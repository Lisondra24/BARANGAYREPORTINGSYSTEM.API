using BarangayReportingAPI.Model.Response;

namespace BarangayReportingAPI.IRepository
{
    public interface IPasswordResetRepository
    {
        Task<ServiceResponse<object>> SendCode(string email);
        Task<ServiceResponse<object>> VerifyCode(string email, string code);
        Task<ServiceResponse<object>> ResetPassword(string email, string code, string newPassword);
    }
}