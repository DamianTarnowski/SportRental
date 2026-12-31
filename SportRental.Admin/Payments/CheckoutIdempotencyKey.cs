using System.Security.Cryptography;
using System.Text;

namespace SportRental.Admin.Payments;

internal static class CheckoutIdempotencyKey
{
    public static string Create(Guid customerId, IEnumerable<Guid> holdIds)
        => Hash($"{customerId:N}|{string.Join('|', holdIds.Order().Select(id => id.ToString("N")))}");

    /// <summary>
    /// Goods have no holds to identify the attempt, so the first one is identified by the purchase id from the cart.
    /// </summary>
    public static string ForGoods(Guid customerId, Guid purchaseId) => Hash($"goods|{customerId:N}|{purchaseId:N}");

    private static string Hash(string canonical)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return $"checkout:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }
}
