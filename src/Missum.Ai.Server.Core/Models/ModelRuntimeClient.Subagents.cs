using System.Security.Cryptography;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Models;

/// <summary>
/// Where a subagent of a model can work now. <see cref="ExecutionMode"/> is parallel (the resident copy on GPU 1),
/// sequential (the main model's only instance) or unavailable; <see cref="Reason"/> tells why it is not parallel.
/// </summary>
public sealed record SubagentRuntimeAvailability(
    bool Allowed, string? Reason, string ModelId, string? InstanceId, int? GpuIndex,
    int ContextLength = 0, long? RequiredBytes = null, long? FreeBytes = null,
    string? ExecutionMode = null, string? ParallelUnavailableReason = null, bool Resident = true)
{
    // Older supervisors can report allowed=true for a branch on the primary.
    // Admission is fail-closed: only the main model's own copy on GPU1 counts, never another model.
    public bool IsParallelAdmitted => Allowed && ExecutionMode == SubagentPlacement.Parallel
        && GpuIndex == 1 && InstanceId == ModelId + "@subagent"
        && RequiredBytes is > 0 && FreeBytes >= RequiredBytes;

    /// <summary>The loaded main model itself; its main agent has to wait while the subagent works.</summary>
    public bool IsSequentialAdmitted => ExecutionMode == SubagentPlacement.Sequential
        && GpuIndex is null or 0 && InstanceId == ModelId;

    /// <summary>One of <see cref="SubagentPlacement"/>, or null when no instance of the main model can take a subagent.</summary>
    public string? Placement => IsParallelAdmitted ? SubagentPlacement.Parallel
        : IsSequentialAdmitted ? SubagentPlacement.Sequential : null;
}

/// <summary>
/// A subagent session to make ready before its first model turn. <paramref name="InstanceId"/> comes from the
/// availability asked with the same <paramref name="ContextLength"/>; messages, tools, role and effort are those of the
/// first inference.
/// </summary>
public sealed record SubagentPreparationRequest(
    string ModelId, string InstanceId, string SessionCacheKey, string SessionId, string? ParentSessionId,
    IReadOnlyList<LmChatMessage> Messages, IReadOnlyList<LmToolDefinition> Tools,
    string ModelRole, string? ReasoningEffort, int ContextLength = 0);

public sealed record SubagentRuntimePreparation(
    string InstanceId, string ModelId, int GpuIndex, string Placement, string CacheStatus, int CachedTokens,
    string? PrefixStatus = null, int? PrefixTokens = null);

/// <summary>The instance a subagent was to be prepared on is gone or became unusable; decide its place again.</summary>
public sealed class SubagentPlacementChangedException(SubagentRuntimeAvailability current)
    : InvalidOperationException("subagent.placement_changed: Die vorgesehene Modellinstanz des Subagenten steht nicht mehr bereit"
        + (current.Reason is { Length: > 0 } reason ? " (" + reason + ")." : "."))
{
    public SubagentRuntimeAvailability Current { get; } = current;
}

public sealed class SubagentPreparationTimeoutException(
    string modelId, string failureKind, string detail, Exception? innerException = null)
    : TimeoutException($"Die Subagent-Vorbereitung für '{modelId}' wurde wegen einer Zeitüberschreitung beendet. {detail}", innerException)
{
    public string ModelId { get; } = modelId;
    public string FailureKind { get; } = failureKind;
}

public sealed partial class ModelRuntimeClient
{
    // The native supervisor watches actual prefill progress (five minutes idle, two hours absolute). Allow a cache
    // save, the shared prefix and the slot drain to finish before this transport deadline releases the instance.
    private static readonly TimeSpan SubagentPreparationTimeout = TimeSpan.FromMinutes(130);
    internal TimeProvider SubagentPreparationTimeProvider { get; init; } = TimeProvider.System;

    public async Task<SubagentRuntimeAvailability> GetSubagentAvailabilityAsync(
        string modelId, int contextLength = 0, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var installed = ResolveInstalledModel(await GetRuntimeModelsAsync(timeout.Token).ConfigureAwait(false), modelId);
            if (installed is null || installed.IsSubagent)
                return new(false, "subagent.model_not_installed", modelId, null, null);
            using var response = await SendJsonAsync(HttpMethod.Post, SubagentControlUri("status"),
                new { model = installed.Id, contextLength = contextLength > 0 ? (int?)contextLength : null }, timeout.Token,
                bufferContent: true).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                cancellationToken: timeout.Token).ConfigureAwait(false);
            return ReadSubagentAvailability(json.RootElement, installed.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException)
        {
            return new(false, "subagent.runtime_control_unavailable", modelId, null, null);
        }
    }

    /// <summary>
    /// Restores or creates the session of a subagent on its instance. This never loads a model and holds only the turn
    /// gate of that instance, so preparing the copy on GPU 1 does not delay the main agent's turns; loading and
    /// unloading take both gates and therefore wait for it. A missing cache is no error: the first turn evaluates the
    /// prompt then.
    /// </summary>
    public async Task<SubagentRuntimePreparation> PrepareSubagentAsync(SubagentPreparationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionCacheKey);
        var turnLease = await AcquireTurnAsync(request.InstanceId, cancellationToken).ConfigureAwait(false);
        var unanswered = false;
        try
        {
            using var deadline = new CancellationTokenSource(SubagentPreparationTimeout, SubagentPreparationTimeProvider);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                var installed = ResolveInstalledModel(await GetRuntimeModelsAsync(timeout.Token).ConfigureAwait(false), request.ModelId)
                    ?? throw new FileNotFoundException($"Das lokale Modell '{request.ModelId}' ist nicht installiert.");
                if (installed.IsSubagent || request.InstanceId != installed.Id && request.InstanceId != installed.Id + "@subagent")
                    throw new ArgumentException("Ein Subagent darf nur das Hauptmodell oder dessen Kopie verwenden.", nameof(request));
                var prefix = CreateSubagentPrefix(installed.Id, request);
                unanswered = true;
                // The supervisor touches only the instance whose turn and lease are held here.
                using var response = await SendJsonAsync(HttpMethod.Post, SubagentControlUri("prepare"),
                    new { model = installed.Id, instanceId = request.InstanceId,
                        contextLength = request.ContextLength > 0 ? (int?)request.ContextLength : null, childSessionCacheKey = request.SessionCacheKey, childSessionId = request.SessionId,
                        parentSessionId = request.ParentSessionId, prefixKey = prefix?.Key, prefixRequest = prefix?.Body }, timeout.Token,
                    bufferContent: true).ConfigureAwait(false);
                unanswered = false;
                using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                    cancellationToken: timeout.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var root = json.RootElement;
                var availability = ReadSubagentAvailability(root, installed.Id);
                if (availability.Reason == "subagent.preparation_timeout")
                    throw new SubagentPreparationTimeoutException(installed.Id, "native_timeout",
                        ReadText("detail") ?? "Die native Vorbereitung meldet keinen weiteren Fortschritt.");
                if (availability.Placement is not { } placement || availability.ModelId != installed.Id
                    || availability.InstanceId != request.InstanceId)
                    throw new SubagentPlacementChangedException(availability);
                InvalidateStatus();
                return new(request.InstanceId, installed.Id, placement == SubagentPlacement.Parallel ? 1 : 0, placement,
                    ReadText("cacheStatus") ?? "miss", ReadCount("cachedTokens") ?? 0, ReadText("prefixStatus"), ReadCount("prefixTokens"));

                string? ReadText(string name) => root.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                int? ReadCount(string name) => root.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) ? count : null;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is not null)
            {
                unanswered = false;
                throw;
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SubagentPreparationTimeoutException(request.ModelId,
                    deadline.IsCancellationRequested ? "deadline_exceeded" : "transport_cancelled",
                    deadline.IsCancellationRequested
                        ? $"Die native Vorbereitung hat innerhalb von {SubagentPreparationTimeout.TotalMinutes:0} Minuten nicht geantwortet."
                        : "Die Verbindung zur nativen Vorbereitung wurde ohne einen Benutzerabbruch unterbrochen.", exception);
            }
        }
        finally
        {
            try
            {
                // Closing the request does not stop llama's current batch. The next turn of this instance would find a
                // busy slot, skip its snapshot and evaluate its whole prompt again.
                if (unanswered) await WaitForPrefillBarrierAsync(request.InstanceId).ConfigureAwait(false);
            }
            catch (NativePrefillBarrierException exception)
            {
                // The reason why the preparation ended matters to the caller, not this one.
                LogSessionCache(_logger, "barrier", "unavailable", exception);
            }
            finally { turnLease.Release(); }
        }
    }

    /// <summary>
    /// The part of a child's first request that every child of the same kind shares: tools, reasoning settings and the
    /// leading system text. One following message (it carries the first value that differs) shows the supervisor where
    /// the shared tokens end. The key is derived from the wire content itself, so equal keys mean equal prefixes.
    /// </summary>
    internal (string Key, IReadOnlyDictionary<string, object?> Body)? CreateSubagentPrefix(string modelId, SubagentPreparationRequest request)
    {
        // Exactly the wire messages, schemas and reasoning kwargs of the first inference.
        var messages = PrepareNativeRequestMessages(request.Messages);
        var stable = messages.TakeWhile(static message => message.Role == "system").Count();
        if (stable == 0 || stable == messages.Count) return null;
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["messages"] = messages.Take(stable).Select(ToOpenAiMessage).ToArray(),
            ["parallel_tool_calls"] = AllowsParallelToolCalls(request.ModelRole, request.Tools),
        };
        ApplyReasoningSettings(body, modelId, request.ModelRole, request.ReasoningEffort);
        if (request.Tools.Count > 0)
        {
            body["tools"] = PrepareTransportTools(modelId, request.Tools);
            body["tool_choice"] = "auto";
        }
        var key = "missum-child-prefix-v1-" + Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new { model = modelId, body }, _json))).ToLowerInvariant();
        body["messages"] = messages.Take(stable + 1).Select(ToOpenAiMessage).ToArray();
        return (key, body);
    }

    private static bool AllowsParallelToolCalls(string modelRole, IReadOnlyList<LmToolDefinition> tools) =>
        string.Equals(modelRole, "coding", StringComparison.Ordinal)
        && !tools.Any(static tool => tool.Name is "computer.observe" or "computer.act");

    /// <summary>
    /// Drops the native session of a finished subagent and its snapshots on both instances; a session that may be
    /// resumed must keep them. This only forgets files and ownership and needs no turn of the instance. False when the
    /// supervisor could not be reached: the snapshots then leave with the ordinary cache limit.
    /// </summary>
    public async Task<bool> DiscardSubagentSessionAsync(string instanceId, string sessionCacheKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionCacheKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            using var response = await SendJsonAsync(HttpMethod.Post, SessionControlUri("discard"),
                new { model = instanceId, sessionKey = sessionCacheKey }, timeout.Token, bufferContent: true).ConfigureAwait(false);
            LogSessionCache(_logger, "discard", "discarded", null);
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogSessionCache(_logger, "discard", "unavailable", exception);
            return false;
        }
    }

    private string SubagentControlUri(string action) => new UriBuilder(_options.ModelRuntimeUri)
        { Port = _options.ModelRuntimeUri.Port + 1, Path = "/agents/" + action, Query = "" }.Uri.AbsoluteUri;

    internal static SubagentRuntimeAvailability ReadSubagentAvailability(JsonElement root, string modelId)
    {
        if (!root.TryGetProperty("allowed", out var allowed) || allowed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new JsonException("Native subagent response requires a boolean allowed field.");
        return new(allowed.GetBoolean(),
            root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null,
            root.TryGetProperty("modelId", out var model) && model.ValueKind == JsonValueKind.String ? model.GetString() ?? modelId : modelId,
            root.TryGetProperty("instanceId", out var instance) && instance.ValueKind == JsonValueKind.String ? instance.GetString() : null,
            root.TryGetProperty("gpuIndex", out var gpu) && gpu.ValueKind == JsonValueKind.Number && gpu.TryGetInt32(out var index) ? index : null,
            root.TryGetProperty("contextLength", out var context) && context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var length) ? length : 0,
            root.TryGetProperty("requiredBytes", out var required) && required.ValueKind == JsonValueKind.Number && required.TryGetInt64(out var bytes) ? bytes : null,
            root.TryGetProperty("freeBytes", out var free) && free.ValueKind == JsonValueKind.Number && free.TryGetInt64(out var freeBytes) ? freeBytes : null,
            root.TryGetProperty("executionMode", out var mode) && mode.ValueKind == JsonValueKind.String ? mode.GetString() : null,
            root.TryGetProperty("parallelUnavailableReason", out var unavailable) && unavailable.ValueKind == JsonValueKind.String ? unavailable.GetString() : null,
            !root.TryGetProperty("resident", out var resident) || resident.ValueKind != JsonValueKind.False);
    }
}
