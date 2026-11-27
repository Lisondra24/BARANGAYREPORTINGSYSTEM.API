using BarangayReportingAPI.IRepository;
using BarangayReportingAPI.Model.Response;
using BARANGAYREPORTINGSYSTEM.API.Services;
using Dapper;
using System.Data.SqlClient;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BarangayReportingAPI.Class
{
    public class PasswordResetClass : IPasswordResetRepository
    {
        private const int CodeExpiryMinutes = 10;      // how long a code works
        private const int MaxAttempts = 5;             // wrong tries before the code is dead
        private const int ResendCooldownSeconds = 60;  // wait time between codes
        private const string InvalidCodeMessage = "Invalid or expired code.";

        private readonly IConfiguration _configuration;
        private readonly IEmailService _email;
        private readonly IHttpContextAccessor _http;

        public PasswordResetClass(IConfiguration config, IEmailService email, IHttpContextAccessor http)
        {
            _configuration = config;
            _email = email;
            _http = http;
        }

        private SqlConnection Db() =>
            new SqlConnection(_configuration["ConnectionStrings:BarangayReportingDb"]);

        private class ResetUser
        {
            public int UserId { get; set; }
            public string FullName { get; set; } = string.Empty;
            public string Email { get; set; } = string.Empty;
        }

        private class ResetRow
        {
            public int ResetId { get; set; }
            public string CodeHash { get; set; } = string.Empty;
            public bool IsExpired { get; set; }
            public int Attempts { get; set; }
        }

        // writes a line in the audit log (the admin and the resident can see it)
        private async Task Audit(SqlConnection db, string? userName, string details, bool failed = false, int? userId = null)
        {
            try
            {
                if (details.Length > 500) details = details.Substring(0, 500);
                if (userName != null && userName.Length > 150) userName = userName.Substring(0, 150);
                var ip = _http.HttpContext?.Connection.RemoteIpAddress?.ToString();
                await db.ExecuteAsync(@"
                    INSERT INTO dbo.AuditLogs (AdminId, UserName, Category, Details, IpAddress, IsFailed, UserId)
                    VALUES (NULL, @userName, 'Login', @details, @ip, @failed, @userId)",
                    new { userName, details, ip, failed, userId });
            }
            catch { }
        }

        // ---------- step 1: send the 6-digit code ----------
        public async Task<ServiceResponse<object>> SendCode(string email)
        {
            var service = new ServiceResponse<object>();

            // Always the same answer, so nobody can use this to find out which emails are registered.
            const string genericMessage = "If that email is registered, a 6-digit code has been sent.";

            try
            {
                email = (email ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(email))
                {
                    service.Status = 400;
                    service.Message = "Email is required.";
                    return service;
                }

                using var db = Db();

                var user = await db.QueryFirstOrDefaultAsync<ResetUser>(@"
                    SELECT UserId, FullName, Email
                    FROM dbo.Users
                    WHERE Email = @email AND IsDeleted = 0 AND VerificationStatus = 'Approved'",
                    new { email });

                if (user == null)
                {
                    service.Status = 200;
                    service.Message = genericMessage;
                    return service;
                }

                // Cooldown: do not send another code if one was just sent
                var recent = await db.ExecuteScalarAsync<int>(@"
                    SELECT COUNT(1) FROM dbo.PasswordResets
                    WHERE UserId = @UserId AND CreatedAt > DATEADD(SECOND, -@sec, GETDATE())",
                    new { user.UserId, sec = ResendCooldownSeconds });

                if (recent > 0)
                {
                    service.Status = 200;
                    service.Message = genericMessage;
                    return service;
                }

                // Old unused codes stop working
                await db.ExecuteAsync(
                    "UPDATE dbo.PasswordResets SET IsUsed = 1 WHERE UserId = @UserId AND IsUsed = 0",
                    new { user.UserId });

                // Random 6 digits (cryptographically secure), e.g. 048213
                string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
                string codeHash = BCrypt.Net.BCrypt.HashPassword(code, workFactor: 10);

                await db.ExecuteAsync(@"
                    INSERT INTO dbo.PasswordResets (UserId, CodeHash, ExpiresAt)
                    VALUES (@UserId, @codeHash, DATEADD(MINUTE, @min, GETDATE()))",
                    new { user.UserId, codeHash, min = CodeExpiryMinutes });

                var body = EmailTemplates.PasswordResetCode(user.FullName, code);
                await _email.SendAsync(user.Email, "Your password reset code", body);

                await Audit(db, user.FullName, "Password reset code requested (forgot password)", false, user.UserId);

                service.Status = 200;
                service.Message = genericMessage;
            }
            catch (Exception ex)
            {
                service.Status = 500;
                service.Message = ex.Message;
            }

            return service;
        }

        // ---------- step 2: check the code ----------
        public async Task<ServiceResponse<object>> VerifyCode(string email, string code)
        {
            var service = new ServiceResponse<object>();

            try
            {
                using var db = Db();
                var check = await CheckCode(db, email, code);

                service.Status = check.Ok ? 200 : 400;
                service.Message = check.Ok ? "Code is valid." : check.Message;
            }
            catch (Exception ex)
            {
                service.Status = 500;
                service.Message = ex.Message;
            }

            return service;
        }

        // ---------- step 3: set the new password ----------
        public async Task<ServiceResponse<object>> ResetPassword(string email, string code, string newPassword)
        {
            var service = new ServiceResponse<object>();

            try
            {
                if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8)
                {
                    service.Status = 400;
                    service.Message = "New password must be at least 8 characters.";
                    return service;
                }

                using var db = Db();
                var check = await CheckCode(db, email, code);

                if (!check.Ok)
                {
                    service.Status = 400;
                    service.Message = check.Message;
                    return service;
                }

                string hash = BCrypt.Net.BCrypt.HashPassword(newPassword, workFactor: 12);

                await db.ExecuteAsync(
                    "UPDATE dbo.Users SET PasswordHash = @hash WHERE UserId = @UserId",
                    new { hash, check.UserId });

                // The code (and any other unused ones) can never be used again
                await db.ExecuteAsync(
                    "UPDATE dbo.PasswordResets SET IsUsed = 1 WHERE UserId = @UserId AND IsUsed = 0",
                    new { check.UserId });

                // Security: sign the resident out on every phone (a stolen session dies here)
                await db.ExecuteAsync(
                    "DELETE FROM dbo.UserSessions WHERE UserId = @UserId", new { check.UserId });

                var u = await db.QueryFirstOrDefaultAsync(
                    "SELECT FullName, Username, Email FROM dbo.Users WHERE UserId = @UserId", new { check.UserId });

                // The resident proved they own the email, so remove any login lockout
                try
                {
                    if (u != null)
                    {
                        string un = ((string)u.Username).Trim().ToLowerInvariant();
                        string em = ((string)u.Email).Trim().ToLowerInvariant();
                        await db.ExecuteAsync(
                            "DELETE FROM dbo.LoginAttempts WHERE Identifier IN (@un, @em)", new { un, em });
                    }
                }
                catch { }

                await Audit(db, u != null ? (string)u.FullName : null,
                    "Password reset completed with email code. All sessions signed out.", false, check.UserId);

                service.Status = 200;
                service.Message = "Password has been reset. You can now log in.";
            }
            catch (Exception ex)
            {
                service.Status = 500;
                service.Message = ex.Message;
            }

            return service;
        }

        // ---------- shared check used by verify and reset ----------
        private async Task<(bool Ok, string Message, int UserId)> CheckCode(SqlConnection db, string email, string code)
        {
            email = (email ?? string.Empty).Trim();
            code = (code ?? string.Empty).Trim();

            if (!Regex.IsMatch(code, @"^\d{6}$"))
                return (false, InvalidCodeMessage, 0);

            var user = await db.QueryFirstOrDefaultAsync<ResetUser>(@"
                SELECT UserId, FullName, Email
                FROM dbo.Users
                WHERE Email = @email AND IsDeleted = 0 AND VerificationStatus = 'Approved'",
                new { email });

            if (user == null)
                return (false, InvalidCodeMessage, 0);

            var row = await db.QueryFirstOrDefaultAsync<ResetRow>(@"
                SELECT TOP 1 ResetId, CodeHash, Attempts,
                       CAST(CASE WHEN ExpiresAt < GETDATE() THEN 1 ELSE 0 END AS BIT) AS IsExpired
                FROM dbo.PasswordResets
                WHERE UserId = @UserId AND IsUsed = 0
                ORDER BY ResetId DESC",
                new { user.UserId });

            if (row == null || row.IsExpired)
                return (false, InvalidCodeMessage, 0);

            if (row.Attempts >= MaxAttempts)
                return (false, "Too many wrong attempts. Please request a new code.", 0);

            if (!BCrypt.Net.BCrypt.Verify(code, row.CodeHash))
            {
                await db.ExecuteAsync(
                    "UPDATE dbo.PasswordResets SET Attempts = Attempts + 1 WHERE ResetId = @ResetId",
                    new { row.ResetId });
                return (false, InvalidCodeMessage, 0);
            }

            return (true, string.Empty, user.UserId);
        }
    }
}