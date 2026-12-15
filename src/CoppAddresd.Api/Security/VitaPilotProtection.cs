using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace CoppAddresd.Api.Security;

/// <summary>
/// Cifra la sesión del piloto con una subclave del secreto de captura, compartido por todas las
/// tareas. Un despliegue o una segunda réplica deben poder abrirla en mitad de una llamada.
/// </summary>
public sealed class VitaPilotProtection
{
    // El prefijo identifica clave, algoritmo y datos asociados: rotar es añadir otra versión.
    private const string Version = "vp1";
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("CoppAddresd.Vita.Pilot.v1");
    private readonly byte[] key;

    public VitaPilotProtection(string sharedSecret)
    {
        if (!VitaProposalTokens.ValidSecret(sharedSecret))
            throw new InvalidOperationException("Vita:CaptureProposalSecret debe ser una clave dedicada de 32 bytes en Base64.");
        var secret = Convert.FromBase64String(sharedSecret);
        try { key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, info: Purpose); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    /// <param name="scope">Huella del titular y de la sesión. Un valor copiado a otra no se abre.</param>
    /// <param name="value">Contenido de la sesión.</param>
    public string Protect(string scope, string value)
    {
        var plaintext = Encoding.UTF8.GetBytes(value);
        var sealedValue = new byte[NonceLength + plaintext.Length + TagLength];
        var nonce = sealedValue.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagLength);
        aes.Encrypt(nonce, plaintext, sealedValue.AsSpan(NonceLength, plaintext.Length),
            sealedValue.AsSpan(NonceLength + plaintext.Length), Associated(scope));
        CryptographicOperations.ZeroMemory(plaintext);
        return $"{Version}.{WebEncoders.Base64UrlEncode(sealedValue)}";
    }

    /// <summary>Cualquier fallo lanza la misma excepción, sin indicar la causa.</summary>
    public string Unprotect(string scope, string token)
    {
        try
        {
            if (!token.StartsWith(Version + ".", StringComparison.Ordinal)) throw new CryptographicException();
            var sealedValue = WebEncoders.Base64UrlDecode(token[(Version.Length + 1)..]);
            if (sealedValue.Length < NonceLength + TagLength) throw new CryptographicException();
            var plaintext = new byte[sealedValue.Length - NonceLength - TagLength];
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(sealedValue.AsSpan(0, NonceLength), sealedValue.AsSpan(NonceLength, plaintext.Length),
                sealedValue.AsSpan(NonceLength + plaintext.Length), plaintext, Associated(scope));
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw new CryptographicException("Sesión del piloto no disponible.");
        }
    }

    private static byte[] Associated(string scope) => Encoding.UTF8.GetBytes($"{Version}|{scope}");
}
