using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.AI;

/// <summary>
/// Finds the person named in a question about a charge using only its text and the registered tenants, never the
/// model. A word outside the known vocabulary, or written like a name in the middle of a sentence, counts as a
/// name: when in doubt the question leads to a clarification, not to the charge of somebody else.
/// </summary>
internal static class ChargeExplanationNameReader
{
    /// <param name="Name">Name as written by the user (or the registered full name), or null.</param>
    /// <param name="PeriodText">Normalized question with the name masked, to read the period from it.</param>
    /// <param name="AmbiguousWord">Word that can be both the month and a person, or null.</param>
    /// <param name="HasUnknownWords">No name was found, but there are words that could be one.</param>
    internal readonly record struct Reading(string? Name, string PeriodText, string? AmbiguousWord, bool HasUnknownWords)
    {
        /// <summary>The question asks for somebody else without saying who ("¿Y la de otro inquilino?").</summary>
        public bool AsksForUnnamedPerson => Name != null
            && Name.Split(' ').All(word => Regex.IsMatch(AiQueryService.NormalizeString(word), UnnamedPersonPattern));

        /// <summary>Besides the name there is only a period ("¿y pedro perez en noviembre?").</summary>
        public bool HasOnlyNameAndPeriod
        {
            get
            {
                var text = PeriodText;
                return Name != null && Regex.Matches(text, WordPattern).All(word =>
                    Regex.IsMatch(word.Value, LinkWordPattern)
                    || Regex.IsMatch(word.Value, PeriodWordPattern)
                    || ChargeExplanationRequestResolver.IsMonthAt(text, word.Index));
            }
        }
    }

    private const char Mask = '•';
    private const string WordPattern = @"(?<![\w•]')\b[^\W\d_]\w*(?:-\w+)*(?:'(?!s\b)\w+)*";

    private const string ParticlePattern = @"^(?:de|del|la|las|los|el|y|e|da|do|dos|van|von)$";
    private const string LinkWordPattern = @"^(?:y|and|ahora|now|what|how|about|en|in|para|for|de|del|of|durante|during)$";
    private const string ChargeWordPattern = @"^(?:charge|one|breakdown|explanation|please|then|too)$";

    private const string PronounPattern = @"^(?:ella|ellos|ellas|his|her|hers|their|him)$";

    // In a follow-up they are the tenant of the conversation, like "su"
    private const string PreviousPersonPattern = @"^(?:ella|her|hers)$";

    // "la habitación de Laura": never part of a name, but a room without a name does not say whose charge it is
    private const string RoomWords = @"habitacion(?:es)?|dormitorios?|rooms?|bedrooms?";
    private const string OwnerBeforeRoom = @"\b(?:su|her|his|their) $";

    private const string UnnamedPersonPattern =
        @"^(?:otr[oa]s?|another|other|others|else|someone|somebody|alguien|demas|el|ella|ellos|ellas|his|her|hers|their|him|"
        + RoomWords + @")$";

    private const string PeriodWordPattern =
        @"^(?:mes|meses|months?|anos?|years?|pasad[oa]|antepasad[oa]|ultim[oa]|anterior|previo|previa|siguiente|proxim[oa]|viene"
        + @"|actual|curso|hace|atras|antes|ago|last|next|previous|following|before|after|this|current|est[ea]|es[ea]|aquel|mism[oa]|same|that"
        + @"|primer[oa]?|segund[oa]|tercer[oa]?|first|second|third|un[oa]s|vari[oa]s|few|several|couple"
        + "|" + ChargeExplanationRequestResolver.NumberWordsPattern + ")$";

    /// <summary>Words of the other assistant queries: a question with them is not taken as a follow-up by its wording.</summary>
    internal const string OtherTopicWords =
        @"ingresos?|ingresad[oa]s?|gastos?|pag(?:o|os|a|ad[oa]s?|ar|aron)|cobr(?:o|os|ad[oa]s?|ar)|deben?|deudas?|pendientes?|facturas?"
        + @"|informes?|reportes?|beneficios?|balance|graficos?|saldo|renta|alquiler|fianza|agua|gas|electricidad|internet|limpieza"
        + @"|income|expenses?|paid|pay|pays|payments?|collected|owes?|owed|invoices?|reports?|profit|rent|deposit|water|electricity";

    private const string ExplanationWords =
        @"de|del|la|las|los|el|y|e|explic\w*|expliq\w*|explain\w*|explanation|desglos\w*|breakdown|calcul\w*|recalcul\w*|detall\w*";

    // Never a person, not even with a capital letter ("la Cuota de Marco")
    private const string SubjectWordPattern =
        "^(?:" + ExplanationWords
        + @"|cuotas?|mensualidad(?:es)?|charges?|inquilin[oa]|tenant|persona|" + OtherTopicWords + @")$";

    // Some of these words are also names ("Can", "Bien"): with a capital letter in the middle of a sentence they are read as such
    private const string FillerWords =
        @"a|o|lo|le|me|te|se|nos|mi|sus?|suy[oa]s?|al|en|para|por|con|sin|que|tal|como|cual|ahora|tambien|solo|pero|favor|porfa|entonces|luego"
        + @"|porque|cuando|donde|dime|dame|di|ver|quiero|quisiera|necesito|puedes|podrias|sabes|saber|muestr[ae]|muestr[ae]me|mostrar|mostrarme|ensena|ensename|ensenar|ensenarme|ha|han|he|sale"
        + @"|es|era|fue|tiene|tenia|tuvo|tendra|correspond\w*|mensual|complet[oa]|actuales|nuevo|mas|(?!clemente)\w+mente"
        + @"|vale|ok|okay|gracias|bien|hola"
        + @"|and|or|the|of|for|from|by|in|on|to|is|was|what|how|why|when|where|then|about|now|also|please|can|could|would|may|you|i|we|they|my|it|its|monthly|full|detailed"
        + @"|are|were|been|exactly|show|tell|give|see|want|like|do|does|did|has|had|have|break|down|with|again|more|i'\w+|\w+n't"
        + @"|desde|hasta|segun|sobre|si|no|ya|salio|igual|entend\w*|entiend\w*|understand|understood"
        + @"|too|as|at|but|which|without"
        + @"|thanks|thank|hi|hello";
    private const string FillerNouns = "total|forma|manera|modo|datos|vez|paso|conceptos?|concepts?|details?|data|rules|step";
    private const string FillerWordPattern = "^(?:" + FillerWords + "|" + FillerNouns + ")$";

    /// <summary>Words that keep the charge as the subject of "la anterior", unlike a noun ("la anterior factura").</summary>
    internal const string WordsAfterUnstatedCharge = ExplanationWords + "|" + FillerWords + "|otra vez";

    private const string PossessiveOfThingPattern =
        @"^(?:months?|years?|what|it|that|let|how|who|there|here|charge|tenant|one)$";

    // Months that are also surnames or first names: next to a name they can belong to it ("Laura Mayo", "Julio Perez")
    private const string NameLikeMonthPattern = @"^(?:enero|marzo|abril|mayo|junio|julio|agosto|march|april|may|june|august|jan|jun)$";
    private const string FirstNameMonthPattern = @"^(?:abril|julio|jan|jun)$";
    private const string ShortMonthPattern = @"^(?:jan|jun)$";

    private const string MonthCertainBefore = @"\b(?:mes de|month of|en|in|durante|during) $";
    private const string MonthCertainAfter = @"^ (?:(?:del?|of) )?(?:20\d{2}|(?:este |el |this |last |next )?(?:ano|year))\b";
    private const string NamePositionBefore = @"\b(?:del?|da|dos?|of|for|about)(?: las?| el| los| the)? $";
    private const string SentenceStartBefore = @"(?:^|[.:;?!¿¡])\W*$";

    /// <param name="isFollowUp">
    /// A follow-up is short, so any unknown word is a name. Complete questions admit more wording: there, an
    /// unregistered word needs a capital letter, a preposition, a possessive or a name next to it. Without any of
    /// those it is only reported in <see cref="Reading.HasUnknownWords"/>.
    /// </param>
    public static Reading Read(string userMessage, IReadOnlyList<Tenant> tenants, int? previousTenantId, bool isFollowUp)
    {
        var (original, text) = Align(userMessage);
        text = Masked(text, 0, Regex.Match(text, ChargeExplanationRequestResolver.LeadInPattern).Length);

        // 1. Registered full names, which can contain months or common words ("Julio Vega")
        var names = new List<string>();
        var fullNames = new List<(int Start, int End)>();
        foreach (var tenant in tenants.OrderByDescending(t => t.FullName.Length))
        {
            var fullName = Normalize(tenant.FullName);
            if (!fullName.Contains(' ')) continue;

            foreach (Match mention in Regex.Matches(text, $@"(?<!\w){Regex.Escape(fullName)}(?!\w)(?:'s\b)?"))
            {
                text = Masked(text, mention.Index, mention.Length);
                fullNames.Add((mention.Index, mention.Index + fullName.Length));
                if (!names.Contains(tenant.FullName)) names.Add(tenant.FullName);
            }
        }

        // 2. Words that are neither months nor known vocabulary
        var words = Regex.Matches(text, WordPattern).ToList();
        var months = words.Where(w => ChargeExplanationRequestResolver.IsMonthAt(text, w.Index)).ToList();
        var rooms = words.Where(w => Regex.IsMatch(w.Value, $"^(?:{RoomWords})$")).ToList();
        var others = words.Except(months).Except(rooms).ToList();
        var nameWords = others.Where(w => IsName(w, original, text, tenants, isFollowUp)).ToList();
        var unknown = others.Except(nameWords).Where(w => !IsVocabulary(w, text, isFollowUp)).ToList();

        bool FollowsName(Match word) => word.Index > 0 && text[word.Index - 1] == ' '
            && (nameWords.Any(n => n.Index + n.Length + 1 == word.Index) || fullNames.Any(n => n.End + 1 == word.Index));
        bool PrecedesNameWord(Match word) => TextAfter(text, word).StartsWith(' ')
            && nameWords.Any(n => word.Index + word.Length + 1 == n.Index);
        bool PrecedesFullName(Match word) => TextAfter(text, word).StartsWith(' ')
            && fullNames.Any(n => word.Index + word.Length + 1 == n.Start);

        // 3. What is written next to a name belongs to it, even if nobody is registered with that name. That
        // includes a month that can be a surname, unless it has a year ("Laura Mayo", but "Laura mayo 2026").
        while (unknown.Find(w => FollowsName(w) || PrecedesNameWord(w) || PrecedesFullName(w)) is { } next)
        {
            unknown.Remove(next);
            nameWords.Add(next);
        }
        nameWords.AddRange(months.Where(m => Regex.IsMatch(m.Value, NameLikeMonthPattern)
            && (PrecedesNameWord(m) || (FollowsName(m)
                && (!Regex.IsMatch(m.Value, ShortMonthPattern) || char.IsUpper(original[m.Index]))
                && !Regex.IsMatch(TextAfter(text, m), MonthCertainAfter)))).ToList());

        // 4. Without any other name, a month can still be somebody called like it ("¿Y la de Julio?")
        string? ambiguousWord = null;
        if (names.Count == 0 && nameWords.Count == 0)
        {
            foreach (var month in months)
            {
                var namesakes = tenants.Where(t => HasWord(t.FullName, month.Value)).ToList();
                bool canBePerson = namesakes.Count > 0
                    || (Regex.IsMatch(month.Value, FirstNameMonthPattern)
                        && IsWrittenAsName(month, original, text, isVocabulary: true));
                if (!canBePerson
                    || Regex.IsMatch(text[..month.Index], MonthCertainBefore)
                    || Regex.IsMatch(TextAfter(text, month), MonthCertainAfter)) continue;

                if (ChargeExplanationRequestResolver.StatesMonth(Masked(text, month.Index, month.Length)))
                {
                    nameWords.Add(month);
                    break;
                }

                // Right after explaining a charge of Julio, "¿Y la de julio?" asks for the month, not for him again
                if (!isFollowUp || namesakes.Count == 0 || namesakes.Any(t => t.Id != previousTenantId))
                    ambiguousWord = original.Substring(month.Index, month.Length);
            }
        }

        // "Explícame la cuota de la habitación 3"
        if (names.Count == 0 && nameWords.Count == 0 && ambiguousWord == null)
            nameWords.AddRange(rooms.Where(r => !Regex.IsMatch(text[..r.Index], OwnerBeforeRoom)).Take(1).ToList());

        foreach (var word in nameWords) text = Masked(text, word.Index, word.Length);
        names.AddRange(nameWords.OrderBy(w => w.Index).Select(w => original.Substring(w.Index, w.Length)));

        return names.Count == 0
            ? new Reading(null, text, ambiguousWord, unknown.Count > 0)
            : new Reading(string.Join(" ", names), text, null, false);
    }

    /// <summary>Registered tenant with that name, whatever apostrophe is used ("O’Brien", "O'Brien").</summary>
    public static Tenant? FindTenant(string name, IReadOnlyList<Tenant> tenants, bool isSpanish, out string? clarification)
    {
        var candidates = tenants.Select(t => new Tenant { Id = t.Id, FullName = UnifyApostrophes(t.FullName) }).ToList();
        var match = AiQueryService.FindBestTenantMatch(UnifyApostrophes(name), candidates, isSpanish, out clarification);
        return match == null ? null : tenants.First(t => t.Id == match.Id);
    }

    /// <summary>Masks an ambiguous word in the period text, once it is known to be a person.</summary>
    public static string WithoutWord(string periodText, string word)
    {
        var mention = Regex.Match(periodText, $@"\b{Regex.Escape(Normalize(word))}\b");
        return Masked(periodText, mention.Index, mention.Length);
    }

    public static bool HasWord(string fullName, string word) => Normalize(fullName).Split(' ').Contains(Normalize(word));

    /// <summary>What follows a possessive is still about the charge ("Marco's November charge").</summary>
    public static bool HasOnlyChargeAndPeriod(string text) =>
        Regex.Matches(text, WordPattern).All(word =>
            Regex.IsMatch(word.Value, LinkWordPattern)
            || Regex.IsMatch(word.Value, PeriodWordPattern)
            || Regex.IsMatch(word.Value, ChargeWordPattern)
            || ChargeExplanationRequestResolver.IsMonthAt(text, word.Index));

    private static bool IsVocabulary(Match word, string text, bool isFollowUp) =>
        Regex.IsMatch(word.Value, PeriodWordPattern)
        || Regex.IsMatch(word.Value, SubjectWordPattern)
        || Regex.IsMatch(word.Value, FillerWordPattern)
        || Regex.Matches(text, ChargeExplanationRequestResolver.LongNumberOfMonthsPattern)
            .Any(number => number.Index <= word.Index && word.Index < number.Index + number.Length)
        || (word.Value == "otra" && TextAfter(text, word).StartsWith(" vez"))
        || Regex.IsMatch(word.Value, isFollowUp ? PreviousPersonPattern : PronounPattern); // "Explain her December charge"

    private static bool IsName(Match word, string original, string text, IReadOnlyList<Tenant> tenants, bool isFollowUp)
    {
        bool isVocabulary = IsVocabulary(word, text, isFollowUp);
        if (IsWrittenAsName(word, original, text, isVocabulary)) return true;

        if (Regex.IsMatch(TextAfter(text, word), @"^'s\b") && !Regex.IsMatch(word.Value, PossessiveOfThingPattern)) return true;

        bool isInNamePosition = Regex.IsMatch(text[..word.Index], NamePositionBefore);

        // "¿Y la de él?": only the accent tells the pronoun from the article
        if (original.Substring(word.Index, word.Length).Equals("él", StringComparison.OrdinalIgnoreCase))
            return isFollowUp || isInNamePosition;

        bool isRegistered = !Regex.IsMatch(word.Value, ParticlePattern) && tenants.Any(t => HasWord(t.FullName, word.Value));
        if (!isVocabulary) return isFollowUp || isRegistered || isInNamePosition;

        if (Regex.IsMatch(word.Value, PronounPattern))
            return isInNamePosition && (!isFollowUp || isRegistered); // "¿Y la de ella?" keeps the previous tenant

        // Somebody called Can: "the charge for can", but not "can you explain..."
        return isRegistered && !Regex.IsMatch(word.Value, PeriodWordPattern)
            && (isInNamePosition || Regex.IsMatch(TextAfter(text, word), @"^\W*$"));
    }

    /// <summary>
    /// A capital letter in the middle of a sentence. The first word never counts, nor does a question in capitals.
    /// </summary>
    private static bool IsWrittenAsName(Match word, string original, string text, bool isVocabulary)
    {
        var written = original.Substring(word.Index, word.Length);
        if (written.Length < 2 || !char.IsUpper(written[0]) || !original.Any(char.IsLower)
            || Regex.IsMatch(word.Value, SubjectWordPattern)
            || Regex.IsMatch(text[..word.Index], SentenceStartBefore)) return false;
        if (!isVocabulary) return true;
        if (!written.Any(char.IsLower)) return false;

        // "Mes Pasado", "Last Month"
        bool isPartOfPeriod = Regex.IsMatch(word.Value, PeriodWordPattern)
            && Regex.Matches(text, @"\w+").Any(other =>
                (other.Index + other.Length + 1 == word.Index || word.Index + word.Length + 1 == other.Index)
                && Regex.IsMatch(other.Value, PeriodWordPattern));
        return !isPartOfPeriod;
    }

    private static string TextAfter(string text, Match word) => text[(word.Index + word.Length)..];

    private static string Masked(string text, int index, int length) =>
        text[..index] + new string(Mask, length) + text[(index + length)..];

    private static string UnifyApostrophes(string text) => text.Replace('’', '\'');

    private static string Normalize(string text) => AiQueryService.NormalizeString(UnifyApostrophes(text));

    /// <summary>The question as written and normalized, with every character in the same position in both.</summary>
    private static (string Original, string Text) Align(string userMessage)
    {
        var original = new StringBuilder();
        var text = new StringBuilder();
        var words = UnifyApostrophes(userMessage).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var c in string.Join(" ", words).Normalize(NormalizationForm.FormC))
        {
            var normalized = c == ' ' ? " " : char.IsSurrogate(c) ? "," : AiQueryService.NormalizeString(c.ToString());
            if (normalized.Length != 1) continue;
            original.Append(c);
            text.Append(normalized);
        }
        return (original.ToString(), text.ToString());
    }
}
