using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Controls;

/// <summary>
/// One display-synchronized clock for streaming animations: subscribers run once per rendered frame
/// (CompositionTarget.Rendering), so text steps and fades land on vsync instead of on a coarse timer.
/// A slow fallback timer keeps time moving while the window does not render (minimized, hidden smoke runs).
/// It is subscribed only while something animates.
/// </summary>
internal static class NativeFrameClock
{
    private const double FallbackMs = 1000.0 / 30;
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly List<Func<double, bool>> Subscribers = [];
    private static bool _rendering;
    private static DispatcherQueueTimer? _fallback;
    private static double _lastFrame = double.NegativeInfinity;

    internal static double Now => Clock.Elapsed.TotalMilliseconds;

    /// <summary>Frames delivered since start (diagnostics).</summary>
    internal static long Frames { get; private set; }

    /// <summary>Runs <paramref name="frame"/> every frame until it returns false. Subscribing twice has no effect.</summary>
    internal static void Subscribe(Func<double, bool> frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!Subscribers.Contains(frame)) Subscribers.Add(frame);
        if (!_rendering)
        {
            try
            {
                CompositionTarget.Rendering += OnRendering;
                _rendering = true;
            }
            catch (Exception exception) when (exception is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                // Without a XAML frame source the fallback timer drives the frames.
            }
        }
        if (_fallback is null)
        {
            if (DispatcherQueue.GetForCurrentThread() is not { } queue) return;
            _fallback = queue.CreateTimer();
            _fallback.Interval = TimeSpan.FromMilliseconds(FallbackMs);
            _fallback.IsRepeating = true;
            _fallback.Tick += (_, _) => { if (Now - _lastFrame > FallbackMs * 1.4) Frame(); };
        }
        if (!_fallback.IsRunning) _fallback.Start();
    }

    private static void OnRendering(object? sender, object args) => Frame();

    private static void Frame()
    {
        var now = Now;
        _lastFrame = now;
        Frames++;
        foreach (var frame in Subscribers.ToArray())
        {
            bool keep;
            try { keep = frame(now); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                keep = false;
            }
            if (!keep) Subscribers.Remove(frame);
        }
        if (Subscribers.Count > 0) return;
        if (_rendering)
        {
            CompositionTarget.Rendering -= OnRendering;
            _rendering = false;
        }
        _fallback?.Stop();
    }
}
