using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TenantManager.Core.Services.AI;

/// <summary>
/// Deterministically recognizes questions that ask to explain one monthly charge and turns the model's
/// interpretation into a canonical plan (payments + list + <see cref="ExplanationField"/> projection).
/// It never calculates amounts: those come from ChargeExplanationService.
/// </summary>
public static class ChargeExplanationRequestResolver
{
    /// <summary>Projection (and requested output) that marks a plan as a charge explanation.</summary>
    public const string ExplanationField = "chargeExplanation";

    /// <summary>Projection that adds the reference recalculation when a payment is already saved.</summary>
    public const string RecalculationField = "currentRecalculation";

    // All patterns run on AiQueryService.NormalizeString output: lower case and without accents ("año" -> "ano").
    private const string SpanishExplainPattern = @"\bexpli(?:c(?!it)|q)\w*|\bdesglos\w*|\bcomo\b.*\bcalcul\w*|\bde donde sale\b";
    private const string EnglishExplainPattern = @"\bexplain\w*|\bexplanation\b|\bbreak ?down\b|\bhow (?:is|was|are|were|do|did)\b.*\bcalculated?\b";
    private const string ChargePattern = @"\b(?:cuota|mensualidad|charge)\b";
    private const string WhoPattern = @"\b(?:quien|quienes|who|que inquilinos?|which tenants?)\b";
    private const string ExplainWhoPattern = @"^\W*" + WhoPattern + @"|\b(?:explic\w*|explain)(?: me| to me)? " + WhoPattern;
    private const string WhichMonthPattern = @"\b(?:que mes|que periodo|(?:what|which) (?:month|period))\b";
    private const string QuantityPattern = @"\b(?:cuant[oa]s?|how (?:much|many))\b";
    private const string RecalculationPattern = @"\b(?:recalcul\w*|calculo actual|datos actuales|current (?:calculation|data|rules))\b";

    private const string LastMonthPattern = @"\b(?:mes pasado|ultimo mes|last month)\b";
    private const string NextMonthPattern = @"\b(?:mes que viene|proximo mes|next month)\b";
    private const string ThisMonthPattern = @"\b(?:mes actual|mes en curso|(?:este|del) mes(?! (?:anterior|siguiente|previo|\d))|(?:this|current) month)\b";
    private const string OtherMonthPattern = @"\b(?:mes|meses|months?)\b";
    private const string RelativePeriodPattern =
        @"\b(?:mes (?:anterior|previo|siguiente|\d{1,2})|(?:previous|following) month|hace .*\bmes(?:es)?|months? ago"
        + @"|ano pasado|ano que viene|proximo ano|este ano|(?:last|next|this) year)\b";

    // "¿A que mes corresponde?", "¿Es de este mes?", "Was that last month?": about the answer already given
    private const string PreviousAnswerPattern =
        @"\bcorrespond\w*|^\W*(?:y )?(?:es|era|fue)\b|(?<!\b(?:cual|cuanto) )\b(?:es|era|fue)(?: la| el)? del?\b|^\W*(?:and )?(?:is|was)\b";

    // "¿Y la de Marco ese mes?", "And Marco's?", "What about Marco?"
    private const string AnotherChargePattern =
        @"^\W*(?:y |ahora )?(?:la|el)(?: cuota| mensualidad)? del?\b"
        + @"|^\W*and (?!(?:what|that|it|who)\b)\w+(?: \w+)*['’]s\b"
        + @"|^\W*(?:and )?(?:what|how) about (?!(?:the|that|it)\b)\w";

    private const string NameParticlePattern = @"^(?:de|del|la|las|los|el|y|da|do|dos|van|von)$";

    private static readonly string[] MonthPatterns =
    {
        "enero|january|ene|jan",
        "febrero|february|feb",
        "marzo|march",
        "abril|april|abr|apr",
        "mayo|may(?! (?:i|we|you)\\b)",
        "junio|june|jun",
        "julio|july|jul",
        "agosto|august|aug",
        "septiembre|setiembre|september|sept|sep",
        "octubre|october|oct",
        "noviembre|november|nov",
        "diciembre|december|dic|dec"
    };

    /// <summary>True when the wording itself asks to explain a charge, whatever the model says.</summary>
    public static bool IsRequestedByMessage(string userMessage)
    {
        var msg = AiQueryService.NormalizeString(userMessage);
        return AsksToExplain(msg)
            && Regex.IsMatch(msg, ChargePattern)
            && !Regex.IsMatch(msg, ExplainWhoPattern)
            && !Regex.IsMatch(msg, WhichMonthPattern);
    }

    /// <summary>
    /// True when the wording asks for it, or when the model marks it and the question is not about
    /// who owes or how much was paid.
    /// </summary>
    public static bool IsRequested(string userMessage, SemanticQueryPlan plan, SemanticRequest? request)
    {
        if (IsRequestedByMessage(userMessage)) return true;

        bool marked = HasExplanation(plan)
            || request?.RequestedOutputs.Any(o => o.Field.Equals(ExplanationField, StringComparison.OrdinalIgnoreCase)) == true;
        if (!marked) return false;

        var msg = AiQueryService.NormalizeString(userMessage);
        return !Regex.IsMatch(msg, WhoPattern)
            && !Regex.IsMatch(msg, WhichMonthPattern)
            && (AsksToExplain(msg) || !Regex.IsMatch(msg, QuantityPattern));
    }

    public static bool HasExplanation(SemanticQueryPlan plan) =>
        plan.Projection.Contains(ExplanationField, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when the previous answer was an explanation and the wording asks for another charge or period,
    /// so it must not be answered with the metadata of that explanation.
    /// </summary>
    public static bool IsFollowUpForAnotherCharge(string userMessage, AssistantContext? context)
    {
        if (!FollowsExplanation(context)) return false;

        var msg = AiQueryService.NormalizeString(userMessage);
        return !Regex.IsMatch(msg, WhichMonthPattern)
            && !Regex.IsMatch(msg, PreviousAnswerPattern)
            && (StatesPeriod(msg) || Regex.IsMatch(msg, AnotherChargePattern));
    }

    /// <summary>Language of the wording ("es"/"en"), or null when it is not conclusive.</summary>
    public static string? DetectLanguage(string userMessage)
    {
        var msg = AiQueryService.NormalizeString(userMessage);
        bool spanish = Regex.IsMatch(msg, SpanishExplainPattern);
        bool english = Regex.IsMatch(msg, EnglishExplainPattern);
        return spanish == english ? null : spanish ? "es" : "en";
    }

    /// <summary>Answer language: the wording first, then the language reported by the model.</summary>
    public static bool IsSpanish(string userMessage, SemanticQueryPlan modelPlan, SemanticRequest? request) =>
        (DetectLanguage(userMessage) ?? request?.Language ?? modelPlan.Language).Equals("es", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the canonical plan. Returns null and a clarification when the month cannot be determined.
    /// A missing or ambiguous tenant is resolved later by the executor, inside the active property.
    /// </summary>
    public static SemanticQueryPlan? BuildPlan(
        string userMessage,
        SemanticQueryPlan modelPlan,
        SemanticRequest? request,
        AssistantContext? context,
        DateTimeOffset now,
        out string? clarification)
    {
        bool isSpanish = IsSpanish(userMessage, modelPlan, request);

        var msg = AiQueryService.NormalizeString(userMessage);
        var tenantNames = GetTenantNames(modelPlan);
        var tenantName = tenantNames.Count == 1 ? tenantNames[0] : null;

        bool isSelfContained = IsRequestedByMessage(userMessage);
        var periodText = tenantName == null ? msg : RemoveTenantName(msg, tenantName, isSelfContained, context);

        var period = ResolvePeriod(
            periodText, isSelfContained, modelPlan, request, context, now, isSpanish, out clarification);
        if (period == null) return null;

        var plan = new SemanticQueryPlan
        {
            Language = isSpanish ? "es" : "en",
            Resource = SemanticQueryResource.Payments,
            Operation = SemanticQueryOperation.List,
            Projection = { ExplanationField },
            Confidence = modelPlan.Confidence
        };
        if (tenantName != null) plan.Filters.Add(EqualsFilter("tenantName", tenantName));
        plan.Filters.Add(EqualsFilter("year", period.Value.Year));
        plan.Filters.Add(EqualsFilter("month", period.Value.Month));
        if (Regex.IsMatch(msg, RecalculationPattern)) plan.Projection.Add(RecalculationField);

        return plan;
    }

    private static bool AsksToExplain(string msg) =>
        Regex.IsMatch(msg, SpanishExplainPattern) || Regex.IsMatch(msg, EnglishExplainPattern);

    private static bool FollowsExplanation(AssistantContext? context) =>
        context?.LastProjection.Contains(ExplanationField, StringComparer.OrdinalIgnoreCase) == true;

    private static bool StatesPeriod(string text) =>
        GetMonths(text).Count > 0
        || Regex.IsMatch(text, @"\b20\d{2}\b")
        || Regex.IsMatch(text, LastMonthPattern)
        || Regex.IsMatch(text, NextMonthPattern)
        || Regex.IsMatch(text, ThisMonthPattern)
        || Regex.IsMatch(text, RelativePeriodPattern);

    /// <summary>
    /// A tenant can be called like a month ("Julio Vega"), so one mention of the name is taken out before reading
    /// the period. The model may return more words than the user wrote: the longest part of the name found in the
    /// text is the mention and, between equal lengths, the one that is not a month ("la cuota de julio de Vega").
    /// </summary>
    private static string RemoveTenantName(string msg, string tenantName, bool isSelfContained, AssistantContext? context)
    {
        var words = AiQueryService.NormalizeString(tenantName).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var mention = Enumerable.Range(0, words.Length)
            .SelectMany(start => Enumerable.Range(1, words.Length - start)
                .Select(length => words.Skip(start).Take(length).ToArray()))
            .Where(part => !part.All(word => Regex.IsMatch(word, NameParticlePattern)))
            .OrderByDescending(part => part.Length)
            .ThenBy(part => GetMonths(string.Join(" ", part)).Count)
            .Select(part => string.Join(" ", part))
            .FirstOrDefault(part => Regex.IsMatch(msg, WholeWords(part)));
        if (mention == null) return msg;

        var text = new Regex(WholeWords(mention)).Replace(msg, " ", 1);

        // "¿Y la de julio?" right after explaining a charge of Julio Vega asks for the month, not for him again
        var lastTenantWords = AiQueryService.NormalizeString(context?.LastTenantDisplayName ?? string.Empty).Split(' ');
        bool isMonthOfSameTenant = !isSelfContained
            && FollowsExplanation(context)
            && !mention.Contains(' ')
            && GetMonths(mention).Count > 0
            && !StatesPeriod(text)
            && words.All(word => lastTenantWords.Contains(word));
        return isMonthOfSameTenant ? msg : text;
    }

    private static string WholeWords(string text) => $@"\b{Regex.Escape(text)}\b";

    private static (int Year, int Month)? ResolvePeriod(
        string text,
        bool isSelfContained,
        SemanticQueryPlan modelPlan,
        SemanticRequest? request,
        AssistantContext? context,
        DateTimeOffset now,
        bool isSpanish,
        out string? clarification)
    {
        clarification = null;
        var months = GetMonths(text);
        var years = Regex.Matches(text, @"\b20\d{2}\b").Select(m => int.Parse(m.Value)).Distinct().ToList();
        if (months.Count > 1 || years.Count > 1)
        {
            clarification = isSpanish
                ? "Solo puedo explicar la cuota de un mes cada vez. ¿Qué mes quieres consultar?"
                : "I can only explain one monthly charge at a time. Which month do you want to check?";
            return null;
        }

        int? statedYear = years.Count == 1 ? years[0]
            : Regex.IsMatch(text, @"\b(?:ano pasado|last year)\b") ? now.Year - 1
            : Regex.IsMatch(text, @"\b(?:ano que viene|proximo ano|next year)\b") ? now.Year + 1
            : Regex.IsMatch(text, @"\b(?:este ano|this year)\b") ? now.Year
            : null;

        // Same criterion as the other queries: year from the model, then the conversation, then today
        int inferredYear = statedYear
            ?? GetModelNumber(modelPlan, "year", now.Year, 2000, 2100)
            ?? InRange(request?.Period.Year, 2000, 2100)
            ?? context?.LastYear
            ?? now.Year;

        if (months.Count == 1) return (inferredYear, months[0]);

        var firstOfMonth = new DateTime(now.Year, now.Month, 1);
        if (Regex.IsMatch(text, LastMonthPattern))
        {
            var previous = firstOfMonth.AddMonths(-1);
            return (previous.Year, previous.Month);
        }
        if (Regex.IsMatch(text, NextMonthPattern))
        {
            var next = firstOfMonth.AddMonths(1);
            return (next.Year, next.Month);
        }
        if (Regex.IsMatch(text, ThisMonthPattern)) return (statedYear ?? now.Year, now.Month);

        // "hace dos meses", "mes 11": only the model can interpret them. Follow-ups to an explanation
        // ("¿Y la de Marco?") keep its month. Any other question without a month means the current one.
        bool isFollowUp = !isSelfContained && FollowsExplanation(context);
        if (isFollowUp || Regex.IsMatch(text, OtherMonthPattern))
        {
            var modelMonth = GetModelNumber(modelPlan, "month", now.Month, 1, 12)
                ?? InRange(request?.Period.Month, 1, 12)
                ?? (isFollowUp ? context?.LastMonth : null);
            if (modelMonth.HasValue) return (inferredYear, modelMonth.Value);
        }

        if (statedYear.HasValue && statedYear != now.Year)
        {
            clarification = isSpanish
                ? $"¿De qué mes de {statedYear} quieres que explique la cuota?"
                : $"Which month of {statedYear} do you want me to explain?";
            return null;
        }

        return (now.Year, now.Month);
    }

    private static List<int> GetMonths(string text)
    {
        var months = new HashSet<int>();
        for (int i = 0; i < MonthPatterns.Length; i++)
        {
            if (Regex.IsMatch(text, $@"\b(?:{MonthPatterns[i]})\b")) months.Add(i + 1);
        }

        foreach (Match m in Regex.Matches(text, @"\b20\d{2}[-/](0?[1-9]|1[0-2])\b|\b(0?[1-9]|1[0-2])[-/]20\d{2}\b"))
        {
            months.Add(int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
        }
        return months.ToList();
    }

    private static List<string> GetTenantNames(SemanticQueryPlan plan)
    {
        return plan.Filters
            .Where(f => (f.Field.Equals("tenantName", StringComparison.OrdinalIgnoreCase)
                    || f.Field.Equals("fullName", StringComparison.OrdinalIgnoreCase))
                && f.Operator is SemanticQueryOperator.Equals or SemanticQueryOperator.Contains or SemanticQueryOperator.In)
            .SelectMany(f => f.Value is JsonElement { ValueKind: JsonValueKind.Array } array
                ? array.EnumerateArray().Select(item => item.ToString())
                : new[] { f.Value?.ToString() ?? string.Empty })
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .DistinctBy(AiQueryService.NormalizeString)
            .ToList();
    }

    private static int? GetModelNumber(SemanticQueryPlan plan, string field, int currentValue, int min, int max)
    {
        var value = plan.Filters.FirstOrDefault(f =>
            f.Field.Equals(field, StringComparison.OrdinalIgnoreCase)
            && f.Operator == SemanticQueryOperator.Equals)?.Value?.ToString();
        if (value?.ToLowerInvariant() is "current" or "hoy" or "ahora") return currentValue;
        return int.TryParse(value, out var number) ? InRange(number, min, max) : null;
    }

    private static int? InRange(int? value, int min, int max) => value >= min && value <= max ? value : null;

    private static SemanticQueryFilter EqualsFilter(string field, object value) =>
        new() { Field = field, Operator = SemanticQueryOperator.Equals, Value = value };
}
