using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.UnrealAdapter;

internal static partial class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Action = "com.missum.unreal/edit";
    // Das Gateway erlaubt höchstens 16 Modellwerkzeuge pro Aktion. Deshalb bündelt das
    // Manifest die Editorbefehle in Gruppenwerkzeuge; hier steht die Übersetzung zurück.
    private static readonly Dictionary<string, string[]> GroupedCommands =
        new Dictionary<string, string[]>
        {
            ["unreal.level"] = ["list", "create", "open", "save", "read"],
            ["unreal.asset"] = ["overview", "search", "list", "read", "preview", "import"],
            ["unreal.material"] = ["create", "read", "edit", "assign", "surface"],
            ["unreal.actor"] = ["place", "scatter", "read", "set", "remove", "verify"],
            ["unreal.camera"] = ["view", "create", "set", "frame"],
            ["unreal.light"] = ["create", "set", "read", "sky", "skyRead"],
            ["unreal.blueprint"] = ["create", "read", "edit", "compile", "save", "template", "classes"],
            ["unreal.toolset"] = ["list", "describe", "call"],
            ["unreal.landscape"] = ["read", "create", "heightmap", "material", "generate", "scatter", "regenerate", "pcgRead"],
            ["unreal.project"] = ["read", "plugin", "restart", "launcher", "fabSearch", "fabLibrary", "fabDetails",
                "fabSignin", "fabInstall", "fabStatus"],
            ["unreal.ui"] = ["create", "read", "preview", "attach", "snapshot", "act", "look"],
        };

    // Operationen, deren Editorbefehl nicht <Werkzeug>.<Operation> heißt: zusammengelegte Werkzeuge
    // (Himmel unter Licht, Klassen unter Blueprint, Fab unter Projekt, Editorbedienung unter UI).
    private static readonly Dictionary<string, string> CommandAliases = new()
    {
        ["unreal.light:sky"] = "sky.create", ["unreal.light:skyRead"] = "sky.read",
        ["unreal.blueprint:classes"] = "class.search",
        // PCG gehört zum Gelände: ein eigenes Werkzeug sprengte das Limit von 16 Werkzeugen je Lauf.
        ["unreal.landscape:scatter"] = "pcg.scatter", ["unreal.landscape:regenerate"] = "pcg.generate",
        ["unreal.landscape:pcgRead"] = "pcg.read",
        ["unreal.project:fabSearch"] = "fab.search", ["unreal.project:fabLibrary"] = "fab.library",
        ["unreal.project:fabDetails"] = "fab.details", ["unreal.project:fabSignin"] = "fab.signin",
        ["unreal.project:fabInstall"] = "fab.install", ["unreal.project:fabStatus"] = "fab.status",
        ["unreal.ui:snapshot"] = "editor.snapshot", ["unreal.ui:act"] = "editor.act", ["unreal.ui:look"] = "editor.look",
    };

    // Teiloperationen von unreal.blueprint mit operation=edit. Sie laufen alle über blueprint.edit;
    // die Laufzeit liest die Teiloperation aus dem Argument operation.
    internal static readonly string[] BlueprintEdits =
    [
        "variable.add", "variable.remove", "variable.default", "graph.create", "graph.remove", "event.override",
        "node.add", "node.remove", "node.types", "pin.connect", "pin.disconnect", "pin.set",
        "component.add", "component.remove", "component.set", "dsl.read", "dsl.write", "dsl.docs",
    ];

    // Lesende Teiloperationen ändern nichts Sichtbares und brauchen keine Sichtprüfung.
    private static readonly string[] ReadOnlyBlueprintEdits = ["node.types", "dsl.read", "dsl.docs"];

    // Gebündelte Werkzeuge tragen die Teiloperation im Feld operation; für edit steht die
    // eigentliche Teiloperation im Feld edit. Der Adapter übersetzt das in den granularen
    // Editorbefehl und entfernt die Steuerfelder, damit die Laufzeit sie nicht als Argument sieht.
    private static readonly string[] MaterialValueFields =
        ["baseColor", "emissiveColor", "metallic", "roughness", "specular", "opacity", "emissiveIntensity"];

    private static string GroupedCommand(string tool, JsonObject args, string[] verbs)
    {
        var verb = String(args, "operation");
        if (Array.IndexOf(verbs, verb) < 0)
            throw new ToolException("unreal.operation_unknown", $"Die Operation '{verb}' gehört nicht zu {tool}.");
        var prefix = tool[(tool.IndexOf('.') + 1)..];
        if (CommandAliases.TryGetValue(tool + ":" + verb, out var aliased))
        {
            args.Remove("operation");
            return aliased;
        }
        if (verb != "edit")
        {
            args.Remove("operation");
            return prefix + "." + verb;
        }
        var sub = String(args, "edit");
        // Models send material values directly (operation=edit, baseColor, roughness ...) without
        // the edit field; that is the "values" sub-operation, not an unknown request.
        if (sub.Length == 0 && prefix == "material"
            && MaterialValueFields.Any(field => args[field] is not null))
            sub = "values";
        if (sub.Length == 0)
            throw new ToolException("unreal.operation_unknown", prefix == "material"
                ? "Für unreal.material mit operation=edit fehlt edit (parameter, expression.add, …) oder ein Wert wie baseColor, metallic, roughness."
                : $"Für {tool} mit operation=edit ist das Feld edit erforderlich.");
        if (prefix == "blueprint")
        {
            if (Array.IndexOf(BlueprintEdits, sub) < 0)
                throw new ToolException("unreal.operation_unknown",
                    "Die Blueprint-Operation wird nicht unterstützt. edit ist eine von: " + string.Join(", ", BlueprintEdits) + ".");
            args.Remove("edit");
            args["operation"] = JsonValue.Create(sub);
            return "blueprint.edit";
        }
        // Material: die Teiloperation wird zum Argument operation des Editorbefehls.
        args["operation"] = JsonValue.Create(sub);
        return "material.edit";
    }
    private static string Workspace => Path.TrimEndingDirectorySeparator(Path.GetFullPath(
        Environment.GetEnvironmentVariable("ASSISTANT_EXTENSION_WORKSPACE_ROOT")
        ?? throw new ToolException("unreal.workspace_missing", "Wähle zuerst einen vorhandenen Projektordner.")));
    private static string Root => Path.Combine(Path.GetTempPath(), "missum-program-integrations");
    /// <summary>
    /// Aufnahmen liegen im Projektordner der Sitzung (Captures\Unreal), nie im temporären Ordner;
    /// dieselbe Regel setzt UnrealApplicationLauncher.CaptureDirectory beim Editorstart.
    /// </summary>
    internal static string CaptureDirectoryFor(string workspace) =>
        Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace)), "Captures", "Unreal");
    private static string CaptureDirectory => CaptureDirectoryFor(Workspace);
    private static string StatePath => Path.Combine(Root, "unreal-workspaces",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Workspace.ToUpperInvariant()))), "unreal.json");

    private static async Task Main()
    {
        Console.InputEncoding = new UTF8Encoding(false, true);
        Console.OutputEncoding = new UTF8Encoding(false, true);
        var id = "unknown";
        try
        {
            var root = JsonNode.Parse(await Console.In.ReadLineAsync().ConfigureAwait(false) ?? "") as JsonObject
                ?? throw new ToolException("adapter.no_request", "Der ExtensionHost hat keine Aktion übergeben.");
            id = String(root, "requestId", "unknown");
            if (String(root, "type") != "action.invoke") throw new ToolException("adapter.unsupported_message", "Unbekannter Nachrichtentyp.");
            var payload = root["payload"] as JsonObject ?? new();
            if (String(payload, "actionId") != Action) throw new ToolException("adapter.unknown_action", "Unbekannte Unreal-Aktion.");
            var args = payload["arguments"] as JsonObject ?? new();
            var endpoint = args["_missumUnreal"] as JsonObject;
            var engines = args["_missumUnrealEngines"]?.DeepClone();
            var channel = args["_missumUnrealChannel"]?.DeepClone();
            var launcher = args["_missumUnrealLauncher"]?.DeepClone();
            args.Remove("_missumUnreal");
            args.Remove("_missumUnrealEngines");
            // The launch receipt must not travel into the editor arguments: it would change
            // the operation fingerprint and leak a local path into the command payload.
            args.Remove("_missumUnrealChannel");
            args.Remove("_missumUnrealLauncher");
            var result = await DispatchAsync(String(payload, "modelToolName"), args, endpoint, engines, channel, launcher).ConfigureAwait(false);
            await ReplyAsync("action.result", id, new JsonObject { ["result"] = result }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var code = ex is ToolException error ? error.Code : "unreal.adapter_failed";
            await ReplyAsync("host.error", id, new JsonObject { ["code"] = code, ["message"] = ex.Message }).ConfigureAwait(false);
        }
    }

    private static async Task<JsonObject> DispatchAsync(string tool, JsonObject args, JsonObject? endpoint,
        JsonNode? engines, JsonNode? launchChannel, JsonNode? launcher)
    {
        // The outer host already enforces the per-tool budget from the manifest. A shorter
        // internal limit would cancel heavy operations such as compiling a Blueprint of a
        // Character before the caller could report a result.
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        await using var stateLock = await LockWorkspaceAsync(token).ConfigureAwait(false);
        var state = LoadState();
        JsonObject? editor = null;
        if (endpoint is not null)
        {
            try { editor = await SendAsync(endpoint, "status", new JsonObject(), token).ConfigureAwait(false); }
            catch (Exception ex) when (tool == "unreal.status" && ex is SocketException or IOException)
            {
                // A stopped editor should not hide other discoverable windows.
            }
        }
        if (editor is not null) ValidateEditor(editor, endpoint!);
        if (tool == "unreal.status" || tool == "unreal.connect")
        {
            var windows = ObserveWindows(editor);
            if (args["visionReview"] is JsonObject review) return Review(state, review, editor);
            var result = new JsonObject
            {
                ["tool"] = tool, ["connected"] = editor is not null,
                ["instances"] = windows, ["selected"] = editor?.DeepClone(),
                ["availableEngines"] = engines,
                // Kanal getrennt vom Rest: der Start ist lokal belegt, die Fähigkeiten melden aus dem Editor.
                ["launchChannel"] = launchChannel?.DeepClone(),
                ["editorChannel"] = editor?["channel"]?.DeepClone(),
                ["editorCapabilities"] = editor?["capabilities"]?.DeepClone(),
                ["capabilityLimits"] = editor?["capabilityLimits"]?.DeepClone(),
                // Knoten und Pins (UE 5.8+), Epics Graph-DSL und die geladenen Toolsets dieses Editors.
                ["editorFeatures"] = editor?["editorFeatures"]?.DeepClone(),
                ["launcher"] = launcher?.DeepClone(),
                ["visionPending"] = OpenReview(state["visionPending"])?.DeepClone(),
                ["nextStep"] = editor is null
                    ? "Mit unreal.connect ein Arbeitsfenster öffnen. Bereits geöffnete Fenster werden nur beobachtet."
                    : "Inhalt des Projekts: unreal.asset operation=overview. Sichtprüfung: unreal.view.capture mit views "
                      + "(mehrere Blickwinkel in einem Aufruf, Befund im Ergebnis). Epics Editor-Toolsets über unreal.toolset.",
                ["channel"] = editor is not null
                    ? $"{String(editor["channel"], "type", "unknown")} über {String(editor["channel"], "pump", "unbekannt")}"
                    : launchChannel is null ? "kein laufender Editor" : $"{String(launchChannel, "channel", "unknown")} über {String(launchChannel, "pump", "unbekannt")}",
            };
            WriteStatus(editor, windows.Count, state);
            return result;
        }
        if (tool == "unreal.project" && String(args, "operation") == "launcher")
        {
            // Works without a running editor: it prepares the machine for the Fab download run.
            if (launcher is not JsonObject found)
                throw new ToolException("unreal.launcher_not_found",
                    "Der Epic Games Launcher wurde auf diesem Rechner nicht gefunden. Installiere ihn oder gib ihn manuell an.");
            found["tool"] = tool;
            found["nextStep"] = Boolean(found, "running")
                ? "Der Launcher ist offen. Im Steuerlauf kann die Fab-Bibliothek jetzt bedient werden."
                : "Der Launcherpfad ist bekannt, das Fenster wurde aber nicht beobachtet.";
            WriteStatus(editor, 0, state);
            return found;
        }
        if (tool == "unreal.landscape" && String(args, "operation") == "generate")
        {
            // Höhenkarte nur rechnen und ansehen: braucht keinen Editor.
            var generated = GenerateTerrain(args);
            WriteStatus(editor, 0, state);
            return generated;
        }
        if (editor is null) throw new ToolException("unreal.not_connected", "Unreal ist nicht verbunden. Zuerst unreal.connect aufrufen.");
        ValidateAssetPath(args);
        if (tool == "unreal.asset" && String(args, "operation") == "import") ValidateImportFile(args);
        var operationId = String(args, "operationId");
        if (operationId.Length == 0) operationId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        string? captureOperationId = null;
        var command = tool switch
        {
            _ when GroupedCommands.TryGetValue(tool, out var verbs) => GroupedCommand(tool, args, verbs),
            "unreal.view.capture" => "view.capture",
            "unreal.python" => "python.run",
            _ => throw new ToolException("unreal.tool_unknown", "Unbekanntes Unreal-Werkzeug."),
        };
        TerrainOutcome? terrain = null;
        if (command is "landscape.create" or "landscape.heightmap")
        {
            terrain = await PrepareLandscapeAsync(command[(command.IndexOf('.') + 1)..], args, endpoint!, token).ConfigureAwait(false);
            if (command == "landscape.create" && terrain is null)
                throw new ToolException("unreal.landscape_heightmap_missing",
                    "Für operation=create fehlt terrain (Beschreibung der Form) oder heightmapPath (Datei im Projektordner).");
        }
        var landscapeSight = (Expect: String(args, "expect").Trim(), Question: String(args, "question").Trim(), Analyze: args["analyze"]?.DeepClone());
        if (command.StartsWith("landscape.", StringComparison.Ordinal)) { args.Remove("expect"); args.Remove("question"); args.Remove("analyze"); }
        var visual = Boolean(args, "requireVisualReview");
        args.Remove("requireVisualReview");
        // Aufnahme und Assetvorschau liefern Bilder. Was geprüft werden soll (expect, question) und ob
        // das Gateway das Bild gleich auswertet (analyze), geht den Editor nichts an.
        // Editorbild (look), Spielvorschau (preview) und Fab-Bogen liefern ebenfalls Bilder; die Fab-Suche nur,
        // wenn Treffer Vorschaubilder haben, und preview stop=true gar keines.
        var pictures = command is "view.capture" or "asset.preview" or "editor.look" or "fab.search" or "fab.library"
            || (command == "ui.preview" && !Boolean(args, "stop"));
        var optionalPicture = command is "fab.search" or "fab.library";
        var expect = String(args, "expect").Trim();
        var question = String(args, "question").Trim();
        var analyze = args["analyze"] is not JsonValue analyzeValue || !analyzeValue.TryGetValue<bool>(out var wanted) || wanted;
        if (pictures)
        {
            args.Remove("expect"); args.Remove("question"); args.Remove("analyze");
            var directory = CaptureDirectory;
            Directory.CreateDirectory(directory);
            args["outputPath"] = Path.Combine(directory, (command switch
                {
                    "view.capture" => "unreal-", "asset.preview" => "assets-", "editor.look" => "editor-",
                    "ui.preview" => "game-ui-", _ => "fab-",
                })
                + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)[..8] + ".png");
        }
        if (command == "view.capture")
        {
            // A change that still waits for its picture claims the capture, whatever the caller named
            // it: the capture shows the current state either way. A capture that already exists does
            // not block the next one; the new picture simply replaces the pending review.
            if (PendingCaptureOperation(state["visionPending"]) is { } pendingId) operationId = pendingId;
            captureOperationId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        }
        args["operationId"] = captureOperationId ?? operationId;
        JsonObject output;
        try { output = await SendAsync(endpoint!, command, args, token).ConfigureAwait(false); }
        catch (ToolException exception) when (pictures && exception.Code is "unreal.capture_path" or "unreal.capture_root_missing")
        {
            // Kein Rückfall in einen temporären Ordner: die Aufnahme gehört in den Projektordner.
            throw new ToolException(exception.Code, exception.Message + " " + OlderEditorHint);
        }
        // Aufträge über mehrere Bilder (Aufnahmen, Vorschauen, Epic-Werkzeuge, Tests) meldet der Editor
        // erst über operation.status fertig; das gilt für jedes Kommando, das pending antwortet.
        var polled = String(output, "state") == "pending";
        while (String(output, "state") == "pending")
        {
            await Task.Delay(command == "toolset.call" ? 150 : 80, token).ConfigureAwait(false);
            output = await SendAsync(endpoint!, "operation.status", new JsonObject { ["operationId"] = String(args, "operationId") }, token).ConfigureAwait(false);
        }
        if (String(output, "state") == "failed" && (polled || pictures || command == "toolset.call"))
            throw new ToolException(String(output, "errorCode", pictures ? "unreal.capture_failed" : "unreal.operation_failed"),
                String(output, "errorMessage", pictures
                    ? "Die Editoraufnahme schlug fehl. Als Rückfall steht die Fensteraufnahme über image.input offen."
                    : "Der Editor meldete einen Fehler."));
        if (command == "toolset.call") VerifyToolsetImages(output);
        if (pictures && optionalPicture && String(output, "path").Length == 0) pictures = false;
        // Ein Button wie "Beenden" (quit) beendet das Spiel: dann gibt es kein Spielbild, und das ist das Ergebnis.
        if (pictures && command == "ui.preview" && String(output, "path").Length == 0
            && output["playing"] is JsonValue playingValue && playingValue.TryGetValue<bool>(out var playing) && !playing)
            pictures = false;
        if (pictures)
        {
            if (!string.Equals(String(output, "projectPath", String(editor, "projectPath")), String(editor, "projectPath"), StringComparison.OrdinalIgnoreCase)
                || String(output, "world", String(editor, "world")) != String(editor, "world")
                || String(output, "instanceId", String(editor, "instanceId")) != String(editor, "instanceId"))
                throw new ToolException("unreal.capture_changed", "Projekt oder Welt änderte sich während der Aufnahme.");
            var (path, hash, mediaType) = VerifyCapture(String(output, "path", String(args, "outputPath")));
            output.Remove("path"); output.Remove("startedAt"); output.Remove("startedWall");
            output["imagePath"] = path; output["sha256"] = hash; output["mediaType"] = mediaType;
            // Einzelbilder der Ansichten: dieselbe Prüfung, damit nur echte Aufnahmen weitergehen.
            if (output["images"] is JsonArray images)
                foreach (var image in images.OfType<JsonObject>())
                {
                    var (viewPath, viewHash, viewType) = string.Equals(String(image, "path"), path, StringComparison.OrdinalIgnoreCase)
                        ? (path, hash, mediaType) : VerifyCapture(String(image, "path"));
                    image.Remove("path");
                    image["imagePath"] = viewPath; image["sha256"] = viewHash; image["mediaType"] = viewType;
                }
            if (output["views"] is JsonArray views)
                foreach (var view in views.OfType<JsonObject>()) view.Remove("path");
            var prompt = String(output, "sightPrompt");
            output.Remove("sightPrompt");
            // sight ist der Auftrag an die Sichtprüfung: Missum lädt die Bilder hoch und das Gateway
            // wertet sie in demselben Schritt aus. Das Ergebnis steht dann als analysis und review dabei.
            // kind sagt, was die Bilder sind: eine Szene wird auf Mängel geprüft, ein Katalog (Asset-Vorschauen)
            // nur beschrieben, denn dort gibt es weder Boden noch Beleuchtung zu beurteilen.
            output["sight"] = new JsonObject { ["analyze"] = analyze, ["prompt"] = prompt,
                ["expect"] = expect, ["question"] = question,
                ["kind"] = command switch
                {
                    "asset.preview" or "fab.search" or "fab.library" => "catalog",
                    "editor.look" or "ui.preview" => "ui",
                    _ => "scene",
                } };
        }
        if (command == "view.capture")
        {
            output["operationId"] = operationId;
            state["visionPending"] = new JsonObject { ["operationId"] = operationId, ["sha256"] = String(output, "sha256"),
                ["projectPath"] = String(editor, "projectPath"), ["world"] = String(editor, "world"),
                ["instanceId"] = String(editor, "instanceId"), ["capturePath"] = String(output, "imagePath"),
                ["serverReview"] = analyze };
            output["vision"] = new JsonObject { ["loadTool"] = "image.input", ["analyzeTool"] = "media.analyze",
                ["instruction"] = analyze
                    ? "Der Sichtbefund steht in analysis und review, wenn die Auswertung gelang. Für eine weitere Frage "
                      + "an dasselbe Bild: imagePath mit image.input laden und mit media.analyze fragen."
                    : "Dieses Bild mit image.input laden, mit media.analyze prüfen und den Befund an unreal.status als visionReview melden." };
            SaveState(state);
        }
        else if (IsVisualMutation(command, args))
        {
            output["operationId"] = operationId;
            output["visualCheck"] = new JsonObject { ["required"] = visual };
            if (visual)
            {
                state["visionPending"] = new JsonObject { ["operationId"] = operationId, ["sha256"] = "",
                    ["projectPath"] = String(editor, "projectPath"), ["world"] = String(editor, "world"),
                    ["instanceId"] = String(editor, "instanceId") };
                SaveState(state);
            }
        }
        if (terrain is not null)
        {
            foreach (var (key, value) in terrain.Report) output[key] = value?.DeepClone();
            // Die Vorschau zeigt die gerechnete Form; ob sie in der Karte stimmt, zeigt erst unreal.view.capture.
            AttachSight(output, terrain.PreviewPath, new JsonObject { ["expect"] = landscapeSight.Expect,
                ["question"] = landscapeSight.Question, ["analyze"] = landscapeSight.Analyze }, analyzeByDefault: false);
        }
        if (command == "python.run" && String(args, "code").Contains("HighResShot", StringComparison.OrdinalIgnoreCase))
            output["captureNotice"] = HighResShotNotice;
        output["tool"] = tool;
        WriteStatus(editor, 0, state);
        return output;
    }

    // In the live run the agent fired HighResShot itself and then guessed the newest file in
    // Saved/Screenshots: the file arrives seconds later, during PIE it shows the game window, and
    // it picked an older picture of a different view. The result says so right away.
    // Ein Editor, den eine ältere Missum-Version startete, kennt nur den alten temporären Aufnahmeordner.
    private const string OlderEditorHint =
        "Der Editor wurde mit einer älteren Missum-Version gestartet; ihn speichern und schließen, dann mit "
        + "unreal.connect neu öffnen, damit Aufnahmen im Projektordner landen.";

    internal const string HighResShotNotice =
        "HighResShot schreibt asynchron, oft erst Sekunden später, und nimmt während einer Spielvorschau "
        + "das Spielfenster statt des Editor-Viewports auf. Die neueste Datei in Saved/Screenshots ist deshalb "
        + "nicht sicher diese Aufnahme. Für eine belegte Aufnahme unreal.view.capture verwenden; sie meldet "
        + "imagePath und sha256 des tatsächlichen Bildes.";

    /// <summary>The pending review the model still has to deliver; a capture the gateway analyses itself is none.</summary>
    internal static JsonNode? OpenReview(JsonNode? pending) =>
        pending is JsonObject open && !Boolean(open, "serverReview") ? open : null;

    /// <summary>The operation of a visible change that has no picture yet, or null.</summary>
    internal static string? PendingCaptureOperation(JsonNode? pending) =>
        String(pending, "operationId") is { Length: > 0 } id && String(pending, "sha256").Length == 0 ? id : null;

    /// <summary>
    /// Changes that can be seen in the viewport get an operation identity and, when the caller
    /// asks for it, a pending visual review. Pure reads never do.
    /// </summary>
    internal static bool IsVisualMutation(string command, JsonObject? args = null) => command switch
    {
        // Der Viewport gehört nicht zur Karte: ihn zu bewegen oder auszurichten ändert nichts Sichtbares an ihr.
        "camera.view" => false,
        "camera.frame" => String(args, "cameraName").Length > 0,
        "camera.create" or "camera.set" or "view.capture" or "python.run" or "toolset.call" => true,
        "blueprint.edit" => Array.IndexOf(ReadOnlyBlueprintEdits, String(args, "operation")) < 0,
        // Speichern schreibt nur den sichtbaren Stand auf die Platte und verändert das Bild nicht.
        _ when command.StartsWith("blueprint.", StringComparison.Ordinal)
            => command is not ("blueprint.read" or "blueprint.compile" or "blueprint.save"),
        _ when command.StartsWith("level.", StringComparison.Ordinal)
            => command is not ("level.read" or "level.list" or "level.save"),
        _ when command.StartsWith("asset.", StringComparison.Ordinal)
            => command is not ("asset.read" or "asset.list" or "asset.overview" or "asset.search" or "asset.preview"),
        _ when command.StartsWith("actor.", StringComparison.Ordinal)
            => command is not ("actor.read" or "actor.verify"),
        _ when command.StartsWith("material.", StringComparison.Ordinal) => command != "material.read",
        _ when command.StartsWith("light.", StringComparison.Ordinal) => command != "light.read",
        _ when command.StartsWith("sky.", StringComparison.Ordinal) => command != "sky.read",
        _ when command.StartsWith("landscape.", StringComparison.Ordinal) => command != "landscape.read",
        _ when command.StartsWith("pcg.", StringComparison.Ordinal) => command != "pcg.read",
        // Ein Menü in die Karte zu hängen setzt einen Actor; Widgets selbst prüft ui.preview im Spiel.
        "ui.attach" => true,
        _ => false,
    };

    /// <summary>
    /// Images that an Epic tool returned were written by the editor into Missum's capture folder.
    /// Only a PNG/JPEG inside that folder whose hash matches the report is handed to the model.
    /// </summary>
    /// <summary>
    /// A capture the editor reports must be a PNG or JPEG inside the project's capture folder. Returns
    /// its full path, SHA-256 and media type; the adapter computes the hash itself.
    /// </summary>
    internal static (string Path, string Sha256, string MediaType) VerifyCapture(string reported, string? captureDirectory = null)
    {
        var root = (captureDirectory ?? CaptureDirectory) + Path.DirectorySeparatorChar;
        if (reported.Length == 0) throw new ToolException("unreal.capture_missing", "Der Editor meldete kein Bild.");
        var path = Path.GetFullPath(reported);
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new ToolException("unreal.capture_path", "Die Aufnahme liegt nicht im Aufnahmeordner des Projekts. " + OlderEditorHint);
        if (!File.Exists(path) || new FileInfo(path).Length is <= 8 or > 25 * 1024 * 1024)
            throw new ToolException("unreal.capture_missing", "Die Unreal-Aufnahme wurde nicht als gültige Bilddatei gespeichert.");
        var bytes = File.ReadAllBytes(path);
        var mediaType = bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ? "image/png"
            : bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF ? "image/jpeg"
            : throw new ToolException("unreal.capture_invalid", "Die Unreal-Aufnahme ist weder PNG noch JPEG.");
        return (path, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), mediaType);
    }

    private static void VerifyToolsetImages(JsonObject output)
    {
        if (output["images"] is not JsonArray images) return;
        var root = CaptureDirectory + Path.DirectorySeparatorChar;
        foreach (var image in images.OfType<JsonObject>())
        {
            var path = Path.GetFullPath(String(image, "imagePath"));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new ToolException("unreal.toolset_image_invalid", "Ein Bild des Toolsets liegt nicht im Aufnahmeordner "
                    + CaptureDirectory + ". " + OlderEditorHint);
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
            if (!string.Equals(hash, String(image, "sha256"), StringComparison.OrdinalIgnoreCase))
                throw new ToolException("unreal.toolset_image_invalid", "Ein Bild des Toolsets wurde nach der Aufnahme verändert.");
            image["sha256"] = hash;
        }
    }

    private static JsonObject Review(JsonObject state, JsonObject review, JsonObject? editor)
    {
        var verdict = String(review, "verdict");
        var summary = String(review, "summary").Trim();
        if (verdict is not ("verified" or "deviation" or "unavailable") || summary.Length == 0)
            throw new ToolException("unreal.vision_invalid", "Der Sichtbefund benötigt verdict und summary.");
        var pending = state["visionPending"] as JsonObject;
        var sha = String(review, "analyzedSha256").ToLowerInvariant();
        var matches = pending is not null && editor is not null
            && String(review, "operationId") == String(pending, "operationId")
            && (verdict == "unavailable" && sha.Length == 0
                || String(pending, "sha256").Length > 0 && String(pending, "sha256") == sha)
            && string.Equals(String(pending, "projectPath"), String(editor, "projectPath"), StringComparison.OrdinalIgnoreCase)
            && String(pending, "world") == String(editor, "world")
            && String(pending, "instanceId") == String(editor, "instanceId");
        var echo = new JsonObject { ["operationId"] = String(review, "operationId"), ["verdict"] = verdict,
            ["analyzedSha256"] = sha, ["matchesCapture"] = matches, ["summary"] = summary };
        if (matches) { state["visionPending"] = null; state["visionReview"] = echo.DeepClone(); SaveState(state); }
        WriteStatus(editor, 0, state);
        return new JsonObject { ["tool"] = "unreal.status", ["connected"] = editor is not null, ["visionReview"] = echo };
    }

    private static void ValidateEditor(JsonObject editor, JsonObject endpoint)
    {
        if (Number(editor, "processId") != Number(endpoint, "processId") || String(editor, "instanceId").Length == 0)
            throw new ToolException("unreal.identity_mismatch", "Die Editoridentität stimmt nicht mit der gestarteten Sitzung überein.");
        var path = Path.GetFullPath(String(editor, "projectPath"));
        if (!path.StartsWith(Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ToolException("unreal.project_outside_workspace", "Das Unreal-Projekt liegt außerhalb des Projektordners.");
    }

    /// <summary>
    /// Asset references may be a name, an object path, a Content-relative or a full file path: the
    /// editor resolves them against its asset registry and says what it found. Only a path that climbs
    /// out of its root is refused here.
    /// </summary>
    internal static void ValidateAssetPath(JsonObject args)
    {
        foreach (var key in new[] { "assetPath", "assetFolder", "folder" })
        {
            var asset = String(args, key).Replace('\\', '/');
            if (asset.Split('/').Any(static part => part == ".."))
                throw new ToolException("unreal.invalid_asset_path", $"{key} darf nicht mit .. aus dem Inhaltsordner führen.");
        }
    }

    private static readonly string[] ImportExtensions = [".fbx", ".obj", ".gltf", ".glb", ".usda", ".abc"];

    /// <summary>
    /// Import sources must stay inside the opened workspace. Reparse points are resolved first,
    /// so a link out of the workspace cannot smuggle a foreign file into the project.
    /// </summary>
    private static void ValidateImportFile(JsonObject args)
    {
        var raw = String(args, "filePath");
        if (raw.Length == 0) throw new ToolException("unreal.import_file_required", "Eine Importdatei fehlt.");
        var full = Path.GetFullPath(Path.IsPathFullyQualified(raw) ? raw : Path.Combine(Workspace, raw));
        var resolved = ResolveReparsePoint(full);
        var extension = Path.GetExtension(resolved).ToLowerInvariant();
        if (!ImportExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new ToolException("unreal.import_extension_unsupported",
                "Unterstützte Formate: " + string.Join(", ", ImportExtensions) + ".");
        if (!File.Exists(resolved))
            throw new ToolException("unreal.import_file_missing", "Die Importdatei existiert nicht: " + resolved);
        if (!resolved.StartsWith(Workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ToolException("unreal.import_outside_workspace",
                "Importdateien müssen innerhalb des Projektordners liegen.");
        args["filePath"] = resolved;
    }

    private static string ResolveReparsePoint(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            var file = new FileInfo(full);
            if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var fileTarget = file.ResolveLinkTarget(true);
                if (fileTarget is not null) full = Path.GetFullPath(fileTarget.FullName);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A link that cannot be read stays as it is; the workspace check below still applies.
        }
        var name = Path.GetFileName(full);
        var directory = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(directory)) return ResolveDirectory(full);
        return Path.GetFullPath(Path.Combine(ResolveDirectory(directory), name));
    }

    /// <summary>Follows directory links a bounded number of times so a link cannot leave the workspace.</summary>
    private static string ResolveDirectory(string directory)
    {
        var current = Path.GetFullPath(directory);
        for (var hop = 0; hop < 8; hop++)
        {
            DirectoryInfo info;
            try
            {
                info = new DirectoryInfo(current);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) == 0) return current;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return current;
            }
            var target = info.ResolveLinkTarget(true);
            if (target is null) return current;
            var next = Path.GetFullPath(target.FullName);
            if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase)) return current;
            current = next;
        }
        return current;
    }

    private static async Task<JsonObject> SendAsync(JsonObject endpoint, string command, JsonObject args, CancellationToken token)
    {
        var port = Number(endpoint, "port");
        var secret = String(endpoint, "token");
        if (port is < 1 or > 65535 || secret.Length < 32)
            throw new ToolException("unreal.endpoint_invalid", "Die Verbindung zum Unreal Editor ist ungültig.");
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
        await using var stream = client.GetStream();
        var id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var request = new JsonObject { ["token"] = secret, ["requestId"] = id, ["command"] = command,
            ["arguments"] = args.DeepClone() };
        var bytes = Encoding.UTF8.GetBytes(request.ToJsonString(Json) + "\n");
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
        if (line is null || line.Length > 4 * 1024 * 1024) throw new ToolException("unreal.reply_invalid", "Der Editor hat nicht gültig geantwortet.");
        var response = JsonNode.Parse(line) as JsonObject ?? throw new ToolException("unreal.reply_invalid", "Ungültige Editorantwort.");
        if (String(response, "requestId") != id) throw new ToolException("unreal.reply_mismatch", "Die Editorantwort gehört zu einem anderen Auftrag.");
        if (!Boolean(response, "ok"))
            throw new ToolException(String(response["error"], "code", "unreal.command_failed"),
                String(response["error"], "message", "Der Editor hat den Auftrag abgelehnt."));
        return response["result"]?.DeepClone() as JsonObject ?? new();
    }

    private static JsonArray ObserveWindows(JsonObject? editor = null)
    {
        var windows = new JsonArray();
        // The editor Missum launched is reachable through its channel; every other window is only observed.
        var channelProcess = editor is null ? 0 : Number(editor, "processId");
        foreach (var process in Process.GetProcessesByName("UnrealEditor"))
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero) continue;
                    var own = channelProcess > 0 && process.Id == channelProcess;
                    windows.Add(new JsonObject
                    {
                        ["processId"] = process.Id,
                        ["instanceId"] = own ? String(editor!, "instanceId") : "fenster-" + process.Id.ToString(CultureInfo.InvariantCulture),
                        ["windowTitle"] = process.MainWindowTitle, ["controllable"] = own,
                        ["detection"] = own ? "missum-channel" : "window",
                    });
                }
                catch (InvalidOperationException) { }
            }
        }
        return windows;
    }

    private static JsonObject LoadState()
    {
        try { return File.Exists(StatePath) ? JsonNode.Parse(File.ReadAllText(StatePath)) as JsonObject ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    private static async Task<FileStream> LockWorkspaceAsync(CancellationToken cancellationToken)
    {
        var path = StatePath + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
        }
    }
    private static void SaveState(JsonObject state) => WriteFile(StatePath, state.ToJsonString(Json));
    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, true);
    }
    private static void WriteStatus(JsonObject? editor, int count, JsonObject state)
    {
        try
        {
            var path = Path.Combine(Root, "status.json");
            var array = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonArray ?? new() : new();
            for (var i = array.Count - 1; i >= 0; i--) if (String(array[i], "actionId") == Action) array.RemoveAt(i);
            array.Add(new JsonObject { ["actionId"] = Action, ["extensionId"] = "com.missum.unreal",
                ["connected"] = editor is not null, ["sceneName"] = String(editor, "world"),
                ["projectName"] = Path.GetFileName(String(editor, "projectPath")), ["updatedAt"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
                ["observedCount"] = count, ["visionState"] = OpenReview(state["visionPending"]) is null ? "" : "pending" });
            WriteFile(path, array.ToJsonString(Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }
    private static string String(JsonNode? node, string key, string fallback = "") =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : fallback;
    private static int Number(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
    private static bool Boolean(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var boolean) && boolean;
    private static Task ReplyAsync(string type, string id, JsonObject payload) =>
        Console.Out.WriteLineAsync(new JsonObject { ["protocolVersion"] = 1, ["type"] = type, ["requestId"] = id, ["payload"] = payload }.ToJsonString(Json));

    private sealed class ToolException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
