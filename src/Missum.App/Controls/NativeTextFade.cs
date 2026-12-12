using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Missum.App.Controls;

/// <summary>Receives what a streaming reveal newly shows: text ranges of a text element, or whole elements.</summary>
internal interface INativeRevealFade
{
    /// <param name="link">The hyperlink that contains these characters: its underline waits for the text.</param>
    void Text(IList<TextHighlighter> owner, int start, int length, Color color, Hyperlink? link = null);
    void Element(UIElement element);
}

/// <summary>
/// Fades newly revealed text in without touching the text itself. A TextHighlighter paints the new
/// characters' foreground on top of the unchanged runs: no run is split, nothing re-lays out, and the
/// highlighter disappears once the text has reached its own color. All fades share the display-synchronized
/// <see cref="NativeFrameClock"/> and a small set of pre-built alpha brushes. A step replaces the highlighter by one
/// with the next brush: only a change of the highlighter collection repaints the text on screen. Swapping the brush
/// of a highlighter in place, or changing the brush's color, repaints nothing until the text is laid out again, so
/// on a slow stream (no text following within the fade) a word stayed invisible and then appeared at once
/// (measured on screen captures by the slow-reveal smoke). The ease-in-out curve keeps a new word faint for a moment, so the reveal is clearly
/// seen as a soft wave behind the reading position. Formulas, display blocks, table rows and code cards fade
/// as whole elements on the compositor thread with the same duration and curve.
/// </summary>
internal static partial class NativeTextFade
{
    internal const double DurationMs = 800;
    internal const int Steps = 32;
    /// <summary>Text revealed within one frame shares one fade; each reveal step starts its own.</summary>
    internal const double PhraseWindowMs = 12;
    private static readonly List<Phrase> ActivePhrases = [];
    private static readonly Dictionary<Color, SolidColorBrush[]> Ramps = [];
    private static SolidColorBrush? _transparent;
    private static readonly Func<double, bool> FrameHandler = OnFrame;
    private static Windows.UI.ViewManagement.UISettings? _settings;
    private static bool? _animationsEnabled;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextHighlighter, object> FadeHighlighters = new();

    internal static double Now => NativeFrameClock.Now;

    /// <summary>True for a transient reveal-fade highlighter (selection and read-aloud never use these).</summary>
    internal static bool IsFade(TextHighlighter highlighter) => FadeHighlighters.TryGetValue(highlighter, out _);

    /// <summary>Highlighters of a text element other than running reveal fades.</summary>
    internal static int CountOthers(IList<TextHighlighter> highlighters) => highlighters.Count(highlighter => !IsFade(highlighter));

    /// <summary>Running text fades (smokes and diagnostics).</summary>
    internal static int ActiveCount => ActivePhrases.Count;

    /// <summary>Highlighters added since start (smokes and diagnostics).</summary>
    internal static long CreatedHighlighters { get; private set; }

    /// <summary>Elements faded since start (smokes and diagnostics).</summary>
    internal static long FadedElements { get; private set; }

    /// <summary>Smokes: fade regardless of the session's animation setting (a smoke may run over Remote Desktop).</summary>
    internal static bool ForceAnimations { get; set; }

    /// <summary>Smokes: behave as with Windows' "Animation effects" switched off.</summary>
    internal static bool DisableAnimations { get; set; }

    private static double _animationsCheckedAt = double.NegativeInfinity;

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    /// <summary>
    /// The reader's "Animation effects" choice as Windows stores it (UserPreferencesMask, bit 33 = client area
    /// animation). A Remote Desktop session switches the effective value off for the connection, whatever the reader
    /// chose; that is not a wish to see text pop in.
    /// </summary>
    private static bool StoredAnimationPreference()
    {
        try
        {
            using var desktop = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            return desktop?.GetValue("UserPreferencesMask") is not byte[] { Length: > 4 } mask || (mask[4] & 0x02) != 0;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    /// <summary>Windows' "Animation effects" setting; off means text simply appears.</summary>
    internal static bool AnimationsEnabled
    {
        get
        {
            if (DisableAnimations) return false;
            if (ForceAnimations) return true;
            // Connecting or leaving Remote Desktop changes the answer without a reliable event: look again now and then.
            if (Now - _animationsCheckedAt > 5_000) { _animationsEnabled = null; _animationsCheckedAt = Now; }
            if (_animationsEnabled is { } enabled) return enabled;
            try
            {
                _settings ??= new Windows.UI.ViewManagement.UISettings();
                _settings.AnimationsEnabledChanged -= OnAnimationsEnabledChanged;
                _settings.AnimationsEnabledChanged += OnAnimationsEnabledChanged;
                const int RemoteSession = 0x1000;
                _animationsEnabled = GetSystemMetrics(RemoteSession) != 0 ? StoredAnimationPreference() : _settings.AnimationsEnabled;
            }
            catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                _animationsEnabled = true;
            }
            return _animationsEnabled.Value;
        }
    }

    private static void OnAnimationsEnabledChanged(Windows.UI.ViewManagement.UISettings sender,
        Windows.UI.ViewManagement.UISettingsAnimationsEnabledChangedEventArgs args) => _animationsEnabled = null;

    /// <summary>One group of text that started to appear at the same moment.</summary>
    internal sealed class Phrase
    {
        internal double Start { get; init; }
        internal int Step { get; set; }
        internal List<TextFade> Texts { get; } = [];
        /// <summary>Restores what the fade suspended (link underlines) once the text has fully appeared.</summary>
        internal List<Action> Finished { get; } = [];
        internal bool IsOpen(double now) => now - Start < PhraseWindowMs;
    }

    /// <summary>
    /// A TextHighlighter tints glyphs, not decorations: hide a link's underline while its text fades in,
    /// so no bare line precedes the word.
    /// </summary>
    internal static void SuspendUnderline(Phrase phrase, Hyperlink link)
    {
        var previous = link.UnderlineStyle;
        if (previous == UnderlineStyle.None) return;
        link.UnderlineStyle = UnderlineStyle.None;
        phrase.Finished.Add(() => link.UnderlineStyle = previous);
    }

    internal sealed class TextFade(IList<TextHighlighter> owner, TextHighlighter highlighter, SolidColorBrush[] ramp, int start, int length)
    {
        internal IList<TextHighlighter> Owner { get; } = owner;
        internal TextHighlighter Highlighter { get; set; } = highlighter;
        internal SolidColorBrush[] Ramp { get; } = ramp;
        internal int Start { get; } = start;
        internal int Length { get; } = length;
    }

    private static TextHighlighter CreateHighlighter(int start, int length, SolidColorBrush foreground)
    {
        var highlighter = new TextHighlighter { Background = Transparent, Foreground = foreground };
        highlighter.Ranges.Add(new TextRange { StartIndex = start, Length = length });
        FadeHighlighters.AddOrUpdate(highlighter, Ramps);
        return highlighter;
    }

    /// <summary>Starts a phrase now; it advances with every display frame.</summary>
    internal static Phrase Begin()
    {
        var phrase = new Phrase { Start = Now, Step = 0 };
        ActivePhrases.Add(phrase);
        NativeFrameClock.Subscribe(FrameHandler);
        return phrase;
    }

    /// <summary>Fades the characters [start, start + length) of a TextBlock or RichTextBlock from transparent to <paramref name="color"/>.</summary>
    internal static void AddText(Phrase phrase, IList<TextHighlighter> owner, int start, int length, Color color)
    {
        if (length <= 0 || start < 0) return;
        var ramp = RampFor(color);
        var highlighter = CreateHighlighter(start, length, ramp[Math.Clamp(phrase.Step, 0, Steps)]);
        owner.Add(highlighter);
        phrase.Texts.Add(new TextFade(owner, highlighter, ramp, start, length));
        CreatedHighlighters++;
    }

    /// <summary>Removes every running text fade of one text element, e.g. when its text was rewritten.</summary>
    internal static void Cancel(IList<TextHighlighter> owner)
    {
        foreach (var phrase in ActivePhrases)
            for (var index = phrase.Texts.Count - 1; index >= 0; index--)
            {
                var fade = phrase.Texts[index];
                if (!ReferenceEquals(fade.Owner, owner)) continue;
                fade.Owner.Remove(fade.Highlighter);
                phrase.Texts.RemoveAt(index);
            }
    }

    /// <summary>Fades an element (formula, display block, table row) as one unit on the compositor.</summary>
    internal static void FadeElement(UIElement element)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var animation = compositor.CreateScalarKeyFrameAnimation();
            // The same ease-in-out as the text ramp (close to smoothstep).
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f));
            animation.InsertKeyFrame(0f, 0f);
            animation.InsertKeyFrame(1f, 1f, easing);
            animation.Duration = TimeSpan.FromMilliseconds(DurationMs);
            visual.StartAnimation(nameof(Visual.Opacity), animation);
            FadedElements++;
        }
        catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // A visual that cannot animate simply appears.
        }
    }

    /// <summary>Pre-built brushes from transparent to the full text color, eased in and out (smoothstep).</summary>
    internal static SolidColorBrush[] RampFor(Color color)
    {
        if (Ramps.TryGetValue(color, out var ramp)) return ramp;
        ramp = new SolidColorBrush[Steps + 1];
        for (var step = 0; step <= Steps; step++)
        {
            var progress = (double)step / Steps;
            var eased = progress * progress * (3 - 2 * progress);
            ramp[step] = new SolidColorBrush(Color.FromArgb((byte)Math.Round(color.A * eased), color.R, color.G, color.B));
        }
        if (Ramps.Count > 32) Ramps.Clear();
        Ramps[color] = ramp;
        return ramp;
    }

    private static SolidColorBrush Transparent => _transparent ??= new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private static bool OnFrame(double now)
    {
        Advance(now);
        return ActivePhrases.Count > 0;
    }

    /// <summary>Steps every phrase to the current time; finished phrases hand the text back to its own color.</summary>
    internal static void Advance(double now)
    {
        for (var index = ActivePhrases.Count - 1; index >= 0; index--)
        {
            var phrase = ActivePhrases[index];
            var step = Math.Clamp((int)((now - phrase.Start) / (DurationMs / Steps)), 0, Steps);
            if (step == phrase.Step && step < Steps) continue;
            phrase.Step = step;
            foreach (var fade in phrase.Texts)
            {
                // A new highlighter per step: the collection change is what repaints the text on screen.
                fade.Owner.Remove(fade.Highlighter);
                if (step >= Steps) continue;
                fade.Highlighter = CreateHighlighter(fade.Start, fade.Length, fade.Ramp[step]);
                fade.Owner.Add(fade.Highlighter);
            }
            if (step >= Steps)
            {
                foreach (var finished in phrase.Finished) finished();
                ActivePhrases.RemoveAt(index);
            }
        }
    }
}
