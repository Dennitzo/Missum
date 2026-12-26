using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Missum.Ai.Contracts;
using Missum.Ai.Client;
using Missum.Core.Extensions;

namespace Missum.App.Services;

/// <summary>Outcome of one step of a computer.act call; Element is the name of what it acted on.</summary>
internal sealed record ComputerStepOutcome(string Kind, string Status, string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Element = null);

/// <summary>
/// Computer-Use: one pair of tools for two surfaces. Web pages run in the Missum browser and are read and driven over
/// their DOM (no picture, no mouse, available in every run); program windows on the desktop are seen as pictures and
/// driven with mouse and keyboard, only when the owner selected Computer-Use. Each step goes to the surface it names
/// (its kind or observationId) or the one the run works on.
/// </summary>
public sealed partial class LocalToolBroker
{
    internal const string DesktopNotAllowedMessage = "Programme auf dem Desktop sind in diesem Lauf nicht freigegeben (Computer-Use ist nicht "
        + "ausgewählt). Webseiten öffnest du mit kind navigate im Missum-Browser.";

    internal const string PlanModeComputerMessage = "Im Planmodus wird nur angesehen: navigate, back, forward, scroll und wait auf Webseiten.";

    private static readonly string[] ComputerObserveProperties = ["scope", "image", "query", "maxTextCharacters"];

    private static readonly string[] ComputerStepProperties =
    [
        "kind", "elementIndex", "x", "y", "endX", "endY", "imageWidth", "imageHeight", "text", "submit", "url", "key", "scrollY",
        "scrollX", "seconds", "windowId", "windowAction", "width", "height", "target", "arguments", "coordinateSpace", "button", "modifiers",
    ];

    /// <summary>
    /// Shows „Computer-Use aktiv“ with its stop button for this run, whether it works on web pages or on the desktop.
    /// A run that has ended is not shown again.
    /// </summary>
    internal void ShowComputerRun(Guid sessionId, string runId) =>
        _ = computerApproval?.ActivateAsync(sessionId, runId, CancellationToken.None);

    internal void EndComputerRun(Guid sessionId, string runId)
    {
        computerDesktop?.End(sessionId, runId);
        computerApproval?.EndRun(runId);
    }

    /// <summary>
    /// The order of a chat is over: Computer-Use ends for its main agent and its subagents. A stop by the user counted for
    /// this order only.
    /// </summary>
    internal void EndComputerUse(Guid sessionId, string? mainRunId, IEnumerable<string> subagentRunIds)
    {
        foreach (var runId in subagentRunIds) EndComputerRun(sessionId, runId);
        if (mainRunId is { Length: > 0 }) EndComputerRun(sessionId, mainRunId);
        computerDesktop?.AllowAgain(sessionId);
    }

    /// <summary>
    /// The call without fields that say nothing: models fill unused optional fields with "", [] or null. An empty text
    /// stays, because it clears a field.
    /// </summary>
    internal static JsonElement WithoutEmptyFields(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return arguments;
        static bool Empty(JsonProperty property) => property.Value.ValueKind switch
        {
            JsonValueKind.Null => true,
            JsonValueKind.String => property.Name != "text" && property.Value.GetString()!.Length == 0,
            JsonValueKind.Array => property.Value.GetArrayLength() == 0,
            _ => false,
        };
        var result = new JsonObject();
        foreach (var property in arguments.EnumerateObject())
        {
            if (Empty(property)) continue;
            result[property.Name] = property.Name == "actions" && property.Value.ValueKind == JsonValueKind.Array
                ? new JsonArray([.. property.Value.EnumerateArray().Select(static step => JsonNode.Parse(WithoutEmptyFields(step).GetRawText()))])
                : JsonNode.Parse(property.Value.GetRawText());
        }
        return JsonSerializer.SerializeToElement(result);
    }

    /// <summary>
    /// The call as it is meant: fields that say nothing are left out, what stands in the wrong place of a chain (the
    /// observation, the picture, the coordinate space, a bare kind next to actions) moves to where it belongs, a number or
    /// a yes in quotes is one, and a click with a named mouse button is the click of that button.
    /// </summary>
    internal static JsonElement AsMeant(JsonElement arguments)
    {
        if (WithoutEmptyFields(arguments) is var stated && stated.ValueKind != JsonValueKind.Object) return stated;
        var call = JsonObject.Create(stated)!;
        if (call["actions"] is JsonArray { Count: > 0 } steps)
        {
            foreach (var step in steps.OfType<JsonObject>())
            {
                foreach (var name in new[] { "observationId", "image" })
                    if (step.Remove(name, out var value) && !call.ContainsKey(name)) call[name] = value;
                TypeFields(step);
                if (call["coordinateSpace"] is { } space && step.ContainsKey("x") && !step.ContainsKey("coordinateSpace"))
                    step["coordinateSpace"] = space.DeepClone();
                NameClick(step);
            }
            // A target of its own next to actions would be a second meaning; without one the kind only repeats them.
            if (!call.Any(static field => field.Key is not ("kind" or "coordinateSpace" or "imageWidth" or "imageHeight") && ComputerStepProperties.Contains(field.Key)))
                foreach (var name in new[] { "kind", "coordinateSpace", "imageWidth", "imageHeight" }) call.Remove(name);
        }
        else NameClick(call);
        TypeFields(call);
        return JsonSerializer.SerializeToElement(call);

        static void TypeFields(JsonObject step)
        {
            foreach (var (name, given) in step.ToArray())
            {
                if (given is not JsonValue value) continue;
                var text = value.TryGetValue<string>(out var stated) ? stated.Trim() : null;
                if (name is "elementIndex" or "x" or "y" or "endX" or "endY" or "imageWidth" or "imageHeight" or "scrollX" or "scrollY" or "seconds" or "width" or "height")
                {
                    if (!double.TryParse(text ?? value.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
                        || !double.IsFinite(number)) continue;
                    step[name] = name is "x" or "y" or "endX" or "endY" ? JsonValue.Create(number)
                        : JsonValue.Create((int)(name == "seconds" ? Math.Clamp(Math.Round(number), 1, BuiltInExtensionCatalog.ComputerMaximumWaitSeconds)
                            : Math.Clamp(Math.Round(number), int.MinValue, int.MaxValue)));
                }
                else if (name is "submit" or "image")
                {
                    if (bool.TryParse(text, out var on)) step[name] = on;
                }
                else if (text is null) step[name] = value.ToJsonString();
            }
        }

        static void NameClick(JsonObject step)
        {
            static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text.ToLowerInvariant() : null;
            var kind = Text(step["kind"]);
            var named = (kind, Text(step["button"])) switch
            {
                ("click" or "right_click", "right") => "right_click",
                ("click" or "middle_click", "middle") => "middle_click",
                ("click" or "double_click", "left") => kind,
                _ => null,
            };
            if (named is null) return;
            step["kind"] = named;
            step.Remove("button");
        }
    }

    private static void ValidateComputerArguments(string name, JsonElement arguments)
    {
        if (name == "computer.observe")
        {
            ValidateProperties(arguments, [], ComputerObserveProperties);
            if (arguments.TryGetProperty("scope", out _)
                && ValidateString(arguments, "scope", 1, 16) is not ("desktop" or "window"))
                throw new InvalidDataException("Beobachtungsbereich muss desktop oder window sein.");
            _ = OptionalBoolean(arguments, "image");
            if (arguments.TryGetProperty("query", out _)) _ = ValidateString(arguments, "query", 1, 2_000);
            if (arguments.TryGetProperty("maxTextCharacters", out _))
                _ = ValidateInteger(arguments, "maxTextCharacters", 200, ComputerBrowser.MaximumTextCharacters);
            return;
        }
        ValidateProperties(arguments, [], [.. ComputerStepProperties, "observationId", "image", "actions"]);
        if (arguments.TryGetProperty("observationId", out _)) _ = ValidateString(arguments, "observationId", 1, 128);
        _ = OptionalBoolean(arguments, "image");
        if (arguments.TryGetProperty("actions", out var actions))
        {
            if (arguments.TryGetProperty("kind", out _))
                throw new InvalidDataException("Entweder kind für eine Aktion oder actions für mehrere Schritte angeben, nicht beides.");
            if (actions.ValueKind != JsonValueKind.Array || actions.GetArrayLength() is 0 or > BuiltInExtensionCatalog.ComputerMaximumBatchActions)
                throw new InvalidDataException($"actions muss 1 bis {BuiltInExtensionCatalog.ComputerMaximumBatchActions} Schritte enthalten.");
            foreach (var step in actions.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Jeder Schritt in actions muss ein Objekt sein.");
                if (step.EnumerateObject().Select(static field => field.Name).FirstOrDefault(static name => !ComputerStepProperties.Contains(name)) is { } unknown)
                    throw new InvalidDataException($"Ein Schritt in actions nennt „{unknown}“, dieses Feld gibt es nicht. Möglich sind: {string.Join(", ", ComputerStepProperties)}.");
                ValidateProperties(step, ["kind"], ComputerStepProperties);
                ValidateComputerStep(step);
            }
            return;
        }
        if (!arguments.TryGetProperty("kind", out _)) throw new InvalidDataException("Das Werkzeugargument 'kind' fehlt.");
        ValidateComputerStep(arguments);
    }

    private static void ValidateComputerStep(JsonElement step)
    {
        var kind = ValidateString(step, "kind", 1, 32);
        if (!BuiltInExtensionCatalog.ComputerActionKinds.Contains(kind, StringComparer.Ordinal))
            throw new InvalidDataException("kind muss eines davon sein: " + string.Join(", ", BuiltInExtensionCatalog.ComputerActionKinds) + ".");
        // What one tool call can carry.
        if (step.TryGetProperty("text", out _)) _ = ValidateString(step, "text", 0, 131_072);
        if (step.TryGetProperty("url", out _)) _ = ValidateString(step, "url", 1, 2048);
        if (step.TryGetProperty("key", out _)) _ = ValidateString(step, "key", 1, 100);
        if (step.TryGetProperty("windowId", out _)) _ = ValidateString(step, "windowId", 1, 128);
        if (step.TryGetProperty("windowAction", out _)) _ = ValidateString(step, "windowAction", 1, 16);
        if (step.TryGetProperty("target", out _)) _ = ValidateString(step, "target", 1, 1024);
        if (step.TryGetProperty("arguments", out _)) _ = ValidateString(step, "arguments", 0, 2048);
        if (step.TryGetProperty("coordinateSpace", out _)) _ = ValidateString(step, "coordinateSpace", 1, 32);
        if (step.TryGetProperty("button", out _)) _ = ValidateString(step, "button", 1, 16);
        if (step.TryGetProperty("modifiers", out _)) _ = ValidateString(step, "modifiers", 1, 32);
        if (step.TryGetProperty("seconds", out _)) _ = ValidateInteger(step, "seconds", 1, BuiltInExtensionCatalog.ComputerMaximumWaitSeconds);
        _ = OptionalBoolean(step, "submit");
        // Type check of the desktop fields; web-only fields (url, submit) and observationId are read elsewhere.
        _ = JsonSerializer.Deserialize<ComputerAction>(step, ComputerStepJson)
            ?? throw new InvalidDataException("Die Computeraktion ist ungültig.");
    }

    private static bool? OptionalBoolean(JsonElement arguments, string name) =>
        !arguments.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ? null
            : value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean()
            : throw new InvalidDataException($"Das Werkzeugargument '{name}' muss true oder false sein.");

    private async Task<ClientToolResult> ExecuteComputerToolAsync(ToolProposal proposal, Guid sessionId,
        Uri? gatewayOverride, bool desktopAllowed, bool planMode, CancellationToken token)
    {
        var broker = computerDesktop ?? throw new InvalidOperationException("Der Computer-Broker ist nicht verfügbar.");
        broker.Begin(sessionId, proposal.RunId);
        ShowComputerRun(sessionId, proposal.RunId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, broker.Lifetime(sessionId, proposal.RunId));
        try { return await ExecuteComputerStepsAsync(broker, proposal, sessionId, gatewayOverride, desktopAllowed, planMode, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // Only Computer-Use ended, not the run: an ordinary refused step, so the agent goes on.
            throw new InvalidOperationException(ComputerDesktopBroker.StoppedByUserMessage);
        }
    }

    private async Task<ClientToolResult> ExecuteComputerStepsAsync(ComputerDesktopBroker broker, ToolProposal proposal, Guid sessionId,
        Uri? gatewayOverride, bool desktopAllowed, bool planMode, CancellationToken token)
    {
        var arguments = proposal.Arguments;
        var image = OptionalBoolean(arguments, "image");
        if (proposal.Name == "computer.observe")
        {
            var scope = arguments.TryGetProperty("scope", out var requestedScope) ? requestedScope.GetString()! : "window";
            if (scope != "desktop" && await WorksOnWebAsync(broker, sessionId, proposal.RunId, desktopAllowed && !planMode, token).ConfigureAwait(false))
                return await ObserveWebAsync(broker, proposal, sessionId, gatewayOverride, image == true, token).ConfigureAwait(false);
            if (!desktopAllowed) throw new UnauthorizedAccessException(DesktopNotAllowedMessage);
            var seen = await ObserveDesktopAsync(broker, proposal, sessionId, scope, gatewayOverride, image != false, token).ConfigureAwait(false);
            // Plan mode may look at the screen, but its steps stay on web pages.
            if (!planMode) broker.SetSurface(sessionId, proposal.RunId, "desktop");
            return seen;
        }
        return await ActAsync(broker, proposal, sessionId, gatewayOverride, desktopAllowed, planMode, image == true, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether an observation without a named surface looks at the web: always without the desktop stage; otherwise
    /// the surface the run works on, and at its first look the Missum browser when its window is the one in front.
    /// </summary>
    private static async Task<bool> WorksOnWebAsync(ComputerDesktopBroker broker, Guid sessionId, string runId, bool desktopAllowed,
        CancellationToken token)
    {
        if (!desktopAllowed) return true;
        if (broker.Surface(sessionId, runId) is { } surface) return surface == "web";
        return broker.SubjectProcessId() is { } subject && await broker.Browser.ProcessIdAsync(token).ConfigureAwait(false) == subject;
    }

    private async Task<ClientToolResult> ObserveWebAsync(ComputerDesktopBroker broker, ToolProposal proposal, Guid sessionId,
        Uri? gatewayOverride, bool image, CancellationToken token)
    {
        broker.SetSurface(sessionId, proposal.RunId, "web");
        var arguments = proposal.Arguments;
        var characters = arguments.TryGetProperty("maxTextCharacters", out var maximum) ? maximum.GetInt32() : ComputerBrowser.DefaultTextCharacters;
        if (arguments.TryGetProperty("query", out var query) && query.GetString() is { Length: > 0 } words)
        {
            // The search names what it found; when it had to scroll to the find, the page state there comes along.
            var (search, moved) = await broker.Browser.QueryAsync(sessionId, proposal.RunId, words,
                Math.Max(characters, ComputerBrowser.DefaultTextCharacters), token).ConfigureAwait(false);
            var found = new JsonObject { ["surface"] = "web", ["search"] = search };
            if (moved is not null)
                foreach (var (key, value) in WebPayload(moved, null).Where(static pair => pair.Key != "surface").ToList())
                    found[key] = value?.DeepClone();
            if (image) await AttachWebImageAsync(broker, proposal, sessionId, gatewayOverride, found, token).ConfigureAwait(false);
            return Result(proposal, "completed", found);
        }
        var state = await broker.Browser.ObserveAsync(sessionId, proposal.RunId, characters, token).ConfigureAwait(false);
        var payload = WebPayload(state, null);
        if (image) await AttachWebImageAsync(broker, proposal, sessionId, gatewayOverride, payload, token).ConfigureAwait(false);
        return Result(proposal, "completed", payload);
    }

    private async Task<ClientToolResult> ObserveDesktopAsync(ComputerDesktopBroker broker, ToolProposal proposal, Guid sessionId,
        string scope, Uri? gatewayOverride, bool image, CancellationToken token)
    {
        using var client = await GatewayClientAsync(gatewayOverride, token).ConfigureAwait(false);
        if (image && !ComputerLocalEndpoint.IsLocal(client.BaseAddress))
            throw new InvalidOperationException("Bildschirmbilder dürfen nur an ein lokales Missum-Gateway übertragen werden.");
        var observation = await broker.ObserveAsync(sessionId, proposal.RunId, scope, token).ConfigureAwait(false);
        // Only an opaque, short-lived transfer reference is journalled. Never put screenshot bytes or a base64 image
        // into the durable tool result.
        var transferId = image
            ? await client.UploadComputerObservationAsync(proposal.RunId, proposal.ProposalId, observation.Content, token).ConfigureAwait(false)
            : null;
        return Result(proposal, "completed", DesktopObservationPayload(observation, transferId));
    }

    /// <summary>What the model reads about a desktop observation (how to use it is in the Computer-Use skill).</summary>
    private static Dictionary<string, object?> DesktopObservationPayload(ComputerObservation observation, string? transferId)
    {
        // Compact window list: the id is what focus/window actions need; bounds are in the image.
        var windows = observation.Windows.Select(window => new { window.Id, window.Title, window.Process }).ToArray();
        var payload = new Dictionary<string, object?>
        {
            ["surface"] = "desktop", ["observationId"] = observation.ObservationId, ["width"] = observation.Width, ["height"] = observation.Height,
            ["desktopX"] = observation.DesktopX, ["desktopY"] = observation.DesktopY, ["desktopWidth"] = observation.DesktopWidth,
            ["desktopHeight"] = observation.DesktopHeight, ["foregroundTitle"] = observation.ForegroundTitle,
            ["foregroundProcessId"] = observation.ForegroundProcessId, ["app"] = observation.App, ["windows"] = windows,
            ["imageRegion"] = observation.ImageRegion, ["elements"] = observation.Elements,
        };
        if (transferId is not null) payload["observationTransferId"] = transferId;
        if (observation.Url is not null) { payload["url"] = observation.Url; payload["viewport"] = observation.Viewport; }
        if (observation.Grid)
            payload["grid"] = "Das Programm meldet kaum Bedienelemente; gelbe Rasterlinien mit Werten je 100 zeigen normalized1000-Koordinaten.";
        return payload;
    }

    private async Task<ClientToolResult> ActAsync(ComputerDesktopBroker broker, ToolProposal proposal, Guid sessionId, Uri? gatewayOverride,
        bool desktopAllowed, bool planMode, bool image, CancellationToken token)
    {
        var arguments = proposal.Arguments;
        var observationId = arguments.TryGetProperty("observationId", out var observed) ? observed.GetString() : null;
        IReadOnlyList<JsonElement> steps = arguments.TryGetProperty("actions", out var batch) ? [.. batch.EnumerateArray()] : [arguments];
        var outcomes = new List<ComputerStepOutcome>();
        ComputerWebState? web = null;
        ComputerActionResult? desktop = null;
        string? lastSurface = null;
        string? failure = null;
        var index = 0;
        while (index < steps.Count && failure is null)
        {
            var surface = SurfaceOf(steps[index], observationId, broker.Surface(sessionId, proposal.RunId));
            if (surface == "desktop")
            {
                if (planMode) { failure = PlanModeComputerMessage; break; }
                if (!desktopAllowed) { failure = DesktopNotAllowedMessage; break; }
                var action = DesktopAction(steps[index], observationId);
                try { desktop = await broker.ExecuteAsync(sessionId, proposal.RunId, action, token).ConfigureAwait(false); }
                // The steps before it did happen: the result says so instead of failing as a whole.
                catch (Exception exception) when (outcomes.Count > 0 && exception is InvalidOperationException or ArgumentException
                    or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                { desktop = new("failed", exception.Message); }
                outcomes.Add(new(action.Kind, desktop.Status, desktop.Status == "failed" ? desktop.Message : desktop.Outcome ?? "Ausgeführt.",
                    desktop.Target is { Length: > 0 } named ? named : null));
                // Only a step that worked moves the run to the desktop: after a refused one the next look stays on the page.
                if (desktop.Status is "completed" or "manual") broker.SetSurface(sessionId, proposal.RunId, "desktop");
                else failure = desktop.Message;
                lastSurface = "desktop";
                index++;
                continue;
            }
            // Consecutive web steps run together; the page is read once after the last of them.
            var group = new List<ComputerWebAction>();
            while (index < steps.Count && SurfaceOf(steps[index], observationId, broker.Surface(sessionId, proposal.RunId)) == "web")
            {
                var step = WebAction(steps[index]);
                if (planMode && step.Kind is not ("navigate" or "back" or "forward" or "scroll" or "wait")) { failure = PlanModeComputerMessage; break; }
                group.Add(step);
                index++;
                broker.SetSurface(sessionId, proposal.RunId, "web");
            }
            if (group.Count == 0) break;
            var (results, state) = await broker.Browser.ActAsync(sessionId, proposal.RunId, group, token).ConfigureAwait(false);
            web = state;
            lastSurface = "web";
            foreach (var result in results)
                outcomes.Add(new(result.Kind, result.Success ? "completed" : "failed", result.Message, result.Element is { Length: > 0 } named ? named : null));
            if (results.FirstOrDefault(static result => !result.Success) is { } failed) failure ??= failed.Message;
        }
        if (lastSurface is null)
            return Result(proposal, "failed", new { failed = true, message = failure }, "computer.action_not_executed", failure);

        object payload;
        if (lastSurface == "web")
        {
            var content = WebPayload(web!, outcomes.Count == 1 ? null : outcomes);
            if (outcomes.Count == 1)
            {
                content["message"] = outcomes[0].Message;
                if (outcomes[0].Element is { } element) content["element"] = element;
            }
            if (failure is not null && outcomes.All(outcome => outcome.Message != failure)) content["failed"] = failure;
            if (image) await AttachWebImageAsync(broker, proposal, sessionId, gatewayOverride, content, token).ConfigureAwait(false);
            payload = content;
        }
        else
        {
            var content = new Dictionary<string, object?>
            {
                ["surface"] = "desktop", ["status"] = desktop!.Status, ["message"] = failure ?? desktop.Message,
            };
            if (desktop.Element is { } inspected) content["element"] = inspected;
            else if (outcomes is [{ Element: { } element }]) content["element"] = element;
            if (desktop.After is { } after) content["after"] = after;
            if (outcomes.Count > 1) content["steps"] = outcomes;
            // A picture right after the action spares the model a separate observe step.
            if (image && failure is null)
            {
                using var client = await GatewayClientAsync(gatewayOverride, token).ConfigureAwait(false);
                if (ComputerLocalEndpoint.IsLocal(client.BaseAddress))
                {
                    var observation = await broker.ObserveAsync(sessionId, proposal.RunId, "window", token).ConfigureAwait(false);
                    var transferId = await client.UploadComputerObservationAsync(proposal.RunId, proposal.ProposalId, observation.Content, token).ConfigureAwait(false);
                    content["observation"] = DesktopObservationPayload(observation, null);
                    content["observationTransferId"] = transferId;
                }
            }
            payload = content;
        }
        return failure is null
            ? Result(proposal, "completed", payload)
            : Result(proposal, "failed", payload, "computer.action_not_executed", failure);
    }

    /// <summary>
    /// The surface of a step: kinds that exist only on web pages (and launch with a web address) go to the Missum
    /// browser, window kinds to the desktop; otherwise the observation it names, else the surface of the run.
    /// </summary>
    internal static string SurfaceOf(JsonElement step, string? observationId, string? current)
    {
        var kind = step.GetProperty("kind").GetString();
        if (kind is "navigate" or "back" or "forward") return "web";
        if (kind == "launch") return step.TryGetProperty("target", out var target) && WebAddress(target.GetString()) is not null ? "web" : "desktop";
        if (kind is "window" or "focus" && step.TryGetProperty("windowId", out var window) && window.GetString() is { Length: > 0 }) return "desktop";
        if (observationId is { Length: > 0 })
            return observationId.StartsWith(ComputerBrowser.ObservationPrefix, StringComparison.Ordinal) ? "web" : "desktop";
        // Without a named window or observation, window means the one the run works in; focus and inspect on a page get
        // the message that says what to use there.
        return current ?? (kind is "window" or "focus" or "inspect" ? "desktop" : "web");
    }

    /// <summary>An http(s) address for a web target ("example.com", "localhost:5173/x"); null for programs and files.</summary>
    internal static string? WebAddress(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        target = target.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https") return absolute.AbsoluteUri;
        if (target.Contains("://", StringComparison.Ordinal) || target.Contains('\\') || target.Contains(' ') || target.Contains(':') && !target.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase)
            && !target.StartsWith("127.0.0.1:", StringComparison.Ordinal)) return null;
        var host = target.Split('/', 2)[0];
        var local = host.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || host.StartsWith("127.0.0.1", StringComparison.Ordinal);
        var labels = host.Split('.');
        var domain = labels.Length >= 2 && labels[^1].Length >= 2 && labels[^1].All(char.IsAsciiLetter)
            && labels[^1].ToLowerInvariant() is not ("exe" or "lnk" or "uproject" or "txt" or "bat" or "cmd" or "msi" or "png" or "jpg" or "pdf");
        if (!local && !domain) return null;
        return Uri.TryCreate((local ? "http://" : "https://") + target, UriKind.Absolute, out var web) ? web.AbsoluteUri : null;
    }

    internal static ComputerWebAction WebAction(JsonElement step)
    {
        var kind = step.GetProperty("kind").GetString()!;
        string? Text(string name) => step.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        int? Integer(string name) => step.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
        double? Number(string name) => step.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
        var url = kind == "launch" ? WebAddress(Text("target")) : Text("url") is { } address ? WebAddress(address) : null;
        if (kind == "launch") kind = "navigate";
        if (Text("coordinateSpace") is "normalized1000")
            throw new InvalidDataException("Auf Webseiten gelten Seitenpixel wie at: x/y mit coordinateSpace pixels oder elementIndex.");
        var action = new ComputerWebAction(kind, Integer("elementIndex"), Number("x"), Number("y"), Number("endX"), Number("endY"), url,
            Text("text"), OptionalBoolean(step, "submit") == true, Text("key")?.ToLowerInvariant(), Integer("scrollY"), Integer("scrollX"),
            Integer("seconds"), Text("modifiers"), Text("button"), Text("windowAction"), Integer("width"), Integer("height"));
        var pointed = action.ElementIndex is not null || action.X is not null && action.Y is not null;
        var problem = kind switch
        {
            "navigate" when url is null => "navigate benötigt url (eine http- oder https-Adresse). Quelltext (view-source) ist nicht nötig: der Seitenzustand ist die gerenderte Seite.",
            "click" or "double_click" or "right_click" or "middle_click" or "move" when !pointed => kind + " benötigt elementIndex oder x und y.",
            "drag" when !pointed || action.EndX is null || action.EndY is null => "drag benötigt elementIndex oder x/y sowie endX und endY.",
            "type" or "set_value" when action.Text is null => kind + " benötigt text.",
            "select" when action.ElementIndex is null || string.IsNullOrWhiteSpace(action.Text) => "select benötigt elementIndex und text (Option).",
            "keypress" when action.Key is null || ComputerBrowser.ParseKey(action.Key) is null => "keypress benötigt key, etwa enter, tab, escape, ctrl+a oder f5.",
            "inspect" => "inspect gilt nur für Programmfenster. Eine Webseite liest du mit computer.observe, eine bestimmte Stelle mit query.",
            "focus" => "focus gilt nur für Programmfenster (mit windowId). Ein Feld einer Webseite erreichst du mit click oder type und elementIndex.",
            "window" when action.WindowAction == "close" => "Das Fenster des Missum-Browsers schließt sich von selbst, wenn du fertig bist; öffne mit navigate eine andere Seite.",
            "window" => ComputerDesktopBroker.WindowActionProblem(action.WindowAction, action.Width, action.Height),
            _ => null,
        };
        return problem is null ? action : throw new InvalidDataException(problem);
    }

    // The allowed properties are checked against the catalog first; this only reads the desktop fields of a step.
    private static readonly JsonSerializerOptions ComputerStepJson = new(MissumAiProtocol.CreateJsonOptions()) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    private static ComputerAction DesktopAction(JsonElement step, string? observationId)
    {
        var action = JsonSerializer.Deserialize<ComputerAction>(step, ComputerStepJson) ?? throw new InvalidDataException("Die Computeraktion ist ungültig.");
        return action with { ObservationId = observationId ?? action.ObservationId ?? "" };
    }

    private static JsonObject WebPayload(ComputerWebState state, IReadOnlyList<ComputerStepOutcome>? steps)
    {
        var payload = new JsonObject { ["surface"] = "web", ["observationId"] = state.ObservationId };
        if (steps is not null) payload["steps"] = JsonSerializer.SerializeToNode(steps, JsonOptions);
        if (state.Notice is not null) payload["notice"] = state.Notice;
        if (state.Complete) payload["page"] = state.Content;
        else payload["changes"] = state.Content.Count == 0 ? "keine sichtbare Änderung" : state.Content;
        return payload;
    }

    /// <summary>A picture of the visible page, sent only to a local gateway (the page state works everywhere).</summary>
    private async Task AttachWebImageAsync(ComputerDesktopBroker broker, ToolProposal proposal, Guid sessionId, Uri? gatewayOverride,
        JsonObject payload, CancellationToken token)
    {
        using var client = await GatewayClientAsync(gatewayOverride, token).ConfigureAwait(false);
        if (!ComputerLocalEndpoint.IsLocal(client.BaseAddress))
        {
            payload["image"] = "Kein Bild: Bilder gehen nur an ein lokales Missum-Gateway.";
            return;
        }
        var png = await broker.Browser.CaptureAsync(sessionId, token).ConfigureAwait(false);
        payload["observationTransferId"] = await client.UploadComputerObservationAsync(proposal.RunId, proposal.ProposalId, png, token).ConfigureAwait(false);
        payload["image"] = "Bild der sichtbaren Seite in Seitenpixeln (dieselben Koordinaten wie at).";
    }

    private async Task<MissumAiClient> GatewayClientAsync(Uri? gatewayOverride, CancellationToken token) => gatewayOverride is null
        ? await connection.CreateClientAsync(token).ConfigureAwait(false)
        : await connection.CreateClientAsync(gatewayOverride, ensureProfileNativeRuntime: false, token).ConfigureAwait(false);
}
