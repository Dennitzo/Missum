using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Controls;

/// <summary>Native Markdown that retains its paragraphs and inline runs while text streams in.</summary>
public sealed partial class NativeStreamingMarkdown : StackPanel
{
    internal const double BodyFontSize = 16;
    private readonly List<SectionView> _sections = [];
    private readonly PreparationQueue _preparations = new();
    /// <summary>The complete received text. While a live reveal runs, the display shows a prefix of it.</summary>
    internal string Source => _target;
    /// <summary>The prefix that is currently requested for display.</summary>
    internal string DisplayedSource => _preparations.Source;
    internal long RenderRevision { get; private set; }
    internal bool IsPreparing => _preparations.HasWork || IsRevealing;
    private string _publishedSource = string.Empty;
    private string _target = string.Empty;

    /// <summary>Pure parser output, prepared before publishing a chronological UI block.</summary>
    internal sealed record PreparedSource(string Source, IReadOnlyList<SectionSpec> Sections,
        IReadOnlyList<SpeechSection?> SpeechSections);

    internal static PreparedSource PrepareSource(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            var speechSections = new List<SpeechSection?>();
            return new(source, ParseSections(source, speechSections), speechSections);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        { return new(source, [new(SectionKind.Paragraph, source, 0, "")], [new(new(0), 0, source.Length)]); }
    }
    internal IReadOnlyList<Grid> RenderedTables => _sections.Where(section => section.Specification.Kind == SectionKind.Table)
        .Select(section => section.Table!.Grid).ToArray();

    /// <summary>The gap between the paragraphs, lists, formulas, tables and code of one text.</summary>
    internal const double BlockSpacing = 9;

    private NativeStreamingMarkdown()
    {
        Spacing = BlockSpacing;
        // Discard pending publications on unload, including a prefix that would
        // otherwise still match. A retained control restarts only its latest work.
        Unloaded += (_, _) =>
        {
            _preparations.Suspend();
            SuspendReveal();
        };
        Loaded += (_, _) =>
        {
            _preparations.Resume();
            ResumeReveal();
            PreparePending();
        };
    }

    public NativeStreamingMarkdown(string text) : this()
    {
        UpdateText(text);
    }

    internal NativeStreamingMarkdown(PreparedSource prepared) : this()
    {
        UpdatePreparedSource(prepared);
    }

    /// <summary>
    /// A block of an answer that the model is still writing: its text is revealed at reading pace and fades in.
    /// <paramref name="revealKey"/> identifies the block across rebuilds, so already shown text never animates twice.
    /// </summary>
    /// <param name="showInitial">The text was written before this view existed (a conversation opened mid-answer):
    /// show it completely and pace only later growth.</param>
    /// <param name="revealOrder">Position of this block in its message (e.g. its source offset); blocks reveal in this order.</param>
    internal NativeStreamingMarkdown(string text, string? revealKey, bool live, PreparedSource? prepared = null, bool showInitial = false,
        long? revealOrder = null) : this()
    {
        ArgumentNullException.ThrowIfNull(text);
        _revealKey = revealKey;
        _revealOrder = revealOrder;
        _live = live;
        if (live || ContinuesReveal(revealKey, text)) StartReveal(text, prepared, showInitial);
        else if (prepared is not null && prepared.Source == text) UpdatePreparedSource(prepared);
        else UpdateText(text);
    }

    /// <summary>A block rebuilt just after its answer finished still shows the rest of its reveal, instead of popping it in.</summary>
    private static bool ContinuesReveal(string? revealKey, string text) => revealKey is not null
        && NativeRevealRegistry.ShownPrefix(revealKey, text, out var recordedAt) is var shown && shown >= 0 && shown < text.Length
        && NativeTextFade.Now - recordedAt <= ResumeJoinMs;

    /// <summary>Publishes already parsed source without starting a second parser on the UI thread.</summary>
    internal void UpdatePreparedSource(PreparedSource prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (_target == prepared.Source && _publishedSource == prepared.Source && !IsPreparing) return;
        if (!prepared.Source.StartsWith(_target, StringComparison.Ordinal)) ClearSpeechHighlight();
        if (PacesUpdates)
        {
            _targetPrepared = prepared;
            Retarget(prepared.Source);
            return;
        }
        StopReveal();
        _target = prepared.Source;
        // An explicitly prepared complete block supersedes any older asynchronous
        // prefix, even when both sources belong to the same append-only stream.
        _preparations.AdoptPrepared(prepared.Source);
        if (!_preparations.IsSuspended) ApplyPrepared(prepared);
    }

    /// <summary>Updates on the owning UI thread without rebuilding unchanged text or code blocks.</summary>
    public void UpdateText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.StartsWith(_target, StringComparison.Ordinal)) ClearSpeechHighlight();
        if (PacesUpdates)
        {
            if (_targetPrepared?.Source != text) _targetPrepared = null;
            Retarget(text);
            return;
        }
        StopReveal();
        _target = text;
        if (!_preparations.Request(text)) return;
        PreparePending();
    }

    private void PreparePending()
    {
        if (_preparations.IsSuspended) return;
        if (_preparations.Source.Length <= 1024 && _preparations.TakeSynchronous() is { } synchronous)
        {
            ApplyPrepared(synchronous.Source == _targetPrepared?.Source ? _targetPrepared : PrepareSource(synchronous.Source));
            return;
        }
        if (_preparations.TryStart() is { } request) _ = PrepareSectionsAsync(request);
    }

    private async Task PrepareSectionsAsync(PreparationQueue.RequestState request)
    {
        var prepared = await Task.Run(() => PrepareSource(request.Source)).ConfigureAwait(false);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            // Continuous token arrivals must not starve completed paragraphs.
            // Publish this finished prefix, then prepare one coalesced successor.
            // A synchronous reveal step may already show more of the same text.
            var superseded = _publishedSource.Length > request.Source.Length && _publishedSource.StartsWith(request.Source, StringComparison.Ordinal);
            if (_preparations.CanPublish(request) && !superseded) ApplyPrepared(prepared);
            _preparations.Complete(request);
            PreparePending();
        });
    }

    private void ApplyPrepared(PreparedSource prepared)
    {
        if (_publishedSource == prepared.Source) return;
        _speechFallback = null;
        try { ApplySections(prepared.Sections, RevealFadeFor(prepared.Source)); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Children.Clear(); _sections.Clear();
            _speechFallback = new TextBlock { Text = prepared.Source, TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true, FontSize = BodyFontSize, Foreground = TextBrush };
            Children.Add(_speechFallback);
            RenderRevision++;
        }
        _publishedSource = prepared.Source;
        NotePublished(prepared.Source);
        _speechSections = prepared.SpeechSections;
        ApplySpeechHighlight();
    }

    /// <summary>UI-owned queue: one active parser and at most one latest successor.</summary>
    internal sealed class PreparationQueue
    {
        internal sealed record RequestState(string Source, long Epoch);
        private long _epoch;
        private bool _pending;
        private RequestState? _active;
        internal string Source { get; private set; } = string.Empty;
        internal bool IsSuspended { get; private set; }
        internal bool HasWork => !IsSuspended && (_pending || _active?.Epoch == _epoch);

        internal bool Request(string source)
        {
            if (Source == source) return false;
            if (!source.StartsWith(Source, StringComparison.Ordinal)) _epoch++;
            Source = source;
            _pending = true;
            return true;
        }

        internal void AdoptPrepared(string source)
        {
            _epoch++;
            Source = source;
            _pending = IsSuspended;
        }

        internal RequestState? TryStart()
        {
            if (IsSuspended || !_pending || _active is not null) return null;
            _pending = false;
            return _active = new(Source, _epoch);
        }

        internal RequestState? TakeSynchronous()
        {
            if (IsSuspended || !_pending) return null;
            _pending = false;
            return new(Source, _epoch);
        }

        internal bool CanPublish(RequestState request) => !IsSuspended && request.Epoch == _epoch
            && Source.StartsWith(request.Source, StringComparison.Ordinal);

        internal void Complete(RequestState request)
        {
            if (ReferenceEquals(_active, request)) _active = null;
        }

        internal void Suspend()
        {
            _pending |= _active?.Epoch == _epoch;
            _epoch++;
            IsSuspended = true;
        }

        internal void Resume() => IsSuspended = false;
    }

    private void ApplySections(IReadOnlyList<SectionSpec> specifications, INativeRevealFade? fade = null)
    {
        RenderRevision++;
        var next = new SectionView?[specifications.Count];
        var used = new HashSet<SectionView>();

        // Reserve exact matches first, including blocks moved by an inserted or removed paragraph.
        var exact = new Dictionary<SectionSpec, Queue<SectionView>>();
        foreach (var section in _sections)
        {
            if (!exact.TryGetValue(section.Specification, out var matches))
            {
                matches = new Queue<SectionView>();
                exact.Add(section.Specification, matches);
            }
            matches.Enqueue(section);
        }
        for (var index = 0; index < specifications.Count; index++)
        {
            if (!exact.TryGetValue(specifications[index], out var matches) || matches.Count == 0) continue;
            next[index] = matches.Dequeue();
            used.Add(next[index]!);
        }

        for (var index = 0; index < specifications.Count; index++)
        {
            if (next[index] is not null) continue;
            var specification = specifications[index];
            SectionView? reusable = null;
            if (index < _sections.Count && !used.Contains(_sections[index]) && _sections[index].Specification.Kind == specification.Kind)
                reusable = _sections[index];
            reusable ??= _sections.FirstOrDefault(section => !used.Contains(section) && section.Specification.Kind == specification.Kind);
            var section = reusable ?? CreateSection(specification.Kind, TextBrush);
            UpdateSection(section, specification, fade, created: reusable is null);
            next[index] = section;
            used.Add(section);
        }

        for (var index = 0; index < next.Length; index++)
        {
            var element = next[index]!.Element;
            if (index < Children.Count && ReferenceEquals(Children[index], element)) continue;
            var oldIndex = Children.IndexOf(element);
            if (oldIndex >= 0) Children.RemoveAt(oldIndex);
            Children.Insert(index, element);
        }
        while (Children.Count > next.Length) Children.RemoveAt(Children.Count - 1);
        _sections.Clear();
        _sections.AddRange(next.Select(section => section!));
    }

    /// <summary>
    /// Reasoning text ("Denkprozess anzeigen"): the same streaming and fade, visibly greyer than the answer, so it reads
    /// as the model's thinking. The whole block is dimmed, so formulas, tables and the fade share the same grey.
    /// </summary>
    internal bool Muted
    {
        get => _muted;
        set
        {
            if (_muted == value) return;
            _muted = value;
            Opacity = value ? MutedOpacity : 1;
        }
    }

    internal const double MutedOpacity = 0.55;

    private bool _muted;

    private static SolidColorBrush TextBrush => NativeThemeBrushes.Text;

    private static SectionView CreateSection(SectionKind kind, SolidColorBrush foreground)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontFamily = new FontFamily(kind == SectionKind.Code ? "Cascadia Mono" : "Segoe UI Variable Text"),
            FontWeight = Microsoft.UI.Text.FontWeights.Normal,
            FontSize = kind == SectionKind.Code ? 15 : BodyFontSize,
            LineHeight = 26,
            Foreground = foreground,
        };
        if (kind is SectionKind.Paragraph or SectionKind.Math or SectionKind.Table) return new SectionView(text, text);

        var language = new TextBlock { FontSize = 12, Foreground = NativeThemeBrushes.MutedText, VerticalAlignment = VerticalAlignment.Center };
        var copy = new Button
        {
            Content = NativeText.Get("Code kopieren"),
            HorizontalAlignment = HorizontalAlignment.Right,
            FontSize = 12,
            Padding = new Thickness(8, 4, 8, 4),
        };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(language);
        Grid.SetColumn(copy, 1);
        header.Children.Add(copy);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(header);
        var codeHost = new ContentControl { Content = text, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        panel.Children.Add(codeHost);
        var border = new Border { Child = panel, Background = NativeThemeBrushes.Resource("MissumLayerBrush", 32), CornerRadius = new CornerRadius(10), Padding = new Thickness(14) };
        var section = new SectionView(border, text) { Language = language, CodeHost = codeHost };
        copy.Click += async (_, _) =>
        {
            var copied = await NativeClipboard.WriteTextAsync(section.Specification.Text);
            ToolTipService.SetToolTip(copy, copied ? "Code kopiert"
                : NativeClipboard.UnavailableMessage);
        };
        return section;
    }

    private bool? DarkHint => IsLoaded ? ActualTheme != ElementTheme.Light : null;

    private void UpdateSection(SectionView section, SectionSpec specification, INativeRevealFade? fade, bool created)
    {
        if (section.Specification == specification) return;
        section.Specification = specification;
        if (specification.Kind == SectionKind.Math)
        {
            section.Element = new ScrollViewer { Content = new NativeFormulaView(specification.Text, true, BodyFontSize, darkHint: DarkHint),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, Margin = new Thickness(0, 6, 0, 6) };
            fade?.Element(section.Element);
            return;
        }
        if (specification.Kind == SectionKind.Table)
        {
            var newTable = section.Table is null;
            section.Table ??= new NativeTableView();
            // A new table fades in as a whole, frame included; later rows and cells fade on their own.
            section.Table.Update(specification.Text, specification.MathTokenPrefix, newTable ? null : fade);
            section.Element = section.Table;
            if (newTable) fade?.Element(section.Table);
            return;
        }
        if (specification.Kind == SectionKind.Code)
        {
            // A new code card fades in as a whole; later lines fade in their own syntax colors.
            if (created) fade?.Element(section.Element);
            section.Language!.Text = specification.Language;
            if (NativeCodeHighlighter.NormalizeLanguage(specification.Language) == "diff")
            {
                if (section.Diff is null) section.Diff = new NativeDiffView(specification.Text);
                else section.Diff.UpdateDiff(specification.Text);
                if (!ReferenceEquals(section.CodeHost!.Content, section.Diff)) section.CodeHost.Content = section.Diff;
            }
            else
            {
                section.CodeHighlighter ??= new NativeCodeHighlighter(section.Text);
                var before = section.CodeHighlighter.Source;
                section.CodeHighlighter.UpdateText(specification.Text, specification.Language);
                if (!ReferenceEquals(section.CodeHost!.Content, section.Text)) section.CodeHost.Content = section.Text;
                FadeNewCode(section, before, created ? null : fade);
            }
            return;
        }

        // What this paragraph showed before (the text element may change when a formula arrives).
        var previousVisible = ReferenceEquals(section.Element, section.Text) ? TextBlockVisibleText(section)
            : section.MathText is not null && ReferenceEquals(section.Element, section.MathText) ? section.MathText.VisibleText : string.Empty;
        if (!string.IsNullOrEmpty(specification.MathTokenPrefix))
        {
            var fresh = section.MathText is null;
            section.MathText ??= new NativeMathParagraph();
            section.MathText.Foreground = TextBrush;
            section.MathText.FontSize = SectionFontSize(specification.HeadingLevel);
            section.MathText.FontWeight = specification.HeadingLevel > 0
                ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            section.MathText.UpdateTokenizedText(specification.Text, specification.MathTokenPrefix, fade,
                fresh ? previousVisible : null);
            section.Element = section.MathText;
            return;
        }
        section.MathText = null;
        var ownText = TextBlockVisibleText(section);
        section.Element = section.Text;
        section.Text.FontSize = SectionFontSize(specification.HeadingLevel);
        section.Text.LineHeight = section.Text.FontSize * 26 / BodyFontSize;
        section.Text.FontWeight = specification.HeadingLevel > 0
            ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        var pieces = ParseInlines(specification.Text);
        for (var index = 0; index < pieces.Count; index++)
        {
            var piece = pieces[index];
            if (index < section.Inlines.Count && section.Inlines[index].Kind == piece.Kind)
            {
                var existing = section.Inlines[index];
                if (!string.Equals(existing.Run.Text, piece.Text, StringComparison.Ordinal)) existing.Run.Text = piece.Text;
                if (existing.Element is Hyperlink hyperlink && hyperlink.NavigateUri != piece.Uri) hyperlink.NavigateUri = piece.Uri;
                continue;
            }
            var run = new Run { Text = piece.Text, FontFamily = new FontFamily(piece.Kind == InlineKind.Code ? "Cascadia Mono" : "Segoe UI Variable Text") };
            Inline element = piece.Kind switch
            {
                InlineKind.Bold => new Bold { Inlines = { run } },
                InlineKind.Link => new Hyperlink { NavigateUri = piece.Uri, Foreground = NativeThemeBrushes.ReadableAccent, Inlines = { run } },
                _ => run,
            };
            var replacement = new InlineView(piece.Kind, element, run);
            if (index < section.Inlines.Count)
            {
                section.Text.Inlines.RemoveAt(index);
                section.Text.Inlines.Insert(index, element);
                section.Inlines[index] = replacement;
            }
            else
            {
                section.Text.Inlines.Add(element);
                section.Inlines.Add(replacement);
            }
        }
        while (section.Inlines.Count > pieces.Count)
        {
            var index = section.Inlines.Count - 1;
            section.Inlines.RemoveAt(index);
            section.Text.Inlines.RemoveAt(index);
        }
        FadeNewText(section, pieces, ownText, previousVisible, fade);
    }

    /// <summary>Newly streamed code fades in run by run, each in its own syntax color.</summary>
    private static void FadeNewCode(SectionView section, string before, INativeRevealFade? fade)
    {
        var highlighter = section.CodeHighlighter!;
        var after = highlighter.Source;
        if (!after.StartsWith(before, StringComparison.Ordinal)) { NativeTextFade.Cancel(section.Text.TextHighlighters); return; }
        if (fade is null || after.Length == before.Length) return;
        foreach (var (start, length, color) in highlighter.Segments)
        {
            var from = Math.Max(start, before.Length);
            var to = start + length;
            if (to > from) fade.Text(section.Text.TextHighlighters, from, to - from, color);
        }
    }

    private static string TextBlockVisibleText(SectionView section) =>
        string.Concat(section.Inlines.Select(static inline => inline.Run.Text));

    /// <summary>Hands the newly visible characters of a paragraph to the reveal fade, split by text color.</summary>
    private static void FadeNewText(SectionView section, List<InlineSpec> pieces, string ownText, string previousVisible, INativeRevealFade? fade)
    {
        var visible = TextBlockVisibleText(section);
        // Earlier fade ranges index this element's old text: a rewrite cancels them.
        if (CommonPrefix(ownText, visible) < ownText.Length) NativeTextFade.Cancel(section.Text.TextHighlighters);
        if (fade is null) return;
        var common = CommonPrefix(previousVisible, visible);
        if (common < previousVisible.Length) return;
        var textColor = (section.Text.Foreground as SolidColorBrush ?? NativeThemeBrushes.Text).Color;
        var offset = 0;
        for (var index = 0; index < pieces.Count; index++)
        {
            var piece = pieces[index];
            var start = Math.Max(common, offset);
            var end = offset + piece.Text.Length;
            var link = index < section.Inlines.Count ? section.Inlines[index].Element as Hyperlink : null;
            if (end > start) fade.Text(section.Text.TextHighlighters, start, end - start,
                piece.Kind == InlineKind.Link ? NativeThemeBrushes.ReadableAccent.Color : textColor, link);
            offset = end;
        }
    }

    internal static int CommonPrefix(string first, string second)
    {
        var limit = Math.Min(first.Length, second.Length);
        var index = 0;
        while (index < limit && first[index] == second[index]) index++;
        return index;
    }

    internal static List<SectionSpec> ParseSections(string text) => ParseSections(text, []);

    private static List<SectionSpec> ParseSections(string text, List<SpeechSection?> speechSections)
    {
        var result = new List<SectionSpec>();
        var pending = new StringBuilder();
        var tokenPrefix = MathTokenPrefix(text);
        var sourceOffset = 0;
        var offsets = new SpeechOffsets(0);
        foreach (var segment in NativeMathSyntax.SplitForRendering(text))
        {
            if (segment.IsMath && segment.Display)
            {
                result.AddRange(ParseTextSections(pending.ToString(), tokenPrefix, offsets, speechSections));
                pending.Clear();
                result.Add(new SectionSpec(SectionKind.Math, segment.Text, 0, "latex"));
                speechSections.Add(new(new(sourceOffset), 0, segment.Text.Length));
                offsets = new SpeechOffsets(sourceOffset + segment.Text.Length);
            }
            else if (segment.IsMath)
            {
                var token = EncodeMathToken(segment, tokenPrefix);
                offsets.Replace(pending.Length, token.Length, sourceOffset, segment.Text.Length);
                pending.Append(token);
            }
            else pending.Append(segment.Text);
            sourceOffset += segment.Text.Length;
        }
        result.AddRange(ParseTextSections(pending.ToString(), tokenPrefix, offsets, speechSections));
        return result;
    }

    private static List<SectionSpec> ParseTextSections(string text, string tokenPrefix, SpeechOffsets offsets,
        List<SpeechSection?> speechSections)
    {
        var result = new List<SectionSpec>();
        var code = new StringBuilder();
        var insideCode = false;
        var fenceCharacter = '`';
        var fenceLength = 3;
        var fenceStart = 0;
        var language = string.Empty;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var starts = new int[lines.Length];
        for (var index = 1; index < starts.Length; index++)
        {
            var end = starts[index - 1] + lines[index - 1].Length;
            starts[index] = end + (text.AsSpan(end).StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1);
        }
        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            var fence = Regex.Match(line, @"^ {0,3}(?<fence>`{3,}|~{3,})(?<info>.*)$", RegexOptions.CultureInvariant);
            var validOpening = fence.Success && (fence.Groups["fence"].Value[0] != '`' || !fence.Groups["info"].Value.Contains('`'));
            if (fence.Success && (!insideCode && validOpening || insideCode && fence.Groups["fence"].Value[0] == fenceCharacter && fence.Groups["fence"].Length >= fenceLength && string.IsNullOrWhiteSpace(fence.Groups["info"].Value)))
            {
                if (insideCode)
                {
                    result.Add(new SectionSpec(SectionKind.Code, code.ToString().TrimEnd('\n'), 0, language)); code.Clear();
                    speechSections.Add(new(offsets, fenceStart, starts[lineIndex] + line.Length - fenceStart));
                }
                else
                {
                    language = fence.Groups["info"].Value.Trim();
                    fenceCharacter = fence.Groups["fence"].Value[0]; fenceLength = fence.Groups["fence"].Length;
                    fenceStart = starts[lineIndex];
                }
                insideCode = !insideCode;
                continue;
            }
            if (insideCode)
            {
                code.Append(line).Append('\n');
                continue;
            }
            // Publication delimiters are transport metadata, including in a
            // delegated Science answer. Literal examples inside code stay visible.
            if (line.Trim() is "<!-- MISSUM_PUBLICATION_BEGIN -->" or "<!-- MISSUM_PUBLICATION_END -->") continue;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (TryParseTable(lines, lineIndex, out var table, out var nextLine))
            {
                result.Add(new SectionSpec(SectionKind.Table, table.Markdown, 0, string.Empty,
                    table.Markdown.Contains(tokenPrefix, StringComparison.Ordinal) ? tokenPrefix : string.Empty));
                var rows = table.ContentLines.Select(index => (lines[index],
                    new SpeechSection(offsets, starts[index], lines[index].Length))).ToArray();
                speechSections.Add(new(offsets, starts[lineIndex], starts[nextLine - 1] + lines[nextLine - 1].Length - starts[lineIndex], Rows: rows));
                lineIndex = nextLine - 1;
                continue;
            }
            var isHeading = TryParseHeading(line, out var headingLevel, out var headingText, out var headingStart);
            var bullet = isHeading ? Match.Empty : BulletPattern().Match(line);
            var source = isHeading ? headingText : bullet.Success ? "•  " + line[bullet.Length..] : line;
            // Only the global parser may recognize formulas. Re-parsing the raw line here
            // would turn examples inside multiline code or unfinished display math into TeX.
            result.Add(new SectionSpec(SectionKind.Paragraph, source, headingLevel, string.Empty,
                source.Contains(tokenPrefix, StringComparison.Ordinal) ? tokenPrefix : string.Empty));
            var prefix = bullet.Success ? 3 : 0;
            speechSections.Add(new(offsets, starts[lineIndex] + (isHeading ? headingStart : bullet.Length), source.Length - prefix, prefix));
        }
        // An opening fence is sufficient: live code must be visible before the closing fence arrives.
        if (insideCode)
        {
            result.Add(new SectionSpec(SectionKind.Code, code.ToString().TrimEnd('\n'), 0, language));
            speechSections.Add(new(offsets, fenceStart, text.Length - fenceStart));
        }
        return result;
    }

    /// <summary>Only a matching Markdown header and delimiter promote pipe text to a table.</summary>
    internal static bool TryParseTable(IReadOnlyList<string> lines, int start, out TableSpec table, out int nextLine)
    {
        table = default;
        nextLine = start;
        var headers = SplitTableCells(lines[start]);
        if (headers.Count == 0 || headers.All(string.IsNullOrWhiteSpace)
            || headers.Count == 1 && !(lines[start].Trim().StartsWith('|') && lines[start].Trim().EndsWith('|'))) return false;
        var separator = start + 1;
        while (separator < lines.Count && string.IsNullOrWhiteSpace(lines[separator])) separator++;
        if (separator >= lines.Count) return false;
        var delimiter = SplitTableCells(lines[separator]);
        if (delimiter.Count != headers.Count || delimiter.Any(cell => !TableDelimiterPattern().IsMatch(cell))) return false;
        var alignments = delimiter.Select(cell => cell.StartsWith(':') && cell.EndsWith(':') ? TextAlignment.Center
            : cell.EndsWith(':') ? TextAlignment.Right : TextAlignment.Left).ToArray();
        var rows = new List<IReadOnlyList<string>>();
        var contentLines = new List<int> { start };
        var markdown = new StringBuilder(lines[start]).Append('\n').Append(lines[separator]);
        nextLine = separator + 1;
        while (nextLine < lines.Count)
        {
            var rowLine = nextLine;
            while (rowLine < lines.Count && string.IsNullOrWhiteSpace(lines[rowLine])) rowLine++;
            if (rowLine >= lines.Count) break;
            var cells = SplitTableCells(lines[rowLine]);
            // The final, unfinished row is visible while it streams. Other malformed
            // rows remain prose, instead of silently discarding or merging columns.
            if (cells.Count == 0 || cells.Count > headers.Count
                || cells.Count != headers.Count && (rowLine != lines.Count - 1 || !lines[rowLine].TrimStart().StartsWith('|'))) break;
            if (cells.Count < headers.Count)
                cells.AddRange(Enumerable.Repeat(string.Empty, headers.Count - cells.Count));
            rows.Add(cells);
            contentLines.Add(rowLine);
            markdown.Append('\n').Append(lines[rowLine]);
            nextLine = rowLine + 1;
        }
        table = new TableSpec(headers, alignments, rows, markdown.ToString(), contentLines);
        return true;
    }

    internal static List<string> SplitTableCells(string line, List<TableCellSource>? sources = null)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        var codeFence = 0;
        var separators = 0;
        var cellStart = 0;
        List<int>? escapes = null;

        void FinishCell()
        {
            var text = cell.ToString();
            cells.Add(text.Trim());
            if (sources is not null)
                sources.Add(new(cellStart + text.Length - text.AsSpan().TrimStart().Length, escapes));
            cell.Clear();
            escapes = null;
        }

        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '`')
            {
                var ticks = 1;
                while (index + ticks < line.Length && line[index + ticks] == '`') ticks++;
                if (codeFence == 0) codeFence = ticks;
                else if (codeFence == ticks) codeFence = 0;
                cell.Append('`', ticks);
                index += ticks - 1;
                continue;
            }
            if (character != '|' || codeFence != 0) { cell.Append(character); continue; }
            var backslashes = 0;
            for (var before = index - 1; before >= 0 && line[before] == '\\'; before--) backslashes++;
            if (backslashes % 2 != 0)
            {
                cell.Length--;
                cell.Append('|');
                if (sources is not null) (escapes ??= []).Add(index - 1);
                continue;
            }
            FinishCell();
            cellStart = index + 1;
            separators++;
        }
        if (separators == 0) return [];
        FinishCell();
        if (cells.Count > 0 && cells[0].Length == 0)
        {
            cells.RemoveAt(0);
            sources?.RemoveAt(0);
        }
        if (cells.Count > 0 && cells[^1].Length == 0)
        {
            cells.RemoveAt(cells.Count - 1);
            sources?.RemoveAt(cells.Count);
        }
        return cells;
    }

    internal static (string Text, string Prefix) TokenizeMath(string text)
    {
        var prefix = MathTokenPrefix(text);
        var source = new StringBuilder();
        foreach (var segment in NativeMathSyntax.SplitForRendering(text))
            source.Append(segment.IsMath ? EncodeMathToken(segment, prefix) : segment.Text);
        return (source.ToString(), prefix);
    }

    private static string MathTokenPrefix(string text)
    {
        var prefix = "\uE000MISSUM_MATH_";
        while (text.Contains(prefix, StringComparison.Ordinal)) prefix = "\uE000" + prefix;
        return prefix;
    }

    private static string EncodeMathToken(MathSegment segment, string prefix) => segment.RenderLatex is { } renderLatex
        ? prefix + "L" + Convert.ToBase64String(Encoding.UTF8.GetBytes(segment.Text)) + ":"
            + Convert.ToBase64String(Encoding.UTF8.GetBytes(renderLatex)) + "\uE001"
        : prefix + (segment.Display ? "D" : "I") + Convert.ToBase64String(Encoding.UTF8.GetBytes(segment.Text)) + "\uE001";

    internal static IReadOnlyList<MathInlineSpec> ParseMathInlines(string source, string tokenPrefix)
    {
        var result = new List<MathInlineSpec>();
        // Markdown sees safe placeholders first, so emphasis and links may surround a
        // formula without losing their opening/closing markup at the formula boundary.
        foreach (var piece in ParseInlines(source))
        {
            var offset = 0;
            while (offset < piece.Text.Length)
            {
                var start = piece.Text.IndexOf(tokenPrefix, offset, StringComparison.Ordinal);
                var end = start < 0 ? -1 : piece.Text.IndexOf('\uE001', start + tokenPrefix.Length);
                if (end < 0)
                {
                    result.Add(new(piece.Text[offset..], false, false, piece.Kind, piece.Uri,
                        MarkupStart: piece.Start + offset, MarkupLength: piece.Text.Length - offset));
                    break;
                }
                if (start > offset) result.Add(new(piece.Text[offset..start], false, false, piece.Kind, piece.Uri,
                    MarkupStart: piece.Start + offset, MarkupLength: start - offset));
                var markupStart = piece.Start + start;
                var markupLength = end - start + 1;
                var payload = piece.Text[(start + tokenPrefix.Length)..end];
                if (payload.Length < 2 || payload[0] is not ('I' or 'D' or 'L'))
                {
                    result.Add(new(piece.Text[start..(end + 1)], false, false, piece.Kind, piece.Uri,
                        MarkupStart: markupStart, MarkupLength: markupLength));
                    offset = end + 1;
                    continue;
                }
                try
                {
                    if (payload[0] == 'L')
                    {
                        var separator = payload.IndexOf(':');
                        if (separator < 2 || separator == payload.Length - 1) throw new FormatException("Incomplete legacy math token.");
                        var original = Encoding.UTF8.GetString(Convert.FromBase64String(payload[1..separator]));
                        var renderLatex = Encoding.UTF8.GetString(Convert.FromBase64String(payload[(separator + 1)..]));
                        result.Add(new(original, true, false, piece.Kind, piece.Uri, renderLatex, markupStart, markupLength));
                    }
                    else
                    {
                        var latex = Encoding.UTF8.GetString(Convert.FromBase64String(payload[1..]));
                        result.Add(new(latex, true, payload[0] == 'D', piece.Kind, piece.Uri,
                            MarkupStart: markupStart, MarkupLength: markupLength));
                    }
                }
                catch (FormatException)
                {
                    result.Add(new(piece.Text[start..(end + 1)], false, false, piece.Kind, piece.Uri,
                        MarkupStart: markupStart, MarkupLength: markupLength));
                }
                offset = end + 1;
            }
        }
        return result;
    }

    private static List<InlineSpec> ParseInlines(string source)
    {
        var result = new List<InlineSpec>();
        var offset = 0;
        foreach (Match match in InlinePattern().Matches(source))
        {
            if (match.Index > offset) result.Add(new InlineSpec(InlineKind.Plain, source[offset..match.Index], offset));
            var bold = match.Groups["bold"];
            var code = match.Groups["code"];
            var label = match.Groups["label"];
            if (bold.Success) result.Add(new InlineSpec(InlineKind.Bold, bold.Value, bold.Index));
            else if (code.Success) result.Add(new InlineSpec(InlineKind.Code, code.Value, code.Index));
            else if (match.Groups["uri"].Value == PendingLinkAddress) result.Add(new InlineSpec(InlineKind.Link, label.Value, label.Index));
            else if (Uri.TryCreate(match.Groups["uri"].Value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                result.Add(new InlineSpec(InlineKind.Link, label.Value, label.Index, uri));
            else result.Add(new InlineSpec(InlineKind.Plain, match.Value, match.Index));
            offset = match.Index + match.Length;
        }
        if (offset < source.Length) result.Add(new InlineSpec(InlineKind.Plain, source[offset..], offset));
        return result;
    }

    internal static double SectionFontSize(int headingLevel) => headingLevel switch
    {
        1 => BodyFontSize + 8, 2 => BodyFontSize + 6, 3 => BodyFontSize + 4,
        4 => BodyFontSize + 2, 5 => BodyFontSize + 1, _ => BodyFontSize,
    };

    internal static bool TryParseHeading(string line, out int level, out string content) =>
        TryParseHeading(line, out level, out content, out _);

    private static bool TryParseHeading(string line, out int level, out string content, out int start)
    {
        var match = HeadingPattern().Match(line);
        var group = match.Groups["content"];
        level = match.Success ? match.Groups["marker"].Length : 0;
        content = match.Success ? HeadingClosingPattern().Replace(group.Value, "").TrimEnd(' ', '\t') : line;
        start = group.Index;
        return match.Success;
    }

    // Model reasoning often indents its scientific draft by four spaces.
    // Fenced/inline code is already protected; indentation alone does not turn
    // text into a code block in this renderer. Recognize headings there too.
    // Horizontal whitespace keeps each streamed line an independent boundary.
    [GeneratedRegex(@"^[ \t]*(?<marker>#{1,6})(?:[ \t]+(?<content>.*)|)$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@"(?:^#+[ \t]*$|[ \t]+#+[ \t]*$)", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingClosingPattern();

    [GeneratedRegex(@"^\s*[-*]\s+", RegexOptions.CultureInvariant)]
    private static partial Regex BulletPattern();

    [GeneratedRegex(@"^:?-{3,}:?$", RegexOptions.CultureInvariant)]
    private static partial Regex TableDelimiterPattern();

    // A streamed link whose address is still being written renders as a link without a target (PendingLinkAddress).
    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|\[(?<label>[^\]]+)\]\((?<uri>https?://[^)]+|missum:pending-link)\)", RegexOptions.CultureInvariant)]
    private static partial Regex InlinePattern();

    /// <summary>The provisional address of a link whose label is shown while its real address still streams.</summary>
    internal const string PendingLinkAddress = "missum:pending-link";

    internal enum SectionKind { Paragraph, Code, Math, Table }
    internal enum InlineKind { Plain, Bold, Code, Link }
    internal readonly record struct MathInlineSpec(string Text, bool IsMath, bool Display, InlineKind Kind, Uri? Uri,
        string? RenderLatex = null, int MarkupStart = 0, int MarkupLength = 0);
    internal readonly record struct SectionSpec(SectionKind Kind, string Text, int HeadingLevel, string Language, string MathTokenPrefix = "");
    internal readonly record struct TableSpec(IReadOnlyList<string> Headers, IReadOnlyList<TextAlignment> Alignments,
        IReadOnlyList<IReadOnlyList<string>> Rows, string Markdown, IReadOnlyList<int> ContentLines);
    private readonly record struct InlineSpec(InlineKind Kind, string Text, int Start, Uri? Uri = null);
    private sealed record InlineView(InlineKind Kind, Inline Element, Run Run);

    private sealed class SectionView(FrameworkElement element, TextBlock text)
    {
        public SectionSpec Specification { get; set; }
        public FrameworkElement Element { get; set; } = element;
        public NativeMathParagraph? MathText { get; set; }
        public NativeTableView? Table { get; set; }
        public TextBlock Text { get; } = text;
        public TextBlock? Language { get; init; }
        public ContentControl? CodeHost { get; init; }
        public NativeDiffView? Diff { get; set; }
        public NativeCodeHighlighter? CodeHighlighter { get; set; }
        public List<InlineView> Inlines { get; } = [];
    }

    /// <summary>Wrapped cells retain their native text and formula controls as rows grow.</summary>
    private sealed class NativeTableView : UserControl
    {
        private readonly Grid _grid = new();
        private readonly List<(Border Border, NativeMathParagraph Text)> _cells = [];
        private int _columns;
        public Grid Grid => _grid;

        internal IEnumerable<NativeMathParagraph> CellsInRow(int row) =>
            _cells.Skip(row * _columns).Take(_columns).Select(cell => cell.Text);

        public NativeTableView()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Content = new Border { BorderBrush = NativeThemeBrushes.Resource("MissumStrokeBrush", 62), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Child = _grid };
        }

        public void Update(string markdown, string tokenPrefix, INativeRevealFade? fade = null)
        {
            if (string.IsNullOrEmpty(tokenPrefix)) tokenPrefix = MathTokenPrefix(markdown);
            var lines = markdown.Split('\n');
            if (!TryParseTable(lines, 0, out var specification, out _)) return;
            if (_columns != specification.Headers.Count)
            {
                _columns = specification.Headers.Count;
                _grid.ColumnDefinitions.Clear();
                _grid.Children.Clear();
                _cells.Clear();
                for (var column = 0; column < _columns; column++)
                    _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            var rowCount = specification.Rows.Count + 1;
            while (_grid.RowDefinitions.Count < rowCount) _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            while (_grid.RowDefinitions.Count > rowCount) _grid.RowDefinitions.RemoveAt(_grid.RowDefinitions.Count - 1);
            var cellCount = rowCount * _columns;
            for (var index = 0; index < cellCount; index++)
            {
                var row = index / _columns;
                var column = index % _columns;
                var createdCell = index >= _cells.Count;
                if (createdCell)
                {
                    var text = new NativeMathParagraph { FontSize = BodyFontSize, HorizontalAlignment = HorizontalAlignment.Stretch };
                    var border = new Border { Child = text, Padding = new Thickness(11, 8, 11, 8), BorderBrush = NativeThemeBrushes.Resource("MissumStrokeBrush", 55),
                        BorderThickness = new Thickness(0, 0, 0, 1), Background = NativeThemeBrushes.Resource(row == 0 ? "MissumHoverBrush" : row % 2 == 0 ? "MissumWindowBrush" : "MissumLayerBrush", 35) };
                    _cells.Add((border, text));
                    _grid.Children.Add(border);
                    Grid.SetRow(border, row);
                    Grid.SetColumn(border, column);
                    // A new cell fades in as a whole; text that streams into an existing cell fades word by word.
                    fade?.Element(border);
                }
                var cell = _cells[index];
                cell.Text.FontWeight = row == 0 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
                cell.Text.Foreground = NativeThemeBrushes.Text;
                cell.Text.TextAlignment = specification.Alignments[column];
                cell.Text.UpdateTokenizedText(row == 0 ? specification.Headers[column] : specification.Rows[row - 1][column], tokenPrefix,
                    createdCell ? null : fade);
            }
            while (_cells.Count > cellCount)
            {
                _grid.Children.Remove(_cells[^1].Border);
                _cells.RemoveAt(_cells.Count - 1);
            }
        }
    }
}
