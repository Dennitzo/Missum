using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Workers;

/// <summary>How far an ordered image is (Step counts the finished steps); <see cref="Describe"/> is the text people and the agent read.</summary>
public sealed record ImageDrawingProgress(string Phase, int Image = 0, int Count = 0, int Step = 0, int Steps = 0)
{
    public static ImageDrawingProgress Loading { get; } = new("loading");

    public string Describe() => Phase switch
    {
        "installing" => "Bildlaufzeit wird einmalig geladen (etwa 1 GB)",
        "waiting" => "wartet, bis das vorige Bild fertig ist",
        "drawing" => (Count > 1 ? $"Bild {Image} von {Count} · " : "") + $"Schritt {Math.Min(Step + 1, Steps)} von {Steps}",
        _ => Image > 1 ? $"Bild {Image} von {Count} · wird vorbereitet" : "Bildmodell wird geladen",
    };
}

public sealed partial class WorkerOrchestrator
{
    /// <summary>Stores a picture the native image runtime returned as an artifact.</summary>
    public async Task<ArtifactDescriptor> ImportGeneratedImageAsync(byte[] data, string fileName,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        Directory.CreateDirectory(_options.WorkerArtifactDirectory);
        var source = Path.Combine(_options.WorkerArtifactDirectory, $"image-{Guid.NewGuid():N}.png");
        try
        {
            await File.WriteAllBytesAsync(source, data, cancellationToken).ConfigureAwait(false);
            return await _artifacts.ImportAsync(source, fileName, "image/png", metadata, cancellationToken).ConfigureAwait(false);
        }
        finally { File.Delete(source); }
    }
}
