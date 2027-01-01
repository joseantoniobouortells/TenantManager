using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using TenantManager.App.Domain;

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

    /// <summary>Numbers in words, from one to twenty-four.</summary>
    internal const string NumberWordsPattern =
        @"una?|uno|dos|tres|cuatro|cinco|seis|siete|ocho|nueve|diez|once|doce|trece|catorce|quince"
        + @"|dieciseis|diecisiete|dieciocho|diecinueve|veinte|veintiun[oa]?|veintidos|veintitres|veinticuatro"
        + @"|an?|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen"
        + @"|sixteen|seventeen|eighteen|nineteen|twenty(?:[- ](?:one|two|three|four))?";

    private const string SpanishTensPattern = "veinte|treinta|cuarenta|cincuenta|sesenta|setenta|ochenta|noventa";
    private const string EnglishTensPattern = "twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety";

    // The end of a longer number is not a number ("thirty-five months ago" is not five)
    private const string NumberPattern =
        @"(?<!\b(?:" + EnglishTensPattern + "|hundred(?: and)?|ciento|(?:" + SpanishTensPattern + @") y)[- ])(?<n>\d{1,3}|"
        + NumberWordsPattern + ")";

    /// <summary>A number of months in words, also above the ones that can be read ("thirty-five months").</summary>
    internal const string LongNumberOfMonthsPattern =
        @"\b(?:veinti(?:cinco|seis|siete|ocho|nueve)|(?:" + SpanishTensPattern + "|" + EnglishTensPattern + "|cien|ciento|hundred)"
        + "(?:[- ](?:(?:y|and) )?(?:" + SpanishTensPattern + "|" + EnglishTensPattern + "|" + NumberWordsPattern + "))*)"
        + @" (?:mes(?:es)?|months?)\b";

    private const string LastMonthPattern = @"\b(?:mes pasado|ultimo mes|last month)\b";
    private const string MonthBeforeLastPattern = @"\b(?:(?<!ano )antepasado|month before last)\b";
    private const string MonthsAgoPattern =
        @"\bhace " + NumberPattern + @" mes(?:es)?\b|\b" + NumberPattern + @" (?:mes(?:es)? atras|months? ago)\b";
    private const string PreviousMonthPattern = @"\b(?:mes (?:anterior|previo)|previous month)\b";
    private const string NextMonthPattern = @"\b(?:mes que viene|proximo mes|next month)\b";
    private const string FollowingMonthPattern = @"\b(?:mes siguiente|following month)\b";
    private const string ThisMonthPattern =
        @"\b(?:mes actual|mes en curso|este mismo mes|(?:este|del) mes(?! (?:anterior|siguiente|previo|\d))|(?:this|current|this same) month)\b";
    private const string SameMonthPattern = @"\b(?:(?:ese|aquel|mismo) mes|(?:that|same) month)\b";
    private const string OtherMonthPattern = @"\b(?:mes|meses|months?)\b";

    // "la cuota anterior", "the next charge", "la anterior de Marco", "Marco's next" (with the name masked),
    // but not "el inquilino anterior" nor "la próxima vez"
    private const string PreviousWords = "(?:anterior|previ[oa]|previous)";
    private const string NextWords = "(?:siguiente|proxim[oa]|next|following)";
    private const string ChargeBefore = @"\b(?:cuota|mensualidad) ";
    private const string ChargeAfter = @" (?:cuota|mensualidad|charge|one)\b";
    private const string UnstatedChargeBefore = @"(?:\b(?:la|the)|•(?:'s)?) ";
    private const string AdjacentWords = "(?:" + PreviousWords + "|" + NextWords + ")";
    private const string UnstatedChargeAfter =
        "(?= (?:" + ChargeExplanationNameReader.WordsAfterUnstatedCharge + @")\b| *(?:[^\w ]|$))";

    // "¿Y la de Marco como la anterior?" only compares
    private const string NotCompared =
        @"(?<!\b(?:como|igual (?:que|al?)|like|same as) (?:(?:en|in) )?(?:(?:la|el|the) )?(?:(?:cuota|mensualidad) )?)";
    private const string PreviousChargePattern =
        NotCompared + "(?:" + ChargeBefore + PreviousWords + @"\b|\b" + PreviousWords + ChargeAfter
        + "|" + UnstatedChargeBefore + PreviousWords + UnstatedChargeAfter + ")";
    private const string NextChargePattern =
        NotCompared + "(?:" + ChargeBefore + NextWords + @"\b|\b" + NextWords + ChargeAfter
        + "|" + UnstatedChargeBefore + NextWords + UnstatedChargeAfter + ")";

    // "¿Y el inquilino anterior?" asks for a person, but "¿Y la del inquilino anterior?" asks for a charge.
    // "¿Y la próxima vez?" is not about a charge either.
    private const string AdjacentTenantPattern =
        @"\b(?:inquilin[oa] " + AdjacentWords + "|" + AdjacentWords + @" (?:inquilin[oa]|tenant))\b";
    private const string AdjacentOtherTopicPattern =
        AdjacentTenantPattern + @"(?:\W+(?:" + ChargeExplanationNameReader.WordsAfterUnstatedCharge + @")\b)*\W*$"
        + @"|\b" + AdjacentWords + @" (?:vez|time)\b";

    // "¿Y el anterior?": it is not clear what it refers to. A year or a comparison is clear.
    private const string UnclearAdjacentPattern = NotCompared + @"(?<!\bano )\b" + AdjacentWords + @"\b(?! (?:ano|year)\b)";

    private const string YearsAgoPattern = @"\bhace " + NumberPattern + @" anos?\b|\b" + NumberPattern + @" years? ago\b";
    private const string RelativePeriodPattern =
        @"\b(?:antepasado|before last|mes (?:anterior|previo|siguiente|\d{1,2})|(?:previous|following) month"
        + @"|hace .*\b(?:mes(?:es)?|anos?)|mes(?:es)? atras|(?:months?|years?) ago"
        + @"|ano (?:pasado|anterior|siguiente|que viene)|proximo ano|este ano|(?:last|next|this|previous|following) year)\b";

    // "¿A que mes corresponde?", "¿Es de este mes?", "Was that last month?": about the answer already given
    private const string PreviousAnswerPattern =
        @"\bcorrespond\w*|^\W*(?:y )?(?:es|era|fue)\b|(?<!\b(?:cual|cuanto) )\b(?:es|era|fue)(?: la| el)? del?\b|^\W*(?:and )?(?:is|was)\b";

    // "¿Y la de Marco ese mes?", "And Marco's?", "What about Marco?"
    private const string AnotherChargePattern =
        @"^\W*(?:y |ahora )?(?:la|el)(?: cuota| mensualidad)? del?\b"
        + @"|^\W*and (?!(?:what|that|it|who)\b)\w+(?: \w+)*['’]s\b"
        + @"|^\W*(?:and )?(?:what|how) about (?!(?:the|that|it)\b)\w";

    // Courtesy words before a follow-up ("Vale, ¿y la de Marco?")
    internal const string LeadInPattern = @"^\W*(?:(?:vale|ok|okay|gracias|perfecto|bien|thanks|thank you|great)\b\W*)+";
    private const string ConnectorPattern = @"^\W*(?:y|and|ahora|now)\b";
    private const string TheOneOfPattern = @"\b(?:la|el) del?\b|\b(?:that|the one) (?:of|for|from)\b";
    private const string StartsWithTheOneOfPattern = @"^\W*(?:y |ahora )?(?:la|el)(?: cuota| mensualidad)? del?\b";
    private const string WhatAboutPattern = @"^\W*(?:and )?(?:what|how) about\b";
    private const string ShowPattern =
        @"^\W*(?:(?:por favor|please|puedes|podrias|can you|could you)\b\W*)*"
        + @"(?:muestr[ae]|mostrar|ensen[ae]|ensenar|quiero|dame|show|give me|i want)(?:me|nos)?\b";
    private const string PossessivePattern = @"\b(?!(?:what|it|that|let|how|who|there|here)\b)\w+['’]s\b";

    // Questions about something else that could look like a follow-up ("¿Y el de los gastos de noviembre?")
    private const string OtherQuestionPattern =
        @"\b(?:donde|cuando|where|when|habitacion(?:es)?|cuartos?|rooms?|contratos?|contracts?|comunidad|la luz|"
        + ChargeExplanationNameReader.OtherTopicWords + @")\b";

    // "¿Y por qué?" is not a follow-up by its wording, but it is not about another topic either.
    // "¿Y la anterior por qué conceptos sale?" asks for the breakdown, not for the reason.
    private const string WhyPattern = @"\b(?:porque|por que(?! conceptos?\b)|why)\b";

    // Nouns of other queries. They do not matter in a connected question about the charge ("¿Y el total de la cuota?").
    private const string OtherSubjectPattern =
        @"\b(?:cuotas|mensualidades|charges|inquilinos|inquilinas|tenants|ocupacion|occupancy|ocupad[oa]s?|vacantes?|vacanc(?:y|ies)"
        + @"|telefonos?|moviles|movil|phones?|correos?|e-?mails?|mail|direccion(?:es)?|address(?:es)?|contactos?|contacts?"
        + @"|dni|nie|iban|pasaportes?|passports?|documentos?|documents?|resumen(?:es)?|summary|totales|totals|historial|historico|history"
        + @"|evolucion|estadisticas?|statistics|stats|viviendas?|propiedad(?:es)?|propert(?:y|ies)|fechas?|dates?)\b"
        + @"|\b(?:el|the) total\b|^\W*(?:y|and) total\b";

    private static readonly string[][] NumberWords =
    {
        new[] { "un", "una", "uno", "a", "an", "one" },
        new[] { "dos", "two" },
        new[] { "tres", "three" },
        new[] { "cuatro", "four" },
        new[] { "cinco", "five" },
        new[] { "seis", "six" },
        new[] { "siete", "seven" },
        new[] { "ocho", "eight" },
        new[] { "nueve", "nine" },
        new[] { "diez", "ten" },
        new[] { "once", "eleven" },
        new[] { "doce", "twelve" },
        new[] { "trece", "thirteen" },
        new[] { "catorce", "fourteen" },
        new[] { "quince", "fifteen" },
        new[] { "dieciseis", "sixteen" },
        new[] { "diecisiete", "seventeen" },
        new[] { "dieciocho", "eighteen" },
        new[] { "diecinueve", "nineteen" },
        new[] { "veinte", "twenty" },
        new[] { "veintiun", "veintiuno", "veintiuna", "twenty one" },
        new[] { "veintidos", "twenty two" },
        new[] { "veintitres", "twenty three" },
        new[] { "veinticuatro", "twenty four" }
    };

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
    /// who owes or how much was paid. After an explanation the model tends to repeat the mark, so there it does
    /// not count either when the question is about another topic ("What about occupancy?").
    /// </summary>
    public static bool IsRequested(
        string userMessage, SemanticQueryPlan plan, SemanticRequest? request, AssistantContext? context)
    {
        if (IsRequestedByMessage(userMessage)) return true;

        bool marked = HasExplanation(plan)
            || request?.RequestedOutputs.Any(o => o.Field.Equals(ExplanationField, StringComparison.OrdinalIgnoreCase)) == true;
        if (!marked) return false;

        var msg = AiQueryService.NormalizeString(userMessage);
        return !Regex.IsMatch(msg, WhoPattern)
            && !Regex.IsMatch(msg, WhichMonthPattern)
            && (AsksToExplain(msg) || !Regex.IsMatch(msg, QuantityPattern))
            && !(FollowsExplanation(context) && IsAboutAnotherTopic(WithoutLeadIn(userMessage)));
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

    /// <summary>
    /// True when the previous answer was an explanation and the wording alone is enough to know that it asks for
    /// another one ("¿Y la del mes pasado?", "And Marco's?"). Such a question is resolved without the model.
    /// </summary>
    public static bool IsRecognizedFollowUp(string userMessage, AssistantContext? context, IReadOnlyList<Tenant> tenants)
    {
        if (!FollowsExplanation(context)) return false;
        if (IsRequestedByMessage(userMessage)) return StartsWithConnector(userMessage);

        var msg = WithoutLeadIn(userMessage);
        if (Regex.IsMatch(msg, WhichMonthPattern)
            || Regex.IsMatch(msg, PreviousAnswerPattern)
            || Regex.IsMatch(msg, WhoPattern)
            || Regex.IsMatch(msg, QuantityPattern)
            || Regex.IsMatch(msg, WhyPattern)
            || IsAboutAnotherTopic(msg)) return false;

        bool mentionsCharge = Regex.IsMatch(msg, ChargePattern);
        bool isConnected = Regex.IsMatch(msg, ConnectorPattern);

        if (Regex.IsMatch(msg, StartsWithTheOneOfPattern)) return true;
        if (AsksToExplain(msg) && Regex.IsMatch(msg, TheOneOfPattern)) return true;

        isConnected |= Regex.IsMatch(msg, WhatAboutPattern);
        if (isConnected && Regex.IsMatch(msg, PreviousChargePattern + "|" + NextChargePattern)) return true;
        bool asksToShow = Regex.IsMatch(msg, ShowPattern);

        // "And Marco's?" and "And Marco's November charge?", but not "And Marco's phone number?"
        var possessive = Regex.Matches(msg, PossessivePattern).LastOrDefault();
        if (possessive != null)
        {
            if (!ChargeExplanationNameReader.HasOnlyChargeAndPeriod(msg[(possessive.Index + possessive.Length)..]))
            {
                if (!mentionsCharge) return false;
            }
            else if (isConnected || asksToShow || AsksToExplain(msg)) return true;
        }

        var reading = ChargeExplanationNameReader.Read(userMessage, tenants, context!.LastTenantId, isFollowUp: true);
        if (reading.Name == null)
        {
            // "And thirty-five months ago?" asks for a month, although it has to be clarified
            return StatesMonth(msg)
                || Regex.IsMatch(msg, LongNumberOfMonthsPattern)
                || (isConnected && mentionsCharge)
                || (StatesPeriod(msg) && (mentionsCharge || Regex.IsMatch(msg, TheOneOfPattern)));
        }
        if (Regex.IsMatch(msg, TheOneOfPattern + @"|\w['’]s\W*$")) return true; // "¿Qué tal la de Marco?"
        if (asksToShow && mentionsCharge) return true; // "Muéstrame la cuota de Marco"

        // "¿Y Marco?", "¿y marco rinaldi en noviembre?", "What about Marco?", "And the charge for Marco?"
        return isConnected
            && (mentionsCharge
                || reading.HasOnlyNameAndPeriod
                || reading.Name.Split(' ').All(word => char.IsUpper(word[0]))
                || ChargeExplanationNameReader.FindTenant(reading.Name, tenants, isSpanish: true, out _) != null);
    }

    /// <summary>Language of a recognized follow-up ("es"/"en"), or null when it is not conclusive.</summary>
    public static string? DetectFollowUpLanguage(string userMessage)
    {
        if (userMessage.Contains('¿')) return "es";

        var msg = WithoutLeadIn(userMessage);
        if (Regex.IsMatch(msg, @"^\W*(?:y|ahora)\b")) return "es";
        if (Regex.IsMatch(msg, @"^\W*(?:and|now|what|how)\b")) return "en";

        bool spanish = Regex.IsMatch(msg, @"\b(?:la|el|del?|mes|meses|cuota|mensualidad)\b");
        bool english = Regex.IsMatch(msg, @"\b(?:the|for|of|months?|charge)\b|['’]s\b");
        return spanish == english ? DetectLanguage(userMessage) : spanish ? "es" : "en";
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
    /// Builds the canonical plan. Returns null and a clarification when the month cannot be determined, or when a
    /// word can be both the month and a tenant, or when the question names somebody who is not exactly one of the
    /// registered tenants. The tenant comes from the question or from the conversation; the one returned by the
    /// model is never enough. Without a tenant, the executor asks for it.
    /// </summary>
    public static SemanticQueryPlan? BuildPlan(
        string userMessage,
        SemanticQueryPlan modelPlan,
        SemanticRequest? request,
        AssistantContext? context,
        IReadOnlyList<Tenant> tenants,
        DateTimeOffset now,
        out string? clarification)
    {
        bool isSpanish = IsSpanish(userMessage, modelPlan, request);

        var msg = AiQueryService.NormalizeString(userMessage);
        var tenantNames = GetTenantNames(modelPlan);
        var tenantName = tenantNames.Count == 1 ? tenantNames[0] : null;

        // "¿Y cómo se calcula la cuota de noviembre?" goes on with the explanation; without "y" it is a new question
        bool isFollowUp = FollowsExplanation(context)
            && (!IsRequestedByMessage(userMessage) || StartsWithConnector(userMessage));
        var reading = ChargeExplanationNameReader.Read(userMessage, tenants, context?.LastTenantId, isFollowUp);
        var writtenName = reading.Name;
        var periodText = reading.PeriodText;

        if (reading.AmbiguousWord is { } word)
        {
            // In a complete question the model can tell the person from the month ("Explícame la cuota de Julio")
            if (isFollowUp || tenantName == null || !ChargeExplanationNameReader.HasWord(tenantName, word))
            {
                clarification = isSpanish
                    ? $"«{word}» puede ser el mes o un inquilino. Indica el mes y el nombre del inquilino."
                    : $"\"{word}\" can be the month or a tenant. Please state both the month and the tenant's name.";
                return null;
            }
            writtenName = word;
            periodText = ChargeExplanationNameReader.WithoutWord(periodText, word);
        }

        if (reading.AsksForUnnamedPerson)
        {
            tenantName = null;
        }
        else if (writtenName != null)
        {
            tenantName = ChargeExplanationNameReader.FindTenant(writtenName, tenants, isSpanish, out clarification)?.FullName;
            if (tenantName == null) return null;
        }
        else
        {
            // Nobody is named: only the tenant of the conversation is possible
            bool isPrevious = isFollowUp
                || (!reading.HasUnknownWords && tenantName != null && IsPreviousTenant(tenantName, context));
            tenantName = isPrevious ? tenants.FirstOrDefault(t => t.Id == context?.LastTenantId)?.FullName : null;
        }

        var period = ResolvePeriod(
            periodText, isFollowUp, modelPlan, request, context, now, isSpanish, out clarification);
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

    /// <summary>True when a question without lead-in words is about other data, not about the charge.</summary>
    private static bool IsAboutAnotherTopic(string msg) =>
        Regex.IsMatch(msg, OtherQuestionPattern)
        || (Regex.IsMatch(msg, OtherSubjectPattern)
            && !(Regex.IsMatch(msg, ConnectorPattern) && Regex.IsMatch(msg, ChargePattern)))
        || (Regex.IsMatch(msg, AdjacentOtherTopicPattern) && !Regex.IsMatch(msg, ChargePattern + "|" + TheOneOfPattern))
        || StatesOnlyAYear(msg);

    /// <summary>A year alone does not ask for another charge ("And in 2026?").</summary>
    private static bool StatesOnlyAYear(string msg) =>
        Regex.IsMatch(msg, @"\b(?:20\d{2}|anos?|years?)\b(?!['’]s)")
        && !StatesMonth(msg)
        && !Regex.IsMatch(msg, OtherMonthPattern)
        && !Regex.IsMatch(msg, ChargePattern + "|" + TheOneOfPattern)
        && ChargeExplanationNameReader.HasOnlyChargeAndPeriod(Regex.Replace(msg, @"\b(?:el|the)\b", string.Empty));

    private static bool FollowsExplanation(AssistantContext? context) =>
        context?.LastProjection.Contains(ExplanationField, StringComparer.OrdinalIgnoreCase) == true;

    private static string WithoutLeadIn(string userMessage) =>
        Regex.Replace(AiQueryService.NormalizeString(userMessage), LeadInPattern, string.Empty);

    private static bool StartsWithConnector(string userMessage) =>
        Regex.IsMatch(WithoutLeadIn(userMessage), ConnectorPattern);

    private static bool IsPreviousTenant(string tenantName, AssistantContext? context)
    {
        var previousWords = AiQueryService.NormalizeString(context?.LastTenantDisplayName ?? string.Empty).Split(' ');
        return AiQueryService.NormalizeString(tenantName).Split(' ').All(word => previousWords.Contains(word));
    }

    private static bool StatesPeriod(string text) =>
        StatesMonth(text)
        || Regex.IsMatch(text, @"\b20\d{2}\b")
        || Regex.IsMatch(text, RelativePeriodPattern);

    /// <summary>True when the text states a month, by its name or counted from another one.</summary>
    internal static bool StatesMonth(string text) =>
        GetMonths(text).Count > 0
        || Regex.IsMatch(text, LastMonthPattern)
        || Regex.IsMatch(text, MonthBeforeLastPattern)
        || Regex.IsMatch(text, MonthsAgoPattern)
        || Regex.IsMatch(text, PreviousMonthPattern)
        || Regex.IsMatch(text, NextMonthPattern)
        || Regex.IsMatch(text, FollowingMonthPattern)
        || Regex.IsMatch(text, ThisMonthPattern);

    /// <summary>True when the word that starts at <paramref name="index"/> is the name of a month.</summary>
    internal static bool IsMonthAt(string text, int index) =>
        MonthPatterns.Any(pattern => new Regex($@"\G(?:{pattern})\b").IsMatch(text, index));

    private static (int Year, int Month)? ResolvePeriod(
        string text,
        bool isFollowUp,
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

        // A follow-up counts "the previous month" from the explained one; "last month" always counts from today
        var today = new DateTime(now.Year, now.Month, 1);
        var reference = isFollowUp && context?.LastYear != null && context.LastMonth != null
            ? new DateTime(context.LastYear.Value, context.LastMonth.Value, 1)
            : today;

        // "¿Y la de hace un año?" keeps the explained month, so its year also counts from the explained one
        var yearsAgo = Regex.Match(text, YearsAgoPattern);
        int yearsAgoFrom = isFollowUp && !StatesMonth(text) ? reference.Year : now.Year;
        int? statedYear = years.Count == 1 ? years[0]
            : yearsAgo.Success ? yearsAgoFrom - ParseNumber(yearsAgo)
            : Regex.IsMatch(text, @"\b(?:ano antepasado|year before last)\b") ? now.Year - 2
            : Regex.IsMatch(text, @"\b(?:ano pasado|last year)\b") ? now.Year - 1
            : Regex.IsMatch(text, @"\b(?:ano que viene|proximo ano|next year)\b") ? now.Year + 1
            : Regex.IsMatch(text, @"\b(?:este ano|this year)\b") ? now.Year
            : Regex.IsMatch(text, @"\b(?:ano anterior|previous year)\b") ? reference.Year - 1
            : Regex.IsMatch(text, @"\b(?:ano siguiente|following year)\b") ? reference.Year + 1
            : Regex.IsMatch(text, @"\b(?:(?:ese|aquel|mismo) ano|(?:that|same) year)\b") ? reference.Year
            : null;

        int InferYear(int month) => isFollowUp ? ClosestYear(month, reference) : LatestYear(month, today);

        if (months.Count == 1) return (statedYear ?? InferYear(months[0]), months[0]);

        var monthsAgo = Regex.Match(text, MonthsAgoPattern);
        DateTime? relative = monthsAgo.Success ? today.AddMonths(-ParseNumber(monthsAgo))
            : Regex.IsMatch(text, MonthBeforeLastPattern) ? today.AddMonths(-2)
            : Regex.IsMatch(text, LastMonthPattern) ? today.AddMonths(-1)
            : Regex.IsMatch(text, NextMonthPattern) ? today.AddMonths(1)
            : Regex.IsMatch(text, PreviousMonthPattern) ? reference.AddMonths(-1)
            : Regex.IsMatch(text, FollowingMonthPattern) ? reference.AddMonths(1)
            : null;
        if (relative.HasValue) return (relative.Value.Year, relative.Value.Month);
        if (Regex.IsMatch(text, ThisMonthPattern)) return (statedYear ?? now.Year, now.Month);

        // "hace unos meses", "el primer mes": only the model can interpret them, so its year goes with its month
        bool isExplainedMonth = isFollowUp && Regex.IsMatch(text, SameMonthPattern);
        if (!isExplainedMonth && Regex.IsMatch(text, OtherMonthPattern))
        {
            var modelMonth = GetModelNumber(modelPlan, "month", now.Month, 1, 12)
                ?? InRange(request?.Period.Month, 1, 12);
            if (modelMonth.HasValue)
            {
                var year = statedYear
                    ?? GetModelNumber(modelPlan, "year", now.Year, 2000, 2100)
                    ?? InRange(request?.Period.Year, 2000, 2100)
                    ?? InferYear(modelMonth.Value);
                return (year, modelMonth.Value);
            }

            if (isFollowUp)
            {
                clarification = AskForMonth(isSpanish);
                return null;
            }
        }

        // Follow-ups without a month ("¿Y la de Marco?") keep the explained one, or the one next to it ("¿Y la cuota
        // anterior?") unless that contradicts the stated year. Any other question means the current one.
        if (isFollowUp)
        {
            int offset = Regex.IsMatch(text, PreviousChargePattern) ? -1 : Regex.IsMatch(text, NextChargePattern) ? 1 : 0;
            if (offset == 0 && Regex.IsMatch(text, UnclearAdjacentPattern) && !Regex.IsMatch(text, AdjacentTenantPattern))
            {
                clarification = AskForMonth(isSpanish);
                return null;
            }

            var adjacent = reference.AddMonths(offset);
            return statedYear == null || statedYear == adjacent.Year
                ? (adjacent.Year, adjacent.Month)
                : (statedYear.Value, reference.Month);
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

    private static string AskForMonth(bool isSpanish) => isSpanish
        ? "¿De qué mes quieres que explique la cuota?"
        : "Which month's charge do you want me to explain?";

    /// <summary>Year of the latest occurrence of the month, up to the next calendar month.</summary>
    private static int LatestYear(int month, DateTime today)
    {
        var limit = today.AddMonths(1);
        return month <= limit.Month ? limit.Year : limit.Year - 1;
    }

    /// <summary>Year that puts the month closest to the reference. At exactly six months, the earlier one is used.</summary>
    private static int ClosestYear(int month, DateTime reference)
    {
        int distance = month - reference.Month;
        return distance >= 6 ? reference.Year - 1
            : distance < -6 ? reference.Year + 1
            : reference.Year;
    }

    private static int ParseNumber(Match match)
    {
        var number = match.Groups["n"].Value.Replace('-', ' ');
        return int.TryParse(number, out var value)
            ? value
            : Array.FindIndex(NumberWords, words => words.Contains(number)) + 1;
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

        foreach (Match m in Regex.Matches(text, @"\b(?:mes|month) (0?[1-9]|1[0-2])\b"))
        {
            months.Add(int.Parse(m.Groups[1].Value));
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
