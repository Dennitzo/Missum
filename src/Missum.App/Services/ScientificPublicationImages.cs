using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Missum.Core.Research;

namespace Missum.App.Services;

/// <summary>Captures only explicitly referenced, current-run images from the owning research sandbox.</summary>
public static partial class ScientificPublicationImages
{
    private const int MaximumImageBytes = 8 * 1024 * 1024;
    internal const int MaximumTotalBytes = 128 * 1024 * 1024;
    internal const int MaximumImages = 64;

    public sealed record ImageArtifact(string RelativePath, string Sha256, ImmutableArray<byte> Bytes);

    public sealed record PreparedImages(string Markdown, ImmutableArray<ImageArtifact> Images)
    {
        internal IReadOnlyList<string> SourceFiles { get; init; } = [];
        public async Task WriteImagesAsync(string stagingDirectory, CancellationToken cancellationToken = default)
        {
            if (Images.IsDefaultOrEmpty) return;
            if (Images.Length > MaximumImages || Images.Sum(image => (long)image.Bytes.Length) > MaximumTotalBytes)
                throw new InvalidDataException("Die Publikationsabbildungen überschreiten die Grenze von 64 Bildern bzw. 128 MiB.");
            var root = Path.GetFullPath(stagingDirectory);
            Directory.CreateDirectory(root);
            var directory = SafePath(root, "figures");
            Directory.CreateDirectory(directory);
            foreach (var image in Images)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Prepared bytes are immutable and copied from the source before fingerprinting;
                // later sandbox edits cannot silently change the PDF under that fingerprint.
                if (!OutputPath().IsMatch(image.RelativePath)) throw new InvalidDataException("Ungültiger Publikationsbildpfad.");
                var destination = SafePath(root, image.RelativePath);
                var bytes = image.Bytes.ToArray();
                if (bytes.Length > MaximumImageBytes || Convert.ToHexStringLower(SHA256.HashData(bytes)) != image.Sha256)
                    throw new InvalidDataException("Die vorbereitete Publikationsabbildung ist ungültig.");
                await File.WriteAllBytesAsync(destination, bytes, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Embeds explicitly linked project images without imposing simulation or run-receipt requirements.</summary>
    internal static async Task<PreparedImages> PrepareDocumentAsync(string markdown, string sourceDirectory,
        string projectDirectory, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(projectDirectory);
        var source = Path.GetFullPath(sourceDirectory);
        var images = ImmutableArray.CreateBuilder<ImageArtifact>();
        var byHash = new HashSet<string>(StringComparer.Ordinal);
        var sourceFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var code = CodeRanges(markdown);
        var output = new StringBuilder(markdown.Length);
        var previous = 0;
        var total = 0L;
        foreach (var match in FindImages(markdown))
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Append(markdown, previous, match.Index - previous);
            previous = match.Index + match.Length;
            if (code.Any(range => match.Index >= range.Start && match.Index < range.End))
            { output.Append(match.Value); continue; }
            var reference = DecodeTarget(match.Target);
            if (reference is null) throw new ScientificPublicationContentException("Ein Abbildungspfad in der Publikation ist ungültig.");
            if (Uri.TryCreate(reference, UriKind.Absolute, out var remote) && remote.Scheme is "http" or "https")
            { output.Append(match.Value); continue; }
            // Historical manuscripts used a virtual sandbox prefix. Resolve it only inside
            // this same project; ordinary absolute paths still undergo the containment check.
            var sandboxReference = reference.StartsWith("/sandbox/", StringComparison.Ordinal);
            if (sandboxReference) reference = reference[9..];
            var candidate = sandboxReference ? Path.GetFullPath(Path.Combine(root, reference))
                : Path.IsPathRooted(reference) ? Path.GetFullPath(reference) : Path.GetFullPath(Path.Combine(source, reference));
            if (!File.Exists(candidate) && !Path.IsPathRooted(reference)) candidate = Path.GetFullPath(Path.Combine(root, reference));
            candidate = SafePath(root, Path.GetRelativePath(root, candidate));
            var image = await ReadImageAsync(candidate, DateTimeOffset.MinValue, MaximumImageBytes, cancellationToken).ConfigureAwait(false)
                ?? throw new ScientificPublicationContentException("Die lokale Publikationsabbildung konnte nicht geladen werden: " + reference
                    + ". Nutze eine vorhandene PNG- oder JPEG-Datei bis 8 MiB.");
            sourceFiles.Add(candidate);
            if (byHash.Add(image.Sha256))
            {
                total += image.Bytes.Length;
                if (images.Count >= MaximumImages || total > MaximumTotalBytes)
                    throw new ScientificPublicationContentException("Die Publikationsabbildungen überschreiten 64 Bilder oder 128 MiB.");
                images.Add(image);
            }
            output.Append("![").Append(EscapeCaption(match.Alt)).Append("](").Append(image.RelativePath).Append(')');
        }
        output.Append(markdown, previous, markdown.Length - previous);
        return new(output.ToString(), images.ToImmutable()) { SourceFiles = sourceFiles.ToArray() };
    }

    internal static string SafePath(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Any(char.IsControl))
            throw new UnauthorizedAccessException("Ungültiger Projektpfad.");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var path = Path.GetFullPath(Path.Combine(parent, relative));
        if (!path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Der Pfad verlässt das Projekt.");
        for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Verknüpfungen sind für Publikationsabbildungen nicht zulässig.");
        return path;
    }

    public static Task<PreparedImages> PrepareAsync(string markdown, string projectId,
        IResearchSandboxService sandbox, DateTimeOffset? runStartedAt, CancellationToken cancellationToken = default) =>
        PrepareCoreAsync(markdown, projectId, sandbox, runStartedAt, null, cancellationToken);

    internal static Task<PreparedImages> PrepareCanonicalAsync(string markdown, string projectId,
        IResearchSandboxService sandbox, IReadOnlyDictionary<string, string> measuredHashes,
        CancellationToken cancellationToken = default) =>
        PrepareCoreAsync(markdown, projectId, sandbox, DateTimeOffset.MinValue, measuredHashes, cancellationToken);

    private static async Task<PreparedImages> PrepareCoreAsync(string markdown, string projectId,
        IResearchSandboxService sandbox, DateTimeOffset? runStartedAt, IReadOnlyDictionary<string, string>? measuredHashes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(sandbox);
        var matches = FindImages(markdown);
        if (matches.Count == 0) return new(markdown, []);
        var code = CodeRanges(markdown);
        var images = ImmutableArray.CreateBuilder<ImageArtifact>();
        var byPath = new Dictionary<string, ImageArtifact?>(StringComparer.OrdinalIgnoreCase);
        var byHash = new Dictionary<string, ImageArtifact>(StringComparer.Ordinal);
        var output = new StringBuilder(markdown.Length);
        ResearchSandboxLayout? layout = null;
        var layoutAttempted = false;
        var previous = 0;
        var totalBytes = 0;
        foreach (var match in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Append(markdown, previous, match.Index - previous);
            previous = match.Index + match.Length;
            if (code.Any(range => match.Index >= range.Start && match.Index < range.End))
            {
                output.Append(match.Value); continue;
            }
            var reference = DecodeTarget(match.Target);
            if (reference is not null && Uri.TryCreate(reference, UriKind.Absolute, out var remote)
                && remote.Scheme is "http" or "https")
            {
                output.Append(match.Value); continue;
            }
            ImageArtifact? image = null;
            string? capacityFailure = null;
            try
            {
                if (runStartedAt is not null && reference is not null && SafeIdentifier().IsMatch(projectId))
                {
                    if (!layoutAttempted)
                    {
                        layoutAttempted = true;
                        layout = await sandbox.EnsureProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
                        if (layout.ProjectId != projectId) layout = null;
                    }
                    if (layout is not null && ResolvePublicationImage(layout, reference, measuredHashes) is { } resolved)
                    {
                        var path = resolved.Path;
                        if (!byPath.TryGetValue(path, out image))
                        {
                            if (File.Exists(path) && new FileInfo(path).Length > MaximumImageBytes)
                                capacityFailure = "Eine Publikationsabbildung ist größer als 8 MiB. Komprimiere den Plot; keine erforderliche Abbildung wurde still ausgelassen.";
                            var loaded = await ReadImageAsync(path, runStartedAt.Value,
                                MaximumImageBytes, cancellationToken).ConfigureAwait(false);
                            if (loaded is not null && resolved.ExpectedHash is not null
                                && !loaded.Sha256.Equals(resolved.ExpectedHash, StringComparison.OrdinalIgnoreCase)) loaded = null;
                            if (loaded is not null)
                            {
                                if (!byHash.TryGetValue(loaded.Sha256, out image))
                                {
                                    if (images.Count >= MaximumImages || (long)totalBytes + loaded.Bytes.Length > MaximumTotalBytes)
                                        capacityFailure = "Die Publikationsabbildungen überschreiten die Grenze von 64 verschiedenen Bildern bzw. 128 MiB. Teile den Bildumfang fachlich auf; keine erforderliche Abbildung wurde still ausgelassen.";
                                    else
                                    {
                                        image = loaded; images.Add(image); byHash.Add(image.Sha256, image);
                                        totalBytes += image.Bytes.Length;
                                    }
                                }
                            }
                            byPath[path] = image;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                             or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // An unavailable or unsafe picture must never suppress the mandatory publication.
            }
            if (capacityFailure is not null) throw new ScientificPublicationContentException(capacityFailure);
            if (image is null) output.Append(UnavailableCaption(match.Alt));
            else output.Append("![").Append(EscapeCaption(match.Alt)).Append("](").Append(image.RelativePath).Append(')');
        }
        output.Append(markdown, previous, markdown.Length - previous);
        return new(output.ToString(), images.ToImmutable());
    }

    private static async Task<ImageArtifact?> ReadImageAsync(string path, DateTimeOffset runStartedAt,
        int remainingBytes, CancellationToken token)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LastWriteTimeUtc < runStartedAt.UtcDateTime || info.Length is < 24 or > MaximumImageBytes
            || info.Length > remainingBytes) return null;
        var before = info.LastWriteTimeUtc;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, useAsync: true);
        var bytes = new byte[(int)info.Length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (stream.ReadByte() != -1) return null;
        info.Refresh();
        if (info.LastWriteTimeUtc != before || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        string extension;
        if (bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            if (!bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) || bytes.Length < 45
                || !bytes.AsSpan(bytes.Length - 12, 12).SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 })) return null;
            var width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
            var height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
            if (width == 0 || height == 0 || width > 16000 || height > 16000 || (ulong)width * height > 64_000_000) return null;
            extension = ".png";
        }
        else if (bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255 && bytes[^2] == 255 && bytes[^1] == 217)
            extension = ".jpg";
        else return null;
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new("figures/" + hash + extension, hash, ImmutableArray.CreateRange(bytes));
    }

    private static string? DecodeTarget(string value)
    {
        try
        {
            value = value.Trim();
            if (value.StartsWith('<') && value.EndsWith('>')) value = value[1..^1];
            value = MarkdownEscape().Replace(value, "$1");
            value = Uri.UnescapeDataString(value).Replace('\\', '/');
            return value.Length is > 0 and <= 4096 && !value.Any(char.IsControl) ? value : null;
        }
        catch (UriFormatException) { return null; }
    }

    private static string? RelativeArtifactPath(string reference)
    {
        if (reference.StartsWith("/sandbox/artifacts/", StringComparison.Ordinal)) reference = reference[19..];
        else if (reference.StartsWith("artifacts/", StringComparison.Ordinal)) reference = reference[10..];
        if (reference.StartsWith('/') || reference.Contains(':') || reference.Contains('?') || reference.Contains('#')) return null;
        var parts = reference.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.'))) return null;
        return Path.GetExtension(reference).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" ? reference : null;
    }

    private static (string Path, string? ExpectedHash)? ResolvePublicationImage(ResearchSandboxLayout layout,
        string reference, IReadOnlyDictionary<string, string>? measuredHashes)
    {
        if (reference.StartsWith("/sandbox/work/", StringComparison.Ordinal)) reference = reference[9..];
        if (reference.StartsWith("work/", StringComparison.Ordinal))
        {
            if (measuredHashes is null || !measuredHashes.TryGetValue(reference, out var expected)
                || expected.Length != 64 || !expected.All(char.IsAsciiHexDigit)) return null;
            var relative = reference[5..];
            if (RelativeArtifactPath(relative) != relative) return null;
            _ = SafePath(layout.RootPath, Path.GetRelativePath(layout.RootPath, layout.WorkPath));
            return (SafePath(layout.WorkPath, relative), expected);
        }
        if (RelativeArtifactPath(reference) is not { } artifact) return null;
        _ = SafePath(layout.RootPath, Path.GetRelativePath(layout.RootPath, layout.ArtifactsPath));
        var artifactKey = "artifacts/" + artifact;
        var expectedHash = measuredHashes is not null && measuredHashes.TryGetValue(artifactKey, out var hash) ? hash : null;
        return (SafePath(layout.ArtifactsPath, artifact), expectedHash);
    }

    private static string UnavailableCaption(string caption)
    {
        var label = caption.Trim();
        if (label.Length > 240) label = label[..240] + "…";
        return "*Abbildung" + (label.Length == 0 ? "" : ": " + EscapeCaption(label)) + " · lokale Bilddatei nicht verfügbar.*";
    }

    /// <summary>
    /// The caption for the renderer (renderCaption in markdown.js), which typesets it like body text: formulas, code
    /// and emphasis stay as written, only HTML characters outside formulas and code become entities.
    /// </summary>
    internal static string EscapeCaption(string caption)
    {
        var output = new StringBuilder(caption.Length);
        for (var index = 0; index < caption.Length;)
        {
            var end = LiteralEnd(caption, index, caption.Length);
            if (end > index)
            {
                // An image start would be read as a figure of its own; a space changes no formula.
                output.Append(caption[index..end].Replace("![", "! [", StringComparison.Ordinal));
                index = end;
                continue;
            }
            _ = caption[index] switch
            {
                '&' => output.Append("&amp;"),
                '<' => output.Append("&lt;"),
                '>' => output.Append("&gt;"),
                '!' when index + 1 < caption.Length && caption[index + 1] == '[' => output.Append("\\!"),
                var character => output.Append(character),
            };
            index++;
        }
        return output.ToString();
    }

    private sealed record ImageMatch(int Index, int Length, string Value, string Alt, string Target);

    /// <summary>
    /// The image references of the text. As in Markdown a caption may contain balanced or escaped square brackets, and
    /// brackets in its formulas and code do not count.
    /// </summary>
    private static List<ImageMatch> FindImages(string markdown)
    {
        var result = new List<ImageMatch>();
        for (var start = markdown.IndexOf("![", StringComparison.Ordinal); start >= 0;)
        {
            var next = start + 2;
            var lineEnd = markdown.AsSpan(next).IndexOfAny('\r', '\n') is >= 0 and var length ? next + length : markdown.Length;
            var match = CaptionEnds(markdown, next, lineEnd)
                .Select(end => (End: end, Target: ImageTarget().Match(markdown, end)))
                .FirstOrDefault(static candidate => candidate.Target is { Success: true });
            if (match.Target is { } target)
            {
                next = target.Index + target.Length;
                result.Add(new(start, next - start, markdown[start..next], markdown[(start + 2)..match.End], target.Groups["target"].Value));
            }
            start = markdown.IndexOf("![", next, StringComparison.Ordinal);
        }
        return result;
    }

    // The balanced end first; with an unbalanced bracket the first one that a target follows, but never beyond another image.
    private static IEnumerable<int> CaptionEnds(string text, int start, int lineEnd)
    {
        var depth = 0;
        for (var index = start; index < lineEnd; index++)
        {
            if (LiteralEnd(text, index, lineEnd) is var end && end > index) { index = end - 1; continue; }
            if (text[index] == '\\') index++;
            else if (text[index] == '[') depth++;
            else if (text[index] == ']' && depth-- == 0) { yield return index; break; }
        }
        for (var index = start; index < lineEnd; index++)
        {
            if (text[index] == '\\') index++;
            else if (text[index] == '!' && index + 1 < lineEnd && text[index + 1] == '[') yield break;
            else if (text[index] == ']') yield return index;
        }
    }

    // The end of the formula or inline code that starts here, by the rules of markdown.js; otherwise the same index.
    private static int LiteralEnd(string text, int index, int limit)
    {
        if (text[index] == '`')
        {
            var ticks = 1;
            while (index + ticks < limit && text[index + ticks] == '`') ticks++;
            var close = text.IndexOf(new string('`', ticks), index + ticks, limit - index - ticks, StringComparison.Ordinal);
            return close < 0 ? index : close + ticks;
        }
        string delimiter;
        int body;
        if (text[index] == '$')
        {
            delimiter = index + 1 < limit && text[index + 1] == '$' ? "$$" : "$";
            body = index + delimiter.Length;
        }
        else if (text[index] == '\\' && index + 1 < limit && text[index + 1] == '(') (delimiter, body) = ("\\)", index + 2);
        else return index;
        if (delimiter[0] == '$' && index > 0 && text[index - 1] == '\\') return index;
        for (var end = body; end + delimiter.Length <= limit; end++)
        {
            if (string.CompareOrdinal(text, end, delimiter, 0, delimiter.Length) == 0)
                return end == body || delimiter == "$" && (char.IsWhiteSpace(text[body]) || char.IsWhiteSpace(text[end - 1]))
                    ? index : end + delimiter.Length;
            if (text[end] == '\\') end++;
        }
        return index;
    }

    internal static List<(int Start, int End)> CodeRanges(string markdown)
    {
        var result = new List<(int, int)>();
        var fenceStart = -1;
        char fence = '\0'; var fenceLength = 0;
        var offset = 0;
        foreach (var line in markdown.Split('\n'))
        {
            var text = line.TrimStart(' ');
            var indent = line.Length - text.Length;
            var markerLength = text.Length > 0 && text[0] is '`' or '~' ? text.TakeWhile(ch => ch == text[0]).Count() : 0;
            if (fenceStart >= 0)
            {
                if (indent <= 3 && markerLength >= fenceLength && text[0] == fence && string.IsNullOrWhiteSpace(text[markerLength..]))
                {
                    result.Add((fenceStart, offset + line.Length + 1)); fenceStart = -1;
                }
            }
            else if (indent <= 3 && markerLength >= 3)
            {
                fenceStart = offset; fence = text[0]; fenceLength = markerLength;
            }
            else
            {
                foreach (Match code in InlineCode().Matches(line)) result.Add((offset + code.Index, offset + code.Index + code.Length));
            }
            offset += line.Length + 1;
        }
        if (fenceStart >= 0) result.Add((fenceStart, markdown.Length));
        return result;
    }

    [GeneratedRegex(@"\G\]\(\s*(?<target><[^>\r\n]+>|(?:\\.|[^\s()\\]|\([^()\r\n]*\))+)(?:\s+(?:""[^""\r\n]*""|'[^'\r\n]*'))?\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex ImageTarget();
    [GeneratedRegex(@"\\([\\`*_{}\[\]()#+.!<> -])", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownEscape();
    [GeneratedRegex(@"(?<ticks>`+)(?<content>[^`\r\n]+)\k<ticks>", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCode();
    [GeneratedRegex(@"^figures/[a-f0-9]{64}\.(png|jpg)$", RegexOptions.CultureInvariant)]
    private static partial Regex OutputPath();
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifier();
}
