using System.Globalization;
using System.Text.Json.Nodes;

namespace Missum.UnrealAdapter;

/// <summary>
/// unreal.landscape: Höhenkarten rechnet der Adapter selbst (schnell, ohne den Editor zu blockieren);
/// der Editor legt die Landschaft an, formt sie um und gibt ihr ein Material.
/// </summary>
internal static partial class Program
{
    private static readonly string[] HeightmapExtensions = [".png", ".r16", ".raw"];

    private const string TerrainPreviewPrompt =
        "Höhenkarte von oben als geschummerte Höhenstufenkarte: Blau = Wasser unter dem Wasserspiegel, Grün = tief, "
        + "Braun = mittel, Grau = steil oder hoch, Weiß = Gipfel; dunklere Linien sind Höhenlinien, Licht kommt von links oben. "
        + "Ausgerichtet wie eine Karte: oben im Bild ist vorn (+X in Unreal), rechts ist rechts (+Y); die Bildmitte ist die Mitte der Landschaft. "
        + "Koordinaten der Formen sind Meter relativ zu dieser Mitte (x vorn, y rechts).";

    /// <summary>Was die Höhenkarte für create/heightmap/generate vorbereitet hat: Dateien, Werte, Vorschau.</summary>
    private sealed record TerrainOutcome(JsonObject Report, string PreviewPath);

    private static string TerrainDirectory => Path.Combine(CaptureDirectory, "Terrain");

    private static string TerrainStem() => Path.Combine(TerrainDirectory, "terrain-"
        + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-"
        + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..6]);

    /// <summary>A heightmap file the model names must lie inside the project folder.</summary>
    private static string WorkspaceHeightmap(string raw)
    {
        var full = ResolveReparsePoint(Path.GetFullPath(Path.IsPathFullyQualified(raw) ? raw : Path.Combine(Workspace, raw)));
        if (!full.StartsWith(Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ToolException("unreal.landscape_outside_workspace", "Höhenkarten müssen innerhalb des Projektordners liegen.");
        if (!HeightmapExtensions.Contains(Path.GetExtension(full).ToLowerInvariant()))
            throw new ToolException("unreal.landscape_heightmap_format", "Höhenkarten: PNG (am besten 16 Bit Graustufen), R16 oder RAW.");
        if (!File.Exists(full)) throw new ToolException("unreal.landscape_heightmap_missing", "Die Höhenkarte fehlt: " + full);
        return full;
    }

    /// <summary>
    /// unreal.landscape operation=generate: rechnet eine Höhenkarte nach Beschreibung und zeigt sie als Vorschau,
    /// ohne den Editor zu berühren. Die Dateien lassen sich danach mit create (heightmapPath, zScale, xyScale) anwenden.
    /// </summary>
    private static JsonObject GenerateTerrain(JsonObject args)
    {
        var spec = args["terrain"] as JsonObject ?? args;
        var (field, cell, notes) = BuildField(spec, null);
        var zScale = args["zScale"] is not null ? Heightmaps.Num(args, "zScale", 100) : Heightmaps.ZScaleFor(field);
        var stem = TerrainStem();
        var values = Heightmaps.ToUnreal(field, zScale, 0, out var clipped);
        Heightmaps.WriteGray16(stem + "-height.png", values, field.Width, field.Height);
        var outcome = Describe(field, cell, spec, stem, notes);
        var report = outcome.Report;
        report["tool"] = "unreal.landscape";
        report["heightmapPath"] = stem + "-height.png";
        report["resolution"] = new JsonArray(field.Width, field.Height);
        report["xyScale"] = Math.Round(cell * 100, 4);
        report["zScale"] = zScale;
        if (clipped > 0) report["clippedPixels"] = clipped;
        report["apply"] = new JsonObject
        {
            ["create"] = new JsonObject { ["operation"] = "create", ["heightmapPath"] = stem + "-height.png",
                ["xyScale"] = Math.Round(cell * 100, 4), ["zScale"] = zScale },
            ["note"] = "Gleiche Form direkt anlegen: unreal.landscape mit diesen Werten. Eine vorhandene Landschaft umformen: "
                + "operation=heightmap mit derselben terrain-Beschreibung (wird auf ihre Auflösung gerechnet).",
        };
        AttachSight(report, outcome.PreviewPath, args, analyzeByDefault: true);
        return report;
    }

    /// <summary>Bereitet create und heightmap vor: Höhenkarte rechnen oder lesen, Dateien schreiben, Argumente setzen.</summary>
    private static async Task<TerrainOutcome?> PrepareLandscapeAsync(string verb, JsonObject args, JsonObject endpoint, CancellationToken token)
    {
        var spec = args["terrain"] as JsonObject;
        var file = String(args, "heightmapPath");
        if (spec is null && file.Length == 0) return null;
        args.Remove("terrain");
        var stem = TerrainStem();
        if (verb == "create")
        {
            Heightmaps.Field field; double cell; var notes = new List<string>();
            if (spec is not null)
            {
                (field, cell, notes) = BuildField(spec, null);
                var zScale = args["zScale"] is not null ? Heightmaps.Num(args, "zScale", 100) : Heightmaps.ZScaleFor(field);
                var values = Heightmaps.ToUnreal(field, zScale, 0, out var clipped);
                if (clipped > 0) notes.Add($"{clipped} Pixel lagen außerhalb des 16-Bit-Bereichs und wurden gekappt; zScale größer wählen.");
                Heightmaps.WriteGray16(stem + "-height.png", values, field.Width, field.Height);
                args["heightmapPath"] = stem + "-height.png";
                args["zScale"] = zScale;
                args["xyScale"] = Math.Round(cell * 100, 4);
                // Die Vorschau zeigt Wasser unter waterLevel; der Editor setzt dort eine echte Wasserfläche.
                if (spec["waterLevel"] is not null) args["waterLevel"] = Heightmaps.Num(spec, "waterLevel", 0);
            }
            else
            {
                var full = WorkspaceHeightmap(file);
                var (values, width, height) = ReadHeightmap(full);
                var zScale = Heightmaps.Num(args, "zScale", 100);
                cell = Heightmaps.Num(args, "xyScale", 100) / 100.0;
                field = Heightmaps.FromUnreal(values, width, height, zScale, 0);
                if (!full.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !IsGray16(full))
                {
                    // Der Dialog liest 16-Bit-Graustufen am genauesten; alles andere wird umgeschrieben.
                    Heightmaps.WriteGray16(stem + "-height.png", values, width, height);
                    full = stem + "-height.png";
                }
                args["heightmapPath"] = full;
                if (Array.IndexOf(Heightmaps.RecommendedSizes, width) < 0 || width != height)
                    notes.Add($"{width}×{height} ist keine empfohlene Kantenlänge ({string.Join(", ", Heightmaps.RecommendedSizes)}); Unreal passt die Komponenten an.");
            }
            return Describe(field, cell, spec ?? new JsonObject(), stem, notes);
        }
        // heightmap: auf die vorhandene Landschaft rechnen.
        var read = await SendAsync(endpoint, "landscape.read", new JsonObject(), token).ConfigureAwait(false);
        var landscape = SelectLandscape(read, String(args, "landscape"));
        var resolution = landscape["resolution"] as JsonArray;
        var targetWidth = resolution?[0]?.GetValue<int>() ?? 0; var targetHeight = resolution?[1]?.GetValue<int>() ?? 0;
        if (targetWidth < 2 || targetHeight < 2) throw new ToolException("unreal.landscape_resolution", "Die Auflösung der Landschaft ist unbekannt.");
        var scale = landscape["scale"] as JsonObject;
        var landscapeCell = Heightmaps.Num(scale, "x", 100) / 100.0;
        var landscapeZ = Heightmaps.Num(scale, "z", 100);
        Heightmaps.Field shaped; var shapeNotes = new List<string>();
        ushort[] encoded;
        if (spec is not null)
        {
            (shaped, _, shapeNotes) = BuildField(spec, (targetWidth, targetHeight, landscapeCell));
            encoded = Heightmaps.ToUnreal(shaped, landscapeZ, 0, out var clipped);
            if (clipped > 0) shapeNotes.Add($"{clipped} Pixel passen nicht in den Höhenbereich dieser Landschaft (zScale {landscapeZ}) und wurden gekappt.");
        }
        else
        {
            var (values, width, height) = ReadHeightmap(WorkspaceHeightmap(file));
            encoded = Heightmaps.Resample(values, width, height, targetWidth, targetHeight);
            if (width != targetWidth || height != targetHeight) shapeNotes.Add($"Von {width}×{height} auf {targetWidth}×{targetHeight} umgerechnet.");
            shaped = Heightmaps.FromUnreal(encoded, targetWidth, targetHeight, landscapeZ, 0);
        }
        args.Remove("heightmapPath");
        Heightmaps.WriteRg(stem + "-rg.png", encoded, targetWidth, targetHeight);
        args["rgPath"] = stem + "-rg.png";
        args["landscape"] = String(landscape, "name");
        return Describe(shaped, landscapeCell, spec ?? new JsonObject(), stem, shapeNotes);
    }

    private static JsonObject SelectLandscape(JsonObject read, string wanted)
    {
        var all = (read["landscapes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (all.Count == 0) throw new ToolException("unreal.landscape_missing", "Die Karte hat keine Landschaft. Zuerst operation=create.");
        if (wanted.Length == 0) return all[0];
        return all.FirstOrDefault(item => string.Equals(String(item, "name"), wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(String(item, "label"), wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolException("unreal.landscape_unknown", "Keine Landschaft " + wanted + ".");
    }

    private static (ushort[] Values, int Width, int Height) ReadHeightmap(string path)
    {
        try { return Heightmaps.Read(path); }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            throw new ToolException("unreal.landscape_heightmap_invalid", exception.Message);
        }
    }

    private static bool IsGray16(string path)
    {
        Span<byte> header = stackalloc byte[26];
        using var stream = File.OpenRead(path);
        return stream.Read(header) == 26 && header[24] == 16 && header[25] == 0;
    }

    /// <summary>Rechnet die Beschreibung auf eine Auflösung; ohne Ziel wählt sie sich aus sizeMeters und cellMeters.</summary>
    private static (Heightmaps.Field Field, double Cell, List<string> Notes) BuildField(JsonObject spec, (int Width, int Height, double Cell)? target)
    {
        var notes = new List<string>();
        int width, height; double cell;
        if (target is { } fixedSize) (width, height, cell) = fixedSize;
        else
        {
            var size = Heightmaps.Num(spec, "sizeMeters", 0);
            var wanted = (int)Heightmaps.Num(spec, "resolution", 0);
            if (wanted > 0)
            {
                width = height = Math.Clamp(wanted, 64, 8129);
                cell = size > 0 ? size / (width - 1) : Heightmaps.Num(spec, "cellMeters", 1);
            }
            else
            {
                cell = Math.Clamp(Heightmaps.Num(spec, "cellMeters", 1), 0.25, 16);
                width = height = Heightmaps.ResolutionFor(size > 0 ? size : 504, cell);
                if (size > 0) cell = size / (width - 1);
            }
        }
        if ((long)width * height > 4033L * 4033L)
            throw new ToolException("unreal.landscape_too_large", "Höchstens 4033×4033 Punkte; cellMeters größer wählen.");
        return (Heightmaps.Generate(spec, width, height, cell, notes), cell, notes);
    }

    private static TerrainOutcome Describe(Heightmaps.Field field, double cell, JsonObject spec, string stem, List<string> notes)
    {
        var water = spec["waterLevel"] is not null ? Heightmaps.Num(spec, "waterLevel", 0) : (double?)null;
        var (min, max) = field.Range();
        var contour = Heightmaps.Num(spec, "contourMeters", Math.Max(1, Math.Round((max - min) / 12.0)));
        var preview = stem + "-preview.png";
        Heightmaps.WritePreview(preview, field, cell, water, contour);
        var report = new JsonObject
        {
            ["terrain"] = new JsonObject
            {
                ["resolution"] = new JsonArray(field.Width, field.Height),
                ["cellMeters"] = Math.Round(cell, 4),
                ["sizeMeters"] = new JsonArray(Math.Round((field.Width - 1) * cell, 1), Math.Round((field.Height - 1) * cell, 1)),
                ["heights"] = Heightmaps.Stats(field, cell),
                ["contourMeters"] = contour,
                ["notes"] = notes.Count > 0 ? new JsonArray(notes.Select(note => (JsonNode)JsonValue.Create(note)!).ToArray()) : null,
                ["files"] = new JsonObject { ["preview"] = preview },
            },
        };
        return new TerrainOutcome(report, preview);
    }

    private static void AttachSight(JsonObject output, string previewPath, JsonObject args, bool analyzeByDefault)
    {
        var (path, hash, mediaType) = VerifyCapture(previewPath);
        output["imagePath"] = path; output["sha256"] = hash; output["mediaType"] = mediaType;
        var analyze = args["analyze"] is JsonValue value && value.TryGetValue<bool>(out var wanted) ? wanted : analyzeByDefault;
        output["sight"] = new JsonObject { ["analyze"] = analyze, ["prompt"] = TerrainPreviewPrompt,
            ["expect"] = String(args, "expect").Trim(), ["question"] = String(args, "question").Trim(), ["kind"] = "image" };
    }
}
