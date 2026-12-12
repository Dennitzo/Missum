using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Missum.App.Controls;

/// <summary>
/// The conversation's content. After every arrangement of it — inside the layout pass, before the frame is drawn —
/// <see cref="Arranged"/> lets the page keep the reading position: a correction made there is part of the same frame
/// as the change that caused it (LayoutUpdated comes too late for that: a frame can be drawn before it is raised).
/// </summary>
public sealed class NativeConversationContent : Grid
{
    internal Action<Size>? Arranged { get; set; }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        Arranged?.Invoke(size);
        return size;
    }
}
