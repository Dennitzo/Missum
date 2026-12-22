using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Missum.App.Controls;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private const string PlanMarker = "```assistant-plan";
    private const string PlanCardName = "NativePlanInteraction";
    private bool _submittingPlanInteraction;
    private Func<string?, bool, Task>? _planInteractionSmokeAdapter;
    private readonly HashSet<string> _discardedPlans = new(StringComparer.Ordinal);
    // Answers chosen for a plan's questions, kept per message so the card stays collapsed.
    private readonly Dictionary<string, IReadOnlyList<(string Question, string Answer)>> _planAnswers = new(StringComparer.Ordinal);
    internal const string PlanAnswersHeader = "Meine Antworten zum Plan";
    // Whether a message came from a plan-mode run; asked once per message, for the hint about a missing plan.
    private readonly Dictionary<string, bool> _planRunMessages = new(StringComparer.Ordinal);
    private const string RepeatPlanPrompt = "Deine letzte Antwort enthält keinen lesbaren assistant-plan-Block. "
        + "Gib deinen vollständigen Plan oder deine Rückfragen jetzt als genau einen assistant-plan-Block aus: gültiges JSON, "
        + "Zeilenumbrüche im Feld markdown als \\n, am Ende der schließende Codezaun. "
        + "Nutze deine vorhandenen Befunde und lies dafür keine Dateien erneut.";

    private static int PlanPayloadStart(string content)
    {
        var fenced = content.LastIndexOf(PlanMarker, StringComparison.OrdinalIgnoreCase);
        if (fenced >= 0 && (fenced == 0 || content[fenced - 1] == '\n')) return fenced;
        var trimmed = content.TrimStart();
        if (trimmed.StartsWith('{')
            && (trimmed.Contains("\"kind\":\"plan\"", StringComparison.Ordinal)
                || trimmed.Contains("\"kind\":\"questions\"", StringComparison.Ordinal)
                || ReadPlanPayload(trimmed, out _) is not null))
            return content.Length - trimmed.Length;
        return -1;
    }

    private static JsonElement? ReadPlanPayload(string source, out int length)
    {
        length = source.Length;
        if (source.StartsWith(PlanMarker, StringComparison.OrdinalIgnoreCase))
        {
            var end = source.IndexOf("\n```", PlanMarker.Length, StringComparison.Ordinal);
            // A complete payload whose closing fence is missing is still readable.
            if (end >= 0) length = end + 4;
            source = source[PlanMarker.Length..(end < 0 ? source.Length : end)].Trim();
        }
        try
        {
            var data = JsonSerializer.Deserialize<JsonElement>(source);
            // Questions without any readable text count as unreadable, so their block stays visible.
            return S(data, "kind") == "plan" || S(data, "kind") == "questions" && StructuredPlanQuestions(data).Length > 0 ? data : null;
        }
        catch (JsonException) { return null; }
    }

    internal static string HidePlanPayload(string content)
    {
        var start = PlanPayloadStart(content);
        if (start < 0) return content;
        _ = ReadPlanPayload(content[start..], out var length);
        // Preserve the source offsets used by tool rows and attachments.
        return content[..start] + new string(' ', length) + content[(start + length)..];
    }

    internal static string PlanApprovalText(string content)
    {
        var start = PlanPayloadStart(content);
        if (start < 0 || ReadPlanPayload(content[start..], out var length) is not { } payload || S(payload, "kind") != "plan")
            return "";
        var plan = FullPlanText(content, start, length, payload);
        return PlanQuestions(payload, plan).Length == 0 ? plan : "";
    }

    private static string FullPlanText(string content, int start, int length, JsonElement payload)
    {
        var body = string.Join("\n\n", new[] { content[..start].Trim(), S(payload, "markdown").Trim(), content[(start + length)..].Trim() }
            .Where(part => part.Length > 0));
        var title = PlanTitlePrefix(payload, body);
        return string.Join("\n\n", new[] { title, body }.Where(part => part.Length > 0));
    }

    /// <summary>
    /// The text a person reads in a plan-mode answer, for copying and reading aloud: the plan as Markdown or the
    /// questions with their options, never the JSON of the block. Other content stays as it is.
    /// </summary>
    internal static string PlanReadableText(string content)
    {
        var start = PlanPayloadStart(content);
        if (start < 0 || ReadPlanPayload(content[start..], out var length) is not { } payload
            || IsEmptyPlan(content, start, length, payload)) return content;
        if (S(payload, "kind") == "plan" && FullPlanText(content, start, length, payload) is { Length: > 0 } plan) return plan;
        var questions = PlanQuestions(payload, "").Select(question => string.Join("\n",
            new[] { question.Text }.Concat(question.Options.Select(option => "- " + option.Label
                + (option.Recommended ? " (" + NativeText.Get("Empfohlen") + ")" : "")
                + (option.Description.Length > 0 ? ": " + option.Description : "")))));
        return string.Join("\n\n", new[] { content[..start].Trim() }.Concat(questions).Append(content[(start + length)..].Trim())
            .Where(part => part.Length > 0));
    }

    private sealed record PlanQuestion(string Text, PlanOption[] Options, bool AllowFreeText);

    internal sealed record PlanOption(string Label, string Description, bool Recommended);

    [GeneratedRegex(@"^\s*[(\[]?(?:empfohlen|empfehlung|recommended)[)\]]?\s*[:–—-]\s*(?<label>\S.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex RecommendedPrefix();

    [GeneratedRegex(@"^(?<label>.*\S)\s*(?:[(\[]\s*(?:empfohlen|recommended)\s*[)\]]|(?:\s[–—-]|[,:])\s*(?:empfohlen|recommended))\s*\.?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex RecommendedSuffix();

    /// <summary>One answer option; models write the recommendation as a flag or somewhere in the label.</summary>
    internal static PlanOption ReadPlanOption(JsonElement option)
    {
        if (option.ValueKind == JsonValueKind.String) return Read(option.GetString()!, "", false);
        if (option.ValueKind != JsonValueKind.Object) return new("", "", false);
        var flagged = option.TryGetProperty("recommended", out var flag) && (flag.ValueKind == JsonValueKind.True
            || flag.ValueKind == JsonValueKind.String && bool.TryParse(flag.GetString(), out var text) && text);
        return Read(S(option, "label"), S(option, "description").Trim(), flagged);

        static PlanOption Read(string label, string description, bool recommended)
        {
            label = label.Trim();
            // Only the mark and no name: the description says what the option is.
            if (label.Trim('(', ')', '[', ']', '.', ':', ' ').ToUpperInvariant() is "EMPFOHLEN" or "RECOMMENDED")
                return description.Length > 0 ? new(description, "", true) : new(label, "", true);
            var match = RecommendedPrefix().Match(label);
            if (!match.Success) match = RecommendedSuffix().Match(label);
            return match.Success ? new(match.Groups["label"].Value.Trim(), description, true) : new(label, description, recommended);
        }
    }

    private static PlanQuestion[] PlanQuestions(JsonElement payload, string plan)
    {
        var structured = StructuredPlanQuestions(payload);
        return structured.Length > 0 ? structured
            : [.. ReadOpenPlanQuestions(plan).Select(text => new PlanQuestion(text, [], true))];
    }

    private static PlanQuestion[] StructuredPlanQuestions(JsonElement payload)
    {
        return Items(payload, "questions").Select(Read).Where(question => question.Text.Length > 0).ToArray();

        static PlanQuestion Read(JsonElement question)
        {
            if (question.ValueKind == JsonValueKind.String) return new(question.GetString()!.Trim(), [], true);
            if (question.ValueKind != JsonValueKind.Object) return new("", [], true);
            return new((S(question, "text") is { Length: > 0 } text ? text : S(question, "question")).Trim(),
                Items(question, "options").Select(ReadPlanOption).Where(option => option.Label.Length > 0).Take(12).ToArray(),
                !question.TryGetProperty("allowFreeText", out var allow) || allow.ValueKind != JsonValueKind.False);
        }
    }

    /// <summary>True for a plan block that names a plan but contains none: nothing to show, approve or answer.</summary>
    private static bool IsEmptyPlan(string content, int start, int length, JsonElement payload) => S(payload, "kind") == "plan"
        && FullPlanText(content, start, length, payload).Length == 0 && StructuredPlanQuestions(payload).Length == 0;

    [GeneratedRegex(@"^(?:[0-9]+[\\]?[.)]|[-+*])\s+")]
    private static partial Regex PlanQuestionListMarker();

    [GeneratedRegex(@"^[0-9]+(?:\.[0-9]+)*\\?[.):]?\s+")]
    private static partial Regex HeadingNumber();

    // "Keine.", "Aktuell gibt es keine offenen Fragen.", "Keine. Alles ist geklärt.", "None – everything is settled."
    [GeneratedRegex(@"^(?:(?:(?:(?:es|hier|derzeit|aktuell|momentan|zurzeit|gibt|bestehen|sind|bleiben)\s+)*keine(?:\s+(?:weiteren?|offenen?|fragen|rückfragen|entscheidungen|punkte|und|oder|mehr|offen|vorhanden|verblieben|nötig|notwendig|erforderlich))*)"
        + @"|entfällt|alles\s+(?:ist\s+)?geklärt|alle\s+(?:offenen\s+)?(?:fragen|entscheidungen|punkte)(?:\s+(?:und|oder)\s+(?:fragen|entscheidungen|punkte))?\s+(?:sind|wurden)\s+(?:bereits\s+)?(?:geklärt|beantwortet|getroffen)"
        + @"|none|(?:there\s+are\s+)?no(?:\s+(?:open|further|remaining|more|questions|decisions|and|or|left|remain))+|all\s+(?:open\s+)?(?:questions|decisions)\s+(?:are|have\s+been)\s+(?:resolved|settled|answered))"
        + @"\s*(?:[.!,;:–—(-].*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex NoOpenQuestions();

    // "Keine, außer der Wahl der Datenbank" still leaves a decision to the owner.
    [GeneratedRegex(@"\?|\b(?:außer|bis\s+auf|abgesehen|aber|allerdings|jedoch|bitte|entscheide|entscheiden\s+sie|except|apart\s+from|but|however|please)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RemainingDecision();

    [GeneratedRegex(@"^(?:[-*_]\s*){3,}$")]
    private static partial Regex HorizontalRule();

    internal static IReadOnlyList<string> ReadOpenPlanQuestions(string plan)
    {
        var questions = new List<string>();
        var question = new StringBuilder();
        var inQuestionSection = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        using var lines = new StringReader(plan);
        while (lines.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line[0] is '`' or '~')
            {
                var length = line.Length - line.TrimStart(line[0]).Length;
                if (fenceLength == 0 && length >= 3)
                {
                    fenceChar = line[0];
                    fenceLength = length;
                    continue;
                }
                if (line[0] == fenceChar && length >= fenceLength && length == line.Length)
                {
                    fenceLength = 0;
                    continue;
                }
            }
            if (fenceLength != 0) continue;

            line = line.TrimEnd('\\').TrimEnd();
            if (line.Length == 0) continue;
            var label = HeadingNumber().Replace(line.Trim('#', ' ', ':', '*', '_'), "").Trim(' ', ':', '*', '_');
            if (label.Equals("Offene Fragen", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Offene Entscheidungen", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Open questions", StringComparison.OrdinalIgnoreCase)
                || label.Equals("Open decisions", StringComparison.OrdinalIgnoreCase))
            {
                FinishQuestion();
                inQuestionSection = true;
                continue;
            }
            if (!inQuestionSection) continue;
            if (line.StartsWith('#'))
            {
                FinishQuestion();
                inQuestionSection = false;
                continue;
            }
            if (HorizontalRule().IsMatch(line)) { FinishQuestion(); continue; }
            var marker = PlanQuestionListMarker().Match(line);
            if (marker.Success) FinishQuestion();
            if (question.Length > 0) question.Append(' ');
            question.Append(line.AsSpan(marker.Length));
        }
        FinishQuestion();
        return questions;

        void FinishQuestion()
        {
            var text = question.ToString().Trim();
            question.Clear();
            if (text.Length == 0) return;
            if (NoOpenQuestions().IsMatch(text.Trim('*', '_', ' ')) && !RemainingDecision().IsMatch(text)) return;
            questions.Add(text);
        }
    }

    private static string PlanTitlePrefix(JsonElement payload, string markdown)
    {
        var title = S(payload, "title").Trim();
        if (title.Length == 0 || markdown.Length == 0) return "";
        var firstLine = markdown.TrimStart().Split('\n', 2)[0].Trim();
        var firstHeading = firstLine.StartsWith('#') ? firstLine.TrimStart('#').Trim() : firstLine;
        return string.Equals(title, firstHeading, StringComparison.OrdinalIgnoreCase) ? "" : "# " + title;
    }

    private string PlanDisplayContent(JsonElement message)
    {
        var content = MessageContent(message);
        if (ActiveSubagent is not null || S(message, "role") != "assistant") return content;
        var start = PlanPayloadStart(content);
        if (start < 0) return content;
        if (ReadPlanPayload(content[start..], out var length) is { } payload
            && !(PlanAnswerFinished(message) && IsEmptyPlan(content, start, length, payload)))
            // All visible plan text moves into the compact card and its full tab.
            // Preserve original offsets for any message attachments/tool rows.
            return S(payload, "kind") == "plan" ? new string(' ', content.Length) : HidePlanPayload(content);
        // Still being written: keep the JSON out of sight. An unreadable block of a finished answer stays visible,
        // otherwise its content would be lost.
        return PlanAnswerFinished(message) ? content : HidePlanPayload(content);
    }

    private static bool PlanAnswerFinished(JsonElement message) => S(message, "status") is "completed" or "failed" or "cancelled" or "interrupted";

    /// <summary>Card for a plan-mode answer whose plan block is unreadable or missing, or null.</summary>
    private Border? PlanProblemCard(Guid session, string messageId, bool unreadable, bool canRepeat)
    {
        var card = PlanCard();
        var layout = (StackPanel)card.Child;
        layout.Children.Add(PlanLabel(NativeText.Get(unreadable
            ? "Der Plan ist unvollständig oder nicht lesbar" : "Diese Antwort enthält keinen Plan zum Freigeben"), bold: true));
        if (unreadable) layout.Children.Add(PlanLabel(NativeText.Get("Der empfangene Text steht unverändert darüber."), bold: false));
        if (canRepeat)
            layout.Children.Add(PlanOptionRow("↻", NativeText.Get("Plan erneut anfordern"), "", () =>
                SubmitPlanInteractionAsync(session, messageId, RepeatPlanPrompt)));
        else if (!unreadable) return null;
        return card;
    }

    /// <summary>Asks once whether a plan-mode run wrote this answer, then shows the hint about the missing plan.</summary>
    private async Task ResolvePlanRunMessageAsync(Guid session, string messageId, StackPanel panel, StackPanel footer)
    {
        if (!Guid.TryParse(messageId, out var id) || !_planRunMessages.TryAdd(messageId, false)) return;
        try
        {
            var run = await App.Current.GetService<IMissumAiRunRepository>().GetByAssistantMessageIdAsync(id, _lifetime.Token);
            if (run?.Action != PromptTriggerAction.PlanMode || _disposed) return;
            _planRunMessages[messageId] = true;
            if (_session == session && panel.Children.Contains(footer) && DisplayMessages.TryGetValue(messageId, out var current))
                UpdatePlanInteraction(messageId, current, panel, footer);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Only the hint is missing then; the answer itself is complete. The next rendering asks again.
            _planRunMessages.Remove(messageId);
        }
    }

    private void UpdatePlanInteraction(string messageId, JsonElement message, StackPanel panel, StackPanel footer)
    {
        var old = panel.Children.OfType<Border>().FirstOrDefault(child => child.Name == PlanCardName);
        var content = MessageContent(message);
        var start = ActiveSubagent is null && S(message, "role") == "assistant" ? PlanPayloadStart(content) : -1;
        var length = 0;
        var data = start < 0 ? null : ReadPlanPayload(content[start..], out length);
        if (data is { } empty && PlanAnswerFinished(message) && IsEmptyPlan(content, start, length, empty)) data = null;
        var session = _session;
        var latest = !DisplayMessages.Values.Any(other => MessageCreatedAt(other) > MessageCreatedAt(message)
            || MessageCreatedAt(other) == MessageCreatedAt(message) && S(other, "role") == "assistant"
                && string.CompareOrdinal(S(other, "id"), messageId) > 0);
        var canSubmit = latest && !_discardedPlans.Contains(messageId) && S(message, "status") == "completed"
            && _persistentAction == BuiltInActionIds.PlanMode;
        if (data is not { } payload)
        {
            var unreadable = start >= 0 && PlanAnswerFinished(message);
            var canRepeat = latest && _persistentAction == BuiltInActionIds.PlanMode && PlanAnswerFinished(message);
            var missing = start < 0 && canSubmit && ActiveSubagent is null && S(message, "role") == "assistant";
            if (missing && !_planRunMessages.ContainsKey(messageId)) _ = ResolvePlanRunMessageAsync(session, messageId, panel, footer);
            missing = missing && _planRunMessages.GetValueOrDefault(messageId);
            var problemKey = (unreadable, missing, canRepeat);
            if (old is not null && Equals(old.Tag, problemKey)) return;
            if (old is not null) panel.Children.Remove(old);
            if ((unreadable || missing) && PlanProblemCard(session, messageId, unreadable, canRepeat) is { } problem)
                panel.Children.Insert(panel.Children.IndexOf(footer), new Border { Name = PlanCardName, Tag = problemKey, Child = problem });
            return;
        }
        var isPlan = S(payload, "kind") == "plan";
        var fullPlan = isPlan ? FullPlanText(content, start, length, payload) : "";
        var questions = PlanQuestions(payload, fullPlan);
        var answered = questions.Length > 0 ? AnsweredPlanQuestions(messageId, message, questions) : null;
        var key = (payload.GetRawText(), canSubmit, fullPlan, answered is null ? "" : string.Join("|", answered.Select(a => a.Answer)));
        if (old is not null && Equals(old.Tag, key)) return;
        if (old is not null) panel.Children.Remove(old);

        var contentPanel = new StackPanel { Spacing = 8 };
        if (fullPlan.Length > 0)
            contentPanel.Children.Add(PlanSummaryCard(session, messageId, S(payload, "title", "Plan"), fullPlan,
                hasOpenQuestions: questions.Length > 0));
        if (answered is not null)
        {
            contentPanel.Children.Add(AnsweredPlanCard(answered));
        }
        else if (questions.Length > 0)
        {
            var answers = new List<Func<(string Question, string Answer)?>>();
            var interaction = PlanCard();
            var layout = (StackPanel)interaction.Child;
            async Task SendAnswersAsync()
            {
                var selected = answers.Select(answer => answer()).ToArray();
                // Several questions share one submission. A typed free-text
                // answer is complete only after its own send arrow is pressed.
                if (selected.Length == 0 || selected.Any(answer => answer is null)) return;
                // Collapse right away: the card now shows question and chosen answer.
                var given = selected.Select(answer => answer!.Value).ToList();
                _planAnswers[messageId] = given;
                var collapsedCard = AnsweredPlanCard(given);
                var index = contentPanel.Children.IndexOf(interaction);
                if (index >= 0) contentPanel.Children[index] = collapsedCard;
                var sent = await SubmitPlanInteractionAsync(session, messageId, PlanAnswersText(given));
                if (!sent)
                {
                    // Nothing was sent (e.g. a run is still busy): offer the choices again.
                    _planAnswers.Remove(messageId);
                    if (panel.Children.OfType<Border>().FirstOrDefault(child => child.Name == PlanCardName) is { } stale) stale.Tag = null;
                    UpdatePlanInteraction(messageId, message, panel, footer);
                }
            }
            foreach (var question in questions)
            {
                var questionText = question.Text;
                if (answers.Count > 0) layout.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 4, 0, 4),
                    Background = ThemeBrush("MissumStrokeBrush", 50) });
                layout.Children.Add(PlanLabel(questionText, bold: true));
                var options = question.Options;
                var selectedIndex = -1;
                string? confirmedAnswer = null;
                var confirmation = new TextBlock { Text = NativeText.Get("Antwort bestätigt"), FontSize = 11,
                    Foreground = ThemeBrush("MissumMutedTextBrush", 180), Visibility = Visibility.Collapsed };
                var optionButtons = new List<Button>();
                var allowFreeText = options.Length == 0 || question.AllowFreeText;
                TextBox? own = null;
                void RefreshOptions()
                {
                    for (var i = 0; i < optionButtons.Count; i++)
                    {
                        SetPlanOptionSelected(optionButtons[i], i == selectedIndex);
                    }
                }
                for (var i = 0; i < options.Length; i++)
                {
                    var index = i;
                    var option = options[index];
                    var row = PlanOptionRow((index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), option.Label,
                        option.Description, recommended: option.Recommended);
                    row.IsEnabled = canSubmit;
                    row.Click += async (_, _) =>
                    {
                        if (own is not null) own.Text = "";
                        confirmedAnswer = null;
                        confirmation.Visibility = Visibility.Collapsed;
                        selectedIndex = index;
                        RefreshOptions();
                        await SendAnswersAsync();
                    };
                    optionButtons.Add(row);
                    layout.Children.Add(row);
                }
                if (allowFreeText)
                {
                    var input = PlanInput(NativeText.Get("Eigene Antwort"), NativeText.Get("Antworten senden"), canSubmit, out own, canSubmit ? async value =>
                    {
                        confirmedAnswer = value.Text.Trim();
                        confirmation.Visibility = confirmedAnswer.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                        if (confirmedAnswer.Length > 0) await SendAnswersAsync();
                    } : null);
                    own.TextChanged += (_, _) =>
                    {
                        if (!string.Equals(own.Text.Trim(), confirmedAnswer, StringComparison.Ordinal))
                        {
                            confirmedAnswer = null;
                            confirmation.Visibility = Visibility.Collapsed;
                        }
                        if (!string.IsNullOrWhiteSpace(own.Text)) { selectedIndex = -1; RefreshOptions(); }
                    };
                    layout.Children.Add(input);
                    layout.Children.Add(confirmation);
                }
                answers.Add(() => confirmedAnswer is { Length: > 0 } answer && own?.Text.Trim() == answer
                    ? (questionText, PlanLines(answer))
                    : selectedIndex >= 0 ? (questionText, options[selectedIndex].Label) : null);
            }
            contentPanel.Children.Add(interaction);
        }
        else if (isPlan && canSubmit && fullPlan.Length > 0)
        {
            var interaction = PlanCard();
            var layout = (StackPanel)interaction.Child;
            layout.Children.Add(PlanLabel(NativeText.Get("Diesen Plan implementieren?"), bold: true));
            layout.Children.Add(PlanOptionRow("✓", NativeText.Get("Plan implementieren"),
                NativeText.Get("Beendet den Planmodus und startet die Umsetzung."), () =>
                SubmitPlanInteractionAsync(session, messageId, null, leavePlanMode: true)));
            layout.Children.Add(PlanOptionRow("×", NativeText.Get("Verwerfen"),
                NativeText.Get("Beendet den Planmodus, ohne etwas umzusetzen."), () =>
                SubmitPlanInteractionAsync(session, messageId, null, leavePlanMode: true, discard: true)));
            var input = PlanInput(NativeText.Get("Änderungswünsche zum Plan"), NativeText.Get("Plan überarbeiten"), true, out _, async revision =>
            {
                if (revision.Text.Trim() is { Length: > 0 } changes)
                    await SubmitPlanInteractionAsync(session, messageId, "Überarbeite den Plan wie folgt.\n\n" + PlanLines(changes));
            });
            layout.Children.Add(input);
            contentPanel.Children.Add(interaction);
        }
        var card = new Border { Name = PlanCardName, Tag = key, Child = contentPanel };
        panel.Children.Insert(panel.Children.IndexOf(footer), card);
    }

    /// <summary>
    /// The answers given to a plan's questions: from this window's own choice, or read back from
    /// the answer message that followed the plan (so the collapsed card survives reloads).
    /// </summary>
    private IReadOnlyList<(string Question, string Answer)>? AnsweredPlanQuestions(string messageId, JsonElement message,
        PlanQuestion[] questions)
    {
        if (_planAnswers.TryGetValue(messageId, out var known)) return known;
        var created = MessageCreatedAt(message);
        var reply = DisplayMessages.Values
            .Where(other => S(other, "role") == "user" && MessageCreatedAt(other) >= created)
            .OrderBy(MessageCreatedAt)
            .FirstOrDefault();
        if (reply.ValueKind != JsonValueKind.Object) return null;
        var text = MessageContent(reply);
        if (!text.StartsWith(PlanAnswersHeader, StringComparison.Ordinal)) return null;
        var parsed = ParsePlanAnswers(text[PlanAnswersHeader.Length..], [.. questions.Select(question => question.Text)]);
        if (parsed.Count == 0) return null;
        _planAnswers[messageId] = parsed;
        return parsed;
    }

    /// <summary>A text box separates lines with a carriage return only.</summary>
    private static string PlanLines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();

    /// <summary>The message sent for a plan's questions; <see cref="ParsePlanAnswers(string, IReadOnlyList{string})"/> reads it back.</summary>
    internal static string PlanAnswersText(IReadOnlyList<(string Question, string Answer)> answers) => PlanAnswersHeader + "\n\n"
        + string.Join("\n\n", answers.Select(answer => answer.Question + "\n" + answer.Answer));

    /// <summary>
    /// "Frage\nAntwort" blocks separated by blank lines. The plan's own questions mark where an answer starts, so a
    /// free-text answer may contain blank lines itself.
    /// </summary>
    internal static IReadOnlyList<(string Question, string Answer)> ParsePlanAnswers(string text, IReadOnlyList<string> questions)
    {
        text = PlanLines(text);
        var found = new List<(string Question, int Start, int Answer)>();
        var from = 0;
        foreach (var question in questions.Select(PlanLines))
        {
            var start = question.Length == 0 ? -1 : text.IndexOf(question + "\n", from, StringComparison.Ordinal);
            while (start > 0 && !text.AsSpan(0, start).EndsWith("\n\n", StringComparison.Ordinal))
                start = text.IndexOf(question + "\n", start + 1, StringComparison.Ordinal);
            if (start < 0) return ParsePlanAnswerBlocks(text);
            from = start + question.Length + 1;
            found.Add((question, start, from));
        }
        if (found.Count == 0) return ParsePlanAnswerBlocks(text);
        return [.. found.Select((item, index) => (item.Question,
            text[item.Answer..(index + 1 < found.Count ? found[index + 1].Start : text.Length)].Trim()))
            .Where(item => item.Item2.Length > 0)];
    }

    private static List<(string Question, string Answer)> ParsePlanAnswerBlocks(string text) =>
        text
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(block => block.Split('\n', 2))
            .Where(parts => parts.Length == 2 && parts[0].Trim().Length > 0 && parts[1].Trim().Length > 0)
            .Select(parts => (parts[0].Trim(), parts[1].Trim()))
            .ToList();

    /// <summary>Collapsed card: each question with its chosen answer below and an accent check mark.</summary>
    private static Border AnsweredPlanCard(IReadOnlyList<(string Question, string Answer)> answers)
    {
        var card = PlanCard();
        card.Padding = new Thickness(14, 10, 14, 10);
        var layout = (StackPanel)card.Child;
        layout.Spacing = 10;
        foreach (var (question, answer) in answers)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 15,
                Margin = new Thickness(0, 2, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Foreground = ThemeBrush("MissumAccentBrush", 180),
            });
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, FontSize = 13,
                Foreground = ThemeBrush("MissumMutedTextBrush", 180) });
            text.Children.Add(new TextBlock { Text = answer, TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = ThemeBrush("MissumTextBrush", 230) });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            layout.Children.Add(row);
        }
        AutomationProperties.SetName(card, NativeText.Get("Beantwortete Rückfragen"));
        return card;
    }

    private static Border PlanCard() => new()
    {
        Child = new StackPanel { Spacing = 8 }, Padding = new Thickness(16, 14, 16, 12),
        CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1),
        BorderBrush = ThemeBrush("MissumStrokeBrush", 50), Background = ThemeBrush("MissumLayerStrongBrush", 44),
    };

    private static TextBlock PlanLabel(string text, bool bold) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ThemeBrush("MissumTextBrush", 220),
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };

    private static SolidColorBrush TransparentBrush() => new(Microsoft.UI.Colors.Transparent);

    private static Button PlanOptionRow(string number, string label, string description, Func<Task>? invoke = null, bool recommended = false)
    {
        var row = new Grid { ColumnSpacing = 9 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var badge = new Border { Width = 21, Height = 21, CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1), BorderBrush = ThemeBrush("MissumStrokeBrush", 55),
            Background = ThemeBrush("MissumLayerBrush", 50), VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = number, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeBrush("MissumMutedTextBrush", 180) } };
        row.Children.Add(badge);
        var text = new StackPanel { Spacing = 2 };
        var title = new Grid { ColumnSpacing = 6 };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (recommended) title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(PlanLabel(label, bold: true));
        if (recommended)
        {
            var recommendation = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(5, 1, 5, 1),
                VerticalAlignment = VerticalAlignment.Top, Background = ThemeBrush("MissumHoverBrush", 65),
                Child = new TextBlock { Text = NativeText.Get("Empfohlen"), FontSize = 11, Foreground = ThemeBrush("MissumMutedTextBrush", 180) } };
            Grid.SetColumn(recommendation, 1);
            title.Children.Add(recommendation);
        }
        text.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(description))
            text.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Foreground = ThemeBrush("MissumMutedTextBrush", 180) });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        // The frame carries the border: unlike the button's own, it keeps the accent of the chosen answer on hover.
        var frame = new Border { Child = row, Padding = new Thickness(7, 5, 7, 5), CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1) };
        var button = new Button { Content = frame, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8), Background = TransparentBrush() };
        button.Tag = new PlanOptionParts(frame, badge, number, string.Join(". ",
            new[] { recommended ? NativeText.Get("Empfohlen") : "", description }.Where(part => !string.IsNullOrWhiteSpace(part))));
        AutomationProperties.SetName(button, label);
        SetPlanOptionSelected(button, false);
        if (invoke is not null) button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await invoke(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private sealed record PlanOptionParts(Border Frame, Border Badge, string Marker, string Help);

    /// <summary>The chosen answer has an accent border and a check mark, so it does not depend on a shade of gray.</summary>
    private static void SetPlanOptionSelected(Button button, bool selected)
    {
        var parts = (PlanOptionParts)button.Tag;
        parts.Frame.BorderBrush = parts.Badge.BorderBrush = selected ? ThemeBrush("MissumAccentBrush", 180) : ThemeBrush("MissumStrokeBrush", 50);
        parts.Frame.Background = selected ? ThemeBrush("MissumHoverBrush", 65) : TransparentBrush();
        var marker = (TextBlock)parts.Badge.Child;
        marker.Text = selected ? "✓" : parts.Marker;
        marker.Foreground = selected ? ThemeBrush("MissumTextBrush", 230) : ThemeBrush("MissumMutedTextBrush", 180);
        AutomationProperties.SetHelpText(button, string.Join(". ", new[] { selected ? NativeText.Get("Ausgewählt") : "", parts.Help }
            .Where(part => part.Length > 0)));
    }

    private static Border PlanInput(string placeholder, string sendName, bool enabled, out TextBox textBox, Func<TextBox, Task>? submit = null)
    {
        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (submit is not null) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = "\uE70F", FontSize = 14, Margin = new Thickness(11, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeBrush("MissumMutedTextBrush", 180) });
        var input = new TextBox { PlaceholderText = placeholder, IsEnabled = enabled, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 38, MaxHeight = 160, Padding = new Thickness(9, 7, 9, 7),
            Background = TransparentBrush(), BorderThickness = new Thickness(0) };
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused",
            "TextControlBackgroundDisabled", "TextControlBorderBrush", "TextControlBorderBrushPointerOver",
            "TextControlBorderBrushFocused", "TextControlBorderBrushDisabled" }) input.Resources[key] = TransparentBrush();
        AutomationProperties.SetName(input, placeholder);
        textBox = input;
        Grid.SetColumn(input, 1);
        grid.Children.Add(input);
        if (submit is not null)
        {
            var send = new Button { Content = new FontIcon { Glyph = "\uE72A", FontSize = 15 },
                VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(8), Background = TransparentBrush() };
            AutomationProperties.SetName(send, sendName);
            ToolTipService.SetToolTip(send, sendName);
            send.Click += async (_, _) =>
            {
                send.IsEnabled = false;
                try { await submit(input); }
                finally { send.IsEnabled = true; }
            };
            input.KeyDown += async (_, args) =>
            {
                if (args.Key != Windows.System.VirtualKey.Enter || Microsoft.UI.Input.InputKeyboardSource
                    .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
                args.Handled = true;
                if (!send.IsEnabled) return;
                send.IsEnabled = false;
                try { await submit(input); }
                finally { send.IsEnabled = true; }
            };
            Grid.SetColumn(send, 2);
            grid.Children.Add(send);
        }
        var border = new Border { Child = grid, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1),
            BorderBrush = ThemeBrush("MissumStrokeBrush", 55), Background = ThemeBrush("MissumInputBrush", 40) };
        input.GotFocus += (_, _) => border.BorderBrush = ThemeBrush("MissumAccentBrush", 180);
        input.LostFocus += (_, _) => border.BorderBrush = ThemeBrush("MissumStrokeBrush", 55);
        return border;
    }

    /// <summary>Returns true once the answer or decision was actually handed to the conversation.</summary>
    private async Task<bool> SubmitPlanInteractionAsync(Guid session, string messageId, string? prompt, bool leavePlanMode = false, bool discard = false)
    {
        if (_disposed || _submittingPlanInteraction || _session != session || _running || _sendPending
            || _persistentAction != BuiltInActionIds.PlanMode || !DisplayMessages.TryGetValue(messageId, out var message)
            || !PlanAnswerFinished(message) || leavePlanMode && S(message, "status") != "completed"
            || DisplayMessages.Values.Any(other => MessageCreatedAt(other) > MessageCreatedAt(message))) return false;
        if (leavePlanMode && !discard)
        {
            var plan = PlanApprovalText(MessageContent(message));
            if (plan.Length == 0) return false;
            prompt = MissumAiAssistantService.PlanApprovalPrefix + "\n\n" + plan;
        }
        _submittingPlanInteraction = true;
        var leftPlanMode = false;
        var sent = false;
        try
        {
            if (IsMessageFooterSmoke && _planInteractionSmokeAdapter is { } smokeAdapter)
            {
                await smokeAdapter(prompt, leavePlanMode);
                return sent = true;
            }
            if (leavePlanMode)
            {
                leftPlanMode = await CommandAsync("action.invoke", new { sessionId = session, actionId = BuiltInActionIds.PlanMode, enabled = false });
                if (!leftPlanMode || _session != session) return false;
                // Only Plan mode goes; the session's other tools stay on for the implementation.
                SetToolSelection(ToolSelectionIds.Toggle(_selectedActions, BuiltInActionIds.PlanMode, false));
            }
            if (prompt is not null) return sent = await SendAsync(prompt);
            else
            {
                _discardedPlans.Add(messageId);
                await RefreshForExternalActivationAsync();
            }
            return sent = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); return false; }
        finally
        {
            // The approval did not go out: back to plan mode, so the plan can be approved again.
            if (leftPlanMode && !sent && !_disposed) await RestorePlanModeAsync(session);
            _submittingPlanInteraction = false;
        }
    }

    private async Task RestorePlanModeAsync(Guid session)
    {
        try
        {
            if (await CommandAsync("action.invoke", new { sessionId = session, actionId = BuiltInActionIds.PlanMode, enabled = true })
                && _session == session)
            {
                SetToolSelection(ToolSelectionIds.Toggle(_selectedActions, BuiltInActionIds.PlanMode, true));
                RenderMessagesNow();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { ShowError(exception.Message); }
    }
}
