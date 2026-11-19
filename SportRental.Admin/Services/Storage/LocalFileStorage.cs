using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;

namespace SportRental.Admin.Services.Storage
{
    public class LocalFileStorage : IFileStorage, ILocalPrivateFileStorage
    {
        private readonly IWebHostEnvironment _env;
        private readonly ITimeLimitedDataProtector _privateUrlProtector;

        public LocalFileStorage(IWebHostEnvironment env, IDataProtectionProvider? dataProtection = null)
        {
            _env = env;
            var dp = dataProtection ?? DataProtectionProvider.Create("SportRental.PrivateFileStorage");
            _privateUrlProtector = dp
                .CreateProtector(LocalStorageSecurity.ProtectorPurpose)
                .ToTimeLimitedDataProtector();
        }

        public async Task<string> SaveAsync(string relativePath, byte[] content, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(GetPublicRoot(), normalized);
            var dir = Path.GetDirectoryName(fullPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(fullPath, content, ct);
            return "/" + normalized;
        }

        public async Task<string> SaveAsync(string relativePath, Stream content, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(GetPublicRoot(), normalized);
            var dir = Path.GetDirectoryName(fullPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            await using var fs = File.Create(fullPath);
            await content.CopyToAsync(fs, ct);
            return "/" + normalized;
        }

        public async Task<byte[]> ReadAsync(string relativePath, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(GetPublicRoot(), normalized);
            return await File.ReadAllBytesAsync(fullPath, ct);
        }

        public Task<bool> ExistsAsync(string relativePath, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(GetPublicRoot(), normalized);
            return Task.FromResult(File.Exists(fullPath));
        }

        public async Task<string> SavePrivateAsync(string relativePath, byte[] content, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(GetPrivateRoot(), normalized);
            var dir = Path.GetDirectoryName(fullPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(fullPath, content, ct);
            return normalized;
        }

        public async Task<byte[]?> ReadPrivateAsync(string storageReference, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(storageReference))
                return null;

            var normalized = LocalStorageSecurity.NormalizeRelativePath(storageReference.Trim().TrimStart('/'));
            var privatePath = LocalStorageSecurity.ResolveSafeFullPath(GetPrivateRoot(), normalized);
            if (!File.Exists(privatePath))
                return null;

            return await File.ReadAllBytesAsync(privatePath, ct);
        }

        public Task<string> GetPrivateReadUrlAsync(string storageReference, TimeSpan ttl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(storageReference))
                throw new ArgumentException("Storage reference is empty", nameof(storageReference));

            var normalized = LocalStorageSecurity.NormalizeRelativePath(storageReference.Trim().TrimStart('/'));
            var effectiveTtl = ttl <= TimeSpan.Zero ? TimeSpan.FromMinutes(10) : ttl;
            var protectedPayload = _privateUrlProtector.Protect(normalized, effectiveTtl);
            var routeToken = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(protectedPayload));
            return Task.FromResult($"/api/private-files/{routeToken}");
        }

        public async Task<PrivateFileReadResult> ReadPrivateByTokenAsync(string token, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(token))
                return new PrivateFileReadResult(PrivateFileReadStatus.Forbidden);

            string normalized;
            try
            {
                var protectedBytes = WebEncoders.Base64UrlDecode(token);
                var protectedPayload = Encoding.UTF8.GetString(protectedBytes);
                var relativePath = _privateUrlProtector.Unprotect(protectedPayload, out _);
                normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
            {
                return new PrivateFileReadResult(PrivateFileReadStatus.Forbidden);
            }

            var privatePath = LocalStorageSecurity.ResolveSafeFullPath(GetPrivateRoot(), normalized);
            if (File.Exists(privatePath))
            {
                var bytes = await File.ReadAllBytesAsync(privatePath, ct);
                return new PrivateFileReadResult(PrivateFileReadStatus.Ok, bytes, LocalStorageSecurity.GetContentType(normalized));
            }

            var legacyPath = LocalStorageSecurity.ResolveSafeFullPath(GetPublicRoot(), normalized);
            if (File.Exists(legacyPath))
            {
                var bytes = await File.ReadAllBytesAsync(legacyPath, ct);
                return new PrivateFileReadResult(PrivateFileReadStatus.Ok, bytes, LocalStorageSecurity.GetContentType(normalized));
            }

            return new PrivateFileReadResult(PrivateFileReadStatus.NotFound);
        }

        private string GetPublicRoot()
            => Path.GetFullPath(_env.WebRootPath ?? Path.Combine(Directory.GetCurrentDirectory(), "wwwroot"));

        private string GetPrivateRoot()
            => Path.Combine(GetPublicRoot(), LocalStorageSecurity.PrivateFolderName);
    }
}
