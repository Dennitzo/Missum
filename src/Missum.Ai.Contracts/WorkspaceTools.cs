using System.Text.Json;

namespace Missum.Ai.Contracts;

/// <summary>Shared schema validation for native workspace tools.</summary>
public static class WorkspaceTools
{
    public const string ImageInput = "image.input";
    public const string ImageEdit = "image.edit";
    public const string Open = "workspace.open";
    public static bool IsLocal(string name) => name is ImageInput or ImageEdit or Open;

    public static void Validate(string name, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw new ArgumentException("Werkzeugargumente müssen ein Objekt sein.");
        string[] allowed = name switch
        {
            ImageInput => ["operation", "path", "windowId"],
            ImageEdit => ["path", "uploadId", "name", "format", "resolution", "upscale", "filter"],
            Open => ["path"],
            _ => throw new ArgumentException("Unbekanntes Workspace-Werkzeug."),
        };
        if (args.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal)))
            throw new ArgumentException("Unbekannte Werkzeugeigenschaft.");
        if (name == Open) { Text(args, "path", 1024); return; }
        if (name == ImageEdit)
        {
            if (AttachedImage(args) is null) Text(args, "path", 1024);
            Optional(args, "name", 80);
            ImageSettings.Validate(args);
            if (ImageSettings.FromArguments(args).IsEmpty) throw new ArgumentException("image.edit braucht mindestens format, resolution, upscale oder filter.");
            return;
        }
        var operation = Text(args, "operation", 20);
        if (operation == "file") Text(args, "path", 1024);
        else if (operation == "capture") Text(args, "windowId", 100);
        else if (operation != "windows") throw new ArgumentException("Ungültige Bildoperation.");
    }

    /// <summary>The upload an image.edit call changes instead of a project file; an upload id given as path counts as well.</summary>
    public static string? AttachedImage(JsonElement args) =>
        Optional(args, "uploadId", 200) ?? (args.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
            && path.GetString()!.StartsWith("upload-", StringComparison.Ordinal) && !path.GetString()!.Contains('.', StringComparison.Ordinal)
            ? path.GetString() : null);

    private static string? Optional(JsonElement args, string name, int maximum) =>
        args.TryGetProperty(name, out _) ? Text(args, name, maximum) : null;

    private static string Text(JsonElement args, string name, int maximum) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) && text.Length <= maximum
            ? text : throw new ArgumentException($"Ungültiges Feld: {name}.");
}
