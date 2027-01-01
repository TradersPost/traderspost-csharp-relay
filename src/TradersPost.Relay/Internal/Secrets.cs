using System.Security.Cryptography;
using System.Text;

namespace TradersPost.Relay.Internal;

internal static class Secrets
{
    public static string Make() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    /// <summary>What is kept in place of a token or a ticket, so that the keys of the store open nothing.</summary>
    public static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public static bool Same(string one, string other) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(one), Encoding.UTF8.GetBytes(other));
}
