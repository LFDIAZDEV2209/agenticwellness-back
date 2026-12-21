namespace CoppAddresd.Auth.Configuration;

/// <summary>
/// Pasarela Whop. Con credenciales presentes el servicio atiende webhooks y conciliación;
/// <see cref="AcceptsOrders"/> controla solo la creación de compras nuevas.
/// </summary>
public sealed record WhopSettings
{
    /// <summary>Versión de la API y de los webhooks contra la que se escribió la integración.</summary>
    public const string ApiVersion = "2026-12-18";
    public const string LiveProvider = "whop";
    public const string SandboxProvider = "whop_sandbox";

    public static readonly WhopSettings Disabled = new();

    public bool IsConfigured { get; private init; }
    public bool AcceptsOrders { get; private init; }
    public bool IsLive { get; private init; }
    public string ApiKey { get; private init; } = "";
    public string WebhookSecret { get; private init; } = "";
    public string AccountId { get; private init; } = "";
    public string MonthlyVariantId { get; private init; } = "";
    public string AnnualVariantId { get; private init; } = "";

    public string Provider => IsLive ? LiveProvider : SandboxProvider;
    public Uri BaseAddress => new(IsLive ? "https://api.whop.com/api/v1/" : "https://sandbox-api.whop.com/api/v1/");

    public string VariantFor(string plan) => plan == "annual" ? AnnualVariantId : MonthlyVariantId;

    /// <summary>Lee la configuración y detiene el arranque si es parcial o mezcla entornos.</summary>
    public static WhopSettings Read(IConfiguration configuration, IHostEnvironment host)
    {
        var section = configuration.GetSection("Whop");
        var enabled = section.GetValue<bool>("Enabled");
        var apiKey = section["ApiKey"]?.Trim() ?? "";
        if (apiKey.Length == 0)
            return enabled ? throw Invalid("falta ApiKey") : Disabled;

        var environment = section["Environment"]?.Trim().ToLowerInvariant();
        if (environment is not ("sandbox" or "production"))
            throw Invalid("Environment debe ser sandbox o production");
        // Sandbox en Production solo con autorización expresa (demostración sin cobros reales).
        if (host.IsProduction() && environment == "sandbox" && !section.GetValue<bool>("AllowSandboxInProduction"))
            throw Invalid("sandbox en Production requiere AllowSandboxInProduction=true");

        var settings = new WhopSettings
        {
            IsConfigured = true,
            AcceptsOrders = enabled,
            IsLive = environment == "production",
            ApiKey = apiKey,
            WebhookSecret = section["WebhookSecret"]?.Trim() ?? "",
            AccountId = section["AccountId"]?.Trim() ?? "",
            MonthlyVariantId = section["MonthlyVariantId"]?.Trim() ?? "",
            AnnualVariantId = section["AnnualVariantId"]?.Trim() ?? "",
        };
        if (!settings.AccountId.StartsWith("biz_", StringComparison.Ordinal))
            throw Invalid("falta AccountId (biz_...)");
        if (!settings.MonthlyVariantId.StartsWith("plan_", StringComparison.Ordinal)
            || !settings.AnnualVariantId.StartsWith("plan_", StringComparison.Ordinal)
            || settings.MonthlyVariantId == settings.AnnualVariantId)
            throw Invalid("MonthlyVariantId y AnnualVariantId deben ser dos planes distintos (plan_...)");
        // En desarrollo se puede trabajar solo con la conciliación, sin un túnel público.
        if (!settings.WebhookSecret.StartsWith("ws_", StringComparison.Ordinal)
            && !(host.IsDevelopment() && settings.WebhookSecret.Length == 0))
            throw Invalid("falta WebhookSecret (ws_...)");
        return settings;
    }

    private static InvalidOperationException Invalid(string reason) => new($"Configuración de Whop no válida: {reason}.");

    // El registro no expone credenciales si alguien lo escribe en un log.
    public override string ToString() => $"WhopSettings {{ Provider = {Provider}, AcceptsOrders = {AcceptsOrders} }}";
}
