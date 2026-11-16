using BarangayReportingAPI.Model.Response;

namespace BarangayReportingAPI.IRepository
{
    public interface IEmailVerificationRepository
    {
        Task<ServiceResponse<object>> SendCode(string email);
        Task<ServiceResponse<object>> VerifyCode(string email, string code);
        Task<bool> IsTokenValid(string email, string token);
        Task ConsumeToken(string email, string token);
    }
}