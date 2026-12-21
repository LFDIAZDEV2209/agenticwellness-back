using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace CoppAddresd.Auth.Configuration;

public sealed record PaidActivationDemoSettings(Uri? WebOrigin, TimeSpan LinkLifetime)
{
    public Uri? AppOrigin { get; init; }
    public string? AppUrl => AppOrigin is null ? null : new Uri(AppOrigin, "/?wellnessJourney=1").ToString();
    private IReadOnlySet<string>? RestrictedRecipients { get; init; }
    private byte[]? ProductionAccessHash { get; init; }
    private DateTimeOffset? ProductionWindowEnd { get; init; }
    private bool AllowAllProductionRecipients { get; init; }
    private bool AllowPublicCheckout { get; init; }
    /// <summary>Hay una pasarela configurada: ninguna confirmación simulada puede conceder acceso.</summary>
    public bool RealPayments { get; private init; }
    public bool IsProductionTest { get; private init; }
    public bool RequiresCheckoutKey => RestrictedRecipients is not null;
    public Uri? PublicLinkOrigin => RequiresCheckoutKey ? WebOrigin : null;
    public bool NativeSetupEnabled => !IsProductionTest
        || LegalDocumentsFor("es") is not null || LegalDocumentsFor("en") is not null;
    private bool WindowOpen => ProductionWindowEnd is null || ProductionWindowEnd > DateTimeOffset.UtcNow;
    public bool AllowsRecipient(string email) =>
        (AllowPublicCheckout || RealPayments || WindowOpen)
        && (AllowAllProductionRecipients || (RestrictedRecipients?.Contains(email) ?? true));

    public bool AllowsCheckoutCode(string? code) => !RealPayments && (!IsProductionTest || WindowOpen
        && ProductionAccessHash is { } accessHash
        && code?.Length == 43 && CryptographicOperations.FixedTimeEquals(
            accessHash, SHA256.HashData(Encoding.UTF8.GetBytes(code))));

    /// <summary>Confirmación pública simulada.</summary>
    public bool AllowsPublicCheckout(string? origin) => !RealPayments && AllowsCheckoutOrigin(origin);

    /// <summary>Pasos comunes del checkout web, con pago simulado o real.</summary>
    public bool AllowsCheckoutOrigin(string? origin)
    {
        if (!(AllowPublicCheckout || RealPayments) || WebOrigin is null)
            return false;
        return string.Equals(origin, WebOrigin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            || WebOrigin is { Scheme: "https", Host: "agenticwellness.ai" }
                && string.Equals(origin, "https://www.agenticwellness.ai", StringComparison.OrdinalIgnoreCase);
    }

    internal static string WelcomePath(bool english) => english ? "/activate-membership" : "/activar-membresia";

    public IReadOnlyDictionary<string, PaidAccountLegalDocumentCodes> AccountDocuments { get; init; }
        = new Dictionary<string, PaidAccountLegalDocumentCodes>
        {
            ["es"] = new() { Terms = "paid-demo-terms-es", Privacy = "paid-demo-privacy-es" },
            ["en"] = new() { Terms = "paid-demo-terms-en", Privacy = "paid-demo-privacy-en" }
        };

    public PaidAccountLegalDocumentCodes? LegalDocumentsFor(string language)
    {
        if (language is not ("es" or "en") || !AccountDocuments.TryGetValue(language, out var codes)
            || string.IsNullOrWhiteSpace(codes.Terms) || string.IsNullOrWhiteSpace(codes.Privacy)
            || string.Equals(codes.Terms, codes.Privacy, StringComparison.Ordinal))
            return null;
        return codes;
    }

    public static PaidActivationDemoSettings Read(
        IConfiguration configuration,
        IHostEnvironment environment,
        string emailProvider,
        bool hasPersistentKeyRing = false,
        bool realPayments = false)
    {
        var lifetime = Math.Clamp(configuration.GetValue("PaidActivationDemo:LinkLifetimeMinutes", 30), 1, 60);
        var disabled = new PaidActivationDemoSettings(null, TimeSpan.FromMinutes(lifetime));
        if (!configuration.GetValue<bool>("PaidActivationDemo:Enabled")
            || !emailProvider.Equals("Smtp", StringComparison.OrdinalIgnoreCase)
            || GetOrigin(configuration["PaidActivationDemo:WebBaseUrl"]) is not { } origin)
            return disabled;

        var production = environment.IsProduction();
        var publicCheckoutEnabled = configuration.GetValue<bool>("PaidActivationDemo:PublicCheckoutEnabled");
        byte[]? accessHash = null;
        DateTimeOffset? windowEnd = null;
        if (production)
        {
            if (!configuration.GetValue<bool>("PaidActivationDemo:ProductionTestEnabled"))
                return disabled;
            if (ReadAccessHash(configuration["PaidActivationDemo:ProductionAccessCodeSha256"]) is { } configuredHash
                && DateTimeOffset.TryParse(configuration["PaidActivationDemo:ProductionTestUntil"],
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var configuredEnd))
            {
                accessHash = configuredHash;
                windowEnd = configuredEnd;
            }
            if (!publicCheckoutEnabled && !realPayments && (accessHash is null || windowEnd <= DateTimeOffset.UtcNow))
                return disabled;
        }

        var allowAllProductionRecipients = production
            && configuration.GetValue<bool>("PaidActivationDemo:ProductionAllowAllRecipients");
        IReadOnlySet<string>? recipients = null;
        var smtpHost = configuration["Email:SmtpHost"];
        var loopback = environment.IsDevelopment() && IsLoopbackSmtp(smtpHost) && origin.IsLoopback;
        if (!loopback)
        {
            if ((!environment.IsStaging() && !production) || !hasPersistentKeyRing || !IsPublicHttps(origin)
                || string.IsNullOrWhiteSpace(smtpHost) || !configuration.GetValue("Email:SmtpUseSsl", true))
                return disabled;

            var configured = configuration.GetSection("PaidActivationDemo:AllowedEmails").Get<string[]>() ?? [];
            recipients = configured.Select(email => email?.Trim() ?? "").Where(IsExactEmail)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (recipients.Count == 0 && !allowAllProductionRecipients)
                return disabled;
        }

        var appOrigin = loopback
            && GetOrigin(configuration["PaidActivationDemo:AppBaseUrl"]) is { } app
            && app.Scheme == origin.Scheme && app.Host == origin.Host
            ? app
            : null;
        var settings = disabled with
        {
            WebOrigin = origin,
            AppOrigin = appOrigin,
            RestrictedRecipients = recipients,
            ProductionAccessHash = accessHash,
            ProductionWindowEnd = windowEnd,
            AllowAllProductionRecipients = allowAllProductionRecipients,
            AllowPublicCheckout = publicCheckoutEnabled,
            RealPayments = realPayments,
            IsProductionTest = production,
        };
        var documents = configuration.GetSection("AccountLegalConsents:Documents");
        // Production nunca usa los documentos de consentimiento sembrados por el demo.
        if (production || documents.Exists() || configuration.GetValue<bool>("AccountLegalConsents:EnforcementEnabled"))
        {
            return settings with
            {
                AccountDocuments = documents.Get<Dictionary<string, PaidAccountLegalDocumentCodes>>() ?? []
            };
        }
        return settings;
    }

    private static byte[]? ReadAccessHash(string? value)
    {
        if (value?.Length != 64)
            return null;
        try { return Convert.FromHexString(value); }
        catch (FormatException) { return null; }
    }

    private static Uri? GetOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is ("https" or "http") && uri.PathAndQuery == "/"
            && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 ? uri : null;

    private static bool IsPublicHttps(Uri origin) => origin.Scheme == Uri.UriSchemeHttps
        && origin.IsDefaultPort && !origin.IsLoopback && origin.HostNameType == UriHostNameType.Dns
        && origin.IdnHost.Contains('.');

    private static bool IsExactEmail(string email) => email.Length <= 254
        && MailAddress.TryCreate(email, out var parsed) && parsed.Address == email;

    private static bool IsLoopbackSmtp(string? host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
}

public sealed class PaidAccountLegalDocumentCodes
{
    public string Terms { get; set; } = "";
    public string Privacy { get; set; } = "";
}
