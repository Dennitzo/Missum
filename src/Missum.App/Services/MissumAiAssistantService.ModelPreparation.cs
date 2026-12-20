using Missum.Ai.Contracts;
using Missum.Core.Models;

namespace Missum.App.Services;

public sealed partial class MissumAiAssistantService
{
    private async Task PrepareSubmittedModelAsync(PromptTriggerAction? action, CancellationToken cancellationToken,
        string? frozenModel = null, int? frozenContext = null, bool gatewayReady = false)
    {
        if (action is PromptTriggerAction.ImageGeneration or PromptTriggerAction.Transcription or PromptTriggerAction.VoiceInput) return;
        var selected = frozenModel ?? CurrentSettings.SelectedModel?.Trim();
        if (string.IsNullOrWhiteSpace(selected)) return;
        var context = frozenContext ?? CurrentSettings.ContextLimitsByModel.GetValueOrDefault(selected);
        try
        {
            using var client = await connection.CreateClientAsync(cancellationToken).ConfigureAwait(false);
            if (!gatewayReady)
                await connection.WaitForGatewayAsync(client, cancellationToken).ConfigureAwait(false);
            if (frozenContext is null && UsesCodingAgent(action)
                && (await GetSubmittedCodingCatalogAsync(client, cancellationToken).ConfigureAwait(false)).Models
                    .FirstOrDefault(model => model.Downloaded && string.Equals(model.Id, selected, StringComparison.OrdinalIgnoreCase)) is { } catalogModel)
                context = CodingRunContext(CurrentSettings, catalogModel);
            await client.PrepareModelAsync(new(selected, context), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Preparation is speculative and compatible with older gateways.
            // The normal run still owns model validation and visible failures.
            RunDiagnostic(logger, selected, "early model preparation unavailable", exception);
        }
    }

    private readonly object _submittedCatalogLock = new();
    private (DateTime Fetched, CodingModelCatalogResponse Catalog)? _submittedCatalog;

    /// <summary>
    /// Early preparation and the run building of the same prompt read the coding catalog a few hundred
    /// milliseconds apart; the second read reuses the first instead of another gateway round trip.
    /// </summary>
    private async Task<CodingModelCatalogResponse> GetSubmittedCodingCatalogAsync(
        Missum.Ai.Client.MissumAiClient client, CancellationToken cancellationToken)
    {
        lock (_submittedCatalogLock)
            if (_submittedCatalog is { } cached && DateTime.UtcNow - cached.Fetched < TimeSpan.FromSeconds(5))
                return cached.Catalog;
        var catalog = await client.GetCodingModelsAsync(cancellationToken).ConfigureAwait(false);
        lock (_submittedCatalogLock) _submittedCatalog = (DateTime.UtcNow, catalog);
        return catalog;
    }

    /// <summary>
    /// The context window a coding run requests for this model. Early preparation and the desktop
    /// classifier ask for the same value: any other value makes the runtime load the model twice
    /// (no own limit set: the run uses the model maximum; a stored limit is clamped to it).
    /// </summary>
    internal static int CodingRunContext(AppSettings settings, ModelRuntimeStatus model) =>
        ModelContextSelection.Resolve(settings, model.Id, model.MaximumContextTokens ?? model.ContextTokens);
}
