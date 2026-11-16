namespace BarangayReportingAPI.Services
{
    /// <summary>Checks that an upload is REALLY an image, not just a file named .jpg</summary>
    public static class ImageValidator
    {
        public const long MaxBytes = 5 * 1024 * 1024; // 5 MB

        /// <summary>Returns the safe extension (.jpg / .png / .webp) or throws ArgumentException.</summary>
        public static async Task<string> CheckAsync(IFormFile? file, string label = "photo")
        {
            if (file == null || file.Length == 0)
                throw new ArgumentException($"No file was uploaded for {label}.");
            if (file.Length > MaxBytes)
                throw new ArgumentException($"The {label} must be 5 MB or smaller.");

            var h = new byte[12];
            int read = 0;
            using (var s = file.OpenReadStream())
            {
                while (read < h.Length)
                {
                    int n = await s.ReadAsync(h, read, h.Length - read);
                    if (n == 0) break;
                    read += n;
                }
            }
            if (read < 12)
                throw new ArgumentException($"The {label} must be a real JPG, PNG or WEBP image.");

            // JPEG starts with FF D8 FF
            if (h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return ".jpg";

            // PNG starts with 89 50 4E 47 0D 0A 1A 0A
            if (h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47 &&
                h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A) return ".png";

            // WEBP is "RIFF" .... "WEBP"
            if (h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' &&
                h[8] == 'W' && h[9] == 'E' && h[10] == 'B' && h[11] == 'P') return ".webp";

            throw new ArgumentException($"The {label} must be a real JPG, PNG or WEBP image.");
        }
    }

    public class FileStorageService : IFileStorageService
    {
        private readonly IWebHostEnvironment _env;

        public FileStorageService(IWebHostEnvironment env)
        {
            _env = env;
        }

        public async Task<string> SaveIdImageAsync(IFormFile file, string username, string imageType)
        {
            string fileExtension = await ImageValidator.CheckAsync(file, imageType.Replace("_", " "));

            // the username becomes a folder name, so it must be a plain name
            username = Path.GetFileName(username ?? string.Empty);
            if (string.IsNullOrWhiteSpace(username) || username.Trim('.').Length == 0)
                throw new ArgumentException("Invalid username.");

            // Saved OUTSIDE wwwroot: not publicly accessible via static file serving
            string uploadsFolder = Path.Combine(_env.ContentRootPath, "PrivateUploads", username);
            Directory.CreateDirectory(uploadsFolder);

            string fileName = $"{imageType}_{Guid.NewGuid()}{fileExtension}";
            string filePath = Path.Combine(uploadsFolder, fileName);

            using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            return Path.Combine(username, fileName).Replace("\\", "/");
        }

        public async Task<string> SaveComplaintPhotoAsync(IFormFile file, int userId)
        {
            string fileExtension = await ImageValidator.CheckAsync(file, "photo");

            // Public: these photos are meant to be viewed in the feed
            string uploadsFolder = Path.Combine(_env.WebRootPath, "uploads", "complaints", userId.ToString());
            Directory.CreateDirectory(uploadsFolder);

            string fileName = $"{Guid.NewGuid()}{fileExtension}";
            string filePath = Path.Combine(uploadsFolder, fileName);

            using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            return Path.Combine("uploads", "complaints", userId.ToString(), fileName).Replace("\\", "/");
        }

        public async Task<string> SaveAnnouncementPhotoAsync(IFormFile file, int adminId)
        {
            string fileExtension = await ImageValidator.CheckAsync(file, "photo");

            // Public: these photos are meant to be viewed in the feed
            string uploadsFolder = Path.Combine(_env.WebRootPath, "uploads", "announcements", adminId.ToString());
            Directory.CreateDirectory(uploadsFolder);

            string fileName = $"{Guid.NewGuid()}{fileExtension}";
            string filePath = Path.Combine(uploadsFolder, fileName);

            using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            return Path.Combine("uploads", "announcements", adminId.ToString(), fileName).Replace("\\", "/");
        }

        public async Task<string> SaveAdminPhotoAsync(IFormFile file, int adminId)
        {
            string ext = await ImageValidator.CheckAsync(file, "photo");

            string folder = Path.Combine(_env.WebRootPath, "uploads", "profiles", "admin_" + adminId);
            Directory.CreateDirectory(folder);

            string fileName = Guid.NewGuid() + ext;
            using (var stream = new FileStream(Path.Combine(folder, fileName), FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            return $"uploads/profiles/admin_{adminId}/{fileName}";
        }
    }
}