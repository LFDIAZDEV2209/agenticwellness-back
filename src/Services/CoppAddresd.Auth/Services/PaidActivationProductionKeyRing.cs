using System.Globalization;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;

namespace CoppAddresd.Auth.Services;

/// <summary>
/// Anillo dedicado a la comprobación pospago de producción. Vive en un secreto
/// cifrado de ECS, no en el sistema de archivos efímero ni en el anillo de Auth.
/// </summary>
internal static class PaidActivationProductionKeyRing
{
    private const int MaxKeyLength = 16_384;

    public static IDataProtectionProvider? TryOpen(string? keyXml)
    {
        if (string.IsNullOrWhiteSpace(keyXml) || keyXml.Length > MaxKeyLength)
            return null;

        try
        {
            using var text = new StringReader(keyXml.TrimStart('\uFEFF'));
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxKeyLength,
            });
            var key = XElement.Load(reader);
            var now = DateTimeOffset.UtcNow;
            if (key.Name != "key"
                || !Guid.TryParse((string?)key.Attribute("id"), out _)
                || !TryDate(key, "activationDate", out var activatesAt) || activatesAt > now
                || !TryDate(key, "expirationDate", out var expiresAt) || expiresAt <= now)
                return null;

            var repository = new ReadOnlyKeyRepository(key);
            var provider = DataProtectionProvider.Create(new DirectoryInfo(AppContext.BaseDirectory), builder =>
            {
                builder.SetApplicationName("CoppAddresd.Auth.PaidWelcome.Production.v1");
                builder.DisableAutomaticKeyGeneration();
                builder.Services.Configure<KeyManagementOptions>(options => options.XmlRepository = repository);
            });
            // Falla cerrado ante un descriptor ilegible en vez de encolar enlaces inválidos.
            _ = provider.CreateProtector("PaidWelcome.Readiness").Protect("ready");
            return provider;
        }
        catch (Exception error) when (error is XmlException or CryptographicException or InvalidOperationException
            or FormatException or ArgumentException)
        {
            // El contenido del secreto no debe aparecer en excepciones ni logs.
            return null;
        }
    }

    private static bool TryDate(XElement key, string name, out DateTimeOffset value) =>
        DateTimeOffset.TryParse((string?)key.Element(name), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out value);

    private sealed class ReadOnlyKeyRepository(XElement key) : IXmlRepository
    {
        public IReadOnlyCollection<XElement> GetAllElements() => [new XElement(key)];
        public void StoreElement(XElement element, string friendlyName) =>
            throw new InvalidOperationException("El anillo de bienvenida es de solo lectura.");
    }
}
