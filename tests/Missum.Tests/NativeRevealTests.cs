using Missum.App.Controls;

namespace Missum.Tests;

public sealed class NativeRevealTests
{
    [Theory]
    [InlineData("Ein Bruch $x", 10)]
    [InlineData("Ein Bruch \\(x+1", 10)]
    [InlineData("Text\n$$\\int_0^1", 5)]
    [InlineData("Text\n\\[ a+b", 5)]
    public void FindsUnclosedFormulaOpeners(string text, int expected) =>
        Assert.Equal(expected, NativeMathSyntax.FindOpenDelimiter(text));

    [Theory]
    [InlineData("Das kostet $5 und")]
    [InlineData("Die Formel $x$ gilt")]
    [InlineData("Ein $x auf einer Zeile\nund weiter")]
    [InlineData("```latex\n$x\n")]
    [InlineData("`$x` bleibt Code")]
    public void IgnoresClosedPriceCodeAndFinishedLines(string text) =>
        Assert.Equal(-1, NativeMathSyntax.FindOpenDelimiter(text));

    [Fact]
    public void CompleteFormulaIsAtomicAndListedForPreparation()
    {
        const string text = "Ein Bruch $\\frac{1}{2}$ im Satz.";
        var plan = NativeRevealSyntax.Analyze(text, live: false, quietMs: 0);
        var start = text.IndexOf('$');
        var end = text.LastIndexOf('$') + 1;
        var formula = Assert.Single(plan.Formulas);
        Assert.Equal((start, end), (formula.Start, formula.End));
        Assert.False(formula.Display);
        for (var position = start + 1; position < end; position++)
            Assert.True(plan.SafeCut(position) <= start, $"Cut {position} split the formula.");
        Assert.Equal(text.Length, plan.Ceiling);
    }

    [Theory]
    [InlineData("Die Formel $\\frac{a}{b", "Die Formel")]
    [InlineData("Die Formel \\(\\sqrt{x", "Die Formel")]
    [InlineData("Herleitung:\n$$\\int_0^\\infty e^{-x}", "Herleitung:")]
    [InlineData("Lies [1", "Lies")]
    [InlineData("Einleitung\n- ", "Einleitung")]
    [InlineData("Einleitung\n## ", "Einleitung")]
    [InlineData("Code:\n```pyth", "Code:")]
    [InlineData("Daten:\n| A | B |\n", "Daten:")]
    [InlineData("Das kostet $5 und", "Das kostet $5")]
    [InlineData("Ein halbes Wo", "Ein halbes")]
    public void LiveTextHoldsUnfinishedConstructs(string text, string visible)
    {
        var plan = NativeRevealSyntax.Analyze(text, live: true, quietMs: 0);
        Assert.Equal(visible, text[..plan.Ceiling]);
        Assert.True(double.IsFinite(plan.ReleaseAfterQuietMs));
    }

    [Theory]
    [InlineData("Die Formel $\\frac{a}{b", false)]
    [InlineData("Lies [1", false)]
    [InlineData("Daten:\n| A | B |\n", true)]
    [InlineData("Ein halbes Wo", true)]
    public void FinishedStreamReleasesEveryHoldAndAPauseReleasesPlainText(string text, bool releasedByPause)
    {
        Assert.Equal(text.Length, NativeRevealSyntax.Analyze(text, live: false, quietMs: 0).Ceiling);
        // A short pause shows plain text, but not raw markup that may still become a formula or a link.
        Assert.Equal(releasedByPause, NativeRevealSyntax.Analyze(text, live: true, quietMs: 1_000).Ceiling >= text.TrimEnd().Length);
        Assert.True(NativeRevealSyntax.Analyze(text, live: true, quietMs: 10_000).Ceiling >= text.TrimEnd().Length);
    }

    [Fact]
    public void TableHeaderAndDelimiterAppearTogetherAndRowsAppearCellByCell()
    {
        const string text = "Text\n| A | B |\n|---|---|\n| eins zwei | drei |\n";
        var plan = NativeRevealSyntax.Analyze(text, live: true, quietMs: 0);
        var header = text.IndexOf('|');
        var delimiterEnd = text.IndexOf("|---|---|", StringComparison.Ordinal) + "|---|---|".Length;
        for (var position = header + 1; position < delimiterEnd; position++)
            Assert.Equal("Text".Length, plan.SafeCut(position));
        var row = text.IndexOf("| eins", StringComparison.Ordinal);
        Assert.Equal(row + "| eins".Length, plan.SafeCut(row + "| eins zw".Length));
        // A cut never leaves a bare pipe that would render as prose.
        Assert.Equal(delimiterEnd, plan.SafeCut(row + 1));
        // Ending in whitespace with nothing held, a live block counts as completely shown.
        Assert.Equal(text.Length, plan.Ceiling);
    }

    [Fact]
    public void BoldCodeAndLinkLabelsAppearWordByWordAndAreClosedProvisionally()
    {
        const string text = "Das ist **sehr wichtig hier** und `var x = 1` mit [der offiziellen Doku](https://example.com) danach.";
        var plan = NativeRevealSyntax.Analyze(text, live: false, quietMs: 0);
        Assert.Equal("Das ist **sehr**", plan.DisplayText(text.IndexOf(" wichtig", StringComparison.Ordinal)));
        Assert.Equal("Das ist **sehr wichtig**", plan.DisplayText(plan.SafeCut(text.IndexOf(" hier", StringComparison.Ordinal))));
        var code = text.IndexOf(" x =", StringComparison.Ordinal);
        Assert.EndsWith("`var`", plan.DisplayText(plan.SafeCut(code)), StringComparison.Ordinal);
        var label = text.IndexOf(" offiziellen", StringComparison.Ordinal);
        Assert.EndsWith("[der](https://example.com)", plan.DisplayText(plan.SafeCut(label)), StringComparison.Ordinal);
        // The markers themselves never end a cut.
        foreach (var marker in new[] { text.IndexOf("**", StringComparison.Ordinal), text.IndexOf('`'), text.IndexOf('[') })
            Assert.True(plan.SafeCut(marker + 2) <= marker);
        foreach (var cut in Cuts(plan)) Assert.Empty(VisibleLeaks(plan.DisplayText(cut)));
    }

    [Fact]
    public void UnclosedBoldAndLinkAtTheStreamEndAreShownWordByWord()
    {
        const string text = "Das ist **sehr wichtig und noch nicht ";
        var plan = NativeRevealSyntax.Analyze(text, live: true, quietMs: 0);
        Assert.Equal("Das ist **sehr wichtig und noch nicht**", plan.DisplayText(plan.Ceiling));
        // A link label appears as a link whose address is still pending; the address itself never shows.
        const string link = "Lies [die offizielle Doku](https://exa";
        var linkPlan = NativeRevealSyntax.Analyze(link, live: true, quietMs: 10_000);
        Assert.Equal("Lies [die offizielle Doku](" + NativeStreamingMarkdown.PendingLinkAddress + ")", linkPlan.DisplayText(linkPlan.Ceiling));
        Assert.Empty(VisibleLeaks(linkPlan.DisplayText(linkPlan.Ceiling)));
        // Finished text that ends inside a construct renders it literally.
        Assert.Equal(text.Length, NativeRevealSyntax.Analyze(text, live: false, quietMs: 0).Ceiling);
    }

    [Fact]
    public void MarkupHasNoReadingWeightAndFormulasWeighWhatTheyShow()
    {
        var plain = NativeRevealSyntax.Analyze("Ein Wort hier", live: false, quietMs: 0).ReceivedWeight;
        var marked = NativeRevealSyntax.Analyze("## Ein **Wort** [hier](https://example.com/a/very/long/address)", live: false, quietMs: 0).ReceivedWeight;
        Assert.Equal(plain, marked);
        Assert.Equal(3, NativeRevealSyntax.FormulaWeight("$\\frac{a}{b}$", display: false));
        Assert.Equal(NativeRevealSyntax.DisplayFormulaMaximumWeight,
            NativeRevealSyntax.FormulaWeight("$$" + string.Concat(Enumerable.Repeat("\\alpha+\\beta+", 30)) + "$$", display: true));
    }

    [Fact]
    public void CutsSitAtWordEndsAndNeverAfterABareMarker()
    {
        const string text = "Hallo Welt, dies ist ein längerer Satz.\n- Erster Punkt\n1. Zweiter Punkt\n## Titel";
        var plan = NativeRevealSyntax.Analyze(text, live: false, quietMs: 0);
        foreach (var cut in Cuts(plan))
        {
            Assert.False(char.IsWhiteSpace(text[cut - 1]));
            Assert.True(cut == text.Length || char.IsWhiteSpace(text[cut]), $"Cut inside a word at {cut}.");
            var lineStart = text.LastIndexOf('\n', cut - 1) + 1;
            Assert.False(NativeRevealSyntax.IsMarkerOnly(text.AsSpan(lineStart, cut - lineStart)), $"Bare marker at {cut}.");
        }
    }

    [Fact]
    public void LimitDelaysAFormulaUntilItIsReadyWithoutABurstAfterIt()
    {
        const string text = "Vorher kommt Text und dann $\\sqrt{x}$ mit dem weiteren Rest des Satzes. ";
        var formula = text.IndexOf('$');
        var ready = false;
        var channel = new NativeRevealChannel();
        var pacer = new NativeRevealPacer("", 0, live: true, now: 0)
        {
            Limit = (from, cut, _) => !ready && cut > formula ? Math.Max(from, formula - 1) : cut,
        };
        channel.Add(pacer, null, 0);
        channel.Arrived(0, pacer.SetText(text, live: true, now: 0));
        var now = 0d;
        for (; now < 2_000; now += Frame) channel.Tick(now);
        Assert.Equal("Vorher kommt Text und dann".Length, pacer.Revealed);
        ready = true;
        channel.Tick(now += Frame);
        Assert.Equal(text.IndexOf(" mit", StringComparison.Ordinal), pacer.Revealed);
        channel.Tick(now += Frame);
        Assert.True(pacer.Revealed <= text.IndexOf(" dem", StringComparison.Ordinal), "Text after the formula burst out at once.");
    }

    [Fact]
    public void RewrittenTextKeepsOnlyTheUnchangedRevealedPrefix()
    {
        var pacer = new NativeRevealPacer("Alter Anfang mit viel Text. ", 28, live: true, now: 0);
        pacer.SetText("Alter Anfang neu formuliert. ", live: true, now: 10);
        Assert.Equal("Alter Anfang ".Length, pacer.Revealed);
    }

    [Fact]
    public void LargeBurstAfterAPauseJoinsInsteadOfAnimating()
    {
        var pacer = new NativeRevealPacer("Ein kurzer Anfang. ", "Ein kurzer Anfang.".Length, live: true, now: 0);
        var burst = "Ein kurzer Anfang. " + string.Join(' ', Enumerable.Repeat("Werkzeugergebnis", 80)) + " ";
        pacer.SetText(burst, live: true, now: 3_000);
        Assert.Equal(burst.Length, pacer.Revealed);
    }

    public static TheoryData<string> ArrivalPatterns => ["local", "cloud", "bursty"];

    /// <summary>
    /// Whatever the content (formulas, bold phrases, links, headings, tables, code) and however the model delivers
    /// it, the text appears at an even pace: similar amounts per half second, no long gaps while text is buffered,
    /// no step larger than one word or formula, never a half construct, and the end equals the source.
    /// </summary>
    [Theory]
    [MemberData(nameof(ArrivalPatterns))]
    public void RevealIsEvenRegardlessOfContentAndDelivery(string pattern)
    {
        var result = Simulate(Answer, pattern, split: false);
        AssertEven(result, pattern);
    }

    /// <summary>The virtualized page gives every paragraph its own block: they still reveal in order at one pace.</summary>
    [Theory]
    [MemberData(nameof(ArrivalPatterns))]
    public void ParagraphBlocksRevealInOrderAtOnePace(string pattern)
    {
        var result = Simulate(Answer, pattern, split: true);
        AssertEven(result, pattern);
        Assert.True(result.BlockCount > 10, "The answer was not split into paragraph blocks.");
        Assert.Empty(result.OrderViolations);
    }

    [Fact]
    public void FinishedAnswerDrainsItsBacklogQuicklyButNotAtOnce()
    {
        var text = string.Join(' ', Enumerable.Repeat("Wort", 80));
        var channel = new NativeRevealChannel();
        var pacer = new NativeRevealPacer("", 0, live: true, now: 0);
        channel.Add(pacer, null, 0);
        channel.Arrived(0, pacer.SetText(text, live: true, now: 0));
        var now = 0d;
        for (; now < 300; now += Frame) channel.Tick(now);
        var before = pacer.Revealed;
        pacer.SetText(text, live: false, now);
        var steps = 0;
        var finishedAt = now;
        for (; now < finishedAt + 3_000 && !pacer.IsComplete; now += Frame)
            if (channel.Tick(now) is not null) steps++;
        Assert.True(pacer.IsComplete);
        Assert.InRange(now - finishedAt, 300, 1_400);
        Assert.True(steps >= 10, $"The rest appeared in only {steps} steps.");
        Assert.True(before < text.Length / 2);
        Assert.Equal(0, pacer.JoinedThrough);
    }

    [Fact]
    public void TextThatJoinsAtOnceStillCountsAsNewAndFadesIn()
    {
        // A whole turn of a slow model arrives after a long pause: it is shown at once, but not as "already seen".
        var pacer = new NativeRevealPacer("Anfang. ", 8, live: true, now: 0);
        Assert.Equal(8, pacer.JoinedThrough);
        pacer.SetText("Anfang. " + string.Concat(Enumerable.Repeat("Ein ganzer Absatz kommt nach der Pause. ", 20)), live: true, now: 5_000);
        Assert.True(pacer.Revealed > 600);
        Assert.Equal(8, pacer.JoinedThrough);
        pacer.Join(5_000);
        Assert.Equal(8, pacer.JoinedThrough);
    }

    [Fact]
    public void StallWhileTheModelWritesDeepensTheBuffer()
    {
        var channel = new NativeRevealChannel();
        var pacer = new NativeRevealPacer("", 0, live: true, now: 0);
        channel.Add(pacer, null, 0);
        var source = string.Concat(Enumerable.Repeat("Wort ", 30)) + "$$" + string.Concat(Enumerable.Repeat("\\alpha+", 30)) + "1$$ "
            + string.Concat(Enumerable.Repeat("Wort ", 30));
        var received = 0;
        var now = 0d;
        // 40 characters per second; the long display formula holds the reader for several seconds.
        for (; now < 20_000; now += Frame)
        {
            var due = Math.Min(source.Length, (int)(now / 25));
            if (due > received) channel.Arrived(now, pacer.SetText(source[..(received = due)], live: true, now));
            channel.Tick(now);
        }
        Assert.True(channel.LagMs > NativeRevealChannel.TargetLagMs);
        Assert.InRange(channel.Rate, 15, 60);
    }

    private const double Frame = 1000.0 / 60;

    private static readonly string Answer = string.Concat(Enumerable.Range(1, 5).Select(index =>
        $"## Abschnitt {index} über Energie\n\n"
        + $"Die Ableitung von $f(x) = x^{index}$ ist **eine wichtige Regel der Analysis** und gilt für alle reellen Zahlen. "
        + $"Mit dem Bruch $\\frac{{a}}{{b}}$ und der [offiziellen Dokumentation zur Funktion](https://example.com/doku/{index}) lässt sich `Process.Start` prüfen.\n\n"
        + "- Erster Punkt mit `Code` und einer Wurzel $\\sqrt{x^2+y^2}$\n- Zweiter Punkt mit **fetter Betonung im Satz**\n\n"
        + $"$$\\int_0^\\infty e^{{-x}}\\,dx = {index}$$\n\n"
        + $"| Größe | Wert |\n|---|---|\n| $\\alpha$ | {index},5 |\n| Länge der Strecke | 3 m |\n\n"
        + "```python\nwert = 2\nprint(wert)\n```\n\n"));

    private sealed record Simulation(List<(double Time, double Weight)> Steps, List<(double Start, double End)> Starved,
        double LastArrival, double Finished, double TotalWeight, List<string> Leaks, List<string> OrderViolations, int BlockCount,
        List<(double Time, double Rate, double Lag)> Rates);

    private static Simulation Simulate(string answer, string pattern, bool split, int? seed = null)
    {
        var random = new Random(seed ?? pattern.Length);
        var channel = new NativeRevealChannel();
        var pacers = new SortedDictionary<int, NativeRevealPacer>();
        var index = new NativeTextBlockIndex();
        var single = new NativeRevealPacer("", 0, live: true, now: 0);
        if (!split) channel.Add(single, null, 0);
        var steps = new List<(double Time, double Weight)>();
        var starved = new List<(double Start, double End)>();
        var leaks = new List<string>();
        var order = new List<string>();
        var received = 0;
        var nextArrival = 0d;
        var lastArrival = 0d;
        var blockCount = 0;
        var previousWeight = 0d;
        double? starvedSince = null;
        var checkedTexts = new Dictionary<NativeRevealPacer, string>();
        var rates = new List<(double Time, double Rate, double Lag)>();
        var now = 0d;

        void Deliver(string text, bool live)
        {
            if (!split)
            {
                channel.Arrived(now, single.SetText(text, live, now));
                return;
            }
            index.Update(text);
            foreach (var block in index.Blocks)
            {
                if (!pacers.TryGetValue(block.Start, out var pacer))
                {
                    pacers[block.Start] = pacer = new NativeRevealPacer(block.Source, 0, live, now);
                    channel.Add(pacer, block.Start, now);
                    blockCount++;
                }
                else channel.Arrived(now, pacer.SetText(block.Source, live, now));
            }
        }

        for (; now < 120_000; now += Frame)
        {
            if (received < answer.Length && now >= nextArrival)
            {
                var (interval, characters) = pattern switch
                {
                    // A local model: about 45 characters per second in small tokens.
                    "local" => (random.Next(50, 130), random.Next(2, 6)),
                    // A fast cloud model: about 170 characters per second in uneven chunks.
                    "cloud" => (random.Next(25, 95), random.Next(4, 18)),
                    // A buffering proxy: about 55 characters per second, delivered twice a second.
                    _ => (random.Next(350, 650), random.Next(18, 38)),
                };
                received = Math.Min(answer.Length, received + characters);
                Deliver(answer[..received], live: true);
                nextArrival = now + interval;
                lastArrival = now;
            }
            else if (received == answer.Length && now >= lastArrival + 30)
                Deliver(answer, live: false);
            channel.Tick(now);
            if (channel.Backlog(now) > 1e-9) rates.Add((now, channel.Rate, channel.LagMs));
            var all = split ? pacers.Values.ToList() : [single];
            var weight = all.Sum(pacer => pacer.PlanAt(now).WeightAt(pacer.Revealed));
            if (weight < previousWeight - 1e-6) leaks.Add($"Reveal moved backwards at {now:F0} ms.");
            if (weight > previousWeight + 1e-6) steps.Add((now, weight - previousWeight));
            previousWeight = weight;
            var buffered = channel.Backlog(now);
            if (buffered <= 1e-9 && received < answer.Length) starvedSince ??= now;
            else if (starvedSince is { } since) { starved.Add((since, now)); starvedSince = null; }
            for (var block = 0; block < all.Count; block++)
            {
                if (block > 0 && all[block].Revealed > 0 && !all[block - 1].IsComplete)
                    order.Add($"Block {block} started before block {block - 1} was complete at {now:F0} ms.");
                var shown = all[block].RevealedText;
                if (checkedTexts.TryGetValue(all[block], out var known) && known == shown) continue;
                checkedTexts[all[block]] = shown;
                foreach (var leak in VisibleLeaks(shown)) leaks.Add($"{now:F0} ms: {leak}");
            }
            if (received == answer.Length && all.All(pacer => pacer.IsComplete)) break;
        }
        var final = split ? string.Concat(pacers.Values.Select(pacer => pacer.RevealedText)) : single.RevealedText;
        if (final != answer) leaks.Add("The final text differs from the source.");
        return new Simulation(steps, starved, lastArrival, now, previousWeight, leaks, order, blockCount, rates);
    }

    private static void AssertEven(Simulation result, string pattern)
    {
        Assert.True(result.Leaks.Count == 0, pattern + ": " + string.Join(" || ", result.Leaks.Take(4)));
        // The steady part: after the first second and while the model still writes.
        var from = result.Steps[0].Time + 1_500;
        var to = result.LastArrival;
        var windows = new List<double>();
        for (var start = from; start + 1_000 <= to; start += 1_000)
            windows.Add(result.Steps.Where(step => step.Time >= start && step.Time < start + 1_000).Sum(step => step.Weight));
        var mean = windows.Average();
        var deviation = Math.Sqrt(windows.Average(value => (value - mean) * (value - mean)));
        var variation = deviation / mean;
        var steady = result.Steps.Where(step => step.Time >= from && step.Time <= to).ToList();
        var largest = steady.Max(step => step.Weight);
        var gaps = steady.Zip(steady.Skip(1), (first, second) => second.Time - first.Time).ToList();
        // Shorter waits disappear in the rhythm of the words (a word every 150–300 ms at reading pace).
        var stalls = result.Starved.Count(stall => stall.Start >= from && stall.End - stall.Start > 250);
        var pace = result.Rates.Where(rate => rate.Time >= from && rate.Time <= to).Select(rate => rate.Rate).ToList();
        var paceMean = pace.Average();
        var paceVariation = Math.Sqrt(pace.Average(value => (value - paceMean) * (value - paceMean))) / paceMean;
        var lag = result.Rates.Where(rate => rate.Time >= from && rate.Time <= to).Max(rate => rate.Lag);
        var summary = $"{pattern}: pace {paceMean:F1}±{paceVariation:P0} (lag ≤ {lag:F0} ms), mean {mean:F1}/s, variation {variation:F2}, largest step {largest:F0}, "
            + $"longest gap {gaps.Max():F0} ms, stalls {stalls}, finished {result.Finished - result.LastArrival:F0} ms after the stream";
        // Variation over one-second windows includes that words are whole (a word every 150–300 ms).
        Assert.True(variation < 0.22 && paceVariation < 0.15, "Uneven pace. " + summary);
        Assert.True(largest <= 20, "A step showed more than a word or formula. " + summary);
        Assert.True(gaps.Max() <= 1_200, "The text stood still too long. " + summary);
        Assert.True(stalls <= 2, "The reader caught up with the model too often. " + summary);
        Assert.True(result.Finished - result.LastArrival < 2_500, "The end took too long. " + summary);
    }

    private static IEnumerable<int> Cuts(NativeRevealPlan plan)
    {
        for (var cut = plan.NextCut(0); cut > 0; cut = plan.NextCut(cut)) yield return cut;
    }

    /// <summary>What the renderer would show as literal markup for this displayed prefix.</summary>
    private static List<string> VisibleLeaks(string shown)
    {
        var leaks = new List<string>();
        foreach (var section in NativeStreamingMarkdown.ParseSections(shown))
        {
            if (section.Kind != NativeStreamingMarkdown.SectionKind.Paragraph) continue;
            if (section.Text.TrimStart().StartsWith('|')) leaks.Add("Table row as prose: " + section.Text);
            if (section.Text.Trim() is "•" or "#" or "##" or "-") leaks.Add("Bare marker: " + section.Text);
            var prefix = section.MathTokenPrefix.Length > 0 ? section.MathTokenPrefix : "NONE";
            foreach (var piece in NativeStreamingMarkdown.ParseMathInlines(section.Text, prefix).Where(piece => !piece.IsMath))
                if (piece.Text.Contains('$') || piece.Text.Contains("**", StringComparison.Ordinal) || piece.Text.Contains('`')
                    || piece.Text.Contains("\\frac", StringComparison.Ordinal) || piece.Text.Contains("](", StringComparison.Ordinal))
                    leaks.Add("Markup visible: " + piece.Text);
        }
        return leaks;
    }

    [Fact]
    public void RegistryReturnsTheStillMatchingShownPrefix()
    {
        var key = "registry-test:" + Guid.NewGuid();
        Assert.Equal(-1, NativeRevealRegistry.ShownPrefix(key, "Text"));
        NativeRevealRegistry.Record(key, "Bereits gezeigt");
        Assert.Equal("Bereits gezeigt".Length, NativeRevealRegistry.ShownPrefix(key, "Bereits gezeigt und neu"));
        Assert.Equal("Bereits ".Length, NativeRevealRegistry.ShownPrefix(key, "Bereits anders"));
    }

    [Fact]
    public void AnalysisOfALargeBlockStaysCheapEnoughForEveryDelta()
    {
        var block = string.Concat(Enumerable.Range(0, 120).Select(index =>
            $"Absatz {index} mit $a_{{{index}}} = \\frac{{b}}{{c}}$, **Fett** und `Code`.\n\n| A | B |\n|---|---|\n| {index} | x |\n\n"));
        Assert.True(block.Length > 8_000);
        NativeRevealSyntax.Analyze(block, live: true, quietMs: 0);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var run = 0; run < 10; run++) NativeRevealSyntax.Analyze(block, live: true, quietMs: 0);
        // The page delivers deltas every 80 ms; one analysis must stay a small fraction of that.
        Assert.True(clock.Elapsed.TotalMilliseconds / 10 < 20, $"Analysis took {clock.Elapsed.TotalMilliseconds / 10:F1} ms.");
    }
}
