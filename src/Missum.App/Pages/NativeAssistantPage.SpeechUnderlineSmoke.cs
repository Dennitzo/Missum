using System.Text.Json;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Missum.App.Controls;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    /// <summary>
    /// Read-aloud mark in a paragraph with an inline formula (RichTextBlock) and in plain text
    /// (TextBlock): the text keeps its colors, only an accent underline marks the spoken text.
    /// </summary>
    private async Task VerifySpeechUnderlineSmokeAsync(JsonElement original)
    {
        if (!IsMessageFooterSmoke) throw new InvalidOperationException("Vorlese-Smoke erfordert das isolierte Testprofil.");
        const string mathSource = "Die Energie $E=mc^2$ bleibt erhalten, und der Impuls bleibt es ebenso.";
        const string plainSource = "Ein zweiter Absatz ohne Formel wird ebenfalls nur unterstrichen.";
        var owner = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow;
        var state = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        state["activeSessionId"] = JsonSerializer.SerializeToElement(owner);
        state["chatMode"] = JsonSerializer.SerializeToElement("general");
        state["messages"] = JsonSerializer.SerializeToElement(new[] { new { id = messageId, sessionId = owner, role = "assistant",
            content = mathSource + "\n\n" + plainSource, status = "completed", createdAt = at, updatedAt = at } });
        try
        {
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(state)); RenderMessagesNow();
            await Task.Delay(200, _lifetime.Token); await WaitForNativeMathPreparationAsync(LayoutRoot); UpdateLayout();
            var view = _messageViews[messageId.ToString()].View;
            // Every paragraph is its own section: the read-aloud mark is set where the paragraph lives.
            var sections = Descendants(view).OfType<NativeStreamingMarkdown>().ToArray();
            NativeStreamingMarkdown Section(int at) => sections.Last(section => section.Tag is NativeSourceAnchor anchor && anchor.Start <= at);
            int Local(int at) => at - ((NativeSourceAnchor)Section(at).Tag).Start;
            var markdown = Section(0);
            var accent = NativeThemeBrushes.ReadableAccent.Color;
            foreach (var (start, length, kind) in new[] { (0, mathSource.Length, "Formelabsatz"),
                (mathSource.Length + 2, plainSource.Length, "Textabsatz") })
            {
                foreach (var section in sections) section.ClearSpeechHighlight();
                Section(start).SetSpeechHighlight(Local(start), length);
                await Task.Delay(120, _lifetime.Token); UpdateLayout(); await Task.Delay(60, _lifetime.Token);
                var underlined = Descendants(view).OfType<Microsoft.UI.Xaml.FrameworkElement>()
                    .Where(static element => element is TextBlock or RichTextBlock)
                    .Select(element => (Element: element, Visual: ElementCompositionPreview.GetElementChildVisual(element) as ContainerVisual))
                    .Where(static item => item.Visual is { Children.Count: > 0 }).ToArray();
                if (underlined.Length != 1)
                    throw new InvalidOperationException($"Vorlesen im {kind}: {underlined.Length} unterstrichene Textelemente statt einem.");
                var lines = underlined[0].Visual!.Children.OfType<SpriteVisual>().ToArray();
                if (lines.Length == 0 || lines.Any(line => ((CompositionColorBrush)line.Brush).Color != accent || line.Size.Y > 3 || line.Size.X < 40))
                    throw new InvalidOperationException($"Vorlesen im {kind}: Die Unterstreichung fehlt oder hat nicht die Akzentfarbe.");
                var highlighters = underlined[0].Element switch
                {
                    TextBlock text => NativeTextFade.CountOthers(text.TextHighlighters),
                    RichTextBlock rich => NativeTextFade.CountOthers(rich.TextHighlighters),
                    _ => 0,
                };
                if (highlighters > 0) throw new InvalidOperationException($"Vorlesen im {kind} färbt den Text noch ein.");
                if (kind == "Formelabsatz" && underlined[0].Element is not RichTextBlock)
                    throw new InvalidOperationException("Der Formelabsatz wurde nicht als RichTextBlock unterstrichen.");
                // The underline ends with the text, not at the paragraph end or the block edge.
                if (lines.Max(static line => line.Offset.X + line.Size.X) > underlined[0].Element.ActualWidth + 16)
                    throw new InvalidOperationException($"Vorlesen im {kind}: Die Unterstreichung reicht über den Text hinaus.");
            }
            foreach (var section in sections) section.ClearSpeechHighlight();
            markdown.SetSpeechHighlight(0, mathSource.Length);
            await Task.Delay(120, _lifetime.Token); UpdateLayout();
            await SaveMathPreviewAsync(ConversationScroll, "native-speech-underline-math.png");
            foreach (var section in sections) section.ClearSpeechHighlight();
            await Task.Delay(60, _lifetime.Token);
            if (Descendants(view).OfType<Microsoft.UI.Xaml.FrameworkElement>()
                .Any(static element => ElementCompositionPreview.GetElementChildVisual(element) is ContainerVisual { Children.Count: > 0 }
                    && element is TextBlock or RichTextBlock))
                throw new InvalidOperationException("Die Unterstreichung bleibt nach dem Vorlesen stehen.");
        }
        finally { ApplyEvent("state.snapshot", original); RenderMessagesNow(); }
    }
}
