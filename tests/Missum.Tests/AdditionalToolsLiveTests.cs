using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Missum.Ai.Client;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.Wave;
using UglyToad.PdfPig;
using Xunit.Abstractions;

namespace Missum.Tests;

public sealed class AdditionalToolsLiveTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Json = MissumAiProtocol.CreateJsonOptions();

    [Fact]
    [Trait("Category", "Live")]
    public async Task DocumentCreatePdfUsesRealRendererAndPersistsReadableHashVerifiedArtifact()
    {
        if (!Enabled("MISSUM_AI_DOCUMENT_PDF_LIVE")) return;
        await using var environment = await TestEnvironment.CreateAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        var chats = environment.Get<IChatRepository>();
        var artifacts = environment.Get<IChatArtifactRepository>();
        var blobs = environment.Get<IBinaryObjectStore>();
        var generated = environment.Get<IGeneratedDocumentRepository>();
        var session = await chats.CreateSessionAsync("Echte document.create PDF-Abnahme");
        var other = await chats.CreateSessionAsync("Unveränderter zweiter Chat");
        await chats.SaveDraftAsync(other.Id, "Entwurf bleibt erhalten", ct);
        var otherBefore = await chats.GetSessionAsync(other.Id, ct);
        var message = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "PDF wird erstellt", MessageStatus.Streaming);
        using var renderer = new DocumentPdfExporter(NullLogger<DocumentPdfExporter>.Instance);
        var service = new LocalDocumentToolService(generated, environment.Get<IDocumentIngestor>(), artifacts,
            blobs, chats, environment.Get<IDocumentFileCodec>(), renderer);
        const string content = "PDFCREATESTART Der echte Dokumentdienst erzeugt diese PDF aus Markdown.\n\n"
            + "| Position | Wert |\n| --- | ---: |\n| Berechnetes Beispiel | 42 |\n\n"
            + "PDFCREATEEND Die Ausgabe muss als PDF lesbar und mit dem gespeicherten Blob identisch sein.";
        var result = JsonSerializer.SerializeToElement(await service.CreateAsync(JsonSerializer.SerializeToElement(new
        {
            operation = "create", reference = "Tool-Abnahme.pdf", format = "pdf", sectionId = "verification",
            heading = "Dokumentwerkzeug PDF", content,
        }), session.Id, message.Id, ct), Json);
        var artifact = await artifacts.GetAsync(result.GetProperty("artifactId").GetGuid(), ct);
        var document = await generated.GetAsync(result.GetProperty("documentId").GetGuid(), ct);
        Assert.NotNull(artifact);
        Assert.NotNull(document);
        Assert.Equal("pdf", document.Format);
        Assert.Equal(session.Id, document.SessionId);
        Assert.Equal(1, document.Revision);
        Assert.Equal(Hash(Encoding.UTF8.GetBytes(document.SourceMarkdown)), document.Sha256);
        Assert.Equal(document.Sha256, result.GetProperty("sha256").GetString());
        Assert.Equal("Tool-Abnahme.pdf", artifact.FileName);
        Assert.Equal("application/pdf", artifact.ContentType);
        Assert.Equal(message.Id, artifact.MessageId);
        Assert.Equal(artifact.Id, Assert.Single(await artifacts.ListForMessageAsync(message.Id, ct)).Id);
        byte[] bytes;
        await using (var stored = await blobs.OpenReadAsync(artifact.BlobId, ct))
        {
            using var copy = new MemoryStream();
            await stored.CopyToAsync(copy, ct);
            bytes = copy.ToArray();
        }
        Assert.Equal(artifact.Length, bytes.LongLength);
        Assert.Equal(artifact.Sha256, Hash(bytes));
        Assert.True(await blobs.VerifyAsync(artifact.BlobId, ct));
        var path = Path.Combine(environment.Directory, artifact.FileName);
        await File.WriteAllBytesAsync(path, bytes, ct);
        using var pdf = PdfDocument.Open(path);
        Assert.True(pdf.NumberOfPages > 0);
        var text = string.Join('\n', pdf.GetPages().Select(page => page.Text));
        Assert.Contains("PDFCREATESTART", text, StringComparison.Ordinal);
        Assert.Contains("PDFCREATEEND", text, StringComparison.Ordinal);
        Assert.Contains("42", text, StringComparison.Ordinal);
        var read = JsonSerializer.SerializeToElement(await service.ReadAsync(JsonSerializer.SerializeToElement(new
        {
            scope = "session", mode = "read", reference = artifact.Id.ToString("D"), maximumCharacters = 4000,
        }), session.Id, ct), Json);
        Assert.Contains("PDFCREATESTART", read.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("PDFCREATEEND", read.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(otherBefore, await chats.GetSessionAsync(other.Id, ct));
        Assert.Empty(await artifacts.ListForSessionAsync(other.Id, ct));
        await SaveEvidenceAsync("document-create-pdf", new
        {
            result, document.Id, document.Revision, artifact, pages = pdf.NumberOfPages,
            binarySha256 = Hash(bytes), sourceSha256 = document.Sha256, read, otherSessionUnchanged = true,
        }, [(artifact.FileName, bytes)]);
    }

    private static bool Enabled(string flag) => Environment.GetEnvironmentVariable(flag) == "1"
        || Environment.GetEnvironmentVariable("MISSUM_AI_ADDITIONAL_TOOLS_LIVE") == "1";
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private async Task SaveEvidenceAsync(string label, object receipt, IEnumerable<(string Name, byte[] Bytes)> files)
    {
        output.WriteLine(JsonSerializer.Serialize(receipt, Json));
        var root = Environment.GetEnvironmentVariable("MISSUM_AI_LIVE_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(root)) return;
        var directory = Path.Combine(Path.GetFullPath(root), "additional-" + label + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "receipt.json"), JsonSerializer.Serialize(receipt, Json));
        foreach (var file in files) await File.WriteAllBytesAsync(Path.Combine(directory, file.Name), file.Bytes);
        output.WriteLine("Evidence: " + directory);
    }

    private sealed class AudioObservation
    {
        public ConcurrentQueue<RunRequest> Runs { get; } = new();
        public ConcurrentQueue<SpeechObservation> Paragraphs { get; } = new();
        public ConcurrentQueue<string> Paths { get; } = new();
        public ConcurrentDictionary<string, byte> ActiveSpeechSessions { get; } = new(StringComparer.Ordinal);
    }
    private sealed record SpeechObservation(SpeechParagraphRequest Request, SpeechParagraphResponse Response);

    /// <summary>Records real HTTP requests/responses; every call is forwarded unchanged to the gateway.</summary>
    private sealed class AudioObservationHandler(AudioObservation observation) : DelegatingHandler(new HttpClientHandler { UseProxy = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            observation.Paths.Enqueue(path);
            SpeechParagraphRequest? paragraph = null;
            if (request.Method == HttpMethod.Post && path == "/v1/runs")
                observation.Runs.Enqueue(JsonSerializer.Deserialize<RunRequest>(await request.Content!.ReadAsStringAsync(cancellationToken), Json)!);
            if (request.Method == HttpMethod.Post && path.EndsWith("/paragraphs", StringComparison.Ordinal))
                paragraph = JsonSerializer.Deserialize<SpeechParagraphRequest>(await request.Content!.ReadAsStringAsync(cancellationToken), Json)!;
            var response = await base.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return response;
            if (paragraph is not null)
                observation.Paragraphs.Enqueue(new(paragraph,
                    JsonSerializer.Deserialize<SpeechParagraphResponse>(await response.Content.ReadAsStringAsync(cancellationToken), Json)!));
            if (request.Method == HttpMethod.Post && path == "/v1/audio/speech/sessions")
            {
                var session = JsonSerializer.Deserialize<SpeechSessionSnapshot>(await response.Content.ReadAsStringAsync(cancellationToken), Json)!;
                observation.ActiveSpeechSessions.TryAdd(session.SessionId, 0);
            }
            if (request.Method == HttpMethod.Post && path.StartsWith("/v1/audio/speech/sessions/", StringComparison.Ordinal)
                && (path.EndsWith("/end", StringComparison.Ordinal) || path.EndsWith("/cancel", StringComparison.Ordinal)))
            {
                var session = JsonSerializer.Deserialize<SpeechSessionSnapshot>(await response.Content.ReadAsStringAsync(cancellationToken), Json)!;
                observation.ActiveSpeechSessions.TryRemove(session.SessionId, out _);
            }
            return response;
        }
    }
}
