using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

/// <summary>Calls and hints from before image.input became a part of media.analyze, and calls that are worked off together.</summary>
public sealed class MediaToolCallsTests
{
    private static LmToolCall Call(string name, string arguments, string id = "call") => new(id, name, JsonSerializer.Deserialize<JsonElement>(arguments));

    [Theory]
    [InlineData("""{"operation":"file","path":"bilder/a.png"}""", "bilder/a.png")]
    [InlineData("""{"operation":"files","paths":["a.png","b.mp4"]}""", "a.png|b.mp4")]
    [InlineData("""{"operation":"capture","windowId":"window-1a2b"}""", "window:window-1a2b")]
    [InlineData("""{"operation":"windows"}""", "window:")]
    [InlineData("""{"operation":"file"}""", "")]
    public void AFormerImageInputCallMeansTheSameFiles(string arguments, string files)
    {
        foreach (var name in new[] { WorkspaceTools.ImageInput, ModelRuntimeClient.ToTransportToolName(WorkspaceTools.ImageInput) })
        {
            var current = MediaToolCalls.Current(Call(name, arguments));
            Assert.Equal(("call", MediaFiles.ToolName), (current.Id, current.Name));
            Assert.Equal(files, string.Join('|', MediaFiles.Orders(current.Arguments).Select(static order => order.File)));
        }
        var other = Call("web.search", arguments);
        Assert.Same(other, MediaToolCalls.Current(other));
    }

    [Fact]
    public void CallsThatFollowEachOtherBecomeOneWithTheQuestionOfEach()
    {
        LmToolCall[] calls =
        [
            Call("web.search", """{"query":"x"}""", "0"),
            Call(MediaFiles.ToolName, """{"prompt":"Welche Farbe?","files":["a.png",{"file":"b.mp4","start":5,"end":9,"prompt":"Wer spricht?"}]}""", "1"),
            Call(MediaFiles.ToolName, """{"uploadId":"upload-1"}""", "2"),
            Call(MediaFiles.ToolName, """{"prompt":"Ist es scharf?","files":[{"file":"c.png","reference":true}]}""", "3"),
            Call(MediaFiles.ToolName, """{"prompt":"Ohne Datei"}""", "4"),
            Call(MediaFiles.ToolName, """{"files":["d.png"]}""", "5"),
        ];

        var (merged, joined) = MediaToolCalls.Join(calls, 1);

        Assert.Equal("1", merged.Id);
        Assert.Equal(["2", "3"], joined.Select(static call => call.Id));
        Assert.Null(MediaFiles.Question(merged.Arguments));
        Assert.Equal([new("a.png", "Welche Farbe?"), new("b.mp4", "Welche Farbe? Wer spricht?", 5, 9), new("upload-1"), new("c.png", "Ist es scharf?", Reference: true)],
            MediaFiles.Orders(merged.Arguments));
        // One question for all of them stays the question of the call.
        var same = MediaToolCalls.Join([Call(MediaFiles.ToolName, """{"prompt":"Was ist da?","file":"a.png"}"""), Call(MediaFiles.ToolName, """{"question":"Was ist da?","file":"b.png"}""")], 0).Call;
        Assert.Equal("Was ist da?", MediaFiles.Question(same.Arguments));
        Assert.All(MediaFiles.Orders(same.Arguments), static order => Assert.Null(order.Prompt));
        // Another tool or a call without a file is no part of it.
        foreach (var index in new[] { 0, 4, 5 }) Assert.Equal(calls[index], MediaToolCalls.Join(calls, index).Call);
        Assert.Empty(MediaToolCalls.Join(calls, 4).Joined);
    }

    [Theory]
    [InlineData("danach image.input und media.analyze und den Befund mit visionReview melden.", "danach media.analyze und den Befund mit visionReview melden.")]
    [InlineData("Das Bild mit image.input und media.analyze prüfen und den Befund über blender.status", "Das Bild mit media.analyze prüfen und den Befund über blender.status")]
    [InlineData("""{"loadTool":"image.input"}""", """{"loadTool":"media.analyze"}""")]
    [InlineData("image.input mit operation=file und diesem imagePath aufrufen und die erhaltene uploadId direkt an media.analyze mit der konkreten Nutzeranforderung übergeben.",
        "media.analyze mit diesem imagePath und der konkreten Nutzeranforderung aufrufen.")]
    [InlineData("image.input mit operation=file und diesem imagePath aufrufen und die erhaltene uploadId direkt an media.analyze mit der konkreten Nutzeranforderung \\u00FCbergeben.",
        "media.analyze mit diesem imagePath und der konkreten Nutzeranforderung aufrufen.")]
    [InlineData("Aufnahme → image.input → media.analyze", "Aufnahme → media.analyze")]
    [InlineData("image.input \\u2192 media.analyze", "media.analyze")]
    [InlineData("Dann image.input, media.analyze und Befund an blender.status.", "Dann media.analyze und Befund an blender.status.")]
    [InlineData("Als Rückfall steht die Fensteraufnahme über image.input offen.", "Als Rückfall steht die Fensteraufnahme über media.analyze (window:<Titel>) offen.")]
    [InlineData("imagePath mit image.input laden und mit media.analyze fragen.", "imagePath mit media.analyze fragen.")]
    [InlineData("Dieses Bild mit image.input laden, mit media.analyze prüfen und den Befund an unreal.status als visionReview melden.",
        "Dieses Bild mit media.analyze prüfen und den Befund an unreal.status als visionReview melden.")]
    [InlineData("Ersatz: image.input operation=windows und capture mit der Fensterkennung des Editors.", "Ersatz: media.analyze mit window:<Titel>.")]
    [InlineData("Nutze die Fensteraufnahme über image.input mit der Fensterkennung des Editors.", "Nutze die Fensteraufnahme über media.analyze mit window:<Titel>.")]
    [InlineData("Bilder mit image.input (imagePath) laden und mit media.analyze prüfen.", "Bilder mit media.analyze (imagePath) prüfen.")]
    [InlineData("Das PNG mit image.input (operation=file) laden, genau diesen Upload mit media.analyze prüfen", "Das PNG mit media.analyze prüfen")]
    [InlineData("Ohne Hinweis bleibt der Text.", "Ohne Hinweis bleibt der Text.")]
    public void HintsOfProgramIntegrationsNameThePresentTool(string hint, string expected) => Assert.Equal(expected, MediaToolCalls.Present(hint));

    [Fact]
    public void AnOlderHistoryReadsWithThePresentToolAndKeepsItsResults()
    {
        var call = new LmChatMessage("assistant", "Ich sehe nach.", ToolCalls: [Call("web.search", "{}", "1"), Call(WorkspaceTools.ImageInput, """{"operation":"file","path":"a.png"}""", "2")]);
        var result = new LmChatMessage("tool", """{"instruction":"Rufe jetzt media.analyze nach image.input auf."}""", ToolCallId: "2");

        var present = MediaToolCalls.Present(call);

        Assert.Equal(["web.search", MediaFiles.ToolName], present.ToolCalls!.Select(static item => item.Name));
        Assert.Equal(("Ich sehe nach.", "2"), (present.Content, present.ToolCalls![1].Id));
        Assert.Same(result, MediaToolCalls.Present(result));
        Assert.Equal("Bilder mit media.analyze ansehen.", MediaToolCalls.Present(new LmChatMessage("system", "Bilder mit image.input und media.analyze ansehen.")).Content);
        var user = new LmChatMessage("user", "Was macht image.input?");
        Assert.Same(user, MediaToolCalls.Present(user));
    }
}
