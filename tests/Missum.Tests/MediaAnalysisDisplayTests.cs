using System.Text.Json;
using Missum.App.Services;
using Missum.Core.Coding;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>Findings from the MissumDivided live run: chat image names and locked editor logs.</summary>
public sealed class MediaAnalysisDisplayTests
{
    private static ChatArtifact Original(string stepId, string uploadId, string fileName = "original.png") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "artifact-1", fileName, "image/png", new string('a', 64), 10,
            "media", DateTimeOffset.UtcNow, new Dictionary<string, string> { ["role"] = "original", ["sourceUploadId"] = uploadId }, stepId);

    [Fact]
    public void AnalyzedOriginalShowsTheFileNameImageInputLoaded()
    {
        var steps = new List<AssistantToolStep>
        {
            new("load", "image.input", "completed",
                InputJson: "{\"operation\":\"file\",\"path\":\"Saved/Screenshots/WindowsEditor/HighresScreenshot00003.png\"}",
                OutputJson: "{\"uploadId\":\"upload-3\",\"sourcePath\":\"C:\\\\P\\\\Saved\\\\Screenshots\\\\WindowsEditor\\\\HighresScreenshot00003.png\"}"),
            new("analyze", "media.analyze", "completed", InputJson: "{\"uploadId\":\"upload-3\"}",
                OutputJson: "{\"kind\":\"image\",\"primaryUpload\":{\"uploadId\":\"upload-3\",\"fileName\":\"HighresScreenshot00003.png\"}}"),
        };
        Assert.Equal("HighresScreenshot00003.png", AssistantArtifactOriginalResolver.DisplayFileName(Original("analyze", "upload-3"), steps));
    }

    [Fact]
    public void WithoutPrimaryUploadTheLoadingStepNamesTheImage()
    {
        var steps = new List<AssistantToolStep>
        {
            new("load", "image.input", "completed", InputJson: "{\"operation\":\"file\",\"path\":\"shots/view.png\"}",
                OutputJson: "{\"uploadId\":\"upload-7\"}"),
            new("analyze", "media.inspect", "completed", InputJson: "{\"uploadId\":\"upload-7\"}", OutputJson: "{\"kind\":\"image\"}"),
        };
        Assert.Equal("view.png", AssistantArtifactOriginalResolver.DisplayFileName(Original("analyze", "upload-7"), steps));
    }

    private static readonly string SeveralFiles = JsonSerializer.Serialize(new
    {
        kind = "mixed",
        analysis = "Das Modell sieht die Bilder und liest das Transkript direkt im Gespräch.",
        primaryUpload = new { uploadId = "upload-1", fileName = "haus.png" },
        files = new object[]
        {
            new { uploadId = "upload-1", name = "haus.png", kind = "image", sha256 = new string('b', 64), status = "completed" },
            new { uploadId = "upload-2", name = "baum.png", kind = "image", sha256 = new string('c', 64), status = "completed" },
            new { uploadId = "upload-3", name = "film.mp4", kind = "video", duration = "1:05", status = "completed", transcript = "[0:01] Hallo." },
            new { file = "fehlt.png", status = "failed", error = "Die Datei gibt es nicht." },
        },
    });

    [Fact]
    public void EachPictureOfSeveralFilesShowsItsOwnName()
    {
        var steps = new List<AssistantToolStep> { new("analyze", "media.analyze", "completed", OutputJson: SeveralFiles) };
        Assert.Equal("haus.png", AssistantArtifactOriginalResolver.DisplayFileName(Original("analyze", "upload-1"), steps));
        Assert.Equal("baum.png", AssistantArtifactOriginalResolver.DisplayFileName(Original("analyze", "upload-2"), steps));
    }

    [Fact]
    public void TheCardListsEveryFileWithItsTranscriptAndItsError()
    {
        var blocks = NativeToolResultFormatter.Receipt("media.analyze", JsonSerializer.SerializeToElement(new { }),
            JsonSerializer.Deserialize<JsonElement>(SeveralFiles), "completed").ToArray();
        Assert.Equal(["Dateien", "Medienanalyse", "Transkript · film.mp4"], blocks.Select(static block => block.Title));
        Assert.Equal("haus.png · Bild\nbaum.png · Bild\nfilm.mp4 · Video · 1:05\nfehlt.png · nicht ausgewertet: Die Datei gibt es nicht.", blocks[0].Text);
        Assert.Equal("[0:01] Hallo.", blocks[2].Text);
    }

    [Fact]
    public void AReviewMayRestOnAnyFileOfTheCall()
    {
        var now = DateTimeOffset.UtcNow;
        bool Receipt(string sha256) => MissumAiAssistantService.UnrealReviewHasVisionReceipt(
            JsonSerializer.SerializeToElement(new { visionReview = new { verdict = "verified", operationId = "edit-1", analyzedSha256 = sha256 } }),
            [
                new("capture", "unreal.view.capture", "completed", StartedAt: now, OutputJson: JsonSerializer.Serialize(new { operationId = "edit-1", sha256 })),
                new("analyze", "media.analyze", "completed", StartedAt: now.AddSeconds(1), OutputJson: SeveralFiles),
            ], now);
        Assert.True(Receipt(new string('c', 64)));
        Assert.False(Receipt(new string('d', 64)));
    }

    [Fact]
    public void OtherArtifactsKeepTheirOwnName()
    {
        var steps = new List<AssistantToolStep>
        {
            new("analyze", "media.analyze", "completed", OutputJson: "{\"primaryUpload\":{\"fileName\":\"shot.png\"}}"),
        };
        var named = Original("analyze", "upload-1", "plan.png");
        Assert.Equal("plan.png", AssistantArtifactOriginalResolver.DisplayFileName(named, steps));
        var unknown = Original("missing", "upload-1");
        Assert.Equal("original.png", AssistantArtifactOriginalResolver.DisplayFileName(unknown, steps));
    }

    [Fact]
    public async Task FileHeldOpenForWritingIsStillReadable()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("missum-shared-read").FullName, "Editor.log");
        try
        {
            await using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            await writer.WriteAsync("LogInit: started\n"u8.ToArray());
            await writer.FlushAsync();
            var bytes = await LocalCodingToolExecutor.ReadSharedAsync(path, CancellationToken.None);
            Assert.Equal("LogInit: started\n", System.Text.Encoding.UTF8.GetString(bytes));
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
