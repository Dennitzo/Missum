using System.Text.Json;
using Missum.App.Controls;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Missum.App.Pages;

public sealed partial class NativeAssistantPage
{
    private async Task VerifyMarkdownHeadingSmokeAsync(JsonElement original)
    {
        const string source = "Einleitung.\n    ## Entropische Planck-Gravitation (EPT): Eine überprüfbare Theorie\n"
            + "    ### Ausgangspunkt\nDie Voraussetzungen werden erklärt.\n    #### Energie $E=mc^2$\n"
            + "```markdown\n## bleibt Quelltext\n```";
        var owner = Guid.NewGuid(); var answerId = Guid.NewGuid().ToString();
        var at = DateTimeOffset.UtcNow;
        var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
        snapshot["activeSessionId"] = JsonSerializer.SerializeToElement(owner);
        snapshot["chatMode"] = JsonSerializer.SerializeToElement("general");
        snapshot["isRunning"] = JsonSerializer.SerializeToElement(true);
        snapshot["runMessageId"] = JsonSerializer.SerializeToElement(answerId);
        snapshot["runStatus"] = JsonSerializer.SerializeToElement("Modell generiert");
        snapshot["generationState"] = JsonSerializer.SerializeToElement("tokenProgress");
        snapshot["generatedTokens"] = JsonSerializer.SerializeToElement(25);
        snapshot["contextUsed"] = JsonSerializer.SerializeToElement(1025);
        snapshot["generationUpdatedAt"] = JsonSerializer.SerializeToElement(at);
        snapshot["messages"] = JsonSerializer.SerializeToElement(new object[]
        {
            new { id = answerId, sessionId = owner, role = "assistant", content = source[..source.IndexOf("    ### Ausgangspunkt", StringComparison.Ordinal)],
                status = "streaming", createdAt = at, updatedAt = at },
        });
        try
        {
            _finishedSessions.Remove(owner);
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            RenderMessagesNow(); RefreshThinkingIndicators();
            // The answer is a list of text sections (one per paragraph or heading), in source order.
            NativeStreamingMarkdown[] Sections() => MessageBlockContents(answerId).OfType<NativeStreamingMarkdown>()
                .OrderBy(block => block.Tag is NativeSourceAnchor anchor ? anchor.Start : 0).ToArray();
            await WaitForNativeMathPreparationAsync(MessageBody(_messageViews[answerId].View));
            var answer = Sections().First(section => section.Children.OfType<TextBlock>().Any(text => Title(text).StartsWith("Entropische", StringComparison.Ordinal)));
            var headingBefore = answer.Children.OfType<TextBlock>().First(text => Title(text).StartsWith("Entropische", StringComparison.Ordinal));
            ApplyEvent("chat.delta", JsonSerializer.SerializeToElement(new
            {
                sessionId = owner, messageId = answerId, content = source,
            }));
            RenderMessagesNow(); RefreshThinkingIndicators();
            if (!Sections().Contains(answer) || !answer.Children.Contains(headingBefore))
                throw new InvalidOperationException("Streaming an indented heading rebuilt the unchanged answer heading.");
            await WaitForNativeMathPreparationAsync(MessageBody(_messageViews[answerId].View));
            VerifyHeadings(Sections());
            AssertChatCursorAbsent(LayoutRoot);
            await SaveMathPreviewAsync(LayoutRoot, "native-markdown-headings-preview.png");
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-markdown-headings-validation.json"),
                JsonSerializer.Serialize(new { passed = true, answerHeadings = true,
                    headingStreamRetainsControl = true, indentedModelDraft = true, mathHeadingTypeset = true, fencedCodePreserved = true }));
        }
        finally { ApplyEvent("state.snapshot", original); RenderMessagesNow(); }

        static string Title(TextBlock text) => string.Concat(text.Inlines.OfType<Run>().Select(run => run.Text));

        static void VerifyHeadings(IReadOnlyList<NativeStreamingMarkdown> sections)
        {
            // The same elements as one document: the answer's sections in order.
            var children = sections.SelectMany(section => section.Children).ToArray();
            if (children.Length != 6 || children[1] is not TextBlock heading || children[2] is not TextBlock subsection
                || children[4] is not NativeMathParagraph mathHeading)
                throw new InvalidOperationException("Scientific headings did not become separate native text/formula sections: "
                    + string.Join(", ", sections.Select(section => section.Children.Count)));
            var title = Title(heading);
            var subtitle = Title(subsection);
            if (title != "Entropische Planck-Gravitation (EPT): Eine überprüfbare Theorie" || subtitle != "Ausgangspunkt"
                || heading.FontSize != NativeStreamingMarkdown.SectionFontSize(2) || subsection.FontSize != NativeStreamingMarkdown.SectionFontSize(3)
                || mathHeading.FontSize != NativeStreamingMarkdown.SectionFontSize(4)
                || heading.FontWeight.Weight != Microsoft.UI.Text.FontWeights.SemiBold.Weight
                || subsection.FontWeight.Weight != Microsoft.UI.Text.FontWeights.SemiBold.Weight
                || heading.Foreground is not SolidColorBrush headingColor || mathHeading.Foreground is not SolidColorBrush mathColor
                || headingColor.Color != mathColor.Color)
                throw new InvalidOperationException("Headings retained hash markers or lost consistent native typography.");
            if (!mathHeading.TrailingInlines.OfType<InlineUIContainer>().Any(inline => inline.Child is NativeFormulaView { IsTypeset: true }))
                throw new InvalidOperationException("A mathematical heading lost its native KaTeX formula rendering.");
        }
    }
}
