using System.Security.Cryptography;
using System.Text;

namespace SportRental.Admin.Payments;

internal static class CheckoutIdempotencyKey
{
    public static string Create(Guid customerId, IEnumerable<Guid> holdIds)
        => Hash($"{customerId:N}|{string.Join('|', holdIds.Order().Select(id => id.ToString("N")))}");

    /// <summary>
    /// Goods have no holds to identify the attempt. The purchase id comes from the cart, and its content is part of the key,
    /// so an edited cart can never resume a payment for different goods.
    /// </summary>
    public static string ForGoods(Guid customerId, Guid purchaseId, string content) => Hash($"goods|{customerId:N}|{purchaseId:N}|{content}");

    private static string Hash(string canonical)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return $"checkout:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }
}
