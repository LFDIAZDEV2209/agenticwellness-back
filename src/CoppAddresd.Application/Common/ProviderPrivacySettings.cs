namespace CoppAddresd.Application.Common;

public sealed class ProviderPrivacySettings
{
    public const string SectionName = "ProviderPrivacy";

    /// <summary>Suspende Food AI cuando su servicio puede usar visión remota.</summary>
    public bool BlockRemoteVision { get; set; }
}
