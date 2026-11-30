using System.Net;
using System.Net.Mail;

namespace CoppAddresd.Auth.Configuration;

public sealed record PaidActivationDemoSettings(Uri? WebOrigin, TimeSpan LinkLifetime)
{
    public Uri? AppOrigin { get; init; }
    public string? AppUrl => AppOrigin is null ? null : new Uri(AppOrigin, "/?wellnessJourney=1").ToString();
    private IReadOnlySet<string>? StagingRecipients { get; init; }
    public bool RequiresCheckoutKey => StagingRecipients is not null;
    public Uri? StagingLinkOrigin => RequiresCheckoutKey ? WebOrigin : null;
    public bool AllowsRecipient(string email) => StagingRecipients?.Contains(email) ?? true;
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
        bool hasPersistentKeyRing = false)
    {
        var lifetime = Math.Clamp(configuration.GetValue("PaidActivationDemo:LinkLifetimeMinutes", 30), 1, 60);
        var disabled = new PaidActivationDemoSettings(null, TimeSpan.FromMinutes(lifetime));
        if (!configuration.GetValue<bool>("PaidActivationDemo:Enabled")
            || !emailProvider.Equals("Smtp", StringComparison.OrdinalIgnoreCase)
            || GetOrigin(configuration["PaidActivationDemo:WebBaseUrl"]) is not { } origin)
            return disabled;

        IReadOnlySet<string>? recipients = null;
        var smtpHost = configuration["Email:SmtpHost"];
        var loopback = environment.IsDevelopment() && IsLoopbackSmtp(smtpHost) && origin.IsLoopback;
        if (!loopback)
        {
            if (!environment.IsStaging() || !hasPersistentKeyRing || !IsPublicHttps(origin)
                || string.IsNullOrWhiteSpace(smtpHost) || !configuration.GetValue("Email:SmtpUseSsl", true))
                return disabled;

            var configured = configuration.GetSection("PaidActivationDemo:AllowedEmails").Get<string[]>() ?? [];
            recipients = configured.Select(email => email?.Trim() ?? "").Where(IsExactEmail)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (recipients.Count == 0)
                return disabled;
        }

        var appOrigin = loopback
            && GetOrigin(configuration["PaidActivationDemo:AppBaseUrl"]) is { } app
            && app.Scheme == origin.Scheme && app.Host == origin.Host
            ? app
            : null;
        var settings = disabled with { WebOrigin = origin, AppOrigin = appOrigin, StagingRecipients = recipients };
        var documents = configuration.GetSection("AccountLegalConsents:Documents");
        if (documents.Exists() || configuration.GetValue<bool>("AccountLegalConsents:EnforcementEnabled"))
        {
            return settings with
            {
                AccountDocuments = documents.Get<Dictionary<string, PaidAccountLegalDocumentCodes>>() ?? []
            };
        }
        return settings;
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
