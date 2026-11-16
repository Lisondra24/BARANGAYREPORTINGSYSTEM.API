using BarangayReportingAPI.IRepository;
using BarangayReportingAPI.Model.Response;
using BARANGAYREPORTINGSYSTEM.API.Services;
using Dapper;
using System.Data.SqlClient;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BarangayReportingAPI.Class
{
    public class EmailVerificationClass : IEmailVerificationRepository
    {
        private const int CodeExpiryMinutes = 10;      // the 6 digits work for 10 minutes
        private const int TokenExpiryMinutes = 30;     // after verifying, you have 30 minutes to finish registering
        private const int MaxAttempts = 5;             // wrong tries before the code is dead
        private const int ResendCooldownSeconds = 60;  // wait between codes
        private const int MaxCodesPerHour = 5;

        private readonly IConfiguration _configuration;
        private readonly IEmailService _email;

        public EmailVerificationClass(IConfiguration config, IEmailService email)
        {
            _configuration = config;
            _email = email;
        }

        private SqlConnection Db() =>
            new SqlConnection(_configuration["ConnectionStrings:BarangayReportingDb"]);

        private class CodeRow
        {
            public int VerificationId { get; set; }
            public string CodeHash { get; set; } = string.Empty;
            public int Attempts { get; set; }
            public bool IsExpired { get; set; }
        }

        private static string Normalize(string? email) => (email ?? string.Empty).Trim().ToLowerInvariant();

        private static bool IsValidEmail(string email)
        {
            if (email.Length == 0 || email.Length > 150) return false;
            try { return new MailAddress(email).Address == email; }
            catch { return false; }
        }

        private static string Mask(string email)
        {
            var at = email.IndexOf('@');
            if (at <= 1) return email;
            return email[0] + new string('*', Math.Min(at - 1, 5)) + email.Substring(at);
        }

        // ---------- step 1: email a 6-digit code ----------
        public async Task<ServiceResponse<object>> SendCode(string email)
        {
            var service = new ServiceResponse<object>();
            try
            {
                email = Normalize(email);
                if (!IsValidEmail(email))
                {
                    service.Status = 400;
                    service.Message = "Enter a valid email address.";
                    return service;
                }

                using var db = Db();

                var taken = await db.ExecuteScalarAsync<int>(
                    "SELECT COUNT(1) FROM dbo.Users WHERE Email = @email AND IsDeleted = 0", new { email });
                if (taken > 0)
                {
                    service.Status = 409;
                    service.Message = "This email is already registered.";
                    return service;
                }

                var recent = await db.ExecuteScalarAsync<int>(@"
                    SELECT COUNT(1) FROM dbo.EmailVerifications
                    WHERE Email = @email AND CreatedAt > DATEADD(SECOND, -@sec, GETDATE())",
                    new { email, sec = ResendCooldownSeconds });
                if (recent > 0)
                {
                    service.Status = 429;
                    service.Message = $"Please wait {ResendCooldownSeconds} seconds before asking for a new code.";
                    return service;
                }

                var hourly = await db.ExecuteScalarAsync<int>(@"
                    SELECT COUNT(1) FROM dbo.EmailVerifications
                    WHERE Email = @email AND CreatedAt > DATEADD(HOUR, -1, GETDATE())", new { email });
                if (hourly >= MaxCodesPerHour)
                {
                    service.Status = 429;
                    service.Message = "Too many requests for this email. Please try again in an hour.";
                    return service;
                }

                // old unused codes stop working
                await db.ExecuteAsync(
                    "UPDATE dbo.EmailVerifications SET IsUsed = 1 WHERE Email = @email AND IsUsed = 0", new { email });

                string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
                string codeHash = BCrypt.Net.BCrypt.HashPassword(code, workFactor: 10);

                int id = await db.QuerySingleAsync<int>(@"
                    INSERT INTO dbo.EmailVerifications (Email, CodeHash, ExpiresAt)
                    VALUES (@email, @codeHash, DATEADD(MINUTE, @min, GETDATE()));
                    SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new { email, codeHash, min = CodeExpiryMinutes });

                var sent = await _email.SendAsync(email, "Your email verification code",
                    EmailTemplates.EmailVerificationCode(code));
                if (!sent)
                {
                    await db.ExecuteAsync("UPDATE dbo.EmailVerifications SET IsUsed = 1 WHERE VerificationId = @id", new { id });
                    service.Status = 500;
                    service.Message = "We could not send the email. Please try again later.";
                    return service;
                }

                service.Status = 200;
                service.Message = $"We sent a 6-digit code to {Mask(email)}. It expires in {CodeExpiryMinutes} minutes.";
            }
            catch (Exception ex)
            {
                service.Status = 500;
                service.Message = ex.Message;
            }
            return service;
        }

        // ---------- step 2: check the code, give back a token ----------
        public async Task<ServiceResponse<object>> VerifyCode(string email, string code)
        {
            var service = new ServiceResponse<object>();
            try
            {
                email = Normalize(email);
                code = (code ?? string.Empty).Trim();

                if (!Regex.IsMatch(code, @"^\d{6}$"))
                {
                    service.Status = 400;
                    service.Message = "Enter the 6-digit code.";
                    return service;
                }

                using var db = Db();
                var row = await db.QueryFirstOrDefaultAsync<CodeRow>(@"
                    SELECT TOP 1 VerificationId, CodeHash, Attempts,
                           CAST(CASE WHEN ExpiresAt < GETDATE() THEN 1 ELSE 0 END AS BIT) AS IsExpired
                    FROM dbo.EmailVerifications
                    WHERE Email = @email AND IsUsed = 0 AND VerifiedToken IS NULL
                    ORDER BY VerificationId DESC", new { email });

                if (row == null || row.IsExpired)
                {
                    service.Status = 400;
                    service.Message = "This code has expired. Please request a new one.";
                    return service;
                }
                if (row.Attempts >= MaxAttempts)
                {
                    service.Status = 400;
                    service.Message = "Too many wrong tries. Please request a new code.";
                    return service;
                }
                if (!BCrypt.Net.BCrypt.Verify(code, row.CodeHash))
                {
                    await db.ExecuteAsync(
                        "UPDATE dbo.EmailVerifications SET Attempts = Attempts + 1 WHERE VerificationId = @id",
                        new { id = row.VerificationId });
                    var left = MaxAttempts - row.Attempts - 1;
                    service.Status = 400;
                    service.Message = left > 0
                        ? $"Wrong code. {left} {(left == 1 ? "try" : "tries")} left."
                        : "Too many wrong tries. Please request a new code.";
                    return service;
                }

                // right code: give a one-time token that the registration must send
                string token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                    .Replace('+', '-').Replace('/', '_').TrimEnd('=');

                await db.ExecuteAsync(@"
                    UPDATE dbo.EmailVerifications
                    SET VerifiedToken = @token, VerifiedExpiresAt = DATEADD(MINUTE, @min, GETDATE())
                    WHERE VerificationId = @id",
                    new { token, min = TokenExpiryMinutes, id = row.VerificationId });

                service.Status = 200;
                service.Message = "Email verified.";
                service.Data = new { verificationToken = token };
            }
            catch (Exception ex)
            {
                service.Status = 500;
                service.Message = ex.Message;
            }
            return service;
        }

        // ---------- used by the registration ----------
        public async Task<bool> IsTokenValid(string email, string token)
        {
            email = Normalize(email);
            if (string.IsNullOrWhiteSpace(token)) return false;
            using var db = Db();
            var n = await db.ExecuteScalarAsync<int>(@"
                SELECT COUNT(1) FROM dbo.EmailVerifications
                WHERE Email = @email AND VerifiedToken = @token
                  AND IsUsed = 0 AND VerifiedExpiresAt > GETDATE()",
                new { email, token });
            return n > 0;
        }

        public async Task ConsumeToken(string email, string token)
        {
            email = Normalize(email);
            using var db = Db();
            await db.ExecuteAsync(
                "UPDATE dbo.EmailVerifications SET IsUsed = 1 WHERE Email = @email AND VerifiedToken = @token",
                new { email, token });
        }
    }
}