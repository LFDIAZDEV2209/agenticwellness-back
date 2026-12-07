namespace CoppAddresd.WhatsApp.Binding;

/// <summary>
/// Sección <c>WhatsApp:Binding</c>. <see cref="LegacyDocumentEnabled"/> mantiene la vinculación por
/// documento + OTP por SMS durante la transición de AWA-110. Ponerlo en <c>false</c> junto con
/// <c>Auth:LegacyPatientIdentityEnabled=false</c>: desde entonces solo se vincula con el código de la app.
/// </summary>
public sealed class WhatsAppBindingOptions
{
    public bool LegacyDocumentEnabled { get; set; } = true;
}
