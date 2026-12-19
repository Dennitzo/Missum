using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.Ai.Server.Core.Models;

public sealed partial class ModelRuntimeClient
{
    /// <summary>
    /// Switches the speculative head or draft of a model in the native supervisor. The supervisor decides from
    /// the model files whether there is one; a resident instance unloads so the next load applies the choice.
    /// </summary>
    public async Task<ModelMtpResponse> SetModelMtpAsync(string modelId, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        // A turn in flight owns the instance; the switch would unload it underneath.
        if (!await _turnGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new(modelId, !enabled, false, "model_busy");
        try
        {
            if (!await _subagentTurnGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                return new(modelId, !enabled, false, "model_busy");
            try
            {
                await _modelGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    var installed = ResolveInstalledModel(await GetRuntimeModelsAsync(timeout.Token).ConfigureAwait(false), modelId);
                    if (installed is null || installed.IsSubagent) return new(modelId, !enabled, false, "model_not_installed");
                    if (!installed.ManagedGpuPlacement) return new(installed.Id, installed.MtpEnabled ?? false, false, "unmanaged_runtime");
                    if (installed.MtpEnabled is not { } current) return new(installed.Id, false, false, "mtp_unavailable");
                    if (current == enabled) return new(installed.Id, enabled, true);
                    var control = new UriBuilder(_options.ModelRuntimeUri)
                        { Port = _options.ModelRuntimeUri.Port + 1, Path = "/models/mtp", Query = "" }.Uri.AbsoluteUri;
                    using (await SendJsonAsync(HttpMethod.Post, control, new { model = installed.Id, enabled }, timeout.Token,
                        bufferContent: true).ConfigureAwait(false)) { }
                    // The supervisor unloaded a resident instance: refresh what this gateway believes is loaded.
                    await GetRuntimeModelsAsync(timeout.Token).ConfigureAwait(false);
                    return new(installed.Id, enabled, true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception) when (exception is HttpRequestException or JsonException or OperationCanceledException)
                {
                    return new(modelId, !enabled, false, "runtime_control_unavailable");
                }
                finally { InvalidateStatus(); _modelGate.Release(); }
            }
            finally { _subagentTurnGate.Release(); }
        }
        finally { _turnGate.Release(); }
    }
}
