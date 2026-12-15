using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace PtixiakiReservations.Services
{
    public class ImageStorageService : IImageStorageService
    {
        private readonly string _webRootPath;
        public string UploadsRoot { get; }

        public ImageStorageService(IConfiguration config, IWebHostEnvironment env)
        {
            _webRootPath = env.WebRootPath;

            var configuredPath = config["Storage:UploadsPath"];
            UploadsRoot = !string.IsNullOrWhiteSpace(configuredPath)
                ? Path.GetFullPath(configuredPath)
                : Path.GetFullPath(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "PtixiakiUploads"));

            Directory.CreateDirectory(UploadsRoot);
        }

        public async Task<string> SaveAsWebpAsync(IFormFile file, params string[] subFolders)
        {
            var targetFolder = Path.Combine(new[] { UploadsRoot }.Concat(subFolders).ToArray());
            Directory.CreateDirectory(targetFolder);

            var uniqueFileName = $"{Guid.NewGuid()}.webp";
            var fullPath = Path.Combine(targetFolder, uniqueFileName);

            using (var image = await Image.LoadAsync(file.OpenReadStream()))
            {
                if (image.Width > 1920)
                {
                    int newHeight = (int)((double)image.Height / image.Width * 1920);
                    image.Mutate(x => x.Resize(1920, newHeight));
                }

                await image.SaveAsync(fullPath, new WebpEncoder { Quality = 80 });
            }

            return $"/images/{string.Join("/", subFolders)}/{uniqueFileName}";
        }

        public async Task<string> SaveOriginalAsync(IFormFile file, params string[] subFolders)
        {
            var targetFolder = Path.Combine(new[] { UploadsRoot }.Concat(subFolders).ToArray());
            Directory.CreateDirectory(targetFolder);

            var uniqueFileName = $"{Guid.NewGuid()}_{Path.GetFileName(file.FileName)}";
            var fullPath = Path.Combine(targetFolder, uniqueFileName);

            using (var stream = new FileStream(fullPath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            return $"/images/{string.Join("/", subFolders)}/{uniqueFileName}";
        }

        public string? ResolvePhysicalPath(string? webPath)
        {
            if (string.IsNullOrWhiteSpace(webPath)) return null;

            var clean = webPath.Replace('\\', '/').TrimStart('/');
            if (clean.Contains("..")) return null;

            var relativeUnderImages = clean.StartsWith("images/", StringComparison.OrdinalIgnoreCase)
                ? clean.Substring("images/".Length)
                : clean;

            var uploadCandidate = Path.GetFullPath(Path.Combine(UploadsRoot, relativeUnderImages));
            if (uploadCandidate.StartsWith(UploadsRoot, StringComparison.Ordinal) && File.Exists(uploadCandidate))
                return uploadCandidate;

            if (!string.IsNullOrEmpty(_webRootPath))
            {
                var webRootFull = Path.GetFullPath(_webRootPath);
                var directCandidate = Path.GetFullPath(Path.Combine(webRootFull, clean));
                if (directCandidate.StartsWith(webRootFull, StringComparison.Ordinal) && File.Exists(directCandidate))
                    return directCandidate;

                var imagesCandidate = Path.GetFullPath(Path.Combine(webRootFull, "images", relativeUnderImages));
                if (imagesCandidate.StartsWith(webRootFull, StringComparison.Ordinal) && File.Exists(imagesCandidate))
                    return imagesCandidate;
            }

            return null;
        }

        public void DeleteUploadedFile(string? webPath)
        {
            if (string.IsNullOrWhiteSpace(webPath)) return;

            var clean = webPath.Replace('\\', '/').TrimStart('/');
            if (clean.Contains("..")) return;

            var relativeUnderImages = clean.StartsWith("images/", StringComparison.OrdinalIgnoreCase)
                ? clean.Substring("images/".Length)
                : clean;

            var fullPath = Path.GetFullPath(Path.Combine(UploadsRoot, relativeUnderImages));
            if (fullPath.StartsWith(UploadsRoot, StringComparison.Ordinal) && File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
    }
}