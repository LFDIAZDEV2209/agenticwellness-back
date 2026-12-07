using System.Text.RegularExpressions;

namespace CoppAddresd.Infrastructure.Services;

/// <summary>
/// Reduce identificadores en el texto antes del salto interno al servicio de IA.
/// Los patrones exigen una etiqueta explícita o una forma de teléfono reconocible
/// para no alterar texto clínico: series de mediciones, fechas, montos y nombres de
/// medicamentos deben llegar intactos al modelo.
/// </summary>
internal static partial class AiPromptPrivacy
{
    // Dos espacios separan columnas de mediciones y no forman parte de un número.
    private const string PhoneDigits = @"\d(?:(?!  )[ .()-]{0,2}\d){6,14}";

    public static string Redact(string text, params string?[] knownIdentifiers)
    {
        text = RedactKnownIdentifiers(text, knownIdentifiers);
        text = Email().Replace(text, "[EMAIL]");
        text = Address().Replace(text, "[DIRECCIÓN]");
        text = Identifier().Replace(text, "$1: [ID]");
        text = LabeledPhone().Replace(text, "$1[TELÉFONO]");
        text = Phone().Replace(text, "[TELÉFONO]");
        return Person().Replace(text, "$1 [NOMBRE]");
    }

    /// <summary>
    /// Solo reemplaza identificadores conocidos (cuenta, paciente, hilo). Se usa en
    /// textos que redacta el sistema, donde un teléfono o una fecha son contenido
    /// legítimo para el paciente.
    /// </summary>
    public static string RedactKnownIdentifiers(string text, params string?[] knownIdentifiers)
    {
        text = text.Normalize();
        foreach (var identifier in knownIdentifiers)
        {
            if (!string.IsNullOrWhiteSpace(identifier) && identifier.Length >= 8)
                text = text.Replace(identifier, "[ID]", StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    // No se vuelve a intentar desde cada carácter de una palabra larga sin arroba.
    [GeneratedRegex(
        @"(?<![\w.\uFF0E!#$%&'*+/=?^_{|}~-])[\w.\uFF0E!#$%&'*+/=?^_{|}~-]{1,64}[@\uFF20][\w-]{1,63}(?:[.\uFF0E][\w-]{1,63}){1,8}")]
    private static partial Regex Email();

    // Número precedido por una etiqueta de teléfono: «celular: 300 123 4567», «tel 6011234567».
    [GeneratedRegex(
        @"\b((?:tel[eé]fono|tel|celular|cel|m[oó]vil|whats ?app|phone|mobile|cell)\.?[ \t]{0,3}(?:[:=#]|es|is)?[ \t]{0,3})(?:\+[ ]{0,2})?\(?"
        + PhoneDigits + @"(?![\w/-]|[.,]\d)",
        RegexOptions.IgnoreCase)]
    private static partial Regex LabeledPhone();

    // Sin etiqueta solo se reconocen formas de teléfono: prefijo internacional, celular
    // colombiano (3xx), fijo colombiano (60x) o el formato 3-3-4 con guiones o puntos.
    // Series como «70.5 71.2 70.8», «98 105 110 120», fechas y montos no coinciden.
    [GeneratedRegex(
        @"(?<![\w+.,/-])(?:\+[ ]{0,2}" + PhoneDigits
        + @"|\(?60\d\)?[ .-]?\d{3}[ .-]?\d{4}|3\d{2}[ .-]?\d{3}[ .-]?\d{4}|\(\d{3}\)[ ]{0,2}\d{3}[ .-]?\d{4}|\d{3}[.-]\d{3}[.-]\d{4})(?![\w/-]|[.,]\d)")]
    private static partial Regex Phone();

    // Una dirección etiquetada termina en otra etiqueta, una columna o una frase.
    // Las abreviaturas de dirección no se interpretan como fin de oración.
    [GeneratedRegex(
        @"\b(?:direcci[oó]n|domicilio|(?:home |mailing )?address)[ \t]{0,8}[:=][ \t]{0,8}"
        + @"(?:(?>\b(?:av|cra|kra|cl|cll|dg|tv|no)\.|(?!(?:[ ]{2}|\t|\.(?:[ \t\r\n]|$)|[ \t]\p{L}[\p{L}\d]{0,29}[ \t]{0,3}[:=]))[^,;\r\n])){1,120}"
        + @"|\b(?:calle|carrera|avenida|diagonal|transversal)\s+[\w -]{1,40}?\s*#\s*\w+(?:\s*-\s*\w+)?",
        RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    // El valor debe contener al menos un dígito: «documento: CC-84123917» se redacta,
    // «documento: examen de sangre» no.
    [GeneratedRegex(
        @"\b((?:(?:account|person|patient|user|thread|conversation)[ _-]*(?:id|number)|(?:id|n[uú]mero) de (?:cuenta|persona|paciente|usuario|hilo|conversaci[oó]n)|documento|identificaci[oó]n|c[eé]dula|dni|pasaporte|passport))(?:\s*[:=#]\s*(?=[\w./-]*\d)|\s+(?:(?:es|is|no\.?)\s+)?(?=[A-Za-z]{0,3}\d))[\w-]+(?:[./][\w-]+)*",
        RegexOptions.IgnoreCase)]
    private static partial Regex Identifier();

    // La etiqueta no distingue mayúsculas; el nombre toma la primera palabra y hasta tres
    // palabras más que empiecen en mayúscula, así «me llamo Juan y tengo dolor» conserva
    // el síntoma. Una palabra seguida de «:» es la siguiente etiqueta y no se consume.
    // «se llama» queda fuera porque suele introducir medicamentos o lugares.
    [GeneratedRegex(
        @"\b((?i:nombre(?: completo)?\s*[:=]|(?:full |patient )?name\s*[:=]|me llamo|mi nombre es|my name is))[ \t]+\p{L}[\p{L}'’-]*(?:[ \t]+(?:(?:de la|del|de)[ \t]+)?(?>\p{Lu}[\p{L}'’-]*)(?![ \t]*[:=])){0,3}")]
    private static partial Regex Person();
}
