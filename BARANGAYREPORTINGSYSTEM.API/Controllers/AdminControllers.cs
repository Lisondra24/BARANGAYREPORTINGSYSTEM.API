using Dapper;
using BarangayReportingAPI.Model;
using BarangayReportingAPI.Services;
using BARANGAYREPORTINGSYSTEM.API.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.IdentityModel.Tokens;
using System.Data;
using System.Data.SqlClient;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Security.Cryptography;

namespace BarangayReportingAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize(Roles = "Admin")]
    public class AdminController : ControllerBase
    {
        private readonly IConfiguration _cfg;
        private readonly IWebHostEnvironment _env;
        private readonly IEmailService _email;
        private readonly IFileStorageService _files;

        public AdminController(IConfiguration cfg, IWebHostEnvironment env, IEmailService email, IFileStorageService files)
        {
            _cfg = cfg;
            _env = env;
            _email = email;
            _files = files;
        }

        // every status a complaint can have (Pending -> In Progress -> Resolved)
        private static readonly string[] AllowedStatuses = { "Pending", "In Progress", "Resolved" };

        // No activity for this many minutes = the old admin session counts as dead
        private const int SessionTimeoutMinutes = 5;

        private SqlConnection Db() => new SqlConnection(_cfg["ConnectionStrings:BarangayReportingDb"]);
        private IActionResult Done(object? data = null, string msg = "Success") => Ok(new { Status = 200, Message = msg, Data = data });

        private class ComplaintOwner
        {
            public string FullName { get; set; } = "";
            public string Email { get; set; } = "";
            public string Status { get; set; } = "";
        }

        // used by Verify to read the user before approving / rejecting
        private class PendingUser
        {
            public string FullName { get; set; } = "";
            public string Email { get; set; } = "";
            public string VerificationStatus { get; set; } = "";
        }

        // ---------- audit log helpers ----------
        // The PHP site sends the admin's real IP in X-Forwarded-For (see includes/api.php)
        private string ClientIp()
        {
            var fwd = Request.Headers["X-Forwarded-For"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(fwd)) return fwd.Split(',')[0].Trim();
            return HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
        }

        // userName = null -> the admin's current name is looked up from dbo.Admins.
        // Never throws, so a logging problem can't break the real action.
        private async Task Audit(SqlConnection db, int? adminId, string? userName, string category, string details, bool failed = false)
        {
            try
            {
                if (details.Length > 500) details = details.Substring(0, 500);
                await db.ExecuteAsync(@"
                    INSERT INTO dbo.AuditLogs (AdminId, UserName, Category, Details, IpAddress, IsFailed)
                    VALUES (@adminId,
                            COALESCE(@userName, (SELECT FullName FROM dbo.Admins WHERE AdminId = @adminId)),
                            @category, @details, @ip, @failed)",
                    new { adminId, userName, category, details, ip = ClientIp(), failed });
            }
            catch { }
        }

        private static async Task<string> UserNameOf(SqlConnection db, int id) =>
            await db.QueryFirstOrDefaultAsync<string>("SELECT FullName FROM dbo.Users WHERE UserId = @id", new { id }) ?? ("user #" + id);

        // ---------- admin login (one device per account) ----------
        [AllowAnonymous]
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequestModel req)
        {
            using var db = Db();
            var a = await db.QueryFirstOrDefaultAsync<AdminRow>(
                "SP_BARANGAYREPORTING_ADMINLOGIN", new { EmailOrUsername = req.EmailOrUsername },
                commandType: CommandType.StoredProcedure);

            if (a == null || !BCrypt.Net.BCrypt.Verify(req.Password, a.PasswordHash))
            {
                await Audit(db, a?.AdminId, req.EmailOrUsername, "Login", "Failed sign-in attempt", true);
                return BadRequest(new { Status = 400, Message = "Invalid Email/Username or Password" });
            }

            if (string.IsNullOrWhiteSpace(req.DeviceId))
                return BadRequest(new { Status = 400, Message = "Device information is required." });

            var deviceId = req.DeviceId.Trim();
            var deviceName = string.IsNullOrWhiteSpace(req.DeviceName) ? "Unknown device" : req.DeviceName.Trim();
            if (deviceName.Length > 150) deviceName = deviceName.Substring(0, 150);

            // ---- one device per admin account ----
            var existing = await db.QueryFirstOrDefaultAsync<AdminSessionRow>(@"
                SELECT DeviceId, DeviceName,
                       CAST(CASE WHEN DATEDIFF(MINUTE, LastActiveAt, GETDATE()) < @mins THEN 1 ELSE 0 END AS BIT) AS IsActive
                FROM dbo.AdminSessions WHERE AdminId = @id",
                new { id = a.AdminId, mins = SessionTimeoutMinutes });

            if (existing != null && existing.IsActive && existing.DeviceId != deviceId)
            {
                await Audit(db, a.AdminId, null, "Login",
                    $"Blocked sign-in on \"{deviceName}\": already logged in on \"{existing.DeviceName}\"", true);
                return StatusCode(409, new
                {
                    Status = 409,
                    Message = $"This account is already logged in on \"{existing.DeviceName}\". Log out there first."
                });
            }

            var sid = Guid.NewGuid().ToString("N");
            await db.ExecuteAsync(@"
                MERGE dbo.AdminSessions AS t
                USING (SELECT @AdminId AS AdminId) AS s ON t.AdminId = s.AdminId
                WHEN MATCHED THEN UPDATE SET DeviceId = @DeviceId, DeviceName = @DeviceName,
                                             SessionToken = @Sid, CreatedAt = GETDATE(), LastActiveAt = GETDATE()
                WHEN NOT MATCHED THEN INSERT (AdminId, DeviceId, DeviceName, SessionToken)
                                      VALUES (@AdminId, @DeviceId, @DeviceName, @Sid);",
                new { AdminId = a.AdminId, DeviceId = deviceId, DeviceName = deviceName, Sid = sid });

            await db.ExecuteAsync("UPDATE dbo.Admins SET LastSeenAt = GETDATE() WHERE AdminId = @id", new { id = a.AdminId });
            await Audit(db, a.AdminId, null, "Login", $"Signed in on {deviceName}");

            var jwt = _cfg.GetSection("JwtSettings");
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt["SecretKey"]!));
            var token = new JwtSecurityToken(jwt["Issuer"], jwt["Audience"],
                new[] {
                    new Claim(JwtRegisteredClaimNames.Sub, a.AdminId.ToString()),
                    new Claim("fullName", a.FullName),
                    new Claim("role", "Admin"),
                    new Claim("sid", sid)
                },
                expires: DateTime.Now.AddMinutes(Convert.ToDouble(jwt["ExpiryMinutes"])),
                signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));

            return Ok(new
            {
                Status = 200,
                Message = "Login successful.",
                Data = new { a.AdminId, a.FullName, a.Email, a.Username, a.ProfilePicturePath },
                Token = new JwtSecurityTokenHandler().WriteToken(token)
            });
        }

        // ---------- my account (settings) ----------
        // The admin id comes from the "sub" claim of the JWT (Program.cs has MapInboundClaims = false)
        private int AdminId => int.Parse(User.FindFirst("sub")!.Value);

        // deletes the old profile picture file, only if it is inside uploads/profiles/admin_*
        private void RemoveOldPhoto(string? rel)
        {
            if (string.IsNullOrEmpty(rel) || !rel.StartsWith("uploads/profiles/admin_")) return;

            var root = Path.GetFullPath(_env.WebRootPath);
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (full.StartsWith(root + Path.DirectorySeparatorChar) && System.IO.File.Exists(full))
                System.IO.File.Delete(full);
        }

        // the page pings this every minute while an admin is working, so "online now" is accurate
        [HttpPost("heartbeat")]
        public async Task<IActionResult> Heartbeat()
        {
            using var db = Db();
            await db.ExecuteAsync("UPDATE dbo.Admins SET LastSeenAt = GETDATE() WHERE AdminId = @id", new { id = AdminId });
            return Done();
        }

        // frees the device lock and removes the admin from the online list
        [HttpPost("logout")]
        public async Task<IActionResult> Logout()
        {
            using var db = Db();
            var sid = User.FindFirst("sid")?.Value ?? "";
            var dev = await db.QueryFirstOrDefaultAsync<string>(
                "SELECT DeviceName FROM dbo.AdminSessions WHERE AdminId = @id AND SessionToken = @sid",
                new { id = AdminId, sid });

            await db.ExecuteAsync("DELETE FROM dbo.AdminSessions WHERE AdminId = @id AND SessionToken = @sid",
                new { id = AdminId, sid });
            await db.ExecuteAsync("UPDATE dbo.Admins SET LastSeenAt = NULL WHERE AdminId = @id", new { id = AdminId });

            await Audit(db, AdminId, null, "Login", dev == null ? "Signed out" : $"Signed out on {dev}");
            return Done(null, "Signed out.");
        }

        [HttpGet("account/me")]
        public async Task<IActionResult> Me()
        {
            using var db = Db();
            var a = await db.QueryFirstOrDefaultAsync(
                "SELECT AdminId, FullName, Username, Email, ProfilePicturePath, CreatedAt FROM dbo.Admins WHERE AdminId = @id",
                new { id = AdminId });

            if (a == null)
                return NotFound(new { Status = 404, Message = "Account not found." });

            return Done(a);
        }

        // NEW: the device this admin is signed in on right now (shown in Settings > General)
        [HttpGet("account/session")]
        public async Task<IActionResult> MySession()
        {
            using var db = Db();
            var sid = User.FindFirst("sid")?.Value ?? "";
            var s = await db.QueryFirstOrDefaultAsync(@"
                SELECT DeviceName, CreatedAt, LastActiveAt
                FROM dbo.AdminSessions WHERE AdminId = @id AND SessionToken = @sid",
                new { id = AdminId, sid });

            if (s == null)
                return NotFound(new { Status = 404, Message = "No active session found." });

            return Done(s);
        }

        [HttpPut("account/me")]
        public async Task<IActionResult> UpdateMe([FromBody] AdminUpdateProfileRequest req)
        {
            var name = (req.FullName ?? "").Trim();
            if (name.Length == 0 || name.Length > 150)
                return BadRequest(new { Status = 400, Message = "Enter your full name (up to 150 characters)." });

            using var db = Db();
            await db.ExecuteAsync("UPDATE dbo.Admins SET FullName = @name WHERE AdminId = @id",
                new { name, id = AdminId });

            await Audit(db, AdminId, null, "Settings", "Updated their profile name");
            return Done(new { fullName = name }, "Profile updated.");
        }

        [HttpPost("account/photo")]
        [RequestSizeLimit(6_000_000)]
        public async Task<IActionResult> UploadPhoto(IFormFile photo)
        {
            if (photo == null || photo.Length == 0)
                return BadRequest(new { Status = 400, Message = "Choose a photo first." });
            if (photo.Length > 5 * 1024 * 1024)
                return BadRequest(new { Status = 400, Message = "The photo must be under 5 MB." });
            if (photo.ContentType is not ("image/jpeg" or "image/png" or "image/webp"))
                return BadRequest(new { Status = 400, Message = "Only JPG, PNG or WEBP images are allowed." });

            using var db = Db();
            var old = await db.QueryFirstOrDefaultAsync<string?>(
                "SELECT ProfilePicturePath FROM dbo.Admins WHERE AdminId = @id", new { id = AdminId });

            string path;
            try { path = await _files.SaveAdminPhotoAsync(photo, AdminId); }
            catch (ArgumentException ex) { return BadRequest(new { Status = 400, Message = ex.Message }); }
            await db.ExecuteAsync("UPDATE dbo.Admins SET ProfilePicturePath = @path WHERE AdminId = @id",
                new { path, id = AdminId });

            RemoveOldPhoto(old);
            await Audit(db, AdminId, null, "Settings", "Changed their profile photo");
            return Done(new { profilePicturePath = path }, "Profile photo updated.");
        }

        [HttpDelete("account/photo")]
        public async Task<IActionResult> RemovePhoto()
        {
            using var db = Db();
            var old = await db.QueryFirstOrDefaultAsync<string?>(
                "SELECT ProfilePicturePath FROM dbo.Admins WHERE AdminId = @id", new { id = AdminId });

            await db.ExecuteAsync("UPDATE dbo.Admins SET ProfilePicturePath = NULL WHERE AdminId = @id",
                new { id = AdminId });

            RemoveOldPhoto(old);
            await Audit(db, AdminId, null, "Settings", "Removed their profile photo");
            return Done(null, "Profile photo removed.");
        }

        // ---------- change password with an email code ----------
        private class AdminContact { public string FullName { get; set; } = ""; public string? Email { get; set; } }
        private class OtpRow { public string CodeHash { get; set; } = ""; public int Attempts { get; set; } public bool Valid { get; set; } }

        private static string MaskEmail(string e)
        {
            var at = e.IndexOf('@');
            if (at < 2) return e;
            return e[0] + new string('*', Math.Min(at - 2, 6)) + e[(at - 1)..];
        }

        [HttpPost("account/password/send-code")]
        public async Task<IActionResult> SendPasswordCode()
        {
            using var db = Db();
            var a = await db.QueryFirstOrDefaultAsync<AdminContact>(
                "SELECT FullName, Email FROM dbo.Admins WHERE AdminId = @id", new { id = AdminId });
            if (a == null || string.IsNullOrWhiteSpace(a.Email))
                return BadRequest(new { Status = 400, Message = "Your account has no email address on file." });

            // one code per minute
            var since = await db.ExecuteScalarAsync<int?>(
                "SELECT DATEDIFF(SECOND, SentAt, GETDATE()) FROM dbo.AdminPasswordOtps WHERE AdminId = @id", new { id = AdminId });
            if (since != null && since < 60)
                return StatusCode(429, new { Status = 429, Message = $"Please wait {60 - since} seconds before asking for a new code." });

            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            await db.ExecuteAsync(@"
                MERGE dbo.AdminPasswordOtps AS t
                USING (SELECT @id AS AdminId) AS s ON t.AdminId = s.AdminId
                WHEN MATCHED THEN UPDATE SET CodeHash = @h, ExpiresAt = DATEADD(MINUTE, 10, GETDATE()), Attempts = 0, SentAt = GETDATE()
                WHEN NOT MATCHED THEN INSERT (AdminId, CodeHash, ExpiresAt, Attempts, SentAt)
                                      VALUES (@id, @h, DATEADD(MINUTE, 10, GETDATE()), 0, GETDATE());",
                new { id = AdminId, h = BCrypt.Net.BCrypt.HashPassword(code) });

            var sent = await _email.SendAsync(a.Email, "Your password change code", EmailTemplates.AdminPasswordCode(a.FullName, code));
            if (!sent)
                return StatusCode(500, new { Status = 500, Message = "We could not send the email. Please try again later." });

            await Audit(db, AdminId, null, "Settings", "Requested a password change code");
            return Done(new { email = MaskEmail(a.Email) }, "Code sent.");
        }

        [HttpPost("account/password/confirm")]
        public async Task<IActionResult> ConfirmPasswordChange([FromBody] AdminPasswordConfirmRequest req)
        {
            var code = (req.Code ?? "").Trim();
            var neu = req.NewPassword ?? "";

            if (code.Length != 6 || !code.All(char.IsDigit))
                return BadRequest(new { Status = 400, Message = "Enter the 6-digit code from your email." });
            if (neu.Length < 8 || neu.Length > 72)
                return BadRequest(new { Status = 400, Message = "The new password must be 8 to 72 characters." });

            using var db = Db();
            var o = await db.QueryFirstOrDefaultAsync<OtpRow>(@"
                SELECT CodeHash, Attempts, CAST(CASE WHEN ExpiresAt > GETDATE() THEN 1 ELSE 0 END AS BIT) AS Valid
                FROM dbo.AdminPasswordOtps WHERE AdminId = @id", new { id = AdminId });

            if (o == null || !o.Valid || o.Attempts >= 5)
            {
                await db.ExecuteAsync("DELETE FROM dbo.AdminPasswordOtps WHERE AdminId = @id", new { id = AdminId });
                return BadRequest(new { Status = 400, Message = "This code has expired. Please request a new one." });
            }

            if (!BCrypt.Net.BCrypt.Verify(code, o.CodeHash))
            {
                await db.ExecuteAsync("UPDATE dbo.AdminPasswordOtps SET Attempts = Attempts + 1 WHERE AdminId = @id", new { id = AdminId });
                await Audit(db, AdminId, null, "Settings", "Failed password change (wrong email code)", true);
                return BadRequest(new { Status = 400, Message = "That code is incorrect." });
            }

            var oldHash = await db.QueryFirstOrDefaultAsync<string>(
                "SELECT PasswordHash FROM dbo.Admins WHERE AdminId = @id", new { id = AdminId });
            if (oldHash != null && BCrypt.Net.BCrypt.Verify(neu, oldHash))
                return BadRequest(new { Status = 400, Message = "Choose a password different from your current one." });

            await db.ExecuteAsync("UPDATE dbo.Admins SET PasswordHash = @h WHERE AdminId = @id",
                new { h = BCrypt.Net.BCrypt.HashPassword(neu), id = AdminId });
            await db.ExecuteAsync("DELETE FROM dbo.AdminPasswordOtps WHERE AdminId = @id", new { id = AdminId });

            await Audit(db, AdminId, null, "Settings", "Changed their password (email code)");
            return Done(null, "Password changed.");
        }

        // ---------- audit logs + online now (admins and residents) ----------
        [HttpGet("audit-logs")]
        public async Task<IActionResult> AuditLogs([FromQuery] int limit = 200)
        {
            limit = Math.Clamp(limit, 1, 500);
            using var db = Db();

            var logs = await db.QueryAsync(@"
                SELECT TOP (@limit) AuditId, UserName, Category, Details, IpAddress, IsFailed, CreatedAt
                FROM dbo.AuditLogs ORDER BY CreatedAt DESC, AuditId DESC", new { limit });

            // active in the last 5 minutes: admins (AdminSessions) + residents on the mobile app (UserSessions)
            var online = (await db.QueryAsync(@"
                SELECT a.AdminId AS Id, a.FullName, a.ProfilePicturePath, s.LastActiveAt AS LastSeenAt,
                       s.DeviceName, 'Administrator' AS Role
                FROM dbo.AdminSessions s JOIN dbo.Admins a ON a.AdminId = s.AdminId
                WHERE a.IsActive = 1 AND s.LastActiveAt >= DATEADD(MINUTE, -@mins, GETDATE())
                UNION ALL
                SELECT u.UserId, u.FullName, u.ProfilePicturePath, s.LastActiveAt,
                       s.DeviceName, 'Resident'
                FROM dbo.UserSessions s JOIN dbo.Users u ON u.UserId = s.UserId
                WHERE u.IsDeleted = 0 AND s.LastActiveAt >= DATEADD(MINUTE, -@mins, GETDATE())
                ORDER BY LastSeenAt DESC", new { mins = 5 })).ToList();

            var stats = await db.QueryFirstAsync(@"
                SELECT (SELECT COUNT(*) FROM dbo.AuditLogs WHERE IsFailed = 0 AND CreatedAt >= CAST(GETDATE() AS DATE)) AS ActionsToday,
                       (SELECT COUNT(*) FROM dbo.AuditLogs WHERE IsFailed = 1 AND Category = 'Login' AND CreatedAt >= CAST(GETDATE() AS DATE)) AS FailedLogins");

            return Done(new
            {
                logs,
                online,
                stats = new { onlineNow = online.Count, actionsToday = (int)stats.ActionsToday, failedLogins = (int)stats.FailedLogins }
            });
        }

        // ---------- dashboard stats ----------
        // counts complaints that are In Progress too
        [HttpGet("stats")]
        public async Task<IActionResult> Stats()
        {
            using var db = Db();
            var counts = await db.QueryFirstAsync(@"
                SELECT (SELECT COUNT(*) FROM dbo.Complaints)                                   AS Total,
                       (SELECT COUNT(*) FROM dbo.Complaints WHERE Status = 'Resolved')         AS Resolved,
                       (SELECT COUNT(*) FROM dbo.Complaints WHERE Status = 'Pending')          AS Pending,
                       (SELECT COUNT(*) FROM dbo.Complaints WHERE Status = 'In Progress')      AS InProgress,
                       (SELECT COUNT(*) FROM dbo.Users WHERE VerificationStatus = 'Approved' AND IsDeleted = 0) AS RegisteredUsers");
            var week = await db.QueryAsync(@"
                SELECT CAST(CreatedAt AS DATE) AS Day, COUNT(*) AS Count FROM dbo.Complaints
                WHERE CreatedAt >= DATEADD(DAY, -6, CAST(GETDATE() AS DATE))
                GROUP BY CAST(CreatedAt AS DATE)");
            var recent = await db.QueryAsync(@"
                SELECT TOP 5 u.FullName, c.Status, COALESCE(c.ResolvedAt, c.CreatedAt) AS At
                FROM dbo.Complaints c JOIN dbo.Users u ON u.UserId = c.UserId
                ORDER BY COALESCE(c.ResolvedAt, c.CreatedAt) DESC");
            var newest = await db.QueryAsync(@"
                SELECT TOP 5 FullName, ProfilePicturePath, CreatedAt FROM dbo.Users
                WHERE IsDeleted = 0 ORDER BY UserId DESC");
            return Done(new { counts, week, recent, newest });
        }

        // ---------- sidebar badges (red dots with a number) ----------
        // residents  = accounts waiting for approval
        // complaints = complaints still Pending
        [HttpGet("badges")]
        public async Task<IActionResult> Badges()
        {
            using var db = Db();
            var b = await db.QueryFirstAsync(@"
                SELECT (SELECT COUNT(*) FROM dbo.Users WHERE VerificationStatus = 'Pending' AND IsDeleted = 0) AS Residents,
                       (SELECT COUNT(*) FROM dbo.Complaints WHERE Status = 'Pending')                          AS Complaints");

            return Done(new { residents = (int)b.Residents, complaints = (int)b.Complaints });
        }

        // ---------- complaints (with email) + status ----------
        [HttpGet("complaints")]
        public async Task<IActionResult> Complaints()
        {
            using var db = Db();
            var rows = await db.QueryAsync(@"
                SELECT c.ComplaintId, c.UserId, u.FullName, u.Email, u.ProfilePicturePath,
                       c.ComplaintText, c.Status, c.CreatedAt
                FROM dbo.Complaints c JOIN dbo.Users u ON u.UserId = c.UserId
                ORDER BY c.CreatedAt DESC");
            return Done(rows);
        }

        // Workflow: Pending -> In Progress -> Resolved (no skipping, no going back)
        [HttpPut("complaints/{id}/status")]
        public async Task<IActionResult> SetStatus(int id, [FromBody] StatusRequest req)
        {
            if (!AllowedStatuses.Contains(req.Status))
                return BadRequest(new { Status = 400, Message = "Invalid status." });

            using var db = Db();

            // get the owner and the current status BEFORE updating
            var owner = await db.QueryFirstOrDefaultAsync<ComplaintOwner>(@"
        SELECT u.FullName, u.Email, c.Status
        FROM dbo.Complaints c JOIN dbo.Users u ON u.UserId = c.UserId
        WHERE c.ComplaintId = @id", new { id });

            if (owner == null)
                return NotFound(new { Status = 404, Message = "Complaint not found." });

            // nothing to change, so no duplicate notification
            if (owner.Status == req.Status)
                return Done(null, "Status unchanged.");

            // only these two moves are allowed
            bool allowed =
                (owner.Status == "Pending" && req.Status == "In Progress") ||
                (owner.Status == "In Progress" && req.Status == "Resolved");

            if (!allowed)
            {
                await Audit(db, AdminId, null, "Complaint",
                    $"Blocked status change on complaint #{id}: {owner.Status} to {req.Status}", true);
                return BadRequest(new
                {
                    Status = 400,
                    Message = $"A complaint cannot go from {owner.Status} to {req.Status}. " +
                              "It must follow Pending → In Progress → Resolved."
                });
            }

            // the message the resident sees in their notifications
            var note = req.Status == "In Progress"
                ? "The barangay is now working on your complaint."
                : "Your complaint was marked as " + req.Status + ".";

            // "AND Status = @current" stops two admins changing the same complaint at the same time
            var changed = await db.ExecuteAsync(@"
        UPDATE dbo.Complaints
        SET Status = @s, ResolvedAt = CASE WHEN @s = 'Resolved' THEN GETDATE() ELSE NULL END
        WHERE ComplaintId = @id AND Status = @current",
                new { s = req.Status, id, current = owner.Status });

            if (changed == 0)
                return Conflict(new { Status = 409, Message = "This complaint was just updated by someone else. Please reload." });

            await db.ExecuteAsync(@"
        INSERT INTO dbo.Notifications (UserId, ComplaintId, Message)
        SELECT UserId, ComplaintId, @note
        FROM dbo.Complaints WHERE ComplaintId = @id", new { id, note });

            await Audit(db, AdminId, null, "Complaint",
                $"Marked complaint #{id} from {owner.FullName} as {req.Status}");

            // email only when it changes to Resolved (no duplicate emails)
            if (req.Status == "Resolved" && !string.IsNullOrWhiteSpace(owner.Email))
            {
                var body = EmailTemplates.ComplaintResolved(owner.FullName, id);

                // SendAsync never throws, so the complaint stays resolved even if the email fails
                await _email.SendAsync(owner.Email, "Your complaint has been resolved", body);
            }

            return Done(null, "Status updated.");
        }

        // ---------- residents registry + pending verification ----------
        [HttpGet("residents")]
        public async Task<IActionResult> Residents()
        {
            using var db = Db();
            var residents = await db.QueryAsync(@"
                SELECT r.ResidentId, r.FullName, p.PurokName, r.Gender, r.BirthYear
                FROM dbo.Residents r LEFT JOIN dbo.Purok p ON p.PurokId = r.PurokId
                ORDER BY r.FullName");
            int withAccounts = await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.Users WHERE VerificationStatus = 'Approved' AND IsDeleted = 0");
            return Done(new { total = residents.Count(), withAccounts, residents });
        }

        [HttpGet("pending")]
        public async Task<IActionResult> Pending()
        {
            using var db = Db();
            var rows = await db.QueryAsync(@"
                SELECT UserId, FullName, Email, IdType, CreatedAt FROM dbo.Users
                WHERE VerificationStatus = 'Pending' AND IsDeleted = 0 ORDER BY CreatedAt");
            return Done(rows);
        }

        // sends an email to the resident when the account is approved or rejected
        [HttpPost("verify/{id}")]
        public async Task<IActionResult> Verify(int id, [FromBody] VerifyRequest req)
        {
            using var db = Db();

            // get the user's details and current status BEFORE updating
            var user = await db.QueryFirstOrDefaultAsync<PendingUser>(
                "SELECT FullName, Email, VerificationStatus FROM dbo.Users WHERE UserId = @id", new { id });

            if (user == null)
                return NotFound(new { Status = 404, Message = "User not found." });

            var newStatus = req.Approve ? "Approved" : "Rejected";

            await db.ExecuteAsync(@"UPDATE dbo.Users SET VerificationStatus = @s, IsActive = @a WHERE UserId = @id",
                new { s = newStatus, a = req.Approve, id });

            await Audit(db, AdminId, null, "Resident", $"{newStatus} the account of {user.FullName}");

            // email only when the status actually changes (no duplicate emails)
            if (user.VerificationStatus != newStatus && !string.IsNullOrWhiteSpace(user.Email))
            {
                var subject = req.Approve
                    ? "Your account has been approved"
                    : "Your account registration was not approved";

                var body = req.Approve
                    ? EmailTemplates.AccountApproved(user.FullName)
                    : EmailTemplates.AccountRejected(user.FullName);

                // SendAsync never throws, so the approval still saves even if the email fails
                await _email.SendAsync(user.Email, subject, body);
            }

            return Done(null, req.Approve ? "Account approved." : "Account rejected.");
        }

        // Private ID photos: only admins can stream them
        [HttpGet("id-image/{userId}/{type}")]
        public async Task<IActionResult> IdImage(int userId, string type)
        {
            string? col = type switch
            {
                "front" => "IdFrontImagePath",
                "back" => "IdBackImagePath",
                "selfie" => "LiveSelfieImagePath",
                _ => null
            };
            if (col == null) return BadRequest();

            using var db = Db();
            var rel = await db.QueryFirstOrDefaultAsync<string>($"SELECT {col} FROM dbo.Users WHERE UserId = @userId", new { userId });
            if (string.IsNullOrEmpty(rel)) return NotFound();

            var root = Path.GetFullPath(Path.Combine(_env.ContentRootPath, "PrivateUploads"));
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar) || !System.IO.File.Exists(full)) return NotFound();

            new FileExtensionContentTypeProvider().TryGetContentType(full, out var ct);
            return PhysicalFile(full, ct ?? "application/octet-stream");
        }

        // ---------- users: list / ban / unban / delete / restore ----------
        [HttpGet("users")]
        public async Task<IActionResult> Users()
        {
            using var db = Db();
            var rows = await db.QueryAsync(@"
                SELECT UserId, FullName, Email, ContactNumber, Age, Gender, ProfilePicturePath,
                       LastLoginAt, BanReason, BanUntil, IsDeleted,
                       CAST(CASE WHEN IsBanned = 1 AND (BanUntil IS NULL OR BanUntil > GETDATE()) THEN 1 ELSE 0 END AS BIT) AS IsBanActive
                FROM dbo.Users WHERE VerificationStatus = 'Approved'
                ORDER BY IsDeleted, FullName");
            return Done(rows);
        }

        [HttpPost("users/{id}/ban")]
        public async Task<IActionResult> Ban(int id, [FromBody] BanRequest req)
        {
            using var db = Db();
            await db.ExecuteAsync(@"
                UPDATE dbo.Users SET IsBanned = 1,
                    BanUntil = CASE WHEN @days > 0 THEN DATEADD(DAY, @days, GETDATE()) ELSE NULL END,
                    BanReason = @reason
                WHERE UserId = @id", new { id, days = req.Days ?? 0, reason = string.IsNullOrWhiteSpace(req.Reason) ? null : req.Reason });

            var length = (req.Days ?? 0) > 0 ? $"{req.Days} day(s)" : "permanently";
            await Audit(db, AdminId, null, "Resident", $"Banned {await UserNameOf(db, id)} ({length})");
            return Done(null, "User banned.");
        }

        [HttpPost("users/{id}/unban")]
        public async Task<IActionResult> Unban(int id)
        {
            using var db = Db();
            await db.ExecuteAsync("UPDATE dbo.Users SET IsBanned = 0, BanUntil = NULL, BanReason = NULL WHERE UserId = @id", new { id });
            await Audit(db, AdminId, null, "Resident", $"Unbanned {await UserNameOf(db, id)}");
            return Done(null, "User unbanned.");
        }

        [HttpDelete("users/{id}")]
        public async Task<IActionResult> Delete(int id)
        {
            using var db = Db();
            await db.ExecuteAsync("UPDATE dbo.Users SET IsDeleted = 1, DeletedAt = GETDATE() WHERE UserId = @id", new { id });
            await Audit(db, AdminId, null, "Resident", $"Deleted the account of {await UserNameOf(db, id)}");
            return Done(null, "Account deleted.");
        }

        [HttpPost("users/{id}/restore")]
        public async Task<IActionResult> Restore(int id)
        {
            using var db = Db();
            await db.ExecuteAsync("UPDATE dbo.Users SET IsDeleted = 0, DeletedAt = NULL WHERE UserId = @id", new { id });
            await Audit(db, AdminId, null, "Resident", $"Restored the account of {await UserNameOf(db, id)}");
            return Done(null, "Account restored.");
        }
    }

    // request bodies for the Settings page (named with "Admin" so they don't clash with ProfileController's classes)
    public class AdminUpdateProfileRequest
    {
        public string? FullName { get; set; }
    }

    public class AdminPasswordConfirmRequest
    {
        public string? Code { get; set; }
        public string? NewPassword { get; set; }
    }

    // the admin's current device session (one row per admin)
    public class AdminSessionRow
    {
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceName { get; set; } = string.Empty;
        public bool IsActive { get; set; }
    }
}