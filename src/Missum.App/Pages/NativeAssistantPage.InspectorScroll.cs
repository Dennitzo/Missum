using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private static readonly TimeSpan InspectorScrollIndicatorIdle = TimeSpan.FromMilliseconds(1500);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _inspectorScrollTimer;

    /// <summary>
    /// The scroll bar of the right sidebar appears only while the user interacts with the sidebar and goes away after
    /// a short pause. The ScrollViewer's own indicator comes back with every change of its content, so during a run
    /// (working plan, sources, changes) it never left.
    /// </summary>
    private void InitialiseInspectorScrollIndicator()
    {
        _inspectorScrollTimer = DispatcherQueue.CreateTimer();
        _inspectorScrollTimer.IsRepeating = false;
        _inspectorScrollTimer.Interval = InspectorScrollIndicatorIdle;
        _inspectorScrollTimer.Tick += (_, _) => SetInspectorScrollIndicator(false);
        var interaction = new PointerEventHandler((_, _) => OnInspectorScrollInteraction());
        // Handled events too: the ScrollViewer consumes the wheel, the thumb the press and the drag.
        foreach (var routed in new[] { UIElement.PointerMovedEvent, UIElement.PointerWheelChangedEvent, UIElement.PointerPressedEvent })
            Inspector.AddHandler(routed, interaction, true);
        Inspector.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, _) => OnInspectorScrollInteraction()), true);
        Inspector.PointerExited += (_, _) => { if (_inspectorScrollTimer is { } timer && !_disposed) { timer.Stop(); timer.Start(); } };
    }

    private void OnInspectorScrollInteraction()
    {
        if (_disposed || _inspectorScrollTimer is not { } timer) return;
        SetInspectorScrollIndicator(true);
        timer.Stop();
        timer.Start();
    }

    private void SetInspectorScrollIndicator(bool visible)
    {
        if (_disposed) return;
        var wanted = visible ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        if (InspectorScroll.VerticalScrollBarVisibility != wanted) InspectorScroll.VerticalScrollBarVisibility = wanted;
    }

    internal bool InspectorScrollIndicatorVisible => InspectorScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto;
}
