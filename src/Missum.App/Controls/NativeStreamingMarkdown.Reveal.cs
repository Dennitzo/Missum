using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using Windows.UI;

namespace Missum.App.Controls;

/// <summary>
/// Live reveal: the received text (<see cref="Source"/>) streams in at the model's pace; the display follows at
/// one steady reading pace about a second behind, shared by all blocks of the message (<see cref="NativeRevealChannel"/>)
/// and only up to safe cuts (<see cref="NativeRevealPlan"/>). Formulas in that backlog are typeset before the
/// reveal reaches them, each step is published in the frame it is taken in, and newly shown text fades in.
/// </summary>
public sealed partial class NativeStreamingMarkdown
{
    /// <summary>The longest a revealed formula waits for its typeset image before it is shown anyway.</summary>
    internal const double FormulaWaitMs = 450;
    /// <summary>A block holds at most 16,384 characters: every step fades, also a whole block that joins at once.</summary>
    private const int MaximumFadedGrowth = 16_384;
    /// <summary>The longest a tool row or card waits for the text before it, then it fades in anyway.</summary>
    internal const double ElementWaitMs = 4000;
    /// <summary>After this absence (another tab, scrolled away) a block shows its current text instead of replaying it.</summary>
    private const double ResumeJoinMs = 1000;
    private readonly string? _revealKey;
    private long? _revealOrder;
    private NativeRevealPacer? _pacer;
    private RevealDriver? _driver;
    private bool _live;
    private PreparedSource? _targetPrepared;
    private double _unloadedAt = double.NaN;
    private NativeTextFade.Phrase? _phrase;
    private (string? Source, int Length) _requestedCloser;
    private int _publishedCloserLength;
    private readonly HashSet<(int Start, string Text)> _preparedFormulas = [];
    private readonly Dictionary<int, double> _formulaWaits = [];
    /// <summary>
    /// A reveal step re-parses its block. On a busy UI thread publishing every display frame squeezed the 800 ms fade
    /// into two or three jumps; a block therefore publishes at most every <see cref="MinimumPublishMs"/> and the
    /// pacer's progress accumulates in between.
    /// </summary>
    internal const double MinimumPublishMs = 33;
    private double _lastShownAt = double.NegativeInfinity;
    private bool _publishPending;

    /// <summary>Pauses every live reveal, e.g. while the reader selects text (a changing run breaks a selection).</summary>
    internal static Func<bool>? RevealPaused { get; set; }

    /// <summary>The model still writes this block: growth is paced and faded in. False drains the rest quickly.</summary>
    internal bool IsLive
    {
        get => _live;
        set
        {
            if (_live == value) return;
            _live = value;
            if (_pacer is not { } pacer) return;
            var now = NativeTextFade.Now;
            _driver?.Channel.Arrived(now, pacer.SetText(_target, value, now));
            _driver?.Wake();
        }
    }

    /// <summary>Received text that is not shown yet.</summary>
    internal bool IsRevealing => _pacer is { } pacer && pacer.Revealed < _target.Length;

    /// <summary>Characters of <see cref="Source"/> that the reveal has released for display.</summary>
    internal int RevealedLength => _pacer?.Revealed ?? _target.Length;

    /// <summary>The reading weight the reveal has passed (diagnostics).</summary>
    internal double RevealPosition => _pacer?.Position ?? double.NaN;

    /// <summary>The pace this block shares with the other blocks of its message (diagnostics).</summary>
    internal NativeRevealChannel? RevealChannel => _driver?.Channel;

    private bool PacesUpdates => _live || IsRevealing;

    private static bool _typesetterWarm;

    private void StartReveal(string text, PreparedSource? prepared, bool showInitial)
    {
        // The first formula of a process loads the math fonts: start that with the first live answer,
        // long before its first formula reaches the reveal.
        if (!_typesetterWarm)
        {
            _typesetterWarm = true;
            _ = NativeMathRenderer.PrepareAsync("x^2", display: false, BodyFontSize, dark: true);
        }
        var now = NativeTextFade.Now;
        _target = text;
        _targetPrepared = prepared?.Source == text ? prepared : null;
        // A rebuilt block continues where the reader was: shown text appears without animation.
        var recordedAt = double.NegativeInfinity;
        var shown = _revealKey is null ? -1 : NativeRevealRegistry.ShownPrefix(_revealKey, text, out recordedAt);
        var pacer = _pacer = new NativeRevealPacer(text, Math.Max(0, shown), _live, now) { Limit = LimitByFormulas };
        _driver = RevealDriver.For(_revealKey);
        if (showInitial) pacer.ShowAll();
        // Back after a longer absence: what was written meanwhile appears at once.
        else if (shown >= 0 && now - recordedAt > ResumeJoinMs) pacer.Join(now);
        // A block that arrives already long while nothing of its message is being revealed was written before. Not for a
        // block the model is writing now: a new segment after a tool call or an answer the server held back and sent
        // in one burst would otherwise appear at once instead of being revealed.
        else if (!_live && shown < 0 && text.Length > NativeRevealPacer.JoinCharacters && _driver.Channel.Backlog(now) <= 0) pacer.Join(now);
        if (pacer.Revealed > 0) ShowRevealed();
        _driver.Attach(this, arrived: true);
        PrepareFormulas();
    }

    private void Retarget(string text)
    {
        var now = NativeTextFade.Now;
        _target = text;
        if (_pacer is null)
        {
            // A block that so far displayed everything continues from its shown text.
            var shown = _preparations.Source;
            _pacer = new NativeRevealPacer(shown, shown.Length, _live, now) { Limit = LimitByFormulas };
            if (IsLoaded || _driver is null && double.IsNaN(_unloadedAt))
            {
                _driver = RevealDriver.For(_revealKey);
                _driver.Attach(this, arrived: false);
            }
        }
        var arrived = _pacer.SetText(text, _live, now);
        if (_driver?.Channel.Contains(_pacer) == true) _driver.Channel.Arrived(now, arrived);
        PrepareFormulas();
        _driver?.Wake();
    }

    /// <summary>Publishes the revealed text in this frame.</summary>
    private void ShowRevealed()
    {
        if (_pacer is not { } pacer) return;
        _lastShownAt = NativeTextFade.Now;
        if (_revealKey is not null) NativeRevealRegistry.Record(_revealKey, pacer.Text, pacer.Revealed, _lastShownAt);
        var shown = pacer.RevealedText;
        _requestedCloser = (shown, pacer.CloserLength);
        if (shown == _targetPrepared?.Source)
        {
            if (_preparations.Source == shown && _publishedSource == shown) return;
            _preparations.AdoptPrepared(shown);
            if (!_preparations.IsSuspended) ApplyPrepared(_targetPrepared);
            return;
        }
        if (!_preparations.Request(shown)) return;
        // Synchronously: a reveal step must appear in the frame it was taken in, not after a queued parse.
        if (_preparations.IsSuspended || _preparations.TakeSynchronous() is not { } request) return;
        ApplyPrepared(request.Source == _targetPrepared?.Source ? _targetPrepared : PrepareSource(request.Source));
    }

    /// <summary>The finished block is shown completely: it leaves the message's reveal.</summary>
    private void FinishReveal()
    {
        _driver?.Detach(this);
        _driver = null;
        _pacer = null;
        _formulaWaits.Clear();
    }

    private void StopReveal()
    {
        FinishReveal();
        _targetPrepared = null;
    }

    private void SuspendReveal()
    {
        _driver?.Detach(this);
        _driver = null;
        _unloadedAt = NativeTextFade.Now;
    }

    private void ResumeReveal()
    {
        if (_pacer is not { } pacer) return;
        var now = NativeTextFade.Now;
        // After a longer absence (another tab, scrolled away) the reader expects the current text, not a replay.
        if (!double.IsNaN(_unloadedAt) && now - _unloadedAt > ResumeJoinMs)
        {
            pacer.Join(now);
            ShowRevealed();
        }
        _unloadedAt = double.NaN;
        // Resolve again: while this block was away its message may have started a new reveal.
        _driver = RevealDriver.For(_revealKey);
        _driver.Attach(this, arrived: false);
        PrepareFormulas();
    }

    /// <summary>Characters that chat blocks published with and without a fade, and why not (smokes and diagnostics).</summary>
    internal static long FadedCharacters { get; private set; }
    internal static long UnfadedCharacters { get; private set; }
    internal static List<string> UnfadedReasons { get; } = [];

    internal static void ResetFadeDiagnostics()
    {
        FadedCharacters = UnfadedCharacters = 0;
        UnfadedReasons.Clear();
    }

    private void NoteFade(string source, bool faded, string reason)
    {
        if (_revealKey is null) return;
        var stable = Math.Max(0, _publishedSource.Length - _publishedCloserLength);
        var added = source.Length - CommonPrefix(_publishedSource[..stable], source);
        if (added <= 0) return;
        if (faded) { FadedCharacters += added; return; }
        UnfadedCharacters += added;
        if (UnfadedReasons.Count < 40) UnfadedReasons.Add($"{reason} +{added} live={_live} key={_revealKey[(_revealKey.IndexOf('/') + 1)..]}");
    }

    /// <summary>A fade sink for a publication that extends the shown text by a reveal step; null otherwise.</summary>
    private SectionFade? RevealFadeFor(string source)
    {
        var reason = FadeObstacle(source);
        NoteFade(source, reason is null, reason ?? "");
        return reason is null ? new SectionFade(this) : null;
    }

    private string? FadeObstacle(string source)
    {
        if (!NativeTextFade.AnimationsEnabled) return "animationsOff";
        if (_pacer is not { } pacer) return "noPacer";
        // A provisional closer ("**", "`", "](url)") is not part of the text that the next step extends.
        var stable = Math.Max(0, _publishedSource.Length - _publishedCloserLength);
        if (!source.AsSpan().StartsWith(_publishedSource.AsSpan(0, stable), StringComparison.Ordinal)) return "rewritten";
        if (source.Length - stable > MaximumFadedGrowth) return "tooLarge";
        var closer = _requestedCloser.Source == source ? _requestedCloser.Length : 0;
        return source.Length - closer <= pacer.JoinedThrough ? "joined" : null;
    }

    /// <summary>Remembers whether the published text ends with a provisional closer.</summary>
    private void NotePublished(string source) =>
        _publishedCloserLength = _requestedCloser.Source == source ? _requestedCloser.Length : 0;

    /// <summary>Groups everything shown within one frame into one fade phrase.</summary>
    private sealed class SectionFade(NativeStreamingMarkdown owner) : INativeRevealFade
    {
        private NativeTextFade.Phrase Phrase()
        {
            var now = NativeTextFade.Now;
            if (owner._phrase is not { } phrase || !phrase.IsOpen(now) || phrase.Step >= NativeTextFade.Steps)
                owner._phrase = phrase = NativeTextFade.Begin();
            return phrase;
        }

        public void Text(IList<TextHighlighter> highlighters, int start, int length, Color color, Hyperlink? link = null)
        {
            var phrase = Phrase();
            NativeTextFade.AddText(phrase, highlighters, start, length, color);
            if (link is not null) NativeTextFade.SuspendUnderline(phrase, link);
        }

        public void Element(UIElement element) => NativeTextFade.FadeElement(element);
    }

    /// <summary>
    /// Everything in a running answer that is not text (a tool step, a receipt, files, the thinking row) appears
    /// through the same reveal: it waits until the text received before it is shown, then fades in as one element.
    /// </summary>
    /// <param name="messageKey">The part of the reveal keys before "/": the message.</param>
    internal static void RevealElement(string? messageKey, UIElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (!NativeTextFade.AnimationsEnabled) return;
        if (RevealDriver.Existing(messageKey) is { } driver && driver.Gate(element)) return;
        NativeTextFade.FadeElement(element);
    }

    /// <summary>Holds the reveal before a formula whose image is not typeset yet, at most <see cref="FormulaWaitMs"/>.</summary>
    private int LimitByFormulas(int from, int cut, double now)
    {
        if (_pacer is not { } pacer || !IsLoaded) return cut;
        var plan = pacer.PlanAt(now);
        var dark = ActualTheme != ElementTheme.Light;
        foreach (var formula in plan.Formulas)
        {
            if (formula.Start < from) continue;
            if (formula.Start >= cut) break;
            if (NativeMathRenderer.TryGetCached(NativeFormulaView.LatexFor(formula.Text, formula.RenderLatex), formula.Display,
                    FormulaFontSize(pacer.Text, formula), dark, out _)) continue;
            if (!_formulaWaits.TryGetValue(formula.Start, out var since)) _formulaWaits[formula.Start] = since = now;
            if (now - since >= FormulaWaitMs) continue;
            PrepareFormula(formula, pacer.Text, dark);
            return Math.Max(from, plan.SafeCut(formula.Start));
        }
        return cut;
    }

    /// <summary>Typesets the complete formulas that are received but not shown yet, ahead of the reveal.</summary>
    private void PrepareFormulas()
    {
        if (_pacer is not { } pacer || !IsLoaded) return;
        var dark = ActualTheme != ElementTheme.Light;
        foreach (var formula in pacer.PlanAt(NativeTextFade.Now).Formulas)
            if (formula.End > pacer.Revealed) PrepareFormula(formula, pacer.Text, dark);
    }

    private void PrepareFormula(NativeRevealFormula formula, string text, bool dark)
    {
        if (!_preparedFormulas.Add((formula.Start, formula.Text))) return;
        if (_preparedFormulas.Count > 512) _preparedFormulas.Clear();
        var task = NativeMathRenderer.PrepareAsync(NativeFormulaView.LatexFor(formula.Text, formula.RenderLatex),
            formula.Display, FormulaFontSize(text, formula), dark);
        if (!task.IsCompleted) _ = ContinueAfterPreparationAsync(task);
    }

    private async Task ContinueAfterPreparationAsync(Task preparation)
    {
        try { await preparation.ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () => _driver?.Wake());
    }

    /// <summary>
    /// Measures a text's formulas in the background (no images), at the sizes its views will use: a section realized
    /// later — by scrolling or a jump — is then laid out at its final height at once.
    /// </summary>
    internal static void MeasureFormulas(string text)
    {
        var offset = 0;
        foreach (var segment in NativeMathSyntax.SplitForRendering(text))
        {
            if (segment.IsMath)
            {
                var formula = new NativeRevealFormula(offset, offset + segment.Text.Length, segment.Text, segment.Display, segment.RenderLatex);
                _ = NativeMathRenderer.MeasureAsync(NativeFormulaView.LatexFor(formula.Text, formula.RenderLatex), formula.Display,
                    FormulaFontSize(text, formula));
            }
            offset += segment.Text.Length;
        }
    }

    /// <summary>The size the renderer will use: display formulas and table cells at body size, inline ones at their line's size.</summary>
    private static double FormulaFontSize(string text, NativeRevealFormula formula)
    {
        if (formula.Display) return BodyFontSize;
        var lineStart = formula.Start == 0 ? 0 : text.LastIndexOf('\n', formula.Start - 1) + 1;
        var lineEnd = text.IndexOf('\n', formula.Start);
        var line = text[lineStart..(lineEnd < 0 ? text.Length : lineEnd)];
        return TryParseHeading(line, out var level, out _) ? SectionFontSize(level) : BodyFontSize;
    }

    /// <summary>
    /// Drives one message's <see cref="NativeRevealChannel"/> from the display frame clock and publishes the
    /// blocks it advanced. Blocks of the same message share a driver through their reveal key ("message/block").
    /// </summary>
    private sealed class RevealDriver
    {
        private static readonly Dictionary<string, RevealDriver> Drivers = new(StringComparer.Ordinal);
        private readonly string? _key;
        private readonly Dictionary<NativeRevealPacer, NativeStreamingMarkdown> _owners = [];
        private readonly Func<double, bool> _frame;
        private DispatcherQueueTimer? _timer;
        // Elements that wait for the text before them: (element, its opacity, the blocks to wait for, deadline).
        private readonly List<(UIElement Element, double Opacity, NativeRevealPacer[] Before, double Deadline)> _gates = [];

        internal static RevealDriver? Existing(string? messageKey) =>
            messageKey is not null && Drivers.TryGetValue(messageKey, out var driver) ? driver : null;

        /// <summary>Hides the element until the blocks that still reveal text are shown; false when nothing is pending.</summary>
        internal bool Gate(UIElement element)
        {
            var before = Channel.Pacers.Where(pacer => !pacer.IsComplete).ToArray();
            if (before.Length == 0) return false;
            _gates.Add((element, element.Opacity, before, NativeTextFade.Now + ElementWaitMs));
            element.Opacity = 0;
            Wake();
            return true;
        }

        private void ReleaseGates(double now, bool all)
        {
            for (var index = _gates.Count - 1; index >= 0; index--)
            {
                var gate = _gates[index];
                if (!all && now < gate.Deadline && gate.Before.Any(pacer => !pacer.IsComplete && Channel.Contains(pacer))) continue;
                _gates.RemoveAt(index);
                gate.Element.Opacity = gate.Opacity;
                NativeTextFade.FadeElement(gate.Element);
            }
        }

        private RevealDriver(string? key)
        {
            _key = key;
            _frame = OnFrame;
        }

        internal NativeRevealChannel Channel { get; } = new();

        internal static RevealDriver For(string? revealKey)
        {
            var slash = revealKey?.IndexOf('/') ?? -1;
            var key = revealKey is null ? null : slash > 0 ? revealKey[..slash] : revealKey;
            if (key is null) return new RevealDriver(null);
            if (!Drivers.TryGetValue(key, out var driver)) Drivers[key] = driver = new RevealDriver(key);
            return driver;
        }

        internal void Attach(NativeStreamingMarkdown owner, bool arrived)
        {
            if (owner._pacer is not { } pacer) return;
            foreach (var stale in _owners.Where(pair => ReferenceEquals(pair.Value, owner) && !ReferenceEquals(pair.Key, pacer)).Select(pair => pair.Key).ToArray())
            {
                Channel.Remove(stale);
                _owners.Remove(stale);
            }
            _owners[pacer] = owner;
            if (!Channel.Contains(pacer)) owner._revealOrder = Channel.Add(pacer, owner._revealOrder, NativeTextFade.Now, arrived);
            Wake();
        }

        internal void Detach(NativeStreamingMarkdown owner)
        {
            foreach (var pacer in _owners.Where(pair => ReferenceEquals(pair.Value, owner)).Select(pair => pair.Key).ToArray())
            {
                Channel.Remove(pacer);
                _owners.Remove(pacer);
            }
            if (Channel.IsEmpty) ReleaseGates(NativeTextFade.Now, all: true);
            if (Channel.IsEmpty && _key is not null && Drivers.TryGetValue(_key, out var current) && ReferenceEquals(current, this))
                Drivers.Remove(_key);
            if (!Channel.IsEmpty) Wake();
        }

        internal void Wake()
        {
            _timer?.Stop();
            if (!Channel.IsEmpty) NativeFrameClock.Subscribe(_frame);
        }

        private bool OnFrame(double now)
        {
            ReleaseGates(now, all: Channel.IsEmpty);
            if (Channel.IsEmpty) return false;
            if (RevealPaused?.Invoke() == true)
            {
                Schedule(_gates.Count > 0 ? 33 : 100);
                return false;
            }
            var deferred = false;
            if (Channel.Tick(now) is { } changed)
                foreach (var pacer in changed)
                    if (_owners.TryGetValue(pacer, out var owner) && ReferenceEquals(owner._pacer, pacer))
                    {
                        if (now - owner._lastShownAt < MinimumPublishMs && !pacer.IsComplete)
                        {
                            owner._publishPending = true;
                            deferred = true;
                            continue;
                        }
                        owner._publishPending = false;
                        owner.ShowRevealed();
                    }
            // Steps held back by the rate limit appear on a later frame, also when the channel itself is idle.
            foreach (var (pacer, owner) in _owners.ToArray())
                if (owner._publishPending && ReferenceEquals(owner._pacer, pacer))
                {
                    if (now - owner._lastShownAt >= MinimumPublishMs || pacer.IsComplete)
                    {
                        owner._publishPending = false;
                        owner.ShowRevealed();
                    }
                    else deferred = true;
                }
            foreach (var (pacer, owner) in _owners.ToArray())
                if (!owner._live && pacer.IsComplete && ReferenceEquals(owner._pacer, pacer)) owner.FinishReveal();
            if (deferred || _gates.Count > 0) return true;
            switch (Channel.NextDue(now))
            {
                case 0: return true;
                case { } due: Schedule(due); return false;
                default: return false;
            }
        }

        private void Schedule(double milliseconds)
        {
            if (_timer is null)
            {
                if (DispatcherQueue.GetForCurrentThread() is not { } queue) return;
                _timer = queue.CreateTimer();
                _timer.IsRepeating = false;
                _timer.Tick += (_, _) => Wake();
            }
            _timer.Stop();
            _timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, milliseconds));
            _timer.Start();
        }
    }
}
