using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

namespace SportRental.Admin.Services.Storage
{
    // Wewnętrzny magazyn plików na dysku poza wwwroot:
    // - pliki publiczne (zdjęcia produktów/logo) pod _rootPath (serwowane przez /files z Cache-Control)
    // - pliki prywatne (umowy PDF z danymi osobowymi/PESEL) w izolowanym _rootPath/_private,
    //   udostępniane wyłącznie przez krótkotrwałe tokeny podpisane DataProtection (/api/private-files/{token}).
    public sealed class AppDataFileStorage : IFileStorage, ILocalPrivateFileStorage
    {
        private readonly string _rootPath;
        private readonly string _privateRootPath;
        private readonly string _requestBase;
        private readonly ITimeLimitedDataProtector _privateUrlProtector;

        public AppDataFileStorage(IConfiguration configuration, IDataProtectionProvider? dataProtection = null)
        {
            var configuredRoot = configuration["Storage:RootPath"];
            if (!string.IsNullOrWhiteSpace(configuredRoot))
            {
                _rootPath = Path.GetFullPath(configuredRoot);
                Directory.CreateDirectory(_rootPath);
            }
            else
            {
                var defaultRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "App_Data"));
                try
                {
                    Directory.CreateDirectory(defaultRoot);
                    _rootPath = defaultRoot;
                }
                catch (Exception)
                {
                    _rootPath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sportrental-appdata"));
                    Directory.CreateDirectory(_rootPath);
                }
            }

            var configuredPrivateRoot = configuration["Storage:PrivateRootPath"];
            _privateRootPath = !string.IsNullOrWhiteSpace(configuredPrivateRoot)
                ? Path.GetFullPath(configuredPrivateRoot)
                : Path.Combine(_rootPath, LocalStorageSecurity.PrivateFolderName);
            Directory.CreateDirectory(_privateRootPath);

            _requestBase = configuration["Storage:RequestPath"] ?? "/files";

            var dp = dataProtection ?? DataProtectionProvider.Create("SportRental.PrivateFileStorage");
            _privateUrlProtector = dp
                .CreateProtector(LocalStorageSecurity.ProtectorPurpose)
                .ToTimeLimitedDataProtector();
        }

        public async Task<string> SaveAsync(string relativePath, byte[] content, CancellationToken ct = default)
        {
            using var ms = new MemoryStream(content, writable: false);
            return await SaveAsync(relativePath, ms, ct);
        }

        public async Task<string> SaveAsync(string relativePath, Stream content, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(_rootPath, normalized);
            var dir = Path.GetDirectoryName(fullPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            await using var fs = File.Create(fullPath);
            await content.CopyToAsync(fs, ct);
            return BuildPublicUrl(normalized);
        }

        public async Task<byte[]> ReadAsync(string relativePath, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(_rootPath, normalized);
            return await File.ReadAllBytesAsync(fullPath, ct);
        }

        public Task<bool> ExistsAsync(string relativePath, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(_rootPath, normalized);
            return Task.FromResult(File.Exists(fullPath));
        }

        public async Task<string> SavePrivateAsync(string relativePath, byte[] content, CancellationToken ct = default)
        {
            var normalized = LocalStorageSecurity.NormalizeRelativePath(relativePath);
            var fullPath = LocalStorageSecurity.ResolveSafeFullPath(_privateRootPath, normalized);
            var dir = Path.GetDirectoryName(fullPath)!;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(fullPath, content, ct);
            return normalized;
        }

        public async Task<byte[]?> ReadPrivateAsync(string storageReference, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(storageReference))
                return null;

            var normalized = NormalizeStorageReference(storageReference);
            var privatePath = LocalStorageSecurity.ResolveSafeFullPath(_privateRootPath, normalized);
            if (!File.Exists(privatePath))
                return null;

            return await File.ReadAllBytesAsync(privatePath, ct);
        }

        public Task<string> GetPrivateReadUrlAsync(string storageReference, TimeSpan ttl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(storageReference))
                throw new ArgumentException("Storage reference is empty", nameof(storageReference));

            var normalized = NormalizeStorageReference(storageReference);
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

            var privatePath = LocalStorageSecurity.ResolveSafeFullPath(_privateRootPath, normalized);
            if (File.Exists(privatePath))
            {
                var bytes = await File.ReadAllBytesAsync(privatePath, ct);
                return new PrivateFileReadResult(PrivateFileReadStatus.Ok, bytes, LocalStorageSecurity.GetContentType(normalized));
            }

            // Fallback dla historycznych rekordów zapisanych przed izolacją katalogu _private
            var legacyPath = LocalStorageSecurity.ResolveSafeFullPath(_rootPath, normalized);
            if (File.Exists(legacyPath))
            {
                var bytes = await File.ReadAllBytesAsync(legacyPath, ct);
                return new PrivateFileReadResult(PrivateFileReadStatus.Ok, bytes, LocalStorageSecurity.GetContentType(normalized));
            }

            return new PrivateFileReadResult(PrivateFileReadStatus.NotFound);
        }

        private string NormalizeStorageReference(string storageReference)
        {
            var trimmed = storageReference.Trim();
            var prefix = _requestBase.TrimEnd('/') + "/";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..];
            }
            else if (trimmed.StartsWith("/files/", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed["/files/".Length..];
            }

            return LocalStorageSecurity.NormalizeRelativePath(trimmed);
        }

        private string BuildPublicUrl(string normalized)
            => _requestBase.TrimEnd('/') + "/" + normalized;
    }
}


