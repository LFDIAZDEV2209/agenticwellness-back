using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CoppAddresd.Auth.Services;

/// <summary>Verifica avisos de Whop (Standard Webhooks con el secreto <c>ws_</c> sin decodificar).</summary>
internal static class WhopWebhookSignature
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    public static bool IsValid(string secret, string? id, string? timestamp, string? signatures,
        ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (secret.Length == 0 || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(signatures)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs(now.ToUnixTimeSeconds() - (decimal)seconds) > (decimal)Tolerance.TotalSeconds)
            return false;

        var prefix = Encoding.UTF8.GetBytes($"{id}.{timestamp}.");
        var signed = new byte[prefix.Length + body.Length];
        prefix.CopyTo(signed, 0);
        body.CopyTo(signed.AsSpan(prefix.Length));
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed);

        // La cabecera admite varias firmas separadas por espacios durante una rotación.
        var valid = false;
        var candidate = new byte[64];
        foreach (var part in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            valid |= part.StartsWith("v1,", StringComparison.Ordinal)
                && Convert.TryFromBase64String(part[3..], candidate, out var length)
                && CryptographicOperations.FixedTimeEquals(candidate.AsSpan(0, length), expected);
        return valid;
    }
}
