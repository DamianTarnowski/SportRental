using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace SportRental.Admin.Services.Contracts;

public interface IContractAccessLinkService
{
    string CreatePath(Guid rentalId);
    bool TryResolveRentalId(string token, out Guid rentalId);
}

/// <summary>
/// Tworzy nieprzewidywalny, integralny i ograniczony czasowo token do odczytu umowy.
/// Token jest związany z key ringiem aplikacji, więc przeżywa restart i rotację kluczy,
/// a jednocześnie wygasa automatycznie po upływie ważności.
/// </summary>
public sealed class ContractAccessLinkService : IContractAccessLinkService
{
    private const string PurposeV2 = "RentSpot.ContractAccess.v2";
    private const string LegacyPurposeV1 = "RentSpot.ContractAccess.v1";
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(30);
    private readonly ITimeLimitedDataProtector _protector;
    private readonly IDataProtector _legacyProtector;

    public ContractAccessLinkService(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector(PurposeV2).ToTimeLimitedDataProtector();
        _legacyProtector = provider.CreateProtector(LegacyPurposeV1);
    }

    public string CreatePath(Guid rentalId) => CreatePath(rentalId, DefaultLifetime);

    internal string CreatePath(Guid rentalId, TimeSpan lifetime)
    {
        if (rentalId == Guid.Empty)
            throw new ArgumentException("Rental id cannot be empty.", nameof(rentalId));

        return $"/c/{_protector.Protect(rentalId.ToString("N"), lifetime)}";
    }

    public bool TryResolveRentalId(string token, out Guid rentalId)
    {
        rentalId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048)
            return false;

        try
        {
            var value = _protector.Unprotect(token, out _);
            return Guid.TryParseExact(value, "N", out rentalId) && rentalId != Guid.Empty;
        }
        catch (CryptographicException)
        {
            // Kompatybilność wsteczna dla linków umów wysłanych klientom przed przejściem na tokeny czasowe v2.
            try
            {
                var legacyValue = _legacyProtector.Unprotect(token);
                return Guid.TryParseExact(legacyValue, "N", out rentalId) && rentalId != Guid.Empty;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
    }
}
