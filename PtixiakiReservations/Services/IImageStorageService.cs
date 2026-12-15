using Microsoft.AspNetCore.Http;
using System.Threading.Tasks;

namespace PtixiakiReservations.Services
{
    public interface IImageStorageService
    {
        string UploadsRoot { get; }
        Task<string> SaveAsWebpAsync(IFormFile file, params string[] subFolders);
        Task<string> SaveOriginalAsync(IFormFile file, params string[] subFolders);
        string? ResolvePhysicalPath(string? webPath);
        void DeleteUploadedFile(string? webPath);
    }
}