using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Missum.App.Controls;

/// <summary>
/// The conversation's message cards. Like <see cref="NativeConversationContent"/> it reports every arrangement, inside
/// the layout pass: cards can move against each other while the content as a whole keeps its size (one grows as another
/// shrinks), and then only this panel is arranged again.
/// </summary>
public sealed class NativeMessagesPanel : StackPanel
{
    internal Action? Arranged { get; set; }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        Arranged?.Invoke();
        return size;
    }
}
