namespace SportRental.Admin.Services.Storage
{
    public interface IFileStorage
    {
        Task<string> SaveAsync(string relativePath, byte[] content, CancellationToken ct = default);
        Task<string> SaveAsync(string relativePath, Stream content, CancellationToken ct = default);
        Task<byte[]> ReadAsync(string relativePath, CancellationToken ct = default);
        Task<bool> ExistsAsync(string relativePath, CancellationToken ct = default);

        /// <summary>
        /// Saves a file to private storage (no anonymous access). Returns an opaque storage reference
        /// (e.g. blob relative path) to persist. Use <see cref="GetPrivateReadUrlAsync"/> to obtain a
        /// short-lived URL when serving the file to a user.
        /// </summary>
        Task<string> SavePrivateAsync(string relativePath, byte[] content, CancellationToken ct = default);

        /// <summary>
        /// Resolves a stored private-storage reference to a time-limited, read-only URL.
        /// </summary>
        Task<string> GetPrivateReadUrlAsync(string storageReference, TimeSpan ttl, CancellationToken ct = default);

        /// <summary>
        /// Reads raw bytes from private storage (e.g., official KSeF UPO XML stored via <see cref="SavePrivateAsync"/>).
        /// Returns <see langword="null"/> when the artifact does not exist.
        /// </summary>
        Task<byte[]?> ReadPrivateAsync(string storageReference, CancellationToken ct = default) =>
            Task.FromResult<byte[]?>(null);
    }

    public enum PrivateFileReadStatus
    {
        Ok = 0,
        Forbidden = 1,
        NotFound = 2
    }

    public readonly record struct PrivateFileReadResult(
        PrivateFileReadStatus Status,
        byte[]? Content = null,
        string ContentType = "application/octet-stream");

    public interface ILocalPrivateFileStorage
    {
        Task<PrivateFileReadResult> ReadPrivateByTokenAsync(string token, CancellationToken ct = default);
    }

    internal static class LocalStorageSecurity
    {
        public const string PrivateFolderName = "_private";
        public const string ProtectorPurpose = "SportRental.PrivateFileStorage.v1";

        public static string NormalizeRelativePath(string relativePath, bool allowPrivatePrefix = false)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new ArgumentException("Path cannot be empty", nameof(relativePath));

            var normalized = relativePath.Replace('\\', '/').TrimStart('/');
            var segments = normalized.Split('/');
            if (segments.Length == 0)
                throw new ArgumentException("Path cannot be empty", nameof(relativePath));

            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment.Length == 0 || segment is "." or "..")
                    throw new ArgumentException("Path contains invalid segments", nameof(relativePath));

                if (!allowPrivatePrefix && i == 0 && segment.Equals(PrivateFolderName, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Reserved private storage prefix is not allowed", nameof(relativePath));
            }

            return normalized;
        }

        public static string ResolveSafeFullPath(string rootPath, string normalizedRelativePath)
        {
            var root = Path.GetFullPath(rootPath);
            var platformPath = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
            var fullPath = Path.GetFullPath(Path.Combine(root, platformPath));
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var rootPrefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!fullPath.StartsWith(rootPrefix, comparison))
                throw new ArgumentException("Path escapes the storage root", nameof(normalizedRelativePath));

            return fullPath;
        }

        public static string GetContentType(string fileName)
        {
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            return ext switch
            {
                ".pdf" => "application/pdf",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".svg" => "image/svg+xml",
                ".txt" => "text/plain; charset=utf-8",
                ".json" => "application/json",
                ".xml" => "application/xml; charset=utf-8",
                _ => "application/octet-stream"
            };
        }
    }
}
