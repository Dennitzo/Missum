using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Controls;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace Missum.App.Pages;

/// <summary>
/// MISSUM_SMOKE_UI_THUMBNAILS=1: the files of a run stand side by side as small tiles under their step, media steps that
/// follow each other are one step with all their files, and a click hands the stored original to its default program. The
/// message goes through the database and the paged view like a real one. Runs the picture, video and position checks too.
/// Writes thumbnails-*.png and native-thumbnails-validation.json into the data directory.
/// </summary>
public sealed partial class NativeAssistantPage
{
    private async Task VerifyThumbnailSmokeAsync(JsonElement original)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MISSUM_SMOKE_INSTANCE_KEY")))
            throw new InvalidOperationException("Der Thumbnail-Smoke ist ausschließlich im isolierten Portable-Smoke erlaubt.");
        var window = App.Current.MainWindow!.AppWindow;
        window.Resize(SmokeWindowSize(1440, 1000));
        await VerifyArtifactImageSmokeAsync();
        await VerifyArtifactVideoSmokeAsync();
        await VerifyArtifactPositionSmokeAsync(original);

        var chats = App.Current.GetService<IChatRepository>();
        var artifacts = App.Current.GetService<IChatArtifactRepository>();
        var session = await chats.CreateSessionAsync("Dateien im Chat", ChatMode.General, _lifetime.Token);
        var question = await chats.AddMessageAsync(session.Id, ChatRole.User, "Sieh dir meine Aufnahmen an und mache daraus vier Bilder und zwei kurze Videos.",
            MessageStatus.Completed, cancellationToken: _lifetime.Token);
        const string looked = "Ich sehe mir zuerst alle Aufnahmen an.\n\n";
        const string painted = "Daraus entstehen jetzt vier Bilder in verschiedenen Formaten.\n\n";
        const string filmed = "Zum Schluss folgen die beiden Videos.\n\n";
        const string text = looked + painted + filmed + "Alles ist fertig.";
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, text, MessageStatus.Completed, cancellationToken: _lifetime.Token);
        var key = message.Id.ToString();
        try
        {
            var steps = new List<AssistantToolStep>();
            void Step(string id, string tool, int offset, object input, object output, string status = "completed") =>
                steps.Add(new(id, tool, status, InputJson: JsonSerializer.Serialize(input), OutputJson: JsonSerializer.Serialize(output),
                    ContentOffset: offset, StartedAt: message.CreatedAt.AddSeconds(steps.Count), CompletedAt: message.CreatedAt.AddSeconds(steps.Count + 1),
                    UpdatedAt: message.CreatedAt.AddSeconds(steps.Count + 1)));

            // An older chat: every picture was loaded and looked at on its own.
            (string Name, uint Width, uint Height)[] pictures =
                [("Haus.png", 1280, 720), ("Garten.png", 720, 720), ("Turm.png", 720, 1280), ("Panorama.png", 1600, 500), ("Wald.png", 1280, 960)];
            foreach (var (name, width, height) in pictures)
            {
                var upload = "upload-" + Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
                Step("load-" + name, "image.input", looked.Length, new { operation = "file", path = "aufnahmen/" + name },
                    new { source = "file", path = "aufnahmen/" + name, uploadId = upload });
                Step("look-" + name, "media.analyze", looked.Length, new { uploadId = upload },
                    new { analysis = "Befund zu " + name, primaryUpload = new { uploadId = upload, fileName = name } });
                await ImportArtifactImageSmokeAsync(artifacts, message.Id, width, height, name, "look-" + name);
            }
            // A current one: the app loads all files of a call at once, and one of them was missing.
            var clip = await CreateVideoSmokeAsync();
            string[] recordings = ["aufnahmen/Rundgang.mp4", "aufnahmen/Interview.wav", "aufnahmen/Notiz.wav"];
            Step("load-recordings", "image.input", looked.Length, new { operation = "files", paths = recordings }, new { source = "files" });
            Step("look-recordings", "media.analyze", looked.Length, new { files = recordings }, new
            {
                files = recordings.Select((file, index) => index < 2
                    ? (object)new { file, name = Path.GetFileName(file), kind = index == 0 ? "video" : "audio", status = "completed" }
                    : new { file, status = "failed", error = "Die Datei fehlt." }),
                analysis = "Befund zu Rundgang.mp4 und Interview.wav",
            });
            // One picture stands for an analyzed video; the video itself is an attachment of the question.
            var attached = await ImportAsync("Rundgang.mp4", "video/mp4", clip, null, question.Id);
            var film = await ImportAsync("Rundgang-vorschau.png", "image/png", await EncodePictureSmokeAsync(512, 288), "look-recordings", metadata: new()
            {
                ["role"] = MediaFiles.PosterRole, [MediaFiles.OriginalName] = attached.FileName, [MediaFiles.OriginalType] = attached.ContentType,
                [MediaFiles.OriginalSha256] = attached.Sha256, [MediaFiles.OriginalLength] = attached.Length.ToString(CultureInfo.InvariantCulture),
            });
            var sound = await ImportAsync("Interview.wav", "audio/wav", Encoding.ASCII.GetBytes("RIFF thumbnail smoke"), "look-recordings");
            string[] lost = ["aufnahmen/Verloren.png"];
            Step("look-lost", "media.analyze", looked.Length, new { files = lost }, new { error = "Die Datei fehlt." }, "failed");

            var second = looked.Length + painted.Length;
            Step("paint", "image.generate", second, new { images = pictures.Take(4).Select(picture => new { name = picture.Name, prompt = "A smoke test" }) }, new { ready = 4 });
            foreach (var (name, width, height) in pictures.Take(4))
                await ImportArtifactImageSmokeAsync(artifacts, message.Id, width, height, "Neu " + name, "paint");
            var third = second + filmed.Length;
            Step("film", "video.generate", third, new { videos = new[] { new { name = "Morgen" }, new { name = "Abend" } } }, new { ready = 2 });
            await ImportAsync("Morgen.mp4", "video/mp4", clip, "film");
            await ImportAsync("Abend.mp4", "video/mp4", clip, "film");
            await chats.UpdateMessageWithToolStepsAsync(message.Id, text, MessageStatus.Completed, steps, cancellationToken: _lifetime.Token);

            var stored = JsonSerializer.SerializeToElement(await _coordinator.BuildConversationForHostAsync(session.Id, _lifetime.Token), JsonOptions);
            var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
            foreach (var field in stored.EnumerateObject()) snapshot[field.Name] = field.Value.Clone();
            snapshot["isRunning"] = JsonSerializer.SerializeToElement(false);
            ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot));
            ShowChatView(); RenderMessagesNow(); UpdateLayout();

            const string joined = "look-Haus.png";
            string[] expected = ["tool:" + joined, "artifacts:step:" + joined, "tool:paint", "artifacts:step:paint", "tool:film", "artifacts:step:film"];
            var shown = expected.Select(name => MessageBlockIndex(key, name)).ToArray();
            if (shown.Contains(-1) || !shown.SequenceEqual(shown.Order()) || shown[1] != shown[0] + 1 || shown[3] != shown[2] + 1 || shown[5] != shown[4] + 1
                || MessageBlockContents(key).OfType<ToolStepView>().Count() != 3)
                throw new InvalidOperationException("Die Medienaufrufe stehen nicht als ein Schritt mit seinen Dateien im Chat: " + MessageBlockKeys(key));
            var title = ((ToolStepView)MessageBlock(key, "tool:" + joined)!).HeaderTitle;
            if (title != NativeText.Get("Medien analysieren") + " · 9 Dateien: Haus.png, Garten.png, Turm.png … · 1 fehlgeschlagen")
                throw new InvalidOperationException("Der gemeinsame Schritt nennt seine Dateien nicht: " + title);
            NativeArtifactLinks Files(string step) => (NativeArtifactLinks)MessageBlock(key, "artifacts:step:" + step)!;
            await WaitArtifactImageSmokeAsync(() => new[] { joined, "paint", "film" }.All(step => Files(step).Thumbnails.All(static tile => tile.IsVisual == tile.HasPicture)));
            var counts = new[] { joined, "paint", "film" }.Select(step => Files(step).Thumbnails.Count).ToArray();
            if (!counts.SequenceEqual([7, 4, 2])) throw new InvalidOperationException("Unter den Schritten fehlen Dateien: " + string.Join(", ", counts));
            // The files of a step begin below its title, not below its icon.
            var tool = (ToolStepView)MessageBlock(key, "tool:paint")!;
            var titleLeft = Descendants(tool).OfType<TextBlock>().First(block => block.Text == tool.HeaderTitle).TransformToVisual(MessagesPanel).TransformPoint(default).X;
            var filesLeft = Files("paint").TransformToVisual(MessagesPanel).TransformPoint(default).X;
            if (Math.Abs(titleLeft - filesLeft) > 2) throw new InvalidOperationException($"Die Thumbnails beginnen bei {filesLeft}, der Titel bei {titleLeft}.");
            var chat = await CaptureWindowAsync("thumbnails-chat.png");

            // A click gives Windows the stored file with its own name, whatever kind it is.
            foreach (var (tile, file) in new[] { (sound, sound), (film, attached) })
            {
                var opened = "";
                var links = Files(joined);
                links.OpenFileSmokeAdapter = target => { opened = target.Path; return Task.FromResult(true); };
                var button = Descendants(links).OfType<Button>()
                    .Single(item => Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(item) == "artifact-" + tile.Id.ToString("N"));
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                await WaitForAsync(() => opened.Length > 0, file.FileName + " wurde nicht geöffnet");
                links.OpenFileSmokeAdapter = null;
                if (Path.GetFileName(opened) != file.FileName
                    || Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(opened, _lifetime.Token))) != file.Sha256)
                    throw new InvalidOperationException("Ein Klick öffnet nicht das unveränderte Original: " + opened);
            }

            // Its tab holds the results of every call it stands for.
            await OpenToolTabAsync(key, joined);
            await WaitForAsync(() => _activeToolTab is { } active && active.StepId == joined && !ToolTabDetailsDeferred(active.Step)
                && Descendants(active.Details).OfType<NativeToolResultView>().Any(), "Die Details des gemeinsamen Schritts wurden nicht geladen");
            UpdateLayout();
            var details = string.Join('\n', Descendants(_activeToolTab!.Details).Select(static element => element switch
            {
                TextBlock block => block.Text.Length > 0 ? block.Text : string.Concat(block.Inlines.OfType<Run>().Select(static run => run.Text)),
                RichTextBlock rich => string.Concat(rich.Blocks.OfType<Paragraph>().SelectMany(static paragraph => paragraph.Inlines).OfType<Run>().Select(static run => run.Text)),
                _ => "",
            }).Where(static line => line.Length > 0));
            var missing = pictures.Select(static picture => "Befund zu " + picture.Name).Append("Die Datei fehlt.")
                .Where(result => !details.Contains(result, StringComparison.Ordinal)).ToArray();
            var tab = await CaptureWindowAsync("thumbnails-details.png");
            if (missing.Length > 0) throw new InvalidOperationException("Im Werkzeug-Tab fehlen Ergebnisse: " + string.Join("; ", missing) + "\n" + details);
            CloseToolTab(_activeToolTab!);

            window.Resize(SmokeWindowSize(760, 1000));
            await Task.Delay(400, _lifetime.Token); UpdateLayout();
            var narrow = await CaptureWindowAsync("thumbnails-narrow.png");
            await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-thumbnails-validation.json"),
                JsonSerializer.Serialize(new { passed = true, processId = Environment.ProcessId, title, files = counts, chat, tab, narrow }, SmokeJsonIndented), _lifetime.Token);
        }
        finally
        {
            ApplyEvent("state.snapshot", original); RenderMessagesNow();
            await chats.DeleteSessionAsync(session.Id, CancellationToken.None);
        }

        async Task<ChatArtifact> ImportAsync(string name, string type, byte[] bytes, string? stepId, Guid? owner = null, Dictionary<string, string>? metadata = null)
        {
            await using var content = new MemoryStream(bytes, writable: false);
            return await artifacts.ImportAsync(owner ?? message.Id, "native-thumbnail-smoke-" + Guid.NewGuid().ToString("N"), name, type,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, "native-thumbnail-smoke", stepId, metadata, content, _lifetime.Token);
        }
    }
}
