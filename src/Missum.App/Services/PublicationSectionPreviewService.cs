using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Missum.Ai.Contracts;
using Missum.Core.Coding;
using Missum.Core.Contracts;

namespace Missum.App.Services;

/// <summary>
/// Claude Science: after the AI edits Publikation.md, renders only the changed chapter in the publication
/// layout (numbered within the whole manuscript) and posts it as a PDF card under that edit. The full
/// publication build stays untouched; the preview does not wait for it.
/// </summary>
public sealed partial class PublicationSectionPreviewService(
    DocumentPdfExporter exporter,
    IChatArtifactRepository artifacts,
    ILogger<PublicationSectionPreviewService> logger) : IDisposable
{
    internal const string Provider = "publication-section";
    internal const string PublicationFileName = "Publikation.md";
    // Rapid consecutive edits of the publication become one preview of their combined change.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(1500);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, PendingPreview> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _running;

    /// <summary>The project's Publikation.md when a completed tool call of this kind edits it; otherwise null.</summary>
    internal static string? PublicationPath(string? workspace, string toolName, JsonElement arguments)
    {
        if (toolName is not (ClientToolNames.CodingWrite or ClientToolNames.CodingEdit)
            || string.IsNullOrWhiteSpace(workspace) || !Path.IsPathFullyQualified(workspace)
            || arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("path", out var value)
            || value.ValueKind != JsonValueKind.String) return null;
        var relative = (value.GetString() ?? string.Empty).Trim().Replace('\\', '/');
        while (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        return string.Equals(relative, PublicationFileName, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(Path.GetFullPath(workspace), PublicationFileName) : null;
    }

    /// <summary>The publication text before an edit; empty when the file does not exist yet.</summary>
    internal static string ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty; }
        catch (IOException) { return string.Empty; }
        catch (UnauthorizedAccessException) { return string.Empty; }
    }

    /// <summary>Queues a chapter preview for an edit; never blocks or fails the AI run.</summary>
    internal void Queue(string publicationPath, string before, Guid messageId, string stepId, Func<Task> notify)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicationPath);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(notify);
        lock (_lock)
        {
            // Keep the oldest "before" of a burst so no change is lost; the card belongs to the latest edit.
            _pending[publicationPath] = _pending.TryGetValue(publicationPath, out var earlier) && earlier.MessageId == messageId
                ? earlier with { StepId = stepId, Notify = notify, QueuedAt = DateTimeOffset.UtcNow }
                : new PendingPreview(publicationPath, before, messageId, stepId, notify, DateTimeOffset.UtcNow);
            if (_running) return;
            _running = true;
        }
        _ = Task.Run(ProcessAsync);
    }

    private async Task ProcessAsync()
    {
        while (true)
        {
            PendingPreview? next;
            lock (_lock)
            {
                next = _pending.Values.OrderBy(static item => item.QueuedAt).FirstOrDefault();
                if (next is null || _lifetime.IsCancellationRequested) { _running = false; return; }
            }
            var wait = next.QueuedAt + Settle - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                try { await Task.Delay(wait, _lifetime.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { lock (_lock) _running = false; return; }
                continue; // a newer edit may have extended the burst
            }
            lock (_lock) _pending.Remove(next.Path);
            try { await RenderChangedSectionsAsync(next, _lifetime.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { lock (_lock) _running = false; return; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogPreviewFailed(next.Path, exception);
            }
        }
    }

    private async Task RenderChangedSectionsAsync(PendingPreview preview, CancellationToken cancellationToken)
    {
        var after = ReadText(preview.Path);
        var sections = PublicationSections.Changed(preview.Before, after);
        foreach (var section in sections)
        {
            var started = DateTimeOffset.UtcNow;
            var staging = Path.Combine(Path.GetTempPath(), "Missum", "PublicationSections", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                var directory = Path.GetDirectoryName(preview.Path)!;
                var marked = PublicationSections.MarkSection(after, section);
                var images = await ScientificPublicationImages.PrepareDocumentAsync(
                    ScientificPublicationService.PreparePublicationProse(marked), directory, directory, cancellationToken).ConfigureAwait(false);
                var source = Path.Combine(staging, PublicationFileName);
                await File.WriteAllTextAsync(source, images.Markdown, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                await images.WriteImagesAsync(staging, cancellationToken).ConfigureAwait(false);
                var output = Path.Combine(staging, "Kapitel.pdf");
                await exporter.RenderPublicationSectionAsync(source, output, cancellationToken).ConfigureAwait(false);
                var bytes = await File.ReadAllBytesAsync(output, cancellationToken).ConfigureAwait(false);
                await using var stream = new MemoryStream(bytes, writable: false);
                await artifacts.ImportAsync(preview.MessageId, "publication-section-" + Guid.NewGuid().ToString("N"),
                    FileName(section), "application/pdf", Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength,
                    Provider, preview.StepId, new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["section"] = section.Title,
                        ["sectionNumber"] = section.Number ?? string.Empty,
                        ["source"] = PublicationFileName,
                    }, stream, cancellationToken).ConfigureAwait(false);
                LogPreviewRendered(section.Number ?? section.Title, (DateTimeOffset.UtcNow - started).TotalSeconds);
            }
            finally
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            try { await preview.Notify().ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // The run may have ended; the card still shows when the chat reloads the message.
                LogNotifyFailed(exception);
            }
        }
    }

    /// <summary>Card and file name: "Kapitel 4.2 – Titel.pdf", unnumbered front matter as "Publikation – Titel.pdf".</summary>
    internal static string FileName(PublicationSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        var title = new string(section.Title.Select(static character =>
            Path.GetInvalidFileNameChars().Contains(character) || character is '$' or '\\' ? ' ' : character).ToArray());
        title = string.Join(' ', title.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > 80) title = title[..80].TrimEnd() + "…";
        var label = section.Number is { Length: > 0 } number ? "Kapitel " + number : "Publikation";
        return label + (title.Length > 0 ? " – " + title : string.Empty) + ".pdf";
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed record PendingPreview(string Path, string Before, Guid MessageId, string StepId, Func<Task> Notify, DateTimeOffset QueuedAt);

    [LoggerMessage(EventId = 5830, Level = LogLevel.Information, Message = "Publication chapter preview {Section} rendered in {Seconds:0.0} s.")]
    private partial void LogPreviewRendered(string section, double seconds);

    [LoggerMessage(EventId = 5831, Level = LogLevel.Warning, Message = "Publication chapter preview for {Path} failed.")]
    private partial void LogPreviewFailed(string path, Exception exception);

    [LoggerMessage(EventId = 5832, Level = LogLevel.Debug, Message = "Publication chapter preview could not refresh the chat.")]
    private partial void LogNotifyFailed(Exception exception);
}
