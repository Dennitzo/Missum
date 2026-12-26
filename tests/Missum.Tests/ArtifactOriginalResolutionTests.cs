using System.Security.Cryptography;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ArtifactOriginalResolutionTests
{
    [Fact]
    public async Task LegacyThumbnailRecoversVerifiedOriginalOnceAndKeepsThumbnailBytes()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var (message, thumbnail) = await ThumbnailAsync(environment);
        var repository = environment.Get<IChatArtifactRepository>();
        var content = "Original image bytes with transparency and full resolution"u8.ToArray();
        var descriptor = Descriptor(content);
        var calls = 0;
        using var resolver = new AssistantArtifactOriginalResolver(repository, environment.Get<IChatRepository>(), (upload, _) =>
        {
            Assert.Equal("upload-image", upload); calls++;
            return Task.FromResult((descriptor, content));
        });
        var original = await resolver.ResolveAsync(thumbnail, CancellationToken.None);
        Assert.Equal("Original.png", original.FileName);
        Assert.Equal(descriptor.Sha256, original.Sha256);
        Assert.Equal(message.Id, original.MessageId);
        Assert.NotEqual(thumbnail.BlobId, original.BlobId);
        Assert.Equal(thumbnail.Sha256, (await repository.GetAsync(thumbnail.Id))!.Sha256);
        var again = await resolver.ResolveAsync(thumbnail, CancellationToken.None);
        Assert.Equal(original.Id, again.Id); Assert.Equal(1, calls);
        await environment.Get<IChatRepository>().SaveToolStepAsync(message.Id,
            new("repeated-analysis", "media.analyze", "completed", InputJson: "{\"uploadId\":\"upload-image\"}"));
        await using var repeatedBytes = new MemoryStream("Repeated thumbnail"u8.ToArray());
        var repeated = await repository.ImportAsync(message.Id, "repeated-thumbnail", "thumbnail.jpg", "image/jpeg",
            Hash("Repeated thumbnail"u8.ToArray()), repeatedBytes.Length, "media", "repeated-analysis",
            new Dictionary<string, string> { ["role"] = "thumbnail" }, repeatedBytes);
        Assert.Equal(original.Id, (await resolver.ResolveAsync(repeated, CancellationToken.None)).Id);
        Assert.Equal(1, calls);
        Assert.Equal(original.Id, Assert.Single(AssistantArtifactOriginalResolver.DisplayArtifacts(
            await repository.ListForMessageAsync(message.Id), (await environment.Get<IChatRepository>().GetMessageAsync(message.Id))!.ToolSteps)).Id);
        using var previews = new AssistantArtifactPreviewService(repository, environment.Get<IBinaryObjectStore>(), Path.Combine(environment.Directory, "previews"));
        var path = await previews.MaterializeOriginalAsync(original.Id, CancellationToken.None);
        Assert.Equal(content, await File.ReadAllBytesAsync(path));
        var corrupted = content.ToArray(); corrupted[0] ^= 1;
        await File.WriteAllBytesAsync(path, corrupted);
        await previews.MaterializeOriginalAsync(original.Id, CancellationToken.None);
        Assert.Equal(content, await File.ReadAllBytesAsync(path));
    }

    /// <summary>Windows picks the program by the ending: an MP4 or MP3 file must not arrive as a picture.</summary>
    [Theory]
    [InlineData("hafen-morgen.mp4", "video/mp4")]
    [InlineData("Kapitel 1.mp3", "audio/mpeg")]
    [InlineData("daten.7z", "application/octet-stream")]
    public async Task TheOpenedFileKeepsItsNameAndEnding(string name, string contentType)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var message = await chats.AddMessageAsync((await chats.CreateSessionAsync("Datei")).Id, ChatRole.Assistant, "Datei", MessageStatus.Completed);
        var content = "Inhalt"u8.ToArray();
        await using var bytes = new MemoryStream(content);
        var artifact = await environment.Get<IChatArtifactRepository>().ImportAsync(message.Id, "file", name, contentType, Hash(content), content.Length, "test", null, null, bytes);
        using var previews = new AssistantArtifactPreviewService(environment.Get<IChatArtifactRepository>(), environment.Get<IBinaryObjectStore>(),
            Path.Combine(environment.Directory, "previews"));
        Assert.Equal(name, Path.GetFileName(await previews.MaterializeOriginalAsync(artifact.Id, CancellationToken.None)));
    }

    /// <summary>The chat shows an analyzed video by one picture of it. A click opens the video, never the picture and never another file.</summary>
    [Fact]
    public async Task ThePictureOfAnAnalyzedVideoOpensTheVideo()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var repository = environment.Get<IChatArtifactRepository>();
        var session = await chats.CreateSessionAsync("Video");
        var question = await chats.AddMessageAsync(session.Id, ChatRole.User, "Sieh dir das an.", MessageStatus.Completed);
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Ein Rundgang.", MessageStatus.Completed);
        var (film, picture) = ("Der Film"u8.ToArray(), "Ein Bild"u8.ToArray());
        var place = Path.Combine(environment.Directory, "Rundgang.mp4");
        await File.WriteAllBytesAsync(place, film);
        var poster = await ImportAsync(message.Id, "Rundgang-vorschau.jpg", "image/jpeg", picture, Poster(place));
        using var resolver = new AssistantArtifactOriginalResolver(repository, chats, (_, _) => throw new InvalidOperationException("Der Server wird nicht gebraucht."));
        using var previews = new AssistantArtifactPreviewService(repository, environment.Get<IBinaryObjectStore>(), Path.Combine(environment.Directory, "previews"), resolver);

        var shown = Assert.Single(AssistantArtifactOriginalResolver.DisplayArtifacts([poster]));
        Assert.Equal((poster.Id, "Rundgang.mp4", "video/mp4", Hash(film), film.LongLength), (shown.Id, shown.FileName, shown.ContentType, shown.Sha256, shown.Length));
        Assert.Equal(picture, await File.ReadAllBytesAsync(await previews.MaterializeAsync(poster, CancellationToken.None)));
        Assert.Equal(place, await previews.MaterializeOriginalAsync(poster.Id, CancellationToken.None));

        // Another film under the same name is not the one that was analyzed, and a program with its content is no film.
        await File.WriteAllBytesAsync(place, "Kein Fil"u8.ToArray());
        var program = Path.ChangeExtension(place, ".exe");
        await File.WriteAllBytesAsync(program, film);
        foreach (var path in new[] { place, program })
        {
            var stale = await ImportAsync(message.Id, "Rundgang-vorschau.jpg", "image/jpeg", picture, Poster(path));
            Assert.Contains(path, (await Assert.ThrowsAsync<InvalidOperationException>(() =>
                previews.MaterializeOriginalAsync(stale.Id, CancellationToken.None))).Message, StringComparison.Ordinal);
        }

        // The same film attached to the chat is found by its content.
        await ImportAsync(question.Id, "Mein Film.mp4", "video/mp4", film, null);
        var copy = await previews.MaterializeOriginalAsync(poster.Id, CancellationToken.None);
        Assert.Equal("Mein Film.mp4", Path.GetFileName(copy));
        Assert.Equal(film, await File.ReadAllBytesAsync(copy));
        await ImportAsync(question.Id, "Rundgang.mp4", "video/mp4", film, null);
        Assert.Equal("Rundgang.mp4", Path.GetFileName(await previews.MaterializeOriginalAsync(poster.Id, CancellationToken.None)));

        Dictionary<string, string> Poster(string path) => new()
        {
            ["role"] = MediaFiles.PosterRole, [MediaFiles.OriginalName] = "Rundgang.mp4", [MediaFiles.OriginalType] = "video/mp4",
            [MediaFiles.OriginalSha256] = Hash(film), [MediaFiles.OriginalLength] = "8", [MediaFiles.OriginalPath] = path,
        };
        async Task<ChatArtifact> ImportAsync(Guid owner, string name, string type, byte[] content, Dictionary<string, string>? metadata)
        {
            await using var bytes = new MemoryStream(content);
            return await repository.ImportAsync(owner, Guid.NewGuid().ToString("N"), name, type, Hash(content), content.Length, "test", null, metadata, bytes);
        }
    }

    [Fact]
    public void AnOlderChatShowsOneOfTheFramesOfAVideo()
    {
        ChatArtifact Frame(string name, string upload, string step) => new(Guid.NewGuid(), Guid.Empty, Guid.Empty, name, name, "image/jpeg", "", 1, "media",
            default, new Dictionary<string, string> { ["role"] = "frame", ["sourceUploadId"] = upload, ["timecodeSeconds"] = "1.5" }, step);
        var plain = Frame("plot.png", "upload-a", "look") with { Metadata = null };

        Assert.Equal(["a1.jpg", "b1.jpg", "plot.png", "c1.jpg"], AssistantArtifactOriginalResolver.DisplayArtifacts([Frame("a1.jpg", "upload-a", "look"),
            Frame("a2.jpg", "upload-a", "look"), Frame("b1.jpg", "upload-b", "look"), plain, Frame("b2.jpg", "upload-b", "look"), Frame("c1.jpg", "upload-a", "again")])
            .Select(static file => file.FileName));
    }

    [Fact]
    public async Task RecordedSourceUploadOverridesWrongRequestedUploadAndDeduplicatesRecoveredDisplay()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var repository = environment.Get<IChatArtifactRepository>();
        var session = await chats.CreateSessionAsync("Tatsächlich verwendetes Originalbild");
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Bild", MessageStatus.Completed);
        var thumbnails = new List<ChatArtifact>();
        var thumbnailBytes = "Small lossy thumbnail"u8.ToArray();
        for (var index = 0; index < 2; index++)
        {
            var stepId = "inspection-" + index;
            // media.inspect can select a current-upload fallback while its
            // old receipt lacks resolvedUploadId. Imported metadata records
            // the real upload, even though the model's input was incorrect.
            await chats.SaveToolStepAsync(message.Id, new(stepId, "media.inspect", "completed",
                InputJson: "{\"uploadId\":\"wrong-requested-upload\"}", OutputJson: "{\"kind\":\"image\"}"));
            await using var input = new MemoryStream(thumbnailBytes, writable: false);
            thumbnails.Add(await repository.ImportAsync(message.Id, "thumbnail-" + index, "thumbnail.jpg", "image/jpeg",
                Hash(thumbnailBytes), thumbnailBytes.Length, "media", stepId,
                new Dictionary<string, string> { ["role"] = "thumbnail", ["sourceUploadId"] = "upload-image" }, input));
        }
        var originalBytes = "Verified bytes of the actually inspected original"u8.ToArray();
        var descriptor = Descriptor(originalBytes);
        var calls = 0;
        using var resolver = new AssistantArtifactOriginalResolver(repository, chats, (upload, _) =>
        {
            Assert.Equal("upload-image", upload);
            calls++;
            return Task.FromResult((descriptor, originalBytes));
        });

        var original = await resolver.ResolveAsync(thumbnails[0], CancellationToken.None);
        Assert.Equal(message.Id, original.MessageId);
        Assert.Equal(Hash(originalBytes), original.Sha256);
        var stored = await repository.ListForMessageAsync(message.Id);
        Assert.Equal(3, stored.Count);
        var steps = (await chats.GetMessageAsync(message.Id))!.ToolSteps;
        // The second thumbnail is not linked by replacesArtifactId. Only its
        // actual source-upload provenance can suppress the duplicate card.
        Assert.Equal(original.Id, Assert.Single(AssistantArtifactOriginalResolver.DisplayArtifacts(stored, steps)).Id);
        Assert.Equal(original.Id, (await resolver.ResolveAsync(thumbnails[1], CancellationToken.None)).Id);
        Assert.Equal(1, calls);
        foreach (var thumbnail in thumbnails)
            Assert.Equal(Hash(thumbnailBytes), (await repository.GetAsync(thumbnail.Id))!.Sha256);
    }

    [Fact]
    public async Task CorruptOriginalNeverReplacesOrHidesTheStoredThumbnail()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var (message, thumbnail) = await ThumbnailAsync(environment);
        var content = "Original"u8.ToArray();
        var descriptor = Descriptor(content) with { Sha256 = new string('0', 64) };
        var repository = environment.Get<IChatArtifactRepository>();
        using var resolver = new AssistantArtifactOriginalResolver(repository, environment.Get<IChatRepository>(),
            (_, _) => Task.FromResult((descriptor, content)));
        await Assert.ThrowsAsync<InvalidDataException>(() => resolver.ResolveAsync(thumbnail, CancellationToken.None));
        Assert.Equal(thumbnail.Id, Assert.Single(await repository.ListForMessageAsync(message.Id)).Id);
    }

    [Fact]
    public async Task ARecordedOriginalInAnotherMessageDoesNotAuthorizeCrossMessageResolution()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var (message, thumbnail) = await ThumbnailAsync(environment);
        var chats = environment.Get<IChatRepository>();
        var foreign = await chats.AddMessageAsync(message.SessionId, ChatRole.Assistant, "Andere Nachricht", MessageStatus.Completed);
        var repository = environment.Get<IChatArtifactRepository>();
        var bytes = "Foreign image"u8.ToArray();
        await using var input = new MemoryStream(bytes);
        await repository.ImportAsync(foreign.Id, "foreign-image", "foreign.png", "image/png", Hash(bytes), bytes.Length,
            "media", thumbnail.StepId, new Dictionary<string, string> { ["role"] = "original", ["replacesArtifactId"] = thumbnail.Id.ToString("D") }, input);
        using var resolver = new AssistantArtifactOriginalResolver(repository, chats, (_, _) =>
            throw new InvalidOperationException("Originalupload nicht mehr verfügbar"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync(thumbnail, CancellationToken.None));
        Assert.Single(await repository.ListForMessageAsync(message.Id));
    }

    [Fact]
    public async Task NormalImageDoesNotNeedAnAiGatewayToPreviewOrOpen()
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var (_, thumbnail) = await ThumbnailAsync(environment);
        var image = thumbnail with { Metadata = new Dictionary<string, string> { ["role"] = "original" } };
        using var resolver = new AssistantArtifactOriginalResolver(environment.Get<IChatArtifactRepository>(),
            environment.Get<IChatRepository>(), (_, _) => throw new InvalidOperationException("No network expected"));
        Assert.Same(image, await resolver.ResolveAsync(image, CancellationToken.None));
    }

    private static async Task<(ChatMessage Message, ChatArtifact Thumbnail)> ThumbnailAsync(TestEnvironment environment)
    {
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Originalbild");
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "Bild", MessageStatus.Completed);
        await chats.SaveToolStepAsync(message.Id, new("image-analysis", "media.analyze", "completed", InputJson: "{\"uploadId\":\"upload-image\"}"));
        var bytes = "Small lossy thumbnail"u8.ToArray();
        await using var input = new MemoryStream(bytes);
        var artifact = await environment.Get<IChatArtifactRepository>().ImportAsync(message.Id, "thumbnail", "thumbnail.jpg",
            "image/jpeg", Hash(bytes), bytes.Length, "media", "image-analysis", new Dictionary<string, string> { ["role"] = "thumbnail" }, input);
        return (message, artifact);
    }

    private static ArtifactDescriptor Descriptor(byte[] content) => new("original-image", "Original.png", "image/png", content.Length,
        Hash(content), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), new Dictionary<string, string>
        { ["role"] = "original", ["sourceUploadId"] = "upload-image" });
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
