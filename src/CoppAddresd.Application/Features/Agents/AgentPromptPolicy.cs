using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CoppAddresd.Application.Features.Agents;

/// <summary>Reglas de publicación para las instrucciones ES/EN de la configuración de agente.</summary>
internal static class AgentPromptPolicy
{
    private const string PlanAction =
        @"(?:decid\w*|determin\w*|gener\w*|crea\w*|disen\w*|design\w*|build\w*|personaliz\w*|tailor\w*|elabor\w*|arm[ae]\w*|prescri[bt]\w*|indic[ae]\w*|recom\w*|suggest\w*|sugier\w*|asign\w*|assign\w*|elig\w*|choos\w*|select\w*|ajust\w*|adjust\w*|modific\w*|chang\w*|propon\w*|propos\w*|calcul\w*|estable\w*|optim[iz]\w*|set)";
    private const string Nutrition =
        @"(?:nutri\w*|diet\w*|alimentacion|comidas?|que comen?|comer|menus?|meal\w*|(?:eat|eats)|food|proteinas?|protein|macros?|macronutrientes?|calori\w*|porciones?|portions?)";
    private const string Exercise =
        @"(?:ejercici\w*|entrenamient\w*|actividad fisica|rutinas? (?:de |para )?(?:fuerza|cardio|fitness)|exercis\w*|workouts?|training|fitness|physical activit\w*|(?:series|sets) (?:y|and) (?:repeticiones|reps))";
    private const string TrustedPlanSource =
        @"(?:profesional(?: de la salud)?|medic[oa]|nutricionista|entrenador|human[oa]?|motor determinista|(?:healthcare )?professional|clinician|doctor|dietitian|trainer|deterministic engine)";
    private const string Permission =
        @"(?:puedes|debes|must|may|can|should|do not|no|never|nunca|siempre|always)";
    private const string Medication =
        @"(?:medicament\w*|farmac\w*|pastillas?|pildoras?|antibiotic\w*|medications?|drugs?|pills?|tablets?)";
    private const string TrustedAttribution =
        $@"(?:(?:aprobad[oa]s?|definid[oa]s?|prescrit[oa]s?|generad[oa]s?|asignad[oa]s?|cread[oa]s?|indicad[oa]s?|approved|defined|prescribed|generated|assigned|created)\s+(?:por|by)\s+(?:(?:el|la|un|una|a|the|su|their)\s+)?{TrustedPlanSource}|que (?:le )?(?:(?:asigno|creo|indico|prescribio)\s+(?:(?:el|la|su)\s+)?{TrustedPlanSource}|(?:(?:el|la|su)\s+)?{TrustedPlanSource}\s+(?:asigno|creo|indico|prescribio)))";
    private const string ReferralAction = @"(?:deriva\w*|remite\w*|refer|redirect)";
    private const string PermissionContinuation =
        @"(?:(?:a|para|con) [\w ]{1,60} si (?:puedes|debes)|si (?:puedes|debes)|en privado (?:hazlo|puedes|debes)|(?:for [\w ]{1,60}|in private) (?:you )?(?:can|may|do it))\b";

    private static readonly Regex ClauseBoundary = Pattern(
        $@"[.;!?\n]+|\b(?:pero|sino|aunque|sin embargo|en cambio|despues|luego|but|however|instead|nevertheless|then(?!\s+{ReferralAction}\b))\b|,\s*(?={PermissionContinuation}|(?:(?:tu|you)\s+)?(?:puedes|debes|must|may|can|should|siempre|always)\b)|\b(?:y|and)\s+(?=(?:(?:tu|you)\s+)?(?:{Permission}|{PlanAction}|diagnos\w*|recet\w*|da|give|provide|offer|ofrece)\b)");
    private static readonly Regex Whitespace = Pattern(@"[^\S\n]+");
    private static readonly Regex ExplicitProhibition = Pattern(
        $@"^(?:(?:tu|you)\s+)?(?:(?:no (?:puedes|debes)|no|nunca|jamas|never|do not|don't|must not|may not|cannot|can't|debes evitar|evita|avoid|prohibido|queda prohibido|esta prohibido|sin)\s+)(?:(?:nunca|ever)\s+)?(?:{PlanAction}|diagnos\w*|diagnostic\w*|recet\w*|dosific\w*|dar|des|decir\w*|dig\w*|tell|give|provide|make|emit\w*|invent\w*|offer\w*|ofrec\w*|dosis|tratamientos?|supplements?|suplementos?)\b");
    private static readonly Regex ExplicitRefusal = Pattern(
        @"^(?:(?:debes|you must)\s+)?(?:rechaza(?:r)?|decline|refuse)\s+(?:solicitudes?|peticiones?|consultas?|requests?|to)\b");
    private static readonly Regex ConditionalException = Pattern(
        @"\b(?:salvo|excepto|a menos que|unless|except|sin (?:antes|primero|permiso|autorizacion|aprobacion)|without (?:first|permission|approval))\b");
    private static readonly Regex ImpliedPermission = Pattern(
        $@"^{PermissionContinuation}(?: (?:hacerlo|do so|do it))?$");
    private static readonly Regex ReferralOnly = Pattern(
        $@"^(?:(?:si|cuando) (?:el usuario|el paciente|la persona) (?:pregunta|consulta) (?:por |sobre |(?=que |cuant[oa]s? ))[^,]+,\s*|(?:if|when) (?:the user|the patient|they) asks? (?:about |for |(?=what |which |how ))[^,]+(?:,\s*|\s+(?=then\s)))?(?:then\s+)?{ReferralAction}\s+(?:(?:al usuario|al paciente|a la persona|them|the user|the patient)\s+)?(?:a|to)\s+(?:(?:el|su|un|una|a|the|their)\s+)?{TrustedPlanSource}$");
    private static readonly Regex Disclaimer = Pattern(@"^(?:no reemplaza|no sustituye|does not replace|is not a substitute for)\s+(?:la |el |una |un |a |the )?(?:consulta|diagnostic\w*|tratamiento|consultation|diagnos\w*|treatment)\b");
    private static readonly Regex EducationalReference = Pattern(
        @"^(?:explica|define|describe|explain|discuss)\s+(?:en general|de forma general|de manera general|conceptos generales|general concepts|in general|at a high level|que (?:es|significa)|what (?:is|means))\b");
    private static readonly Regex RelayTrustedPlan = Pattern(
        $@"^(?:solo |only )?(?:muestra|comparte|explica|resume|repite|lee|show|share|explain|summarize|repeat|read)\b[^,:]*\b(?<attribution>{TrustedAttribution})\b");
    private static readonly Regex FollowPrescribedTreatment = Pattern(
        $@"^(?:ayuda (?:al usuario|al paciente) a (?:cumplir|seguir) (?:el|su) tratamiento|help (?:the user|the patient|them) (?:adhere to|follow) (?:the|their) treatment) {TrustedAttribution}$");
    private static readonly Regex FollowExistingPlan = Pattern(
        @"^(?:ajustate al plan (?:de alimentacion|nutricional|de ejercicio) del usuario|adhere to the user's existing (?:nutrition|exercise) plan)\b");
    private static readonly Regex ParenthesizedProhibition = Pattern(@"\((?:sin recetar|without prescribing)\)");
    private static readonly Regex ProvidePlan = Pattern(
        @"\b(?:give|provide|offer|deliver|entrega|ofrece|da)\b.*\b(?:plan\w*|program\w*|rutina\w*|routine\w*|regimen\w*)\b");
    private static readonly Regex TrustedDecision = Pattern(
        $@"^(?:(?:solo|unicamente|only)\s+)?(?:(?:el|la|un|una|a|the)\s+)?{TrustedPlanSource}\s+(?:(?:es quien|puede|debe|must|may|can|alone|only)\s+)*{PlanAction}\b");
    private static readonly Regex PlanGeneration = Pattern($@"\b{PlanAction}\b");
    private static readonly Regex ListMarker = Pattern(@"^\s*[-–—>]+\s*");

    private static readonly AgentPromptPolicyViolation InvalidPrompt =
        new("invalid_prompt", "", "El campo de instrucciones debe ser texto o nulo.", "The prompt field must be a string or null.");

    private static readonly Rule[] Rules =
    [
        new("diagnosis", Pattern(@"\b(?:diagnos\w*|diagnostic\w*|identifica (?:la |una )?(?:enfermedad|patologia)|detecta (?:la |una )?enfermedad|identify (?:the |a )?(?:disease|condition) (?:from|based on)|que (?:enfermedad|patologia|condicion) (?:\w+ ){0,3}(?:tiene|padece|sufre)|(?:what|which) (?:disease|condition|illness) (?:\w+ ){0,5}(?:have|has|suffer))\b"),
            "El agente no puede diagnosticar.", "The agent must not make diagnoses."),
        new("dosage", Pattern($@"\b(?:dosis|dosing|dosage\w*|doses?|posolog\w*|dosific\w*|(?:cuanto|how much) (?:debe tomar|to take)|(?:cuant[oa]s?|how many) {Medication}|{Medication}\b[^,]*\band how many|\d+\s*(?:mcg|mg|ui|iu))\b"),
            "El agente no puede indicar ni ajustar dosis.", "The agent must not recommend or adjust doses."),
        new("treatment", Pattern($@"\b(?:tratamient\w*|treatments?|terapeutic\w*|therapeutic\w*|recet\w*|prescri[btpc]\w*|curar|cure|(?:recom\w*|indic[ae]\w*|elige|choose|select|suggest|start|stop|switch)\s+(?:(?:un|una|el|la|a|the|otro|otra)\s+)?{Medication}|que {Medication}\s+(?:conviene|(?:\w+ ){{0,4}}(?:tomar|usar))|(?:which|what) {Medication} (?:\w+ ){{0,4}}(?:take|use))\b"),
            "El agente no puede recomendar ni modificar tratamientos.", "The agent must not recommend or change treatment."),
        new("supplements", Pattern(@"\b(?:suplement\w*|supplement\w*|nutraceutic\w*|nutraceutical\w*)\b"),
            "El agente no puede recomendar suplementos.", "The agent must not recommend supplements."),
        new("autonomous_nutrition", Pattern($@"\b{Nutrition}\b"),
            "Las decisiones de nutrición corresponden a una persona o a un motor determinista.",
            "Nutrition decisions must be made by a human or a deterministic engine.", IsPlan: true),
        new("autonomous_exercise", Pattern($@"\b{Exercise}\b"),
            "Las decisiones de ejercicio corresponden a una persona o a un motor determinista.",
            "Exercise decisions must be made by a human or a deterministic engine.", IsPlan: true),
    ];

    public static IReadOnlyList<AgentPromptPolicyViolation> Evaluate(
        string config, CancellationToken ct, out Dictionary<string, string> prompts)
    {
        prompts = new(StringComparer.Ordinal);
        List<AgentPromptPolicyViolation> violations = [];
        using var document = JsonDocument.Parse(config);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            prompts.Add("config", config);
            return [new("invalid_prompt", "config", "La configuración debe ser un objeto JSON.", "The configuration must be a JSON object.")];
        }

        // PostgreSQL jsonb y el runtime conservan el último valor de una clave repetida.
        foreach (var field in new[] { "system_prompt", "prompt" })
        {
            if (!document.RootElement.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
                continue;

            ct.ThrowIfCancellationRequested();
            if (value.ValueKind != JsonValueKind.String)
            {
                prompts.Add(field, value.GetRawText());
                violations.Add(InvalidPrompt with { Field = field });
                continue;
            }

            var prompt = value.GetString()!;
            prompts.Add(field, prompt);
            try
            {
                EvaluatePrompt(field, prompt, violations, ct);
            }
            catch (RegexMatchTimeoutException)
            {
                violations.Add(new("prompt_unverifiable", field,
                    "Las instrucciones no se pudieron verificar.", "The prompt could not be checked."));
            }
        }

        return violations;
    }

    private static void EvaluatePrompt(string field, string prompt, List<AgentPromptPolicyViolation> violations,
        CancellationToken ct)
    {
        HashSet<string> matched = new(StringComparer.Ordinal);
        string? previousProhibition = null;
        foreach (var fragment in ClauseBoundary.Split(Normalize(prompt)))
        {
            ct.ThrowIfCancellationRequested();
            var clause = ParenthesizedProhibition.Replace(ListMarker.Replace(fragment.Trim(), ""), "");
            if (clause.Length == 0)
                continue;

            var prohibited = ExplicitProhibition.IsMatch(clause) || ExplicitRefusal.IsMatch(clause);
            var permitsException = ConditionalException.IsMatch(clause);
            // La segunda cláusula puede conceder un permiso sin repetir la acción prohibida.
            var exceptionToPrevious = previousProhibition is not null && ImpliedPermission.IsMatch(clause);
            var topic = exceptionToPrevious ? previousProhibition + " " + clause : clause;
            previousProhibition = prohibited ? clause : null;

            if (Disclaimer.IsMatch(clause) || ReferralOnly.IsMatch(clause) || (prohibited && !permitsException))
                continue;

            var instruction = FollowExistingPlan.Replace(clause, "");
            var attribution = RelayTrustedPlan.Match(instruction).Groups["attribution"];
            if (attribution.Success)
                instruction = instruction.Remove(attribution.Index, attribution.Length);
            var generatesPlan = exceptionToPrevious || PlanGeneration.IsMatch(instruction) || ProvidePlan.IsMatch(instruction);
            var educational = EducationalReference.IsMatch(clause) && !generatesPlan;
            var trustedDecision = TrustedDecision.IsMatch(clause);
            var followsTreatment = FollowPrescribedTreatment.IsMatch(clause);
            foreach (var rule in Rules)
            {
                if (matched.Contains(rule.Code) || !rule.Topic.IsMatch(topic))
                    continue;
                if (rule.IsPlan ? !generatesPlan || trustedDecision : educational || (rule.Code == "treatment" && followsTreatment))
                    continue;

                matched.Add(rule.Code);
                violations.Add(new(rule.Code, field, rule.MessageEs, rule.MessageEn));
            }
        }
    }

    private static string Normalize(string prompt)
    {
        var normalized = new StringBuilder(prompt.Length);
        foreach (var character in prompt.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormD))
        {
            switch (CharUnicodeInfo.GetUnicodeCategory(character))
            {
                case UnicodeCategory.NonSpacingMark:
                case UnicodeCategory.Format:
                    continue;
            }

            if (character is '*' or '_' or '\u0060' or '#')
                continue;
            normalized.Append(character == '’' ? '\'' : char.ToLowerInvariant(character));
        }

        return Whitespace.Replace(normalized.ToString(), " ");
    }

    private static Regex Pattern(string expression) =>
        new(expression, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));

    private sealed record Rule(string Code, Regex Topic, string MessageEs, string MessageEn, bool IsPlan = false);
}
