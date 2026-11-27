using BarangayReportingAPI.IRepository;
using BarangayReportingAPI.Model;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BarangayReportingAPI.Controllers
{
    [ApiController]
    [Route("api/ForgotPassword")]
    [EnableRateLimiting("auth")]   // max 10 requests per minute from one IP
    public class PasswordResetController : ControllerBase
    {
        private readonly IPasswordResetRepository _passwordResetRepository;

        public PasswordResetController(IPasswordResetRepository passwordResetRepository)
        {
            _passwordResetRepository = passwordResetRepository;
        }

        // POST api/ForgotPassword/send-code     { "email": "..." }
        [HttpPost("send-code")]
        public async Task<IActionResult> SendCode([FromBody] ForgotPasswordRequest request)
        {
            var result = await _passwordResetRepository.SendCode(request.Email);
            return StatusCode(result.Status, result);
        }

        // POST api/ForgotPassword/verify-code   { "email": "...", "code": "123456" }
        [HttpPost("verify-code")]
        public async Task<IActionResult> VerifyCode([FromBody] VerifyResetCodeRequest request)
        {
            var result = await _passwordResetRepository.VerifyCode(request.Email, request.Code);
            return StatusCode(result.Status, result);
        }

        // POST api/ForgotPassword/reset         { "email": "...", "code": "123456", "newPassword": "..." }
        [HttpPost("reset")]
        public async Task<IActionResult> Reset([FromBody] ResetPasswordRequest request)
        {
            var result = await _passwordResetRepository.ResetPassword(request.Email, request.Code, request.NewPassword);
            return StatusCode(result.Status, result);
        }
    }
}