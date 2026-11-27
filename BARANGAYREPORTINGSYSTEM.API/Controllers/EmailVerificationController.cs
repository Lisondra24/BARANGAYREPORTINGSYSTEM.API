using BarangayReportingAPI.IRepository;
using BarangayReportingAPI.Model;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace BarangayReportingAPI.Controllers
{
    [ApiController]
    [Route("api/EmailVerification")]
    [EnableRateLimiting("auth")]
    public class EmailVerificationController : ControllerBase
    {
        private readonly IEmailVerificationRepository _repo;

        public EmailVerificationController(IEmailVerificationRepository repo) 
        {
            _repo = repo;
        }

        [HttpPost("send-code")]
        public async Task<IActionResult> SendCode([FromBody] SendEmailCodeRequest request)
        {
            var result = await _repo.SendCode(request.Email);
            return StatusCode(result.Status, result);
        }

        
        [HttpPost("verify-code")]
        public async Task<IActionResult> VerifyCode([FromBody] VerifyEmailCodeRequest request)
        {
            var result = await _repo.VerifyCode(request.Email, request.Code);
            return StatusCode(result.Status, result);
        }
    }
}