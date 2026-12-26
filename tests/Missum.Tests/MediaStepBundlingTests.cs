using System.Text.Json;
using Missum.App.Pages;
using Missum.App.Services;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>Media steps that follow each other are one step of the chat with all its files.</summary>
public sealed class MediaStepBundlingTests
{
    private static readonly string[] Recordings = ["medien/film.mp4", "medien/ton.wav"];

    /// <summary>A step as the chat gets it: its header, but neither input nor output.</summary>
    private static JsonElement Step(string id, string tool, object? input = null, object? output = null, string status = "completed", int offset = 0, bool deferred = true)
    {
        var step = new AssistantToolStep(id, tool, status, InputJson: JsonSerializer.Serialize(input ?? new { }),
            OutputJson: output is null ? null : JsonSerializer.Serialize(output), ContentOffset: offset);
        return JsonSerializer.SerializeToElement(deferred
            ? step with { DisplayHeader = AssistantToolStepHeaders.Create(step), InputJson = null, OutputJson = null, DetailsDeferred = true } : step, JsonSerializerOptions.Web);
    }

    private static JsonElement Load(string name, int offset = 0) => Step("load-" + name, "image.input", new { operation = "file", path = "bilder/" + name },
        new { source = "file", uploadId = "upload-" + name[0] }, offset: offset);

    private static JsonElement Look(string name, int offset = 0, bool deferred = true) => Step("look-" + name, "media.analyze", new { uploadId = "upload-" + name[0] },
        new { analysis = "Befund zu " + name, primaryUpload = new { uploadId = "upload-" + name[0], fileName = name } }, offset: offset, deferred: deferred);

    private static JsonElement Thought(string text) => JsonSerializer.SerializeToElement(new
        { id = "thought-" + text.Length, tool = "assistant.reasoning", status = "completed", contentOffset = 0, detail = text });

    private static string Text(JsonElement step, string name) => step.GetProperty(name).GetString()!;

    [Fact]
    public void PicturesLoadedAndLookedAtOneByOneAreOneStep()
    {
        JsonElement[] steps = [Load("a.png"), Look("a.png"), Thought(""), Load("b.png"), Look("b.png"), Load("c.png"), Load("d.png"), Look("c.png"), Look("d.png")];

        var joined = Assert.Single(MediaStepBundling.Bundle(steps, ""));

        Assert.Equal(("look-a.png", "media.analyze", "completed", "4 Dateien: a.png, b.png, c.png …"),
            (Text(joined, "id"), Text(joined, "tool"), Text(joined, "status"), Text(joined, "summary")));
        Assert.Equal(Text(joined, "summary"), Text(joined.GetProperty("displayHeader"), "summary"));
        Assert.True(MediaStepBundling.IsJoined(joined));
        Assert.Equal(8, MediaStepBundling.MissingDetails(joined).Length);

        // The details of its steps arrive one by one; the common step is complete with the last of them.
        Assert.Equal(JsonValueKind.Undefined, MediaStepBundling.WithDetails(joined, Look("x.png")).ValueKind);
        foreach (var name in new[] { "a.png", "b.png", "c.png", "d.png" })
        {
            joined = MediaStepBundling.WithDetails(joined, Look(name, deferred: false));
            joined = MediaStepBundling.WithDetails(joined, Step("load-" + name, "image.input", new { operation = "file", path = name }, new { }, deferred: false));
        }
        Assert.Empty(MediaStepBundling.MissingDetails(joined));
        Assert.False(joined.GetProperty("detailsDeferred").GetBoolean());
        Assert.Equal("4 Dateien: a.png, b.png, c.png …", Text(joined, "summary"));
        Assert.Equal(["look-a.png", "look-b.png", "look-c.png", "look-d.png"], MediaStepBundling.Shown(joined).Select(static part => Text(part, "id")));
    }

    [Fact]
    public void WhatTheReaderSeesBetweenTwoStepsKeepsThemApart()
    {
        const string content = "Erst das Haus. Dann der Wald.";
        Assert.Equal(["look-a.png", "look-b.png"], Shown([Look("a.png"), Look("b.png", offset: 14)], content));
        Assert.Equal(["look-a.png"], Shown([Look("a.png"), Look("b.png")], content));
        Assert.Equal(["look-a.png", "read", "look-b.png"], Shown([Look("a.png"), Step("read", "coding.read"), Look("b.png")], ""));

        // A thought is something to read only while the chat shows thoughts.
        JsonElement[] thinking = [Look("a.png"), Thought("Jetzt das zweite Bild."), Look("b.png")];
        Assert.Equal(["look-a.png"], Shown(thinking, ""));
        Assert.Equal(["look-a.png", "thought-22", "look-b.png"], Shown(thinking, "", showReasoning: true));
        // After the last step it is the current work of the model and stays.
        Assert.Equal(["look-a.png", "thought-10"], Shown([Look("a.png"), Look("b.png"), Thought("Und fertig")], ""));

        static string[] Shown(JsonElement[] steps, string content, bool showReasoning = false) =>
            [.. MediaStepBundling.Bundle(steps, content, showReasoning).Select(static step => Text(step, "id"))];
    }

    [Fact]
    public void LoadingFilesForAStepHasNoRowOfItsOwn()
    {
        var load = Step("load", "image.input", new { operation = "files", paths = Recordings }, new { source = "files" });
        var look = Step("look", "media.analyze", new { files = Recordings }, new { files = Recordings.Select(static file => new { file, status = "completed" }) });

        // A single analysis stays the stored step itself.
        var single = Assert.Single(MediaStepBundling.Bundle([load, look], ""));
        Assert.Equal(look.GetRawText(), single.GetRawText());
        Assert.Equal("2 Dateien: film.mp4, ton.wav", Text(single.GetProperty("displayHeader"), "summary"));
        Assert.Equal(["look"], MediaStepBundling.MissingDetails(single));
        Assert.Empty(MediaStepBundling.Bundle([load], ""));

        // An older chat that only loaded files keeps showing that.
        Assert.Equal(["load-a.png", "load-b.png"], MediaStepBundling.Bundle([Load("a.png"), Load("b.png")], "").Select(static step => Text(step, "id")));
    }

    [Fact]
    public void TheCommonStepRunsUntilItsLastPartAndNamesFailures()
    {
        var running = Step("look-b", "media.analyze", new { files = Recordings }, status: "running");
        var failed = Step("look-c", "media.analyze", new { files = new[] { new { file = "weg.png" } } }, new { error = "Die Datei fehlt." }, "failed");

        Assert.Equal(("running", "3 Dateien: a.png, film.mp4, ton.wav"), State([Look("a.png"), running]));
        Assert.Equal(("completed", "2 Dateien: a.png, weg.png · 1 fehlgeschlagen"), State([Look("a.png"), failed]));
        Assert.Equal(("failed", "weg.png"), State([failed, Step("look-d", "media.analyze", new { files = new[] { new { file = "weg.png" } } }, status: "failed")]));

        // A picture that could not even be loaded is part of the details.
        var lost = Step("load-lost", "image.input", new { operation = "file", path = "weg.png" }, new { error = "Die Datei fehlt." }, "failed");
        var joined = Assert.Single(MediaStepBundling.Bundle([lost, Look("a.png")], ""));
        Assert.Equal(["load-lost", "look-a.png"], MediaStepBundling.Shown(joined).Select(static part => Text(part, "id")));

        static (string, string) State(JsonElement[] steps) =>
            Assert.Single(MediaStepBundling.Bundle(steps, "")) is var joined ? (Text(joined, "status"), Text(joined, "summary")) : default;
    }

    [Fact]
    public void TheFilesOfAllPartsStandUnderTheCommonStepOnce()
    {
        var message = JsonSerializer.SerializeToElement(new { role = "assistant", status = "completed" });
        JsonElement[] steps = [Load("a.png"), Look("a.png"), Load("b.png"), Look("b.png"), Step("paint", "image.generate")];
        JsonElement[] files = [File("1", "a.png", "look-a.png"), File("2", "b.png", "look-b.png"), File("3", "a.png", "look-b.png"), File("4", "neu.png", "paint")];

        var blocks = NativeAssistantPage.BuildLogicalBlocks(message, "", steps, files, false, []);

        Assert.Equal(["tool:look-a.png", "artifacts:step:look-a.png", "tool:paint", "artifacts:step:paint"],
            blocks.Select(static block => block.Key).Where(static key => key.StartsWith("tool:", StringComparison.Ordinal) || key.StartsWith("artifacts", StringComparison.Ordinal)));
        Assert.Equal(["1", "2"], blocks.Single(static block => block.Key == "artifacts:step:look-a.png").Artifacts!.Select(static file => Text(file, "id")));

        static JsonElement File(string id, string name, string stepId) =>
            JsonSerializer.SerializeToElement(new { id, fileName = name, sha256 = "hash of " + name, stepId });
    }
}
