using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SportRental.Admin.Services.Invoices.Ksef;

/// <summary>
/// Kryptografia zgodna z oficjalną specyfikacją KSeF API 2.0 (v2.10.0):
/// - RSA-OAEP z SHA-256 do szyfrowania tokenu autoryzacyjnego (<c>token|timestampMs</c>) oraz 32-bajtowego klucza AES sesji online,
/// - AES-256-CBC z wypełnieniem PKCS7 do szyfrowania dokumentu XML FA(3),
/// - SHA-256 (Base64) skrótów faktury przed i po zaszyfrowaniu.
/// </summary>
public static class KsefV2Crypto
{
    public sealed record EncryptedInvoicePackage(
        byte[] EncryptedBytes,
        string PlainSha256Base64,
        long PlainSize,
        string EncryptedSha256Base64,
        long EncryptedSize);

    public static X509Certificate2 LoadCertificateFromBase64Der(string base64Der)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(base64Der);
        var cleaned = base64Der
            .Replace("-----BEGIN CERTIFICATE-----", string.Empty, StringComparison.Ordinal)
            .Replace("-----END CERTIFICATE-----", string.Empty, StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();
        var derBytes = Convert.FromBase64String(cleaned);
        return X509CertificateLoader.LoadCertificate(derBytes);
    }

    public static string EncryptTokenForChallenge(string ksefToken, long timestampMs, X509Certificate2 certificate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ksefToken);
        ArgumentNullException.ThrowIfNull(certificate);

        using var rsa = certificate.GetRSAPublicKey()
            ?? throw new InvalidOperationException("Certyfikat publiczny KSeF nie zawiera klucza RSA.");
        var payload = Encoding.UTF8.GetBytes($"{ksefToken.Trim()}|{timestampMs}");
        var encrypted = rsa.Encrypt(payload, RSAEncryptionPadding.OaepSHA256);
        return Convert.ToBase64String(encrypted);
    }

    public static (byte[] Key32, byte[] Iv16) GenerateSymmetricKeyAndIv() =>
        (RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(16));

    public static string EncryptSymmetricKey(byte[] key32, X509Certificate2 certificate)
    {
        if (key32 is null || key32.Length != 32)
            throw new ArgumentException("Klucz symetryczny AES-256 musi mieć dokładnie 32 bajty.", nameof(key32));
        ArgumentNullException.ThrowIfNull(certificate);

        using var rsa = certificate.GetRSAPublicKey()
            ?? throw new InvalidOperationException("Certyfikat publiczny KSeF nie zawiera klucza RSA.");
        var encrypted = rsa.Encrypt(key32, RSAEncryptionPadding.OaepSHA256);
        return Convert.ToBase64String(encrypted);
    }

    public static EncryptedInvoicePackage EncryptInvoiceAes256Cbc(byte[] plainXmlBytes, byte[] key32, byte[] iv16)
    {
        if (plainXmlBytes is null || plainXmlBytes.Length == 0)
            throw new ArgumentException("Dokument XML faktury jest pusty.", nameof(plainXmlBytes));
        if (key32 is null || key32.Length != 32)
            throw new ArgumentException("Klucz AES-256 musi mieć 32 bajty.", nameof(key32));
        if (iv16 is null || iv16.Length != 16)
            throw new ArgumentException("Wektor inicjalizujący IV musi mieć 16 bajtów.", nameof(iv16));

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key32;
        aes.IV = iv16;

        byte[] encryptedBytes;
        using (var encryptor = aes.CreateEncryptor())
        using (var ms = new MemoryStream())
        {
            using (var cs = new CryptoStream(ms, encryptor, CryptoStreamMode.Write))
            {
                cs.Write(plainXmlBytes, 0, plainXmlBytes.Length);
                cs.FlushFinalBlock();
            }
            encryptedBytes = ms.ToArray();
        }

        return new EncryptedInvoicePackage(
            EncryptedBytes: encryptedBytes,
            PlainSha256Base64: ComputeSha256Base64(plainXmlBytes),
            PlainSize: plainXmlBytes.LongLength,
            EncryptedSha256Base64: ComputeSha256Base64(encryptedBytes),
            EncryptedSize: encryptedBytes.LongLength);
    }

    public static byte[] DecryptInvoiceAes256Cbc(byte[] encryptedBytes, byte[] key32, byte[] iv16)
    {
        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = key32;
        aes.IV = iv16;

        using var decryptor = aes.CreateDecryptor();
        using var ms = new MemoryStream(encryptedBytes);
        using var cs = new CryptoStream(ms, decryptor, CryptoStreamMode.Read);
        using var output = new MemoryStream();
        cs.CopyTo(output);
        return output.ToArray();
    }

    public static string ComputeSha256Base64(byte[] data) =>
        Convert.ToBase64String(SHA256.HashData(data));
}
