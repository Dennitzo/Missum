using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Models;

public sealed partial class ModelRuntimeClient
{
    /// <summary>
    /// Asks the native supervisor how a model would load with this context limit, without loading it, and
    /// which window still fits one GPU.
    /// </summary>
    public async Task<ModelPlacementPlan> GetPlacementPlanAsync(
        string modelId, int contextLength = 0, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        // The first plan of a quantization projects a few windows (up to about 15 s); later ones are cached.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var installed = ResolveInstalledModel(await GetRuntimeModelsAsync(timeout.Token).ConfigureAwait(false), modelId);
            if (installed is null || installed.IsSubagent)
                return ModelPlacementPlan.Unavailable(modelId, "model_not_installed");
            if (!installed.ManagedGpuPlacement)
                return ModelPlacementPlan.Unavailable(installed.Id, "unmanaged_runtime");
            var requested = contextLength > 0 ? Math.Min(contextLength, installed.MaximumContextLength) : 0;
            using var response = await SendJsonAsync(HttpMethod.Post, PlacementControlUri(),
                new { model = installed.Id, contextLength = requested > 0 ? (int?)requested : null }, timeout.Token,
                bufferContent: true).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                cancellationToken: timeout.Token).ConfigureAwait(false);
            return ReadPlacementPlan(json.RootElement, installed.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException)
        {
            return ModelPlacementPlan.Unavailable(modelId, "runtime_control_unavailable");
        }
    }

    private string PlacementControlUri() => new UriBuilder(_options.ModelRuntimeUri)
        { Port = _options.ModelRuntimeUri.Port + 1, Path = "/placement/plan", Query = "" }.Uri.AbsoluteUri;

    internal static ModelPlacementPlan ReadPlacementPlan(JsonElement root, string modelId)
    {
        var placement = Text("placement") ?? "unknown";
        return new(Text("modelId") ?? modelId, Int("contextLength") ?? 0, placement,
            placement == ModelPlacementPlan.SingleGpu && root.TryGetProperty("subagentExpected", out var subagent)
                && subagent.ValueKind == JsonValueKind.True,
            Long("requiredBytes"), Text("source"), Long("weightsBytes"))
        {
            MaxSingleGpuContext = Int("maxSingleGpuContext"),
            ContextCapped = root.TryGetProperty("contextCapped", out var capped) && capped.ValueKind == JsonValueKind.True,
            ModelMaximumContext = Int("modelMaximumContext"),
            BytesPerToken = Long("bytesPerToken"),
            ContextBytesPerToken = Long("contextBytesPerToken"),
            ComputeBytesPerToken = Long("computeBytesPerToken"),
            DraftBytesPerToken = Long("draftBytesPerToken"),
            FixedBytes = Long("fixedBytes"),
            CapacityBytes = Long("capacityBytes"),
            CapacityGpu = Int("capacityGpu"),
            MaxMultiGpuContext = Int("maxMultiGpuContext"),
            MultiContextCapped = root.TryGetProperty("multiContextCapped", out var multiCapped) && multiCapped.ValueKind == JsonValueKind.True,
            MultiBytesPerToken = Long("multiBytesPerToken"),
            MultiContextBytesPerToken = Long("multiContextBytesPerToken"),
            MultiComputeBytesPerToken = Long("multiComputeBytesPerToken"),
            MultiDraftBytesPerToken = Long("multiDraftBytesPerToken"),
            MultiFixedBytes = Long("multiFixedBytes"),
            MultiWeightsBytes = Long("multiWeightsBytes"),
            MultiCapacityBytes = Long("multiCapacityBytes"),
        };

        string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        int? Int(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number) && number >= 0 ? number : null;
        long? Long(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number) && number >= 0 ? number : null;
    }
}
