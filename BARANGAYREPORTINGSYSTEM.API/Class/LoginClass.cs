using Dapper;
using BarangayReportingAPI.Model.Response;
using BarangayReportingAPI.IRepository;
using BarangayReportingAPI.Model;
using System.Data;
using System.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace BarangayReportingAPI.Class
{
    public class LoginClass : ILoginRepository
    {
        // No heartbeat for this many minutes = the old session counts as dead
        private const int SessionTimeoutMinutes = 30;

        // Lockout: 5 wrong passwords = login locked for 15 minutes
        private const int MaxFailedLogins = 5;   // wrong passwords allowed
        private const int LockMinutes = 15;      // how long the lock lasts

        private readonly IConfiguration _configuration;
        private readonly IHttpContextAccessor _http;
        private readonly SqlConnection conn;

        public LoginClass(IConfiguration config, IHttpContextAccessor http)
        {
            _configuration = config;
            _http = http;
            conn = new SqlConnection(config["ConnectionStrings:BarangayReportingDb"]);
        }

        private class LockInfo
        {
            public int Cnt { get; set; }
            public int? SecondsSinceLast { get; set; }
        }

        // 0 = not locked, otherwise the minutes left
        private async Task<int> LockMinutesLeft(string key)
        {
            var info = await conn.QueryFirstAsync<LockInfo>(@"
                SELECT COUNT(*) AS Cnt,
                       DATEDIFF(SECOND, MAX(AttemptedAt), GETDATE()) AS SecondsSinceLast
                FROM dbo.LoginAttempts
                WHERE Identifier = @key AND AttemptedAt > DATEADD(MINUTE, -@win, GETDATE())",
                new { key, win = LockMinutes });

            if (info.Cnt < MaxFailedLogins || info.SecondsSinceLast == null) return 0;
            var left = LockMinutes * 60 - info.SecondsSinceLast.Value;
            return left <= 0 ? 0 : (int)Math.Ceiling(left / 60.0);
        }

        // Residents have no AdminId, so their rows are saved with AdminId = NULL and the resident's name.
        // Never throws, so a logging problem can't break the login.
        private async Task Audit(string? userName, string details, bool failed = false, int? userId = null)
        {
            try
            {
                if (details.Length > 500) details = details.Substring(0, 500);
                if (userName != null && userName.Length > 150) userName = userName.Substring(0, 150);
                var ip = _http.HttpContext?.Connection.RemoteIpAddress?.ToString();
                await conn.ExecuteAsync(@"
                    INSERT INTO dbo.AuditLogs (AdminId, UserName, Category, Details, IpAddress, IsFailed, UserId)
                    VALUES (NULL, @userName, 'Login', @details, @ip, @failed, @userId)",
                    new { userName, details, ip, failed, userId });
            }
            catch { }
        }

        public async Task<ServiceResponse<object>> GetLogin(string emailOrUsername, string password,
                                                            string? deviceId = null, string? deviceName = null)
        {
            ServiceResponse<object> service = new ServiceResponse<object>();
            try
            {
                // what the user typed, same key for upper/lower case
                var key = (emailOrUsername ?? string.Empty).Trim().ToLowerInvariant();
                if (key.Length > 150) key = key.Substring(0, 150);

                // Locked? Stop here, before even checking the password.
                var minsLeft = await LockMinutesLeft(key);
                if (minsLeft > 0)
                {
                    service.Status = 429;
                    service.Message = $"Too many failed attempts. Try again in {minsLeft} minute{(minsLeft == 1 ? "" : "s")}.";
                    return service;
                }

                var param = new DynamicParameters();
                param.Add("@EmailOrUsername", emailOrUsername);

                var result = await conn.QueryFirstOrDefaultAsync<UserLoginModel>(
                    "SP_BARANGAYREPORTING_GETLOGIN", param, commandType: CommandType.StoredProcedure);

                if (result == null || !BCrypt.Net.BCrypt.Verify(password, result.PasswordHash))
                {
                    await Audit(result?.FullName ?? emailOrUsername, "Failed sign-in attempt (mobile app)", true, result?.UserId);

                    // remember this wrong try
                    await conn.ExecuteAsync(
                        "INSERT INTO dbo.LoginAttempts (Identifier, IpAddress) VALUES (@key, @ip)",
                        new { key, ip = _http.HttpContext?.Connection.RemoteIpAddress?.ToString() });

                    var used = await conn.ExecuteScalarAsync<int>(@"
                        SELECT COUNT(*) FROM dbo.LoginAttempts
                        WHERE Identifier = @key AND AttemptedAt > DATEADD(MINUTE, -@win, GETDATE())",
                        new { key, win = LockMinutes });
                    var left = MaxFailedLogins - used;

                    if (left <= 0)
                    {
                        await Audit(result?.FullName ?? emailOrUsername,
                            $"Login locked for {LockMinutes} minutes after {MaxFailedLogins} failed sign-ins", true, result?.UserId);
                        service.Status = 429;
                        service.Message = $"Too many failed attempts. Try again in {LockMinutes} minutes.";
                        return service;
                    }

                    service.Status = 400;
                    service.Message = left <= 2
                        ? $"Invalid Email/Username or Password. {left} attempt{(left == 1 ? "" : "s")} left."
                        : "Invalid Email/Username or Password";
                    return service;
                }

                // correct password: forget the wrong tries (and old rows)
                await conn.ExecuteAsync(
                    "DELETE FROM dbo.LoginAttempts WHERE Identifier = @key OR AttemptedAt < DATEADD(DAY, -1, GETDATE())",
                    new { key });

                if (result.VerificationStatus == "Pending")
                {
                    service.Status = 403;
                    service.Message = "Your account is still waiting for admin verification.";
                    return service;
                }
                if (result.VerificationStatus == "Rejected")
                {
                    service.Status = 403;
                    service.Message = "Your registration was rejected. Please contact the barangay office.";
                    return service;
                }

                var f = await conn.QueryFirstAsync<AccountFlags>(
                    "SELECT IsBanned, BanUntil, BanReason, IsDeleted FROM dbo.Users WHERE UserId = @Id",
                    new { Id = result.UserId });

                if (f.IsDeleted)
                {
                    service.Status = 403;
                    service.Message = "This account has been deleted.";
                    return service;
                }
                if (f.IsBanned && (f.BanUntil == null || f.BanUntil > DateTime.Now))
                {
                    service.Status = 403;
                    service.Message = (f.BanUntil == null ? "Your account has been banned." : $"Your account is banned until {f.BanUntil:MMM d, yyyy}.")
                                      + (string.IsNullOrWhiteSpace(f.BanReason) ? "" : $" Reason: {f.BanReason}");
                    return service;
                }

                // ---- one device per account ----
                var dev = string.IsNullOrWhiteSpace(deviceName) ? "Unknown device" : deviceName;
                string? sid = null;
                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    var existing = await conn.QueryFirstOrDefaultAsync<UserSessionRow>(@"
                        SELECT DeviceId, DeviceName,
                               CASE WHEN DATEDIFF(MINUTE, LastActiveAt, GETDATE()) < @Mins THEN 1 ELSE 0 END AS IsActive
                        FROM dbo.UserSessions WHERE UserId = @Id",
                        new { Id = result.UserId, Mins = SessionTimeoutMinutes });

                    if (existing != null && existing.IsActive && existing.DeviceId != deviceId)
                    {
                        await Audit(result.FullName, $"Blocked sign-in on \"{dev}\": already logged in on \"{existing.DeviceName}\"", true, result.UserId);
                        service.Status = 409;
                        service.Message = $"This account is already logged in on \"{existing.DeviceName}\". Log out there first.";
                        return service;
                    }

                    sid = Guid.NewGuid().ToString("N");
                    await conn.ExecuteAsync(@"
                        MERGE dbo.UserSessions AS t
                        USING (SELECT @UserId AS UserId) AS s ON t.UserId = s.UserId
                        WHEN MATCHED THEN UPDATE SET DeviceId = @DeviceId, DeviceName = @DeviceName,
                                                     SessionToken = @Sid, CreatedAt = GETDATE(), LastActiveAt = GETDATE()
                        WHEN NOT MATCHED THEN INSERT (UserId, DeviceId, DeviceName, SessionToken)
                                              VALUES (@UserId, @DeviceId, @DeviceName, @Sid);",
                        new
                        {
                            UserId = result.UserId,
                            DeviceId = deviceId,
                            DeviceName = dev,
                            Sid = sid
                        });
                }

                await conn.ExecuteAsync("UPDATE dbo.Users SET LastLoginAt = GETDATE() WHERE UserId = @Id", new { Id = result.UserId });
                await Audit(result.FullName, string.IsNullOrWhiteSpace(deviceId) ? "Signed in (mobile app)" : $"Signed in on {dev}", false, result.UserId);

                service.Status = 200;
                service.Data = new { result.UserId, result.FullName, result.PurokId, result.PurokName, result.Email, result.Username, result.VerificationStatus };
                service.Token = GenerateToken(result, sid);
                service.Message = "Login successful.";
            }
            catch (Exception ex)
            {
                service.Status = 500;
                service.Message = ex.Message;
            }
            return service;
        }

        public async Task<bool> Heartbeat(int userId, string sid)
        {
            var rows = await conn.ExecuteAsync(
                "UPDATE dbo.UserSessions SET LastActiveAt = GETDATE() WHERE UserId = @userId AND SessionToken = @sid",
                new { userId, sid });
            return rows > 0;   // false = this session was replaced or logged out
        }

        public async Task Logout(int userId, string sid)
        {
            var info = await conn.QueryFirstOrDefaultAsync(@"
                SELECT u.FullName, s.DeviceName
                FROM dbo.UserSessions s JOIN dbo.Users u ON u.UserId = s.UserId
                WHERE s.UserId = @userId AND s.SessionToken = @sid", new { userId, sid });

            await conn.ExecuteAsync(
                "DELETE FROM dbo.UserSessions WHERE UserId = @userId AND SessionToken = @sid",
                new { userId, sid });

            if (info != null) await Audit((string)info.FullName, $"Signed out on {(string)info.DeviceName}", false, userId);
        }

        private string GenerateToken(UserLoginModel user, string? sid = null)
        {
            var jwtSettings = _configuration.GetSection("JwtSettings");
            var key = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtSettings["SecretKey"])
            );
            var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
            var claims = new List<Claim>
            {
                new Claim(JwtRegisteredClaimNames.Sub, user.UserId.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, user.Email),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                new Claim("username", user.Username),
                new Claim("fullName", user.FullName),
                new Claim("purokId", user.PurokId.ToString()),
                new Claim("verificationStatus", user.VerificationStatus),
                new Claim("role", "User")
            };
            if (sid != null) claims.Add(new Claim("sid", sid));

            var token = new JwtSecurityToken(
                issuer: jwtSettings["Issuer"],
                audience: jwtSettings["Audience"],
                claims: claims,
                expires: DateTime.Now.AddMinutes(
                    Convert.ToDouble(jwtSettings["ExpiryMinutes"])
                ),
                signingCredentials: credentials
            );
            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}