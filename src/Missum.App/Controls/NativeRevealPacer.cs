namespace Missum.App.Controls;

/// <summary>What a text update delivered: its reading weight and its raw characters.</summary>
internal readonly record struct NativeRevealArrival(double Weight, int Characters);

/// <summary>
/// One text block of a streamed answer. Its playhead moves in reading weight (see <see cref="NativeRevealPlan"/>)
/// and stops only at safe cuts; the pace itself comes from the message's <see cref="NativeRevealChannel"/>.
/// Times are milliseconds from any monotonic clock; the class is pure and owned by one thread.
/// </summary>
internal sealed class NativeRevealPacer
{
    /// <summary>A burst this large after a pause is shown at once instead of animating a long backlog.</summary>
    internal const int RejoinCharacters = 600;
    /// <summary>A block that arrives with this much text was already written: show it immediately.</summary>
    internal const int JoinCharacters = 400;
    /// <summary>Silence before a large burst that counts as a reconnect or tab switch rather than a stream.</summary>
    internal const double RejoinPauseMs = 1500;

    private string _text;
    private bool _live;
    private bool _final;
    private NativeRevealPlan? _plan;
    private double _changedAt;

    internal NativeRevealPacer(string text, int revealed, bool live, double now)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _live = live;
        _changedAt = now;
        // Text that is revealed from the start was shown before: it counts as joined, not as new.
        JoinedThrough = Revealed = Math.Clamp(revealed, 0, _text.Length);
        Position = PlanAt(now).WeightAt(Revealed);
    }

    internal string Text => _text;
    internal int Revealed { get; private set; }

    /// <summary>The reading weight the playhead has passed; <see cref="Revealed"/> is the last cut within it.</summary>
    internal double Position { get; private set; }

    internal bool IsLive => _live;
    internal bool IsComplete => Revealed >= _text.Length;

    /// <summary>A later block of the same message exists, so this text no longer grows: nothing at its end is held.</summary>
    internal bool IsFinal
    {
        get => _final;
        set
        {
            if (_final == value) return;
            _final = value;
            _plan = null;
        }
    }

    /// <summary>The shown text: the revealed prefix plus the closer of an emphasis, code span or link it ends inside.</summary>
    internal string RevealedText => (_plan ?? PlanAt(_changedAt)).DisplayText(Revealed);

    /// <summary>Characters at the end of <see cref="RevealedText"/> that only close a construct provisionally.</summary>
    internal int CloserLength => (_plan ?? PlanAt(_changedAt)).CloserAt(Math.Min(Revealed, _text.Length)).Length;

    /// <summary>Optionally lowers a proposed cut, e.g. to wait for a formula image: (from, cut, now) → cut.</summary>
    internal Func<int, int, double, int>? Limit { get; set; }

    /// <summary>The end of the text that was shown at once rather than revealed (it does not fade in).</summary>
    internal int JoinedThrough { get; private set; }

    internal NativeRevealPlan PlanAt(double now)
    {
        if (_plan is null || now - _changedAt >= _plan.ReleaseAfterQuietMs)
            _plan = NativeRevealSyntax.Analyze(_text, _live && !_final, now - _changedAt);
        return _plan;
    }

    /// <summary>Reading weight that may be shown now but is not shown yet (positive whenever a cut is pending).</summary>
    internal double Backlog(double now)
    {
        var plan = PlanAt(now);
        return plan.Ceiling > Revealed ? Math.Max(1e-6, plan.CeilingWeight - Position) : 0;
    }

    /// <summary>Milliseconds until a hold at the end is released by quiet time; null without holds.</summary>
    internal double? ReleaseDue(double now)
    {
        if (Revealed >= _text.Length) return null;
        var plan = PlanAt(now);
        return double.IsFinite(plan.ReleaseAfterQuietMs) ? Math.Max(1, _changedAt + plan.ReleaseAfterQuietMs - now) : null;
    }

    /// <summary>Accepts the latest received text; returns what arrived with it.</summary>
    internal NativeRevealArrival SetText(string text, bool live, double now)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text == _text)
        {
            if (live != _live) { _live = live; _plan = null; }
            return default;
        }
        var before = PlanAt(now).ReceivedWeight;
        var sinceLastChange = now - _changedAt;
        var delta = text.Length - _text.Length;
        var rewritten = !text.StartsWith(_text, StringComparison.Ordinal);
        if (rewritten)
        {
            var common = NativeStreamingMarkdown.CommonPrefix(text, _text);
            Revealed = Math.Min(Revealed, common);
            JoinedThrough = Math.Min(JoinedThrough, common);
        }
        _text = text;
        _live = live;
        _changedAt = now;
        _plan = null;
        var plan = PlanAt(now);
        if (rewritten) Position = plan.WeightAt(Revealed);
        // A large burst after a pause (reconnect, tool result, tab switch) joins directly.
        if (Revealed > 0 && delta > RejoinCharacters && plan.Ceiling - Revealed > RejoinCharacters && sinceLastChange >= RejoinPauseMs)
            Join(now);
        return new(Math.Max(0, plan.ReceivedWeight - before), Math.Max(0, delta));
    }

    /// <summary>Shows everything that may be shown now, without pacing. It still fades in, as one step.</summary>
    internal void Join(double now)
    {
        var plan = PlanAt(now);
        if (plan.Ceiling > Revealed) Revealed = plan.Ceiling;
        Position = Math.Max(Position, plan.WeightAt(Revealed));
    }

    /// <summary>Shows at least everything before <paramref name="position"/> at once, e.g. the sentence being read aloud.</summary>
    internal void ShowThrough(int position)
    {
        var end = Math.Clamp(position, 0, _text.Length);
        if (end <= Revealed) return;
        Revealed = end;
        JoinedThrough = Math.Max(JoinedThrough, end);
        Position = Math.Max(Position, (_plan ?? PlanAt(_changedAt)).WeightAt(end));
    }

    /// <summary>Shows the whole received text as already known, e.g. a conversation opened while it streams.</summary>
    internal void ShowAll()
    {
        JoinedThrough = Revealed = _text.Length;
        Position = Math.Max(Position, (_plan ?? PlanAt(_changedAt)).ReceivedWeight);
    }

    /// <summary>
    /// Moves the playhead by up to <paramref name="weight"/> and reveals the last cut it passed. Returns the weight
    /// it moved: less at the end of the showable text, or before a formula whose image is not ready (it then waits
    /// just in front of it, so the formula appears the moment it is ready and nothing bursts out after it).
    /// </summary>
    internal double Play(double weight, double now)
    {
        var plan = PlanAt(now);
        var start = Math.Min(Position, Math.Max(plan.CeilingWeight, plan.WeightAt(Revealed)));
        var target = Math.Max(start, Math.Min(plan.CeilingWeight, start + Math.Max(0, weight)));
        var cut = Math.Min(plan.CutForWeight(target), plan.Ceiling);
        if (cut > Revealed && Limit is { } limit)
        {
            var limited = Math.Max(Revealed, limit(Revealed, cut, now));
            if (limited < cut)
            {
                cut = limited;
                var next = plan.NextCut(limited);
                if (next > 0) target = Math.Max(start, Math.Min(target, plan.ThresholdAt(next) - 0.001));
            }
        }
        Position = target;
        if (cut > Revealed) Revealed = cut;
        return target - start;
    }
}

/// <summary>
/// The pace of one streamed message. Its blocks are revealed strictly in reading order at one shared, steady
/// rate in reading weight per second. A playout buffer of about a second absorbs bursts of the network,
/// formulas and table headers that are still being written, and layout work. The rate follows the model's
/// average speed only slowly, so the reader sees an even flow; the buffer grows when the stream stalls.
/// Times are milliseconds from any monotonic clock; the class is pure and owned by one thread.
/// </summary>
internal sealed class NativeRevealChannel
{
    /// <summary>Playout buffer the rate aims for, as time at the model's average speed.</summary>
    internal const double TargetLagMs = 1100;
    internal const double MaximumLagMs = 3200;
    /// <summary>Each stall while the model keeps writing deepens the buffer by this much, for the rest of the answer.</summary>
    internal const double LagGrowthMs = 600;
    internal const double LagRecoveryPerSecondMs = 8;
    /// <summary>Text after a wait starts once this much time has passed or <see cref="StartWeight"/> is buffered.</summary>
    internal const double StartDelayMs = 350;
    internal const double StartWeight = 28;
    /// <summary>Reading weight per second before the model's speed is known (a calm reading pace).</summary>
    internal const double InitialRate = 32;
    internal const double MinimumRate = 18;
    internal const double MaximumRate = 1500;
    internal const double RateSmoothingMs = 1200;
    internal const double FinishSmoothingMs = 220;
    /// <summary>The backlog error is corrected over this time, which keeps rate changes gentle.</summary>
    internal const double CorrectionMs = 4000;
    /// <summary>A finished answer shows its backlog within about this time.</summary>
    internal const double FinishDrainMs = 900;
    /// <summary>Text that waited through a long pause of the model (a released hold) appears within about this time.</summary>
    internal const double StaleDrainMs = 500;
    /// <summary>A longer frame (a busy UI thread) does not make the text jump: the lost time is not caught up at once.</summary>
    internal const double MaximumFrameMs = 100;
    internal const double RateWindowMs = 6000;
    /// <summary>Silence after which arrivals start a new speed measurement (a tool call, a thinking pause).</summary>
    internal const double PauseMs = 1200;
    /// <summary>Silence during which the pace is kept rather than slowed towards the end of the buffer.</summary>
    internal const double QuietMs = 400;
    /// <summary>The buffer level is judged over this time, so single deliveries do not change the pace.</summary>
    internal const double BacklogSmoothingMs = 1500;
    /// <summary>Buffer deviations within this share of the target are not corrected at all.</summary>
    internal const double DeadBand = 0.3;

    private readonly List<(long Order, NativeRevealPacer Pacer)> _entries = [];
    private readonly Queue<(double Time, double Weight)> _arrivals = new();
    private double _received;
    private double _receivedCharacters;
    private double _lastArrivalAt = double.NegativeInfinity;
    private double _rate = InitialRate;
    private double _inputRate = InitialRate;
    private double _priorRate = InitialRate;
    private double _lagMs = TargetLagMs;
    private double _gapMs;
    private double _averageBacklog = double.NaN;
    private bool _freshStart = true;
    private double _measuredSinceMs = double.NaN;
    private double _lagGrownAt = double.NegativeInfinity;
    private double _lastTickAt = double.NaN;
    private double _startAt = double.NaN;
    private bool _starved = true;

    /// <summary>Current reveal pace in reading weight per second.</summary>
    internal double Rate => _rate;

    /// <summary>Measured average speed of the model in reading weight per second.</summary>
    internal double InputRate => _inputRate;

    /// <summary>Current playout buffer target.</summary>
    internal double LagMs => Math.Max(_lagMs, GapLagFactor * _gapMs);

    /// <summary>The buffer covers this many of the longest recent intervals between deliveries.</summary>
    internal const double GapLagFactor = 2.5;

    internal bool IsEmpty => _entries.Count == 0;

    internal IEnumerable<NativeRevealPacer> Pacers => _entries.Select(static entry => entry.Pacer);

    internal bool Contains(NativeRevealPacer pacer) => _entries.Any(entry => ReferenceEquals(entry.Pacer, pacer));

    /// <summary>Registers a block. Without an order it follows the blocks already registered.</summary>
    /// <param name="arrived">Its unshown text counts as newly received (false when a known block returns).</param>
    /// <returns>The order the block was registered with; pass it again when the block returns.</returns>
    internal long Add(NativeRevealPacer pacer, long? order, double now, bool arrived = true)
    {
        ArgumentNullException.ThrowIfNull(pacer);
        var existing = _entries.FindIndex(entry => ReferenceEquals(entry.Pacer, pacer));
        if (existing >= 0) return _entries[existing].Order;
        var value = order ?? (_entries.Count == 0 ? 0 : _entries[^1].Order + 1);
        var index = _entries.FindIndex(entry => entry.Order > value);
        _entries.Insert(index < 0 ? _entries.Count : index, (value, pacer));
        UpdateFinality();
        if (arrived) Arrived(now, new(Math.Max(0, pacer.PlanAt(now).ReceivedWeight - pacer.Position), pacer.Text.Length - pacer.Revealed));
        return value;
    }

    internal void Remove(NativeRevealPacer pacer)
    {
        var index = _entries.FindIndex(entry => ReferenceEquals(entry.Pacer, pacer));
        if (index < 0) return;
        _entries.RemoveAt(index);
        pacer.IsFinal = false;
        UpdateFinality();
    }

    /// <summary>Only the last block can still grow.</summary>
    private void UpdateFinality()
    {
        for (var index = 0; index < _entries.Count; index++) _entries[index].Pacer.IsFinal = index < _entries.Count - 1;
    }

    /// <summary>
    /// Text arrived for one of the blocks. The model's speed is measured in characters, which it writes at a steady
    /// rate whatever they are, and converted to reading weight with the message's average weight per character:
    /// a stretch of formulas or long addresses does not slow the pace, the buffer absorbs it.
    /// </summary>
    internal void Arrived(double now, NativeRevealArrival arrival)
    {
        if (arrival.Characters <= 0 && arrival.Weight <= 0) return;
        if (now - _lastArrivalAt > PauseMs)
        {
            // A new stretch of writing: measure its speed afresh, and let the first words gather a small buffer.
            if (_arrivals.Count > 0) _priorRate = _inputRate;
            _arrivals.Clear();
            _measuredSinceMs = now;
            if (_starved)
            {
                _startAt = now + StartDelayMs;
                _freshStart = true;
            }
        }
        // Deliveries that come in large intervals (a buffering proxy) need a buffer of a few intervals.
        var gap = now - _lastArrivalAt;
        _gapMs = gap <= PauseMs ? Math.Max(gap, _gapMs * 0.98) : _gapMs;
        _received += Math.Max(0, arrival.Weight);
        _receivedCharacters += Math.Max(0, arrival.Characters);
        _lastArrivalAt = now;
        _arrivals.Enqueue((now, _receivedCharacters));
        while (_arrivals.Count > 2 && now - _arrivals.Peek().Time > RateWindowMs) _arrivals.Dequeue();
        var (firstTime, firstCharacters) = _arrivals.Peek();
        var span = now - firstTime;
        if (span < 150) return;
        var weightPerCharacter = _receivedCharacters > 0 ? _received / _receivedCharacters : 1;
        var measured = Math.Clamp((_receivedCharacters - firstCharacters) / span * 1000 * weightPerCharacter, MinimumRate, MaximumRate);
        // Trust the measurement as its window fills.
        var trust = Math.Clamp((span - 150) / 1500, 0, 1);
        _inputRate = _priorRate + (measured - _priorRate) * trust;
    }

    /// <summary>Reading weight that may be shown now but is not shown yet, over all blocks.</summary>
    internal double Backlog(double now) => _entries.Sum(entry => entry.Pacer.Backlog(now));

    /// <summary>Advances the shared playhead; returns the blocks whose shown text changed.</summary>
    internal List<NativeRevealPacer>? Tick(double now)
    {
        var dt = double.IsNaN(_lastTickAt) ? 0 : Math.Clamp(now - _lastTickAt, 0, MaximumFrameMs);
        _lastTickAt = now;
        var backlog = 0d;
        var live = false;
        foreach (var (_, pacer) in _entries)
        {
            backlog += pacer.Backlog(now);
            live |= pacer.IsLive;
        }
        if (backlog <= 1e-9)
        {
            if (!_starved)
            {
                _starved = true;
                // The reader caught up while the model is still writing: keep a deeper buffer from now on. While the
                // model's speed is still being measured, a catch-up says nothing about the buffer.
                if (live && now - _lastArrivalAt < QuietMs && now - _measuredSinceMs > 2500 && now - _lagGrownAt > 2000)
                {
                    _lagMs = Math.Min(MaximumLagMs, _lagMs + LagGrowthMs);
                    _lagGrownAt = now;
                }
            }
            return null;
        }
        var restarting = _starved && _freshStart;
        if (_starved)
        {
            if (live && now < _startAt && backlog < StartWeight) return null;
            _starved = false;
            dt = Math.Min(dt, 1000.0 / 60);
        }
        _freshStart = false;
        _averageBacklog = restarting || double.IsNaN(_averageBacklog) ? backlog
            : _averageBacklog + (backlog - _averageBacklog) * (1 - Math.Exp(-dt / BacklogSmoothingMs));

        double target;
        var silence = now - _lastArrivalAt;
        // Finished, or written long ago (a hold released after a long pause): nothing to wait for, show it soon.
        if (!live || silence > PauseMs) target = Math.Max(_rate, backlog / (live ? StaleDrainMs : FinishDrainMs) * 1000);
        // The model pauses briefly (a tool, a thought): keep the pace rather than slowing down into the pause.
        else if (silence > QuietMs) target = _rate;
        else
        {
            var desired = Math.Max(_inputRate * Math.Max(_lagMs, GapLagFactor * _gapMs) / 1000, 4);
            var error = _averageBacklog - desired;
            // A fuller buffer than needed is tolerated longer than an emptier one.
            error = Math.Sign(error) * Math.Max(0, Math.Abs(error) - (error > 0 ? DeadBand : DeadBand / 2) * desired);
            // A buffer about to run dry slows the pace before it stops.
            if (backlog < desired * 0.25) error = Math.Min(error, backlog - desired * 0.25);
            target = Math.Clamp(_inputRate + error / CorrectionMs * 1000, _inputRate * 0.6, _inputRate * 3);
        }
        target = Math.Clamp(target, MinimumRate, MaximumRate);
        // After a pause the text starts calmly from a small buffer and speeds up as the buffer fills. A short stall
        // in the middle of writing keeps the pace it had.
        if (restarting && live) _rate = Math.Min(_rate, target);
        _rate += (target - _rate) * (1 - Math.Exp(-dt / (live && silence <= PauseMs ? RateSmoothingMs : FinishSmoothingMs)));
        if (live) _lagMs = Math.Max(TargetLagMs, _lagMs - LagRecoveryPerSecondMs * dt / 1000);

        var budget = _rate * dt / 1000;
        List<NativeRevealPacer>? changed = null;
        foreach (var (_, pacer) in _entries)
        {
            if (pacer.IsComplete) continue;
            var before = pacer.Revealed;
            budget -= pacer.Play(budget, now);
            if (pacer.Revealed != before) (changed ??= []).Add(pacer);
            // Later blocks wait until this one is shown completely.
            if (!pacer.IsComplete || budget <= 1e-9) break;
        }
        return changed;
    }

    /// <summary>0 while text waits to be shown (tick every frame), the time until a hold releases, or null when idle.</summary>
    internal double? NextDue(double now)
    {
        double? due = null;
        foreach (var (_, pacer) in _entries)
        {
            if (pacer.Backlog(now) > 1e-9) return 0;
            if (pacer.ReleaseDue(now) is { } release) due = due is { } current ? Math.Min(current, release) : release;
        }
        return due;
    }
}

/// <summary>
/// How much of each live text block was already shown. A recycled or rebuilt block of the same message
/// continues from there instead of animating text the reader has already seen.
/// </summary>
internal static class NativeRevealRegistry
{
    private const int Capacity = 256;
    private static readonly object Gate = new();
    // The shown prefix is kept as (source, length): a reveal records every frame, and copying the prefix each time
    // cost a string of the whole block per frame.
    private static readonly Dictionary<string, LinkedListNode<(string Key, string Text, int Length, double At)>> Entries = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, string Text, int Length, double At)> Recency = new();

    internal static void Record(string key, string revealedText, double now = 0) => Record(key, revealedText, revealedText.Length, now);

    /// <summary>The first <paramref name="length"/> characters of <paramref name="text"/> are shown.</summary>
    internal static void Record(string key, string text, int length, double now)
    {
        length = Math.Clamp(length, 0, text.Length);
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out var node))
            {
                Recency.Remove(node);
                node.Value = (key, text, length, now);
                Recency.AddFirst(node);
                return;
            }
            Entries[key] = Recency.AddFirst((key, text, length, now));
            while (Entries.Count > Capacity)
            {
                var oldest = Recency.Last!;
                Entries.Remove(oldest.Value.Key);
                Recency.RemoveLast();
            }
        }
    }

    /// <summary>The length of the previously shown prefix that the new text still starts with.</summary>
    internal static int ShownPrefix(string key, string text) => ShownPrefix(key, text, out _);

    /// <param name="recordedAt">When that prefix was last shown.</param>
    internal static int ShownPrefix(string key, string text, out double recordedAt)
    {
        lock (Gate)
        {
            recordedAt = double.NegativeInfinity;
            if (!Entries.TryGetValue(key, out var node)) return -1;
            recordedAt = node.Value.At;
            return Math.Min(node.Value.Length, NativeStreamingMarkdown.CommonPrefix(node.Value.Text, text));
        }
    }
}
