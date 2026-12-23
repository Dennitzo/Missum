using System.Text.RegularExpressions;

namespace Missum.Core.Memory;

/// <summary>
/// Whether the user asked for something to be kept for the project. Project entries exist only on such a request;
/// the profile and the lessons are kept without one. Two ways lead there: trigger words, which are recognised here,
/// and any other wording, which the model understands and proves with a verbatim quote of the user's words.
/// </summary>
public static class ProjectMemoryRequest
{
    /// <summary>Shorter quotes ("ja", "mach das") would be found in almost any message.</summary>
    public const int MinimumQuoteCharacters = 8;

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <param name="Asked">The message asks to keep, change or delete something in the memory of the project.</param>
    /// <param name="Named">It names the project's memory, its state or the project as the place to keep it.</param>
    /// <param name="Rule">It states a lasting rule for this project.</param>
    /// <param name="Standing">It asks to keep things from now on, not only once.</param>
    /// <param name="Refused">It only says that nothing shall be kept.</param>
    public readonly record struct Signal(bool Asked, bool Named, bool Rule, bool Standing, bool Refused);

    private static readonly Regex SentenceEnd = new(@"(?<=[.!?])\s+|[\r\n]+", Options);

    // "vergiss nicht, …" is a reminder and no refusal.
    private static readonly Regex Reminder = new(@"\b(vergiss|vergesse)\s+(bitte\s+)?nicht\b|\bnicht\s+(zu\s+)?vergessen\b|\bdon'?t\s+forget\b", Options);

    private static readonly Regex MemoryPlace = new(
        @"\b(ins?|im|zum|aus|to|from)\s+((das|dem|den|dein\w*|unser\w*|the|your|this)\s+)?(projekt[-\s]?(ged[äa]chtnis|wissen|memory)|ged[äa]chtnis|project('?s)?\s+(memory|knowledge))\b"
        + @"|\b(in|to|from)\s+your\s+memory\b", Options);

    private static readonly Regex StatePlace = new(@"\bprojektstand\b|\bstand\s+(des|dieses|vom)\s+projekts?\b|\bproject\s+state\b", Options);

    private static readonly Regex Keep = new(
        @"\b(ab|ein|auf)?(ge)?(speicher|sicher|notier|schreib|schrieb|trag|leg|nehm|nimm|nomm|merk|aktualisier|korrigier|berichtig|[äa]nder|l[öo]sch|entfern|streich|hinterleg|pack|[üu]bernimm|[üu]bernehm|[üu]bernomm)(e|en|t|st|et|te)?\b"
        + @"|\bhalt(e|et|en)?\b[^.?!\n]*\bfest\b|\bfest(ge|zu)?halten\b|\b(vergiss|vergesse)\b"
        + @"|\b(save|store|record|add|put|keep|note|write|update|correct|delete|remove|forget|remember)\b", Options);

    private static readonly Regex ProjectReference = new(
        @"\b(f[üu]rs|f[üu]r\s+(das|dieses|unser|mein)|im|in\s+(diesem|unserem|meinem)|for\s+(this|the|our)|in\s+this)\s+(projekt|project|repo|repository|workspace|projektordner)\b", Options);

    // Words that mean remembering whatever stands around them; "speichere" needs an object that is no file.
    private static readonly Regex RememberSomething = new(
        @"\bmerk(e|en|t|st)?\b|\bgemerkt\b|\bnotier(e|en|t|st)?\b|\bhalt(e|et|en)?\b[^.?!\n]*\bfest\b|\bfest(ge|zu)?halten\b"
        + @"|\bspeicher(e|n|t)?\s+(dir\b|(es|das|dies)\s+(bitte\s+)?(f[üu]r|im|in)|diese[nrs]?\s+(erkenntnis|info\w*|entscheidung|regel|vorgabe|hinweis))"
        + @"|\b(remember|memori[sz]e|make\s+a\s+note)\b", Options);

    private static readonly Regex PlainRemember = new(
        @"\bmerk(e|t)?\s+((es|das|dies)\s+)?(dir|euch)\b|\bdir\b[^.?!\n]{0,80}\bmerken\b|\bdauerhaft\s+(merken|speichern|festhalten)\b|\bremember\s+(this|that)\b", Options);

    private static readonly Regex ThisProject = new(
        @"\b(in|f[üu]r)\s+dies(em|es)\s+(projekt|repo|repository|workspace|projektordner)\b|\bhier\s+im\s+(projekt|repo|repository|workspace)\b|\b(in|for)\s+this\s+(project|repo|repository|workspace)\b"
        + @"|\bnur\s+(im|f[üu]rs|f[üu]r\s+das)\s+projekt\b", Options);

    private static readonly Regex Lasting = new(
        @"\b(k[üu]nftig|zuk[üu]nftig|ab\s+jetzt|ab\s+sofort|fortan|von\s+nun\s+an|f[üu]r\s+(die\s+)?zukunft|immer|stets|grunds[äa]tzlich|generell|standardm[äa](?:ß|ss)ig|dauerhaft|niemals|from\s+now\s+on|always|never|going\s+forward)\b", Options);

    private static readonly Regex Directive = new(
        @"\b(bitte|soll|antwor|nutz|verwend|schreib|erkl[äa]r|fasse|pr[üu]f|stell|formulier|erl[äa]uter|verzicht|arbeit|lass|halte|benutz|korrig|ersetz|use|write|reply|keep|avoid)", Options);

    private static readonly Regex Applies = new(@"\bgilt\s*(:|ab\b|k[üu]nftig|immer|stets|dauerhaft|folgende)|\b(gelten|gelte)\b|\bapplies\b", Options);

    private static readonly Regex FromNowOn = new(
        @"\b(ab\s+jetzt|ab\s+sofort|k[üu]nftig|zuk[üu]nftig|fortan|von\s+nun\s+an|in\s+zukunft|laufend|fortlaufend|automatisch|selbst(st)?[äa]ndig|jede[nrms]?|from\s+now\s+on|going\s+forward|every|automatically"
        + @"|alle\s+(wichtigen\s+|neuen\s+)*(entscheidungen|erkenntnisse|fallstricke|ergebnisse|fehler)|all\s+(decisions|insights|findings))\b", Options);

    private static readonly Regex Refusal = new(
        @"\b(nicht|nichts|nie|niemals)\b[^.?!:\n]{0,40}\b(merken|notieren|fest(zu)?halten|fest)\b"
        + @"|\b(nicht|nichts|nie|niemals|kein\w*)\b[^.?!:\n]{0,40}\b(ins?|im)\s+((das|dem|dein\w*)\s+)?(projekt|ged[äa]chtnis|projektged[äa]chtnis|projektwissen)\b[^.?!:\n]{0,40}(speicher|aufnehm|ableg|eintrag|schreib|merk|halt|anleg|$)"
        + @"|\bmerk(e|t)?\s+((es|das|dies)\s+)?dir\s+((es|das|dies|davon|dazu|hiervon|hier)\s+)?(nicht|nichts)\b"
        + @"|\b(speicher|halt|notier|schreib|leg)(e|t|et)?\b[^.?!:,\n]{0,60}\b(nicht|nichts|kein\w*)\b[^.?!:,\n]{0,40}\b(projekt\w*|ged[äa]chtnis)\b"
        + @"|\b(speicher|halt|notier|schreib|leg)(e|t|et)?\b[^.?!:,\n]{0,40}\b(projekt\w*|ged[äa]chtnis)\b[^.?!:,\n]{0,30}\b(nicht|nichts)\b"
        + @"|\bkeine?n?\s+(neuen?\s+|weiteren?\s+)?(projekt|ged[äa]chtnis)eintr[äa]ge?\b"
        + @"|\b(don'?t|do\s+not|never|stop)\s+(\w+\s+){0,2}(remember|memori[sz])\w*"
        + @"|\b(don'?t|do\s+not|never|stop)\b[^.?!:\n]{0,50}\b(project|your)('?s)?\s+(memory|knowledge)\b", Options);

    private static readonly Regex Asking = new(
        @"^\W*(was|welche\w*|warum|wieso|weshalb|wie|wo|wann|wer|hast|steht|gibt|ist|sind|what|which|why|how|where|when|who|did|is|are|does)\b[^?]*\?", Options);

    /// <summary>Reads the trigger words of one message, sentence by sentence.</summary>
    public static Signal Read(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        bool asked = false, named = false, rule = false, standing = false, refused = false;
        foreach (var part in SentenceEnd.Split(text))
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            var sentence = Reminder.Replace(part, " ");
            if (Refusal.IsMatch(sentence)) { refused = true; continue; }
            if (Asking.IsMatch(sentence)) continue;
            var place = Keep.IsMatch(sentence) && (MemoryPlace.IsMatch(sentence) || StatePlace.IsMatch(sentence))
                || RememberSomething.IsMatch(sentence) && ProjectReference.IsMatch(sentence);
            var plain = PlainRemember.IsMatch(sentence);
            var lasting = !sentence.TrimEnd().EndsWith('?') && ThisProject.IsMatch(sentence)
                && (Lasting.IsMatch(sentence) && Directive.IsMatch(sentence) || Applies.IsMatch(sentence));
            named |= place;
            rule |= lasting;
            asked |= place || plain || lasting;
            // What shall be remembered may say "ab jetzt" itself; only the request in front of it counts.
            standing |= (place || plain) && FromNowOn.IsMatch(Head(sentence));
        }
        return new Signal(asked, named, rule, standing, refused && !asked);
    }

    /// <summary>
    /// Whether a project entry may be written: the newest message asks for it, an earlier one asked to keep things
    /// from now on, a stored rule of the user does, or the quote stands in a message of the user. A later "merke dir
    /// nichts" ends what was asked before it.
    /// </summary>
    /// <param name="userMessages">What the user wrote in this chat, oldest first.</param>
    /// <param name="quote">The user's words the model refers to.</param>
    /// <param name="ownRules">Rules the user set for this project or everywhere.</param>
    public static bool IsAuthorized(IReadOnlyList<string> userMessages, string? quote, IEnumerable<string>? ownRules = null)
    {
        ArgumentNullException.ThrowIfNull(userMessages);
        var signals = userMessages.Select(Read).ToArray();
        var first = Array.FindLastIndex(signals, static signal => signal.Refused) + 1;
        if (first == 0 && ownRules?.Any(static text => Read(text).Standing) == true) return true;
        if (first == signals.Length) return false;
        if (signals[^1].Asked || signals.Skip(first).Any(static signal => signal.Standing)) return true;
        var words = Normalize(quote);
        return words.Length >= MinimumQuoteCharacters && !Read(quote).Refused
            && userMessages.Skip(first).Any(message => Normalize(message).Contains(words, StringComparison.Ordinal));
    }

    private static string Head(string sentence)
    {
        var end = sentence.IndexOf(':', StringComparison.Ordinal);
        var clause = sentence.IndexOf(" dass ", StringComparison.OrdinalIgnoreCase);
        if (clause >= 0 && (end < 0 || clause < end)) end = clause;
        return end < 0 ? sentence : sentence[..end];
    }

    // Letters and digits only: models change quotation marks, line breaks and punctuation when they quote.
    private static string Normalize(string? text) => string.Join(' ', Regex.Matches(text ?? string.Empty, @"[\p{L}\p{N}]+")
        .Select(static match => match.Value.ToLowerInvariant()));
}
