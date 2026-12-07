namespace CoppAddresd.WhatsApp.Binding;

/// <summary>
/// Sección <c>WhatsApp:Binding</c>. <see cref="LegacyDocumentEnabled"/> mantiene la vinculación por
/// documento + OTP por SMS durante la transición de AWA-110. Ponerlo en <c>false</c> junto con
/// <c>Auth:LegacyPatientIdentityEnabled=false</c>: desde entonces solo se vincula con el código de la app.
/// <see cref="AutoLinkProfilePhone"/> vincula sin código un número que coincide con el teléfono del
/// perfil. Sin el acceso por documento + OTP por SMS nadie comprueba ese teléfono, así que se apaga
/// en el mismo corte: un número mal escrito o reasignado no debe llegar al asistente de otra persona.
/// Los vínculos ya creados se conservan.
/// </summary>
public sealed class WhatsAppBindingOptions
{
    public bool LegacyDocumentEnabled { get; set; } = true;
    public bool AutoLinkProfilePhone { get; set; } = true;
}
