using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Missum.Tests;

public sealed class WorkspaceToolServiceTests
{
    [Theory]
    [InlineData("plot.png", "image/png")]
    [InlineData("szene.mp4", "video/mp4")]
    public async Task FileUploadUsesFrozenGatewayAndReturnsExactSourceIdentity(string name, string mediaType)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Path.Combine(environment.Directory, "workspace");
        Directory.CreateDirectory(workspace);
        var path = Path.Combine(workspace, name);
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
        await File.WriteAllBytesAsync(path, bytes);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var observed = new List<Uri>();
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        await settings.UpdateAsync(value => value with { MissumAiServerUrl = "http://changed-gateway.invalid:1111" });
        using var connection = new MissumAiConnectionService(settings, NullLogger<MissumAiConnectionService>.Instance,
            () => new UploadHandler(observed, sha, bytes.Length, mediaType));
        var proposal = new ToolProposal("image-source", "science-run", WorkspaceTools.ImageInput,
            JsonSerializer.SerializeToElement(new { operation = "file", path = name }),
            ToolRiskClass.ReadOnly, "Plot laden", DateTimeOffset.UtcNow.AddMinutes(1));
        var result = JsonSerializer.SerializeToElement(await new WorkspaceToolService(connection).ExecuteAsync(proposal,
            workspace, null, gatewayOverride: new("http://frozen-gateway.invalid:2222")));
        Assert.NotEmpty(observed);
        Assert.All(observed, uri => Assert.Equal("frozen-gateway.invalid:2222", uri.Authority));
        // A single file of an older chat is loaded like a list with one entry.
        var file = Assert.Single(result.GetProperty("files").EnumerateArray());
        Assert.Equal((name, mediaType, sha), (file.GetProperty("path").GetString(), file.GetProperty("mediaType").GetString(), file.GetProperty("sha256").GetString()));
        Assert.Equal((Path.GetFullPath(path), name), (file.GetProperty("sourcePath").GetString(), file.GetProperty("projectPath").GetString()));
    }

    [Fact]
    public void AWindowIsFoundByItsTitleAndAnyOtherNameListsTheOpenOnes()
    {
        DesktopCaptureTarget[] open =
        [
            new("monitor-1", DesktopCaptureTargetKind.Monitor, "Bildschirm mit Rechner", 0, 0, 100, 100),
            Window("window-1", "Rechner"), Window("window-2", "Notizen – Rechner erklärt"), Window("window-3", "Notizen – Einkauf"),
        ];
        Assert.Equal("window-1", WorkspaceToolService.FindWindow(open, "rechner").Id);
        Assert.Equal("window-2", WorkspaceToolService.FindWindow(open, " „erklärt“ ").Id);
        Assert.Equal("window-3", WorkspaceToolService.FindWindow(open, "window-3").Id);
        Assert.Contains("„Notizen – Rechner erklärt“ (window-2), „Notizen – Einkauf“ (window-3)", Message(open, "Notizen"), StringComparison.Ordinal);
        Assert.StartsWith("Kein offenes Fenster passt", Message(open, "Karte"), StringComparison.Ordinal);
        Assert.StartsWith("Offene Fenster: „Rechner“ (window-1)", Message(open, ""), StringComparison.Ordinal);
        Assert.Contains("kein Programmfenster offen", Message(open[..1], "Rechner"), StringComparison.Ordinal);

        static DesktopCaptureTarget Window(string id, string title) => new(id, DesktopCaptureTargetKind.Window, DesktopCaptureTarget.WindowLabel + title, 0, 0, 100, 100);
        static string Message(DesktopCaptureTarget[] open, string title) =>
            Assert.Throws<InvalidOperationException>(() => WorkspaceToolService.FindWindow(open, title)).Message;
    }

    [Fact]
    public async Task SeveralMediaFilesLoadTogetherAndOneThatFailsStopsNone()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace", "medien")).Parent!.FullName;
        byte[] bytes = [1, 2, 3, 4];
        foreach (var name in new[] { "bild.png", "film.mp4", "ton.mp3", "notiz.txt" }) await File.WriteAllBytesAsync(Path.Combine(workspace, "medien", name), bytes);
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        using var connection = new MissumAiConnectionService(settings, NullLogger<MissumAiConnectionService>.Instance,
            () => new UploadHandler([], Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, mediaType: null));
        string[] paths = ["medien/bild.png", @"medien\film.mp4", "medien/ton.mp3", "medien/fehlt.png", "medien/notiz.txt", "../aussen.png",
            "medien/fillm.mp4", "medien/ton.wav", "keiner/film.mp4"];
        var proposal = new ToolProposal("media-files", "run", WorkspaceTools.ImageInput, MediaFiles.LoadArguments(paths),
            ToolRiskClass.ReadOnly, "Dateien laden", DateTimeOffset.UtcNow.AddMinutes(1));

        var result = JsonSerializer.SerializeToElement(await new WorkspaceToolService(connection).ExecuteAsync(proposal,
            workspace, null, gatewayOverride: new("http://frozen-gateway.invalid:2222")), MissumAiProtocol.CreateJsonOptions());

        var loaded = MediaFiles.ReadLoaded(result);
        Assert.Equal(paths, loaded.Select(static file => file.Path));
        Assert.All(loaded.Take(3), static file => Assert.True(file.UploadId is not null && file.Error is null, file.Error));
        Assert.All(loaded.Skip(3), static file => Assert.True(file.UploadId is null && !string.IsNullOrWhiteSpace(file.Error)));
        Assert.Equal(["image/png", "video/mp4", "audio/mpeg"], result.GetProperty("files").EnumerateArray().Take(3).Select(static file => file.GetProperty("mediaType").GetString()));
        Assert.Equal(("medien/film.mp4", Path.Combine(workspace, "medien", "film.mp4")), (loaded[1].ProjectPath, loaded[1].SourcePath));
        // A misspelt name or another extension names the file that is there.
        const string missing = "Die Datei gibt es nicht.";
        Assert.Equal((missing, missing + " Ähnlich heißt in diesem Ordner: film.mp4.", missing + " Ähnlich heißt in diesem Ordner: ton.mp3.", missing),
            (loaded[3].Error, loaded[6].Error, loaded[7].Error, loaded[8].Error));
    }

    [Fact]
    public async Task OutsideFileAndWindowCaptureAreNotClaimedAsProjectPlots()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var root = Path.Combine(environment.Directory, "workspace");
        Directory.CreateDirectory(root);
        var outside = Path.Combine(environment.Directory, "outside.png");
        Assert.False(WorkspaceToolService.ImageSourceIdentity(outside, root, temporary: false).FromWorkspace);
        var captured = WorkspaceToolService.ImageSourceIdentity(Path.Combine(root, "capture.png"), root, temporary: true);
        Assert.False(captured.FromWorkspace);
        Assert.Null(captured.SourcePath);
    }

    private sealed class UploadHandler(List<Uri> observed, string sha, int length, string? mediaType) : HttpMessageHandler
    {
        private const string Id = "upload-0123456789abcdef0123456789abcdef";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (observed) observed.Add(request.RequestUri!);
            object result;
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/v1/uploads")
            {
                var manifest = JsonSerializer.Deserialize<UploadManifest>(await request.Content!.ReadAsStringAsync(cancellationToken), MissumAiProtocol.CreateJsonOptions())!;
                Assert.Equal((sha, mediaType ?? manifest.MediaType), (manifest.Sha256, manifest.MediaType));
                result = new UploadCreated(Id, MissumAiProtocol.UploadChunkSize, 1, [], DateTimeOffset.UtcNow.AddHours(1));
            }
            else if (request.Method == HttpMethod.Put && path == $"/v1/uploads/{Id}/chunks/0")
            {
                var chunk = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                Assert.Equal(sha, Convert.ToHexStringLower(SHA256.HashData(chunk)));
                result = new UploadChunkReceipt(Id, 0, sha, length, true);
            }
            else if (request.Method == HttpMethod.Post && path == $"/v1/uploads/{Id}/complete")
                result = new UploadCompleted(Id, "source", mediaType ?? "image/png", length, sha, DateTimeOffset.UtcNow.AddHours(1));
            else throw new InvalidOperationException("Unexpected isolated upload request: " + path);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(result, MissumAiProtocol.CreateJsonOptions()), Encoding.UTF8, "application/json"),
            };
        }
    }
}
