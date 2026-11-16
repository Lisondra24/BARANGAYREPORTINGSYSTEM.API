using BarangayReportingAPI.Class;
using BarangayReportingAPI.IRepository;
using BarangayReportingAPI.Services;
using BARANGAYREPORTINGSYSTEM.API.Models;
using BARANGAYREPORTINGSYSTEM.API.Services;
using Dapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.IdentityModel.Tokens;
using System.Data.SqlClient;
using System.Text;
using System.Threading.RateLimiting;

namespace BARANGAYREPORTINGSYSTEM.API
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Add services to the container.
            builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("EmailSettings"));
            builder.Services.AddHttpContextAccessor();   // NEW: lets LoginClass read the client IP for the audit log
            builder.Services.AddScoped<IEmailService, EmailService>();
            builder.Services.AddScoped<IChatbotFaqRepository, ChatbotFaqClass>();
            builder.Services.AddScoped<IAnnouncementRepository, AnnouncementClass>();
            builder.Services.AddScoped<IRegisterRepository, RegisterClass>();
            builder.Services.AddScoped<ILoginRepository, LoginClass>();
            builder.Services.AddScoped<IFileStorageService, FileStorageService>();
            builder.Services.AddScoped<IComplaintRepository, ComplaintClass>();
            builder.Services.AddScoped<IPasswordResetRepository, PasswordResetClass>();  
            builder.Services.AddScoped<IEmailVerificationRepository, EmailVerificationClass>(); 

            builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 20 * 1024 * 1024);
            builder.Services.AddRateLimiter(o =>
            {
                o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                o.AddPolicy("auth", http => RateLimitPartition.GetFixedWindowLimiter(
                    http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 10,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
            });

            // CORS (needed if Flutter runs in Chrome / web)
            builder.Services.AddCors(options =>
            {
                options.AddPolicy("AllowAll", policy =>
                {
                    policy.AllowAnyOrigin()
                          .AllowAnyHeader()
                          .AllowAnyMethod();
                });
            });

            builder.Services.AddControllers();
            builder.Services.AddEndpointsApiExplorer();

            builder.Services.AddSwaggerGen(options =>
            {
                options.AddSecurityDefinition("Bearer", new Microsoft.OpenApi.Models.OpenApiSecurityScheme
                {
                    Name = "Authorization",
                    Type = Microsoft.OpenApi.Models.SecuritySchemeType.Http,
                    Scheme = "Bearer",
                    BearerFormat = "JWT",
                    In = Microsoft.OpenApi.Models.ParameterLocation.Header,
                    Description = "Enter your JWT token like this: Bearer {your token}"
                });

                options.AddSecurityRequirement(new Microsoft.OpenApi.Models.OpenApiSecurityRequirement
                {
                    {
                        new Microsoft.OpenApi.Models.OpenApiSecurityScheme
                        {
                            Reference = new Microsoft.OpenApi.Models.OpenApiReference
                            {
                                Type = Microsoft.OpenApi.Models.ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            }
                        },
                        new string[] {}
                    }
                });
            });

            // JWT authentication setup
            var jwtSettings = builder.Configuration.GetSection("JwtSettings");
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.MapInboundClaims = false;
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidateAudience = true,
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        ValidIssuer = jwtSettings["Issuer"],
                        ValidAudience = jwtSettings["Audience"],
                        IssuerSigningKey = new SymmetricSecurityKey(
                            Encoding.UTF8.GetBytes(jwtSettings["SecretKey"]!)),
                        RoleClaimType = "role"
                    };

                    // NEW: an admin token only works while its session row exists.
                    // If another device logs in, or the admin logs out, the old token stops working.
                    // Every admin request also counts as activity (LastActiveAt).
                    options.Events = new JwtBearerEvents
                    {
                        OnTokenValidated = async ctx =>
                        {
                            var p = ctx.Principal;
                            if (p?.FindFirst("role")?.Value != "Admin") return;

                            var sid = p.FindFirst("sid")?.Value;
                            var ok = false;
                            if (!string.IsNullOrEmpty(sid) && int.TryParse(p.FindFirst("sub")?.Value, out var adminId))
                            {
                                var cfg = ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                                using var db = new SqlConnection(cfg["ConnectionStrings:BarangayReportingDb"]);
                                ok = await db.ExecuteAsync(
                                    "UPDATE dbo.AdminSessions SET LastActiveAt = GETDATE() WHERE AdminId = @adminId AND SessionToken = @sid",
                                    new { adminId, sid }) > 0;
                            }
                            if (!ok) ctx.Fail("Session ended.");
                        }
                    };
                });
            builder.Services.AddAuthorization();

            var app = builder.Build();

            if (app.Environment.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            // Only redirect to https outside Development, so plain http works from Flutter
            if (!app.Environment.IsDevelopment())
            {
                app.UseHttpsRedirection();
            }

            app.UseStaticFiles();

            app.UseCors("AllowAll");

            app.UseAuthentication();
            app.UseAuthorization();

            app.MapControllers();

            app.Run();
        }
    }
}