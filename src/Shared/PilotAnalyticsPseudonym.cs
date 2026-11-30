using System.Security.Cryptography;

namespace CoppAddresd.Shared.Security;

// API y Auth calculan el mismo subject para la ingesta y la purga.
internal static class PilotAnalyticsPseudonym
{
    public const string KeyPath = "PilotAnalytics:PseudonymKey";

    public static string? Compute(string? encodedKey, Guid userId)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            return TryDecode(encodedKey, key)
                ? Convert.ToHexStringLower(HMACSHA256.HashData(key, userId.ToByteArray()))
                : null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static bool IsValidKey(string? encodedKey)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            return TryDecode(encodedKey, key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static bool TryDecode(string? encodedKey, Span<byte> key) =>
        encodedKey is not null &&
        Convert.TryFromBase64String(encodedKey, key, out var written) && written == key.Length;
}
