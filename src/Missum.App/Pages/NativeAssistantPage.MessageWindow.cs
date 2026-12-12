namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    // Every step of a message is a section of its virtualized panel; older steps that the server has not sent yet are
    // loaded by the panel's first section ("earlierBlocks", LoadEarlierToolBlocksAsync). No client-side step window.
    private double _lastConversationOffset;

    private bool LoadMessageBlocksOnUpwardScroll()
    {
        if (LoadPromptTimelineGapNearViewport()) return true;
        _lastConversationOffset = ConversationScroll.VerticalOffset;
        return false;
    }
}
