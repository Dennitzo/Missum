using Missum.Ai.Contracts;
using System.Buffers;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Client;

public sealed class MissumAiClient : IDisposable
{
    private const int MaximumRateLimitRetries = 3;
    private readonly HttpClient _httpClient;
    private readonly HttpClient _longOperationHttpClient;
    private readonly JsonSerializerOptions _jsonOptions = MissumAiProtocol.CreateJsonOptions();
    private readonly bool _ownsHttpClient;
    private readonly TimeSpan _streamIdleTimeout;
    private bool _disposed;

    public Uri? BaseAddress => _httpClient.BaseAddress;

    public MissumAiClient(HttpClient httpClient, string? clientId = null, bool ownsHttpClient = false, TimeSpan? streamIdleTimeout = null,
        HttpClient? longOperationHttpClient = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _longOperationHttpClient = longOperationHttpClient ?? httpClient;
        _ownsHttpClient = ownsHttpClient;
        _streamIdleTimeout = streamIdleTimeout ?? TimeSpan.FromSeconds(90);
        if (_streamIdleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(streamIdleTimeout));
        _httpClient.DefaultRequestHeaders.Remove(MissumAiHeaders.ClientId);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            MissumAiHeaders.ClientId,
            string.IsNullOrWhiteSpace(clientId) ? $"client-{Guid.NewGuid():N}" : clientId.Trim());
        if (!ReferenceEquals(_longOperationHttpClient, _httpClient))
        {
            _longOperationHttpClient.DefaultRequestHeaders.Remove(MissumAiHeaders.ClientId);
            _longOperationHttpClient.DefaultRequestHeaders.TryAddWithoutValidation(MissumAiHeaders.ClientId,
                _httpClient.DefaultRequestHeaders.GetValues(MissumAiHeaders.ClientId));
        }
    }

    public Task<HealthSnapshot> GetLiveHealthAsync(CancellationToken cancellationToken = default) =>
        GetAsync<HealthSnapshot>("v1/health/live", cancellationToken);

    public async Task<HealthSnapshot> GetReadyHealthAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.GetAsync("v1/health/ready", cancellationToken).ConfigureAwait(false);
        // A readiness endpoint intentionally uses HTTP 503 while returning a
        // valid HealthSnapshot with the exact missing dependency and repair
        // instruction. Preserve that diagnostic instead of turning a reachable
        // server into a generic transport failure.
        if (response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable)
        {
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        }

        return await response.Content
            .ReadFromJsonAsync<HealthSnapshot>(_jsonOptions, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new JsonException("The server returned no HealthSnapshot payload.");
    }

    public Task<CapabilitySnapshot> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        GetAsync<CapabilitySnapshot>("v1/capabilities", cancellationToken);

    public Task<ModelStatusSnapshot> GetModelStatusAsync(CancellationToken cancellationToken = default) =>
        GetAsync<ModelStatusSnapshot>("v1/models/status", cancellationToken);

    /// <summary>Transfers a desktop observation only into the gateway's short-lived memory.</summary>
    public async Task<string> UploadComputerObservationAsync(string runId, string proposalId, byte[] png,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var content = new ByteArrayContent(png);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        using var response = await _httpClient.PostAsync($"v1/runs/{Uri.EscapeDataString(runId)}/computer-observations/{Uri.EscapeDataString(proposalId)}", content, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return json.RootElement.GetProperty("observationTransferId").GetString()
            ?? throw new JsonException("Die Computer-Beobachtungskennung fehlt.");
    }

    public Task<CodingModelCatalogResponse> GetCodingModelsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<CodingModelCatalogResponse>("v1/models/coding", cancellationToken);

    public Task<ModelPreparationResponse> PrepareModelAsync(ModelPreparationRequest request,
        CancellationToken cancellationToken = default) =>
        PostAsync<ModelPreparationRequest, ModelPreparationResponse>("v1/models/prepare", request, cancellationToken);

    /// <summary>Pre-check without loading: main agent on GPU0 with or without a GPU1 subagent, or across all GPUs.</summary>
    public Task<ModelPlacementPlan> GetModelPlacementAsync(ModelPreparationRequest request,
        CancellationToken cancellationToken = default) =>
        PostAsync<ModelPreparationRequest, ModelPlacementPlan>("v1/models/placement", request, cancellationToken);

    /// <summary>Switches a model's speculative head or draft; a resident instance unloads and reloads on its next use.</summary>

    public async Task<SessionContextCompactionResponse> CompactSessionContextAsync(SessionContextCompactionRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _longOperationHttpClient.PostAsJsonAsync("v1/sessions/context/compact", request,
            _jsonOptions, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<SessionContextCompactionResponse>(_jsonOptions, cancellationToken)
            .ConfigureAwait(false) ?? throw new JsonException("The server returned no SessionContextCompactionResponse payload.");
    }

    public Task<GpuStatusSnapshot> GetGpuStatusAsync(CancellationToken cancellationToken = default) =>
        GetAsync<GpuStatusSnapshot>("v1/gpu/status", cancellationToken);

    public Task<EmbeddingBatchResponse> CreateEmbeddingsAsync(
        EmbeddingBatchRequest request,
        CancellationToken cancellationToken = default) =>
        PostAsync<EmbeddingBatchRequest, EmbeddingBatchResponse>(
            "v1/context/embeddings",
            request,
            cancellationToken);

    public async Task ReleaseEmbeddingModelAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PostAsync(
            "v1/context/embeddings/release",
            content: null,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ServiceStatusSnapshot>> GetServiceStatusAsync(CancellationToken cancellationToken = default) =>
        GetAsync<IReadOnlyList<ServiceStatusSnapshot>>("v1/services/status", cancellationToken);

    public Task<WebSearchResponse> SearchWebAsync(WebSearchRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<WebSearchRequest, WebSearchResponse>("v1/research/web", request, cancellationToken);

    public Task<WebFetchResponse> FetchWebAsync(WebFetchRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<WebFetchRequest, WebFetchResponse>("v1/research/fetch", request, cancellationToken);

    public Task<TranscriptionResponse> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<TranscriptionRequest, TranscriptionResponse>("v1/audio/transcriptions", request, cancellationToken);

    public Task<SpeechResponse> SynthesizeSpeechAsync(SpeechRequest request, CancellationToken cancellationToken = default) =>
        PostWithRateLimitRetryAsync<SpeechRequest, SpeechResponse>("v1/audio/speech", request, cancellationToken);

    public Task<SpeechSessionSnapshot> CreateSpeechSessionAsync(
        SpeechSessionRequest request,
        CancellationToken cancellationToken = default) =>
        PostWithRateLimitRetryAsync<SpeechSessionRequest, SpeechSessionSnapshot>(
            "v1/audio/speech/sessions",
            request,
            cancellationToken);

    public Task<SpeechParagraphResponse> SynthesizeSpeechParagraphAsync(
        string sessionId,
        SpeechParagraphRequest request,
        CancellationToken cancellationToken = default) =>
        PostWithRateLimitRetryAsync<SpeechParagraphRequest, SpeechParagraphResponse>(
            $"v1/audio/speech/sessions/{Uri.EscapeDataString(sessionId)}/paragraphs",
            request,
            cancellationToken);

    public Task<SpeechSessionSnapshot> EndSpeechSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        PostWithoutBodyWithRateLimitRetryAsync<SpeechSessionSnapshot>(
            $"v1/audio/speech/sessions/{Uri.EscapeDataString(sessionId)}/end",
            cancellationToken);

    public Task<SpeechSessionSnapshot> CancelSpeechSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        PostWithoutBodyWithRateLimitRetryAsync<SpeechSessionSnapshot>(
            $"v1/audio/speech/sessions/{Uri.EscapeDataString(sessionId)}/cancel",
            cancellationToken);

    public Task<UtteranceIntentResponse> ClassifyUtteranceIntentAsync(
        UtteranceIntentRequest request,
        CancellationToken cancellationToken = default) =>
        PostAsync<UtteranceIntentRequest, UtteranceIntentResponse>(
            "v1/audio/utterance-intent", request, cancellationToken);

    public Task<ComputerRoutingResponse> ClassifyComputerRouteAsync(
        ComputerRoutingRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<ComputerRoutingRequest, ComputerRoutingResponse>(
            "v1/computer/route", request, cancellationToken);

    public Task<LiveCaptionSessionSnapshot> CreateLiveCaptionSessionAsync(
        LiveCaptionSessionRequest request,
        CancellationToken cancellationToken = default) =>
        PostAsync<LiveCaptionSessionRequest, LiveCaptionSessionSnapshot>(
            "v1/audio/live-captions/sessions",
            request,
            cancellationToken);

    public Task<LiveCaptionSessionSnapshot> GetLiveCaptionSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        GetAsync<LiveCaptionSessionSnapshot>(
            $"v1/audio/live-captions/sessions/{Uri.EscapeDataString(sessionId)}",
            cancellationToken);

    public Task<LiveCaptionSessionSnapshot> KeepLiveCaptionSessionAliveAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        PostWithoutBodyAsync<LiveCaptionSessionSnapshot>(
            $"v1/audio/live-captions/sessions/{Uri.EscapeDataString(sessionId)}/heartbeat",
            cancellationToken);

    public async Task<LiveCaptionChunkResponse> SendLiveCaptionChunkAsync(
        string sessionId,
        long sequence,
        ReadOnlyMemory<byte> waveAudio,
        CancellationToken cancellationToken = default) =>
        await SendLiveCaptionChunkAsync(
            sessionId,
            sequence,
            waveAudio,
            metadata: null,
            cancellationToken).ConfigureAwait(false);

    public async Task<LiveCaptionChunkResponse> SendLiveCaptionChunkAsync(
        string sessionId,
        long sequence,
        ReadOnlyMemory<byte> waveAudio,
        LiveCaptionChunkMetadata? metadata,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentOutOfRangeException.ThrowIfNegative(sequence);
        if (waveAudio.Length is < 44 or > MissumAiProtocol.MaximumLiveCaptionChunkBytes)
        {
            throw new ArgumentException("Live-caption WAV chunk has an invalid size.", nameof(waveAudio));
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"v1/audio/live-captions/sessions/{Uri.EscapeDataString(sessionId)}/chunks/{sequence}")
        {
            Content = new ReadOnlyMemoryContent(waveAudio),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        if (metadata is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(metadata.TurnId);
            ArgumentOutOfRangeException.ThrowIfNegative(metadata.Revision);
            ArgumentOutOfRangeException.ThrowIfNegative(metadata.WindowStartMilliseconds);
            request.Headers.TryAddWithoutValidation(MissumAiHeaders.CaptionTurnId, metadata.TurnId);
            request.Headers.TryAddWithoutValidation(
                MissumAiHeaders.CaptionRevision,
                metadata.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation(
                MissumAiHeaders.CaptionWindowStartMilliseconds,
                metadata.WindowStartMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation(MissumAiHeaders.CaptionFinal, metadata.IsFinal ? "true" : "false");
        }
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<LiveCaptionChunkResponse>(response, cancellationToken).ConfigureAwait(false);
    }

    public Task<LiveCaptionSessionSnapshot> StopLiveCaptionSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        PostWithoutBodyAsync<LiveCaptionSessionSnapshot>(
            $"v1/audio/live-captions/sessions/{Uri.EscapeDataString(sessionId)}/stop",
            cancellationToken);

    public Task<RunAccepted> GenerateImageAsync(
        ImageGenerationRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default) =>
        PostRunWorkloadAsync("v1/images/generations", request, idempotencyKey, cancellationToken);

    public Task<RunAccepted> AnalyzeMediaAsync(
        MediaJobRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default) =>
        PostRunWorkloadAsync("v1/media/analyze", request, idempotencyKey, cancellationToken);

    /// <summary>
    /// Returns a reason while new runs must not start (for example during a self-improvement apply);
    /// null allows them. Existing runs, their streams and tool results are never affected.
    /// </summary>
    public static Func<string?>? RunCreationHold { get; set; }

    private static void ThrowIfRunCreationHeld()
    {
        if (RunCreationHold?.Invoke() is { } reason) throw new InvalidOperationException(reason);
    }

    public async Task<RunAccepted> CreateRunAsync(
        RunRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfRunCreationHeld();
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/runs")
        {
            Content = JsonContent.Create(request, options: _jsonOptions),
        };
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            message.Headers.TryAddWithoutValidation(MissumAiHeaders.IdempotencyKey, idempotencyKey);
        }

        using var response = await _httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RunAccepted>(response, cancellationToken).ConfigureAwait(false);
    }

    public Task<RunSnapshot> GetRunAsync(string runId, CancellationToken cancellationToken = default) =>
        GetAsync<RunSnapshot>($"v1/runs/{Uri.EscapeDataString(runId)}", cancellationToken);

    public Task<RunEvent> SelectRunModelAsync(string runId, RunModelSelectionRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<RunModelSelectionRequest, RunEvent>($"v1/runs/{Uri.EscapeDataString(runId)}/selection", request, cancellationToken);

    public Task<RunSteeringAccepted> SteerRunAsync(string runId, RunSteeringRequest request, CancellationToken cancellationToken = default) =>
        PostAsync<RunSteeringRequest, RunSteeringAccepted>($"v1/runs/{Uri.EscapeDataString(runId)}/steer", request, cancellationToken);

    /// <summary>A prompt of another session takes precedence; the run leaves the model at its next round boundary.</summary>
    public Task<RunPauseState> PauseRunAsync(string runId, CancellationToken cancellationToken = default) =>
        PostAsync<object, RunPauseState>($"v1/runs/{Uri.EscapeDataString(runId)}/pause", new { }, cancellationToken);

    public Task<RunPauseState> ResumeRunAsync(string runId, CancellationToken cancellationToken = default) =>
        PostAsync<object, RunPauseState>($"v1/runs/{Uri.EscapeDataString(runId)}/resume", new { }, cancellationToken);

    public Task CancelRunAsync(string runId, CancellationToken cancellationToken = default) =>
        PostCancelAsync($"v1/runs/{Uri.EscapeDataString(runId)}/cancel", cancellationToken);

    /// <summary>Ends one subagent because the user stopped it; the main agent learns that and goes on without it.</summary>
    public Task StopSubagentAsync(string runId, CancellationToken cancellationToken = default) =>
        PostCancelAsync($"v1/runs/{Uri.EscapeDataString(runId)}/cancel?stop={MissumAiProtocol.SubagentStopValue}", cancellationToken);

    private async Task PostCancelAsync(string path, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PostAsync(
            path,
            content: null,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelRunByIdempotencyKeyAsync(string sessionId, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        using var response = await _httpClient.PostAsJsonAsync("v1/runs/cancel-by-key",
            new RunCancelByKeyRequest(sessionId, idempotencyKey), _jsonOptions, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Ends a background process the gateway runs itself. False when the gateway does not know it.</summary>
    public async Task<bool> StopProcessAsync(string processId, string reason, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PostAsJsonAsync($"v1/processes/{Uri.EscapeDataString(processId)}/stop",
            new ProcessStopRequest(reason), _jsonOptions, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<ClientToolProgressResponse> SubmitClientToolProgressAsync(string runId, ClientToolProgress progress,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PostAsJsonAsync(
            $"v1/runs/{Uri.EscapeDataString(runId)}/client-tool-progress", progress, _jsonOptions, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<ClientToolProgressResponse>(_jsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Die Prozessüberwachung lieferte keine Antwort.");
    }

    public async Task SubmitClientToolResultAsync(
        string runId,
        ClientToolResult result,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var attempt = 0; ; attempt++)
        {
            using var response = await _httpClient.PostAsJsonAsync(
                $"v1/runs/{Uri.EscapeDataString(runId)}/client-tool-results",
                result,
                _jsonOptions,
                cancellationToken).ConfigureAwait(false);
            if (await WaitForRateLimitRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            return;
        }
    }

    public async IAsyncEnumerable<RunEvent> StreamRunEventsAsync(
        string runId,
        long lastEventId = 0,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"v1/runs/{Uri.EscapeDataString(runId)}/events");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (lastEventId > 0)
        {
            request.Headers.TryAddWithoutValidation(MissumAiHeaders.LastEventId, lastEventId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: false);

        var data = new StringBuilder();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Heartbeats arrive every 15 seconds even during long inference.
            // Bound silence, never the lifetime of the job; the caller reconnects
            // with its persisted event cursor if a half-open connection stalls.
            string? line;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                idle.CancelAfter(_streamIdleTimeout);
                try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("Der Ereignisstream hat keine Heartbeats mehr geliefert. Die Verbindung muss wiederhergestellt werden.");
                }
            }
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    var item = JsonSerializer.Deserialize<RunEvent>(data.ToString(), _jsonOptions)
                        ?? throw new JsonException("The server returned an empty SSE event.");
                    data.Clear();
                    yield return item;
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line.AsSpan(5).TrimStart());
            }
        }
    }

    public async Task<UploadCreated> CreateUploadAsync(
        UploadManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PostAsJsonAsync(
            "v1/uploads",
            manifest,
            _jsonOptions,
            cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<UploadCreated>(response, cancellationToken).ConfigureAwait(false);
    }

    public Task<UploadCreated> GetUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default) =>
        GetAsync<UploadCreated>($"v1/uploads/{Uri.EscapeDataString(uploadId)}", cancellationToken);

    public Task<ArtifactDescriptor> ExportOriginalUploadAsync(string uploadId, CancellationToken cancellationToken = default) =>
        PostAsync<object, ArtifactDescriptor>($"v1/uploads/{Uri.EscapeDataString(uploadId)}/original-artifact", new { }, cancellationToken);

    public async Task DeleteUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.DeleteAsync(
            $"v1/uploads/{Uri.EscapeDataString(uploadId)}",
            cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UploadChunkReceipt> PutUploadChunkAsync(
        string uploadId,
        int index,
        Stream content,
        string sha256,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"v1/uploads/{Uri.EscapeDataString(uploadId)}/chunks/{index}")
        {
            Content = new StreamContent(content),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation("X-Chunk-SHA256", sha256);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<UploadChunkReceipt>(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UploadCompleted> CompleteUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PostAsync(
            $"v1/uploads/{Uri.EscapeDataString(uploadId)}/complete",
            content: null,
            cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<UploadCompleted>(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UploadCompleted> UploadFileAsync(
        string filePath,
        string mediaType,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(filePath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("Upload file does not exist.", filePath);
        }

        var overallHash = await HashFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        var chunkCount = checked((int)Math.Ceiling(file.Length / (double)MissumAiProtocol.UploadChunkSize));
        var upload = await CreateUploadAsync(
            new UploadManifest(file.Name, mediaType, file.Length, overallHash, MissumAiProtocol.UploadChunkSize, chunkCount),
            cancellationToken).ConfigureAwait(false);
        return await UploadFileCoreAsync(file, upload, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UploadCompleted> ResumeUploadFileAsync(
        string uploadId,
        string filePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(filePath);
        if (!file.Exists)
        {
            throw new FileNotFoundException("Upload file does not exist.", filePath);
        }

        var upload = await GetUploadAsync(uploadId, cancellationToken).ConfigureAwait(false);
        var expectedChunkCount = checked((int)Math.Ceiling(file.Length / (double)upload.ChunkSize));
        if (upload.ChunkSize != MissumAiProtocol.UploadChunkSize || upload.ChunkCount != expectedChunkCount)
        {
            throw new InvalidDataException("The local file does not match the resumable upload shape.");
        }

        return await UploadFileCoreAsync(file, upload, progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<UploadCompleted> UploadFileCoreAsync(
        FileInfo file,
        UploadCreated upload,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var received = upload.ReceivedChunks.ToHashSet();
        var buffer = ArrayPool<byte>.Shared.Rent(upload.ChunkSize);
        try
        {
            await using var stream = new FileStream(
                file.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                upload.ChunkSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            for (var index = 0; index < upload.ChunkCount; index++)
            {
                var requested = (int)Math.Min(upload.ChunkSize, stream.Length - stream.Position);
                var read = await ReadExactlyOrToEndAsync(stream, buffer, requested, cancellationToken).ConfigureAwait(false);
                if (!received.Contains(index))
                {
                    var hash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read))).ToLowerInvariant();
                    await using var chunk = new MemoryStream(buffer, 0, read, writable: false, publiclyVisible: true);
                    _ = await PutUploadChunkAsync(upload.UploadId, index, chunk, hash, cancellationToken).ConfigureAwait(false);
                }

                progress?.Report((index + 1d) / upload.ChunkCount);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return await CompleteUploadAsync(upload.UploadId, cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadArtifactAsync(
        string artifactId,
        string destinationPath,
        long existingLength = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(existingLength);
        if (existingLength > 0)
        {
            var destination = new FileInfo(destinationPath);
            if (!destination.Exists || destination.Length != existingLength)
            {
                throw new InvalidDataException("The local artifact length does not match the requested resume offset.");
            }
        }

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"v1/artifacts/{Uri.EscapeDataString(artifactId)}");
            if (existingLength > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existingLength, null);
            }

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (await WaitForRateLimitRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            if (existingLength > 0
                && (response.StatusCode != System.Net.HttpStatusCode.PartialContent
                    || response.Content.Headers.ContentRange?.From != existingLength))
            {
                throw new InvalidDataException("The server did not honor the artifact resume range.");
            }
            var mode = existingLength > 0 ? FileMode.Append : FileMode.Create;
            await using var output = new FileStream(destinationPath, mode, FileAccess.Write, FileShare.None, 81920, true);
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            return;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
            if (!ReferenceEquals(_longOperationHttpClient, _httpClient)) _longOperationHttpClient.Dispose();
        }
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.GetAsync(path, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<T>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path,
        TRequest value,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PostAsJsonAsync(path, value, _jsonOptions, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostWithRateLimitRetryAsync<TRequest, TResponse>(
        string path,
        TRequest value,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var attempt = 0; ; attempt++)
        {
            using var response = await _httpClient.PostAsJsonAsync(
                path,
                value,
                _jsonOptions,
                cancellationToken).ConfigureAwait(false);
            if (await WaitForRateLimitRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            return await ReadRequiredAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TResponse> PutAsync<TRequest, TResponse>(
        string path,
        TRequest value,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var response = await _httpClient.PutAsJsonAsync(
            path,
            value,
            _jsonOptions,
            cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostWithoutBodyAsync<TResponse>(
        string path,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TResponse> PostWithoutBodyWithRateLimitRetryAsync<TResponse>(
        string path,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (await WaitForRateLimitRetryAsync(response, attempt, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            return await ReadRequiredAsync<TResponse>(response, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> WaitForRateLimitRetryAsync(
        HttpResponseMessage response,
        int attempt,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.TooManyRequests
            || attempt >= MaximumRateLimitRetries)
        {
            return false;
        }

        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta
            ?? (retryAfter?.Date is { } retryAt
                ? retryAt - DateTimeOffset.UtcNow
                : TimeSpan.FromSeconds(Math.Min(8, 1 << attempt)));
        delay = TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 0, TimeSpan.FromSeconds(65).TotalMilliseconds));
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<RunAccepted> PostRunWorkloadAsync<TRequest>(
        string path,
        TRequest value,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfRunCreationHeld();
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(value, options: _jsonOptions),
        };
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            message.Headers.TryAddWithoutValidation(MissumAiHeaders.IdempotencyKey, idempotencyKey);
        }

        using var response = await _httpClient.SendAsync(message, cancellationToken).ConfigureAwait(false);
        return await ReadRequiredAsync<RunAccepted>(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ReadRequiredAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<T>(_jsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException($"The server returned no {typeof(T).Name} payload.");
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        MissumAiProblem? problem = null;
        try
        {
            problem = await response.Content.ReadFromJsonAsync<MissumAiProblem>(_jsonOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            // A non-conforming intermediary response is represented by the status code below.
        }

        throw new MissumAiApiException(
            problem?.Detail ?? $"Missum AI Server returned HTTP {(int)response.StatusCode}.",
            (int)response.StatusCode,
            problem);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task<int> ReadExactlyOrToEndAsync(
        Stream stream,
        byte[] buffer,
        int requested,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < requested)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, requested - total), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
