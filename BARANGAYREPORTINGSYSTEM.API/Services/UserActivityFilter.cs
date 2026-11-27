using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Data.SqlClient;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace BarangayReportingAPI.Services
{
    /// <summary>
    /// Runs after every API action. When a signed-in RESIDENT changes something,
    /// it writes a line in dbo.AuditLogs so the resident can see it in the app.
    /// </summary>
    public class UserActivityFilter : IAsyncActionFilter
    {
        private readonly IConfiguration _cfg;

        public UserActivityFilter(IConfiguration cfg)
        {
            _cfg = cfg;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var executed = await next();   // run the real action first

            try
            {
                var http = context.HttpContext;
                var user = http.User;
                if (user?.Identity?.IsAuthenticated != true || !user.IsInRole("User")) return;

                var sub = user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                          ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (!int.TryParse(sub, out var userId)) return;

                int status = 200;
                if (executed.Exception != null && !executed.ExceptionHandled) status = 500;
                else if (executed.Result is ObjectResult o) status = o.StatusCode ?? 200;
                else if (executed.Result is StatusCodeResult s) status = s.StatusCode;

                var method = http.Request.Method.ToUpperInvariant();
                var path = (http.Request.Path.Value ?? "").TrimEnd('/').ToLowerInvariant();

                string? category = null, details = null;
                bool failed = false;

                if (method == "PUT" && path == "/api/profile")
                {
                    if (status < 300) { category = "Settings"; details = "Updated their profile information"; }
                }
                else if (method == "POST" && path == "/api/profile/photo")
                {
                    if (status < 300) { category = "Settings"; details = "Changed their profile photo"; }
                }
                else if (method == "POST" && path == "/api/profile/password")
                {
                    category = "Settings";
                    if (status < 300) details = "Changed their password";
                    else { details = "Failed password change"; failed = true; }
                }
                else if (method == "DELETE" && path == "/api/profile")
                {
                    if (status < 300) { category = "Settings"; details = "Deleted their account"; }
                }
                else if (method == "POST" && path == "/api/complaint")
                {
                    if (status < 300) { category = "Complaint"; details = "Posted a new complaint / request"; }
                }

                if (category == null || details == null) return;

                using var db = new SqlConnection(_cfg["ConnectionStrings:BarangayReportingDb"]);
                await db.ExecuteAsync(@"
                    INSERT INTO dbo.AuditLogs (AdminId, UserName, Category, Details, IpAddress, IsFailed, UserId)
                    SELECT NULL, u.FullName, @category, @details, @ip, @failed, u.UserId
                    FROM dbo.Users u WHERE u.UserId = @userId",
                    new
                    {
                        category,
                        details,
                        ip = http.Connection.RemoteIpAddress?.ToString(),
                        failed,
                        userId
                    });
            }
            catch
            {
                // the audit log must never break the real request
            }
        }
    }
}