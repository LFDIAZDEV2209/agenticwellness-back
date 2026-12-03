using System.Text.RegularExpressions;

namespace CoppAddresd.Infrastructure.Services;

/// <summary>Reduce identificadores en el texto antes del salto interno al servicio de IA.</summary>
internal static partial class AiPromptPrivacy
{
    public static string Redact(string text, params string?[] knownIdentifiers)
    {
        text = text.Normalize();
        foreach (var identifier in knownIdentifiers)
        {
            if (!string.IsNullOrWhiteSpace(identifier) && identifier.Length >= 8)
                text = text.Replace(identifier, "[ID]", StringComparison.OrdinalIgnoreCase);
        }

        text = Email().Replace(text, "[EMAIL]");
        text = Address().Replace(text, "[DIRECCIÓN]");
        text = Identifier().Replace(text, "$1: [ID]");
        text = Phone().Replace(text, "[TELÉFONO]");
        return Person().Replace(text, "$1 [NOMBRE]");
    }

    [GeneratedRegex(@"[\w.!#$%&'*+/=?^_{|}~-]+@[\w-]+(?:\.[\w-]+)+", RegexOptions.IgnoreCase)]
    private static partial Regex Email();

    [GeneratedRegex(
        @"(?<![\w./-])(?!\d{4}-\d{2}-\d{2}\b|\d{2}-\d{2}-\d{4}\b)(?:\+\s*)?(?:\(?\d\)?[ .()-]*){8,15}(?<![ .()-])(?![\w./-])")]
    private static partial Regex Phone();

    [GeneratedRegex(
        @"\b(direcci[oó]n|domicilio|(?:home |mailing )?address)\s*[:=]\s*[^,;\r\n]+|\b(?:calle|carrera|avenida|diagonal|transversal)\s+[\w -]{1,40}?\s*#\s*\w+(?:\s*-\s*\w+)?",
        RegexOptions.IgnoreCase)]
    private static partial Regex Address();

    [GeneratedRegex(
        @"\b((?:(?:account|person|patient|user|thread|conversation)[ _-]*(?:id|number)|(?:id|n[uú]mero) de (?:cuenta|persona|paciente|usuario|hilo|conversaci[oó]n)|documento|c[eé]dula|dni|pasaporte|passport))\s*[:=#]\s*[\w-]+(?:[./][\w-]+)*",
        RegexOptions.IgnoreCase)]
    private static partial Regex Identifier();

    [GeneratedRegex(
        @"\b((?i:nombre(?: completo)?\s*[:=]|(?:full |patient )?name\s*[:=]|me llamo|mi nombre es|my name is|se llama))\s+\p{L}[\p{L}'’-]*(?:[ \t]+(?:(?i:de la|de|del|y)[ \t]+)?\p{L}[\p{L}'’-]*){0,5}?(?=[,;.\r\n]|$|[ \t]+(?i:con|tiene|presenta|reports|has|with)\b)")]
    private static partial Regex Person();
}
