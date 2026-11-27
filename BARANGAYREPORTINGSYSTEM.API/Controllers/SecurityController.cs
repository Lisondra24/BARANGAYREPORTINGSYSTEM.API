using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Data.SqlClient;
using System.IdentityModel.Tokens.Jwt;

namespace BarangayReportingAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize(Roles = "User")]
    public class SecurityController : ControllerBase
    {
        private readonly IConfiguration _cfg;

        public SecurityController(IConfiguration cfg)
        {
            _cfg = cfg;
        }

        private SqlConnection Db() =>
            new SqlConnection(_cfg["ConnectionStrings:BarangayReportingDb"]);

        private int Uid => int.Parse(User.FindFirst(JwtRegisteredClaimNames.Sub)!.Value);
        private string Sid => User.FindFirst("sid")?.Value ?? "";

        // GET api/Security/devices : the phone(s) logged in to THIS resident's account
        [HttpGet("devices")]
        public async Task<IActionResult> Devices()
        {
            using var db = Db();
            var rows = await db.QueryAsync(@"
                SELECT DeviceName,
                       CreatedAt  AS SignedInAt,
                       LastActiveAt,
                       CAST(CASE WHEN SessionToken = @sid THEN 1 ELSE 0 END AS BIT) AS IsCurrent
                FROM dbo.UserSessions
                WHERE UserId = @u
                ORDER BY LastActiveAt DESC", new { u = Uid, sid = Sid });

            return Ok(new { Status = 200, Data = rows });
        }

        // GET api/Security/activity?limit=50 : only THIS resident's own activity
        [HttpGet("activity")]
        public async Task<IActionResult> Activity([FromQuery] int limit = 50)
        {
            limit = Math.Clamp(limit, 1, 200);
            using var db = Db();
            var rows = await db.QueryAsync(@"
                SELECT TOP (@limit) AuditId, Category, Details, IpAddress, IsFailed, CreatedAt
                FROM dbo.AuditLogs
                WHERE UserId = @u
                ORDER BY CreatedAt DESC, AuditId DESC", new { u = Uid, limit });

            return Ok(new { Status = 200, Data = rows });
        }
    }
}