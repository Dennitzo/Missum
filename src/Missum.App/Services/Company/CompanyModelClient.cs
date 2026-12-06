using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;

namespace Missum.App.Services.Company;

/// <summary>
/// One-off model calls of the host in a fresh context: the counter-check of claims before publication and the
/// short weekly letter. No tools, no conversation history; the answer is a bounded text or JSON object.
/// </summary>
public sealed class CompanyModelClient(MissumAiConnectionService connection, SettingsCoordinator settings)
{
    private static readonly JsonSerializerOptions ProtocolJson = MissumAiProtocol.CreateJsonOptions();

    public async Task<string> AskAsync(string prompt, int maximumOutputTokens, CancellationToken cancellationToken)
    {
        using var client = await connection.CreateClientAsync(cancellationToken).ConfigureAwait(false);
        var (modelId, reasoning, contextLimit) = Meetings.MeetingAgentService.ResolveSelection(settings.Current);
        var request = new RunRequest(
            MissumAiProtocol.Version,
            RunMode.General,
            [new RunMessage("user", [new ContentPart("text", Text: prompt)])],
            ClientCapabilities: [],
            Limits: new RunLimits(maximumOutputTokens, contextLimit, 900),
            AllowedServerTools: [],
            PreferredGeneralModelId: string.IsNullOrWhiteSpace(modelId) ? null : modelId,
            ReasoningEffort: reasoning);
        var accepted = await client.CreateRunAsync(request, $"company-{Guid.NewGuid():N}", cancellationToken).ConfigureAwait(false);
        var content = new StringBuilder();
        try
        {
            await foreach (var item in client.StreamRunEventsAsync(accepted.RunId, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                switch (item.Type)
                {
                    case RunEventTypes.TextDelta:
                        content.Append(item.Data.Deserialize<TextDeltaEvent>(ProtocolJson)?.Delta);
                        break;
                    case RunEventTypes.RunFailed:
                        throw new InvalidOperationException(item.Data.Deserialize<RunFailedEvent>(ProtocolJson)?.Message ?? "Der Prüflauf ist fehlgeschlagen.");
                    case RunEventTypes.RunCancelled:
                        throw new OperationCanceledException("Der Prüflauf wurde abgebrochen.");
                    case RunEventTypes.RunCompleted:
                        return content.ToString();
                }
            }
            throw new InvalidDataException("Der Prüflauf endete ohne Abschluss.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { await client.CancelRunAsync(accepted.RunId, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException) { _ = exception; }
            throw;
        }
    }

    /// <summary>Extracts the first JSON object from a model answer (models sometimes wrap it in prose or fences).</summary>
    public static JsonElement? ExtractJson(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return null;
        var start = answer.IndexOf('{', StringComparison.Ordinal);
        var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var document = JsonDocument.Parse(answer[start..(end + 1)]);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
