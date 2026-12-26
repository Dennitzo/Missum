using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Configuration;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using Missum.Ai.Server.Core.Research;
using Missum.Ai.Server.Core.Runtime;
using Missum.Ai.Server.Core.Storage;
using Missum.Ai.Server.Core.Workers;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class AgentToolExecutor
{
    private const int DefaultTargetedFetchCharacters = 8_000;
    private const int MaximumTargetedFetchCharacters = 12_000;
    private const int DefaultFetchContextCharacters = 500;
    private const int MaximumFetchPreviewCharacters = 2_000;
    private const int MaximumToolResultBytes = 512 * 1024;
    private static readonly Regex ResearchBoilerplatePattern = new(
        @"\b(?:navigation|menü|menu|anmelden|login|cookie|datenschutz|impressum|hauptseite|footer|breadcrumb|zurück|weiter)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ResearchContentWordPattern = new(
        @"\p{L}[\p{L}\p{N}_-]{2,}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ResearchFormulaPattern = new(
        @"(?:\b\d+(?:[.,]\d+)?\s*(?:m|s|kg|N|J|W|Pa|Hz)\b|\\(?:frac|sqrt|sum|int)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly WebResearchService _research;
    private readonly WorkerOrchestrator _workers;
    private readonly UploadService _uploads;
    private readonly ArtifactService _artifacts;
    private readonly ModelRuntimeClient _modelRuntime;
    private readonly GpuLeaseScheduler _scheduler;
    private readonly ServiceActivityTracker _serviceActivities;
    private readonly MissumAiServerOptions _options;
    private readonly ServerRuntimeState _runtime;
    private readonly JsonSerializerOptions _jsonOptions = MissumAiProtocol.CreateJsonOptions();

    public AgentToolExecutor(
        WebResearchService research,
        WorkerOrchestrator workers,
        UploadService uploads,
        ArtifactService artifacts,
        ModelRuntimeClient modelRuntime,
        GpuLeaseScheduler scheduler,
        ServiceActivityTracker serviceActivities,
        IOptions<MissumAiServerOptions> options,
        ServerRuntimeState? runtime = null)
    {
        _research = research;
        _workers = workers;
        _uploads = uploads;
        _artifacts = artifacts;
        _modelRuntime = modelRuntime;
        _scheduler = scheduler;
        _serviceActivities = serviceActivities;
        _options = options.Value;
        _runtime = runtime ?? new ServerRuntimeState(options);
    }

    public Task<AgentToolExecutionResult> ExecuteAsync(string name, JsonElement arguments, string runId,
        CancellationToken cancellationToken = default) => ExecuteAsync(name, arguments, runId, null, cancellationToken);

    public Task<AgentToolExecutionResult> ExecuteAsync(
        string name,
        JsonElement arguments,
        string runId,
        string? selectedModelId,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(name, arguments, runId, selectedModelId, null, cancellationToken);

    public Task<AgentToolExecutionResult> ExecuteAsync(
        string name,
        JsonElement arguments,
        string runId,
        string? selectedModelId,
        string? reasoningEffort,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(name, arguments, runId, selectedModelId, reasoningEffort, null, cancellationToken);

    public Task<AgentToolExecutionResult> ExecuteAsync(
        string name,
        JsonElement arguments,
        string runId,
        string? selectedModelId,
        string? reasoningEffort,
        IReadOnlyList<string>? currentUploadIds,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(name, arguments, runId, selectedModelId, reasoningEffort, currentUploadIds, null, cancellationToken);

    public Task<AgentToolExecutionResult> ExecuteAsync(
        string name, JsonElement arguments, string runId, string? selectedModelId,
        string? reasoningEffort, IReadOnlyList<string>? currentUploadIds, string? runtimeInstanceId,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(name, arguments, runId, selectedModelId, reasoningEffort, currentUploadIds, runtimeInstanceId,
            conversation: null, cancellationToken);

    /// <param name="conversation">
    /// What media.analyze has to know about the conversation it belongs to; null for a look outside of one, which always
    /// answers with an analysis of its own.
    /// </param>
    internal async Task<AgentToolExecutionResult> ExecuteAsync(
        string name, JsonElement arguments, string runId, string? selectedModelId,
        string? reasoningEffort, IReadOnlyList<string>? currentUploadIds, string? runtimeInstanceId,
        MediaConversation? conversation, CancellationToken cancellationToken)
    {
        var mediaContext = new MediaOperationContext(selectedModelId);
        try
        {
            return name switch
            {
                "web.search" => await SearchAsync(arguments, runId, cancellationToken).ConfigureAwait(false),
                "web.fetch" => await FetchAsync(arguments, runId, cancellationToken).ConfigureAwait(false),
                MediaFiles.ToolName => await AnalyzeMediaAsync(arguments, runId, selectedModelId, reasoningEffort, currentUploadIds,
                    runtimeInstanceId, conversation, mediaContext, cancellationToken).ConfigureAwait(false),
                "speech.synthesize" => await SynthesizeSpeechAsync(arguments, runId, cancellationToken).ConfigureAwait(false),
                AgentToolCatalog.SkillReadToolName => Result(AgentToolCatalog.ReadSkillFile(arguments)),
                "context.embed" => await EmbedAsync(arguments, runId, cancellationToken).ConfigureAwait(false),
                "context.retrieve" => await RetrieveAsync(arguments, runId, cancellationToken).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"No server executor exists for tool {name}.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsRecoverableResearchFailure(name, exception))
        {
            var failure = DescribeResearchFailure(name, exception);
            return Result(
                new
                {
                    success = false,
                    errorCode = failure.ErrorCode,
                    message = failure.Message,
                    retryable = failure.Retryable,
                    engineFailures = (exception as SearxngEngineUnavailableException)?.Failures,
                },
                succeeded: false,
                errorCode: failure.ErrorCode,
                errorMessage: failure.Message);
        }
        catch (Exception exception) when (IsRecoverableMediaFailure(name, exception))
        {
            var failure = DescribeMediaFailure(exception);
            var cause = SanitizeMediaFailureDetail(exception is WorkerRequestException worker ? worker.Detail ?? worker.Message : exception.Message);
            var message = failure.Message + $" Phase: {mediaContext.Stage}."
                + (mediaContext.ModelId is null ? "" : $" Modell: {mediaContext.ModelId}.")
                + (cause.Length == 0 ? "" : $" Ursache: {cause}");
            _runtime.WriteLog("Warning", "media.pipeline.failed", JsonSerializer.Serialize(new
            {
                runId, tool = name, stage = mediaContext.Stage, modelId = mediaContext.ModelId,
                selectedModelId, uploadId = mediaContext.UploadId, failure.ErrorCode,
                exceptionType = exception.GetType().FullName, exception.HResult,
                cause, exceptions = DescribeMediaExceptionChain(exception),
                stackTrace = SanitizeMediaFailureDetail(exception.StackTrace ?? "", 3000),
            }, _jsonOptions));
            return Result(
                new
                {
                    success = false,
                    errorCode = failure.ErrorCode,
                    message,
                    retryable = failure.Retryable,
                    stage = mediaContext.Stage,
                    modelId = mediaContext.ModelId,
                    selectedModelId,
                    uploadId = mediaContext.UploadId,
                    providerPhase = (exception as ModelProviderRequestException)?.Phase,
                    providerCode = (exception as ModelGenerationTerminatedException)?.ProviderCode,
                    workerErrorCode = (exception as WorkerRequestException)?.ErrorCode,
                    httpStatus = exception is HttpRequestException { StatusCode: { } status } ? (int?)status : null,
                    cause,
                    recovery = MediaFailureRecovery(failure),
                    currentUploadIds = currentUploadIds ?? [],
                    files = mediaContext.Files,
                },
                succeeded: false,
                errorCode: failure.ErrorCode,
                errorMessage: message);
        }
    }

    internal static bool IsRecoverableResearchFailure(string toolName, Exception exception) =>
        toolName is "web.search" or "web.fetch"
        && exception is HttpRequestException
            or TimeoutException
            or TaskCanceledException
            or IOException
            or InvalidDataException
            or JsonException
            or ArgumentException
            or UriFormatException;

    internal static bool IsRecoverableMediaFailure(string toolName, Exception exception) =>
        toolName == MediaFiles.ToolName
        && exception is KeyNotFoundException
            or FileNotFoundException
            or HttpRequestException
            or TimeoutException
            or TaskCanceledException
            or IOException
            or InvalidDataException
            or InvalidOperationException
            or JsonException
            or ReasoningLoopDetectedException;

    internal static ResearchToolFailure DescribeMediaFailure(Exception exception) => exception switch
    {
        MediaFileException file => new("media.file_unavailable", file.Message, false),
        KeyNotFoundException => new(
            "media.upload_unavailable",
            "Der angeforderte temporäre Medien-Upload ist nicht mehr verfügbar. Nenne den Pfad der Datei im Projekt oder eine uploadId der neuesten Nutzernachricht; liegt bereits eine erfolgreiche Bildanalyse vor, arbeite mit deren Befunden weiter.",
            false),
        WorkerRequestException worker => new(
            worker.ErrorCode?.StartsWith("media.", StringComparison.Ordinal) == true ? worker.ErrorCode : "media.worker_failed",
            $"Der {worker.WorkerName}-Worker konnte das Medium nicht verarbeiten (HTTP {(int)worker.StatusCode!}).",
            IsRetryableMediaStatus(worker.StatusCode)),
        ModelProviderRequestException provider => new(
            "media.provider_unavailable",
            $"Die native Vision-Modellanfrage scheiterte bei {provider.Phase}.",
            IsRetryableMediaStatus(provider.StatusCode)),
        ModelGenerationTerminatedException generation => new(
            "media.provider_generation_failed",
            $"Die Vision-Modellgenerierung wurde beendet ({generation.ProviderCode}).",
            true),
        ReasoningLoopDetectedException => new(
            "media.reasoning_loop",
            "Das Vision-Modell wiederholte seinen Denkprozess auch beim direkten Wiederholungsversuch. Arbeite mit vorhandenen Bildbefunden weiter und analysiere erst nach einer neuen Render-Etappe erneut.",
            true),
        HttpRequestException transport => new(
            "media.transport_failed",
            "Die Verbindung zum Medienworker oder zum nativen Vision-Modell ist fehlgeschlagen.",
            IsRetryableMediaStatus(transport.StatusCode)),
        _ => new(
            "media.analysis_unavailable",
            "Die Medienanalyse konnte in diesem Schritt nicht abgeschlossen werden. Der übrige Projektlauf kann mit vorhandenen Befunden fortgesetzt werden.",
            true),
    };

    private static bool IsRetryableMediaStatus(System.Net.HttpStatusCode? status) => status is null
        || (int)status >= 500 || status is System.Net.HttpStatusCode.Conflict
            or System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests;

    private static string MediaFailureRecovery(ResearchToolFailure failure) => failure.ErrorCode switch
    {
        "media.upload_unavailable" => "Nenne in files den Pfad der Datei im Projekt oder die uploadId eines aktuellen Anhangs.",
        "media.reasoning_loop" => "Keine erneute unmittelbare Analyseschleife; kennzeichne die Sichtprüfung als offen und verwende nur vorhandene echte Bildbefunde.",
        _ when failure.Retryable => "Die Analyse enthält keine bestätigten Sichtbefunde. Wiederhole höchstens einmal mit denselben Dateien, wenn der Provider wieder bereit ist; bei erneutem Fehler kennzeichne die Sichtprüfung als offen und arbeite mit vorhandenen Befunden weiter.",
        _ => "Korrigiere den genannten Eingabe- oder Workerfehler vor einem neuen Versuch. Behaupte keine erfolgreiche Sichtprüfung.",
    };

    internal static string SanitizeMediaFailureDetail(string value, int maximumCharacters = 1200)
    {
        var bounded = value[..Math.Min(value.Length, 8192)];
        bounded = Regex.Replace(bounded, @"data:[^\s""'<>]+", "[Medieninhalt]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        bounded = Regex.Replace(bounded, @"[A-Za-z0-9+/=_-]{256,}", "[Medieninhalt]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        bounded = string.Concat(bounded.Select(static character => char.IsControl(character) ? ' ' : character)).Trim();
        return bounded[..Math.Min(bounded.Length, maximumCharacters)];
    }

    private static object[] DescribeMediaExceptionChain(Exception exception)
    {
        var chain = new List<object>();
        for (Exception? current = exception; current is not null && chain.Count < 4; current = current.InnerException)
            chain.Add(new { type = current.GetType().FullName, current.HResult, message = SanitizeMediaFailureDetail(current.Message) });
        return chain.ToArray();
    }

    private sealed class MediaOperationContext(string? selectedModelId)
    {
        public string Stage { get; set; } = "upload_resolution";
        public string? ModelId { get; set; } = selectedModelId;
        public string? UploadId { get; set; }
        /// <summary>Every file with its own error, when a call named several and none could be used.</summary>
        public IReadOnlyList<object>? Files { get; set; }
    }

    private async Task<AgentToolExecutionResult> SynthesizeSpeechAsync(JsonElement args, string runId, CancellationToken token)
    {
        var speech = await _workers.SynthesizeAsync(new SpeechRequest(args.GetProperty("text").GetString()!), runId, token).ConfigureAwait(false);
        return Result(new { speech.Provider, artifact = speech.Artifact }, [speech.Artifact]);
    }

    internal static ResearchToolFailure DescribeResearchFailure(string toolName, Exception exception)
    {
        if (exception is ArgumentException or UriFormatException)
            return new ResearchToolFailure($"{toolName}.invalid_arguments",
                toolName == "web.fetch"
                    ? "Die Quellenadresse ist ungültig. Verwende die vollständige absolute HTTP- oder HTTPS-URL aus dem Auftrag oder einem Suchtreffer, ohne Zugangsdaten; korrigiere den Aufruf und arbeite weiter."
                    : "Die Suchparameter sind ungültig. Korrigiere Suchtext, Sprache oder Suchprofil und arbeite mit den vorhandenen Quellen weiter.",
                false);
        if (exception is SearxngEngineUnavailableException)
            return new ResearchToolFailure($"{toolName}.engines_unavailable", exception.Message, false);
        var statusCode = exception is HttpRequestException httpException
            ? httpException.StatusCode
            : null;
        var retryable = statusCode is null
            || statusCode is System.Net.HttpStatusCode.RequestTimeout
                or System.Net.HttpStatusCode.TooManyRequests
                or System.Net.HttpStatusCode.InternalServerError
                or System.Net.HttpStatusCode.BadGateway
                or System.Net.HttpStatusCode.ServiceUnavailable
                or System.Net.HttpStatusCode.GatewayTimeout;

        if (toolName == "web.fetch")
        {
            var message = statusCode switch
            {
                System.Net.HttpStatusCode.Forbidden =>
                    "Die Zielseite verweigert den automatisierten Abruf (HTTP 403). Wähle einen anderen Suchtreffer oder eine alternative Quelle.",
                System.Net.HttpStatusCode.NotFound =>
                    "Die Zielseite wurde nicht gefunden (HTTP 404). Wähle einen anderen Suchtreffer oder eine alternative Quelle.",
                System.Net.HttpStatusCode.TooManyRequests =>
                    "Die Zielseite begrenzt Abrufe (HTTP 429). Verwende zunächst einen anderen Suchtreffer.",
                { } value =>
                    $"Die Zielseite konnte nicht abgerufen werden (HTTP {(int)value}). Wähle einen anderen Suchtreffer oder eine alternative Quelle.",
                _ =>
                    "Die Zielseite konnte nicht abgerufen werden. Wähle einen anderen Suchtreffer oder eine alternative Quelle.",
            };
            return new ResearchToolFailure("web.fetch.unavailable", message, retryable);
        }

        var serviceName = "SearXNG-Websuche";
        var serviceMessage = statusCode is { } serviceStatus
            ? $"Die {serviceName} ist momentan nicht verfügbar (HTTP {(int)serviceStatus}). Prüfe den lokalen Suchdienst und seine Verbindung; behaupte keine neuen Recherchebelege."
            : $"Die {serviceName} ist momentan nicht erreichbar oder hat ihr Zeitlimit überschritten. Prüfe den lokalen Suchdienst und seine Verbindung; behaupte keine neuen Recherchebelege.";
        return new ResearchToolFailure($"{toolName}.unavailable", serviceMessage, retryable);
    }

    public async Task<EmbeddingBatchResponse> CreateEmbeddingBatchAsync(
        EmbeddingBatchRequest request,
        string operationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var activity = _serviceActivities.Begin("embedding", operationId);
        var (modelId, vectors) = await CreateEmbeddingsWithLeaseAsync(
            request.Inputs.Select(static item => item.Text).ToArray(),
            operationId,
            cancellationToken).ConfigureAwait(false);
        if (vectors.Count != request.Inputs.Count
            || vectors.Count == 0
            || vectors.Any(vector => vector.Count == 0 || vector.Count != vectors[0].Count))
        {
            throw new InvalidDataException("Der Embedding-Anbieter lieferte eine inkonsistente Batch-Antwort.");
        }
        var dimensions = vectors.Count == 0 ? 0 : vectors[0].Count;
        return new EmbeddingBatchResponse(
            modelId,
            dimensions,
            request.Inputs.Select((item, index) => new EmbeddingVector(item.Id, vectors[index])).ToArray());
    }

    public static Task ReleaseEmbeddingModelAsync(CancellationToken cancellationToken = default)
    {
        // Kept as a protocol-compatible endpoint. Model residency is request-driven:
        // the embedding model remains loaded until another AI run requests a target.
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    private async Task<AgentToolExecutionResult> SearchAsync(
        JsonElement arguments,
        string runId,
        CancellationToken cancellationToken)
    {
        using var activity = _serviceActivities.Begin("web-search", runId);
        var response = await _research.SearchAsync(
            new WebSearchRequest(
                arguments.GetProperty("query").GetString()!,
                GetInt(arguments, "maximumResults", 10),
                GetString(arguments, "language") ?? "de-DE",
                GetString(arguments, "profile")),
            cancellationToken).ConfigureAwait(false);
        if (response.Provider != "searxng" || response.IsFallback)
            throw new InvalidDataException("Die Websuche akzeptiert ausschließlich SearXNG ohne Provider-Fallback.");
        return Result(response);
    }

    private async Task<AgentToolExecutionResult> FetchAsync(
        JsonElement arguments,
        string runId,
        CancellationToken cancellationToken)
    {
        using var activity = _serviceActivities.Begin("web-fetch", runId);
        var response = await WebResearchService.FetchAsync(
            new WebFetchRequest(arguments.GetProperty("url").GetString()!),
            cancellationToken).ConfigureAwait(false);
        return Result(CreateTargetedFetchResult(response, arguments));
    }

    internal Task<ArtifactDescriptor> ImportGeneratedImageAsync(byte[] data, string fileName,
        IReadOnlyDictionary<string, string> metadata, CancellationToken cancellationToken) =>
        _workers.ImportGeneratedImageAsync(data, fileName, metadata, cancellationToken);

    internal static string? SelectCurrentUploadFallback(
        string requestedUploadId,
        IReadOnlyList<UploadCompleted> currentUploads)
    {
        var candidates = currentUploads
            .Where(item => !string.Equals(item.UploadId, requestedUploadId, StringComparison.Ordinal))
            .Select(static item => item.UploadId)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    internal static IReadOnlyList<ArtifactDescriptor> VisibleMediaArtifacts(
        IReadOnlyList<ArtifactDescriptor> artifacts)
    {
        var originals = artifacts.Where(item => Metadata(item, "role") == "original").ToArray();
        var originalIds = originals.Select(static item => item.ArtifactId).ToHashSet(StringComparer.Ordinal);
        var originalUploads = originals.Select(item => Metadata(item, "sourceUploadId"))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var singleImageResult = originals.Length == 1 && artifacts.All(item =>
            Metadata(item, "role") is ("original" or "vision_input" or "thumbnail")
            && Metadata(item, "group") is null && Metadata(item, "timecodeSeconds") is null);
        return artifacts.Where(item =>
        {
            var role = Metadata(item, "role");
            if (role == "vision_input") return false;
            if (role != "thumbnail" || originals.Length == 0) return true;
            // Keep video/frame previews and unrelated images. Only replace a
            // thumbnail when the corresponding exact original is present.
            if (Metadata(item, "originalArtifactId") is { } originalId) return !originalIds.Contains(originalId);
            if (Metadata(item, "sourceUploadId") is { } uploadId) return !originalUploads.Contains(uploadId);
            return !singleImageResult;
        }).ToArray();

        static string? Metadata(ArtifactDescriptor item, string key) =>
            item.Metadata is { } metadata && metadata.TryGetValue(key, out var value) ? value : null;
    }

    internal static IReadOnlyList<string> ReadReferenceUploadIds(JsonElement arguments) =>
        ReadUploadIds(arguments, "referenceUploadIds");

    internal static IReadOnlyList<string> ReadUploadIds(JsonElement arguments, string property)
    {
        if (!arguments.TryGetProperty(property, out var references) || references.ValueKind != JsonValueKind.Array)
            return [];
        return references.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString()!)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Take(6)
            .ToArray();
    }

    private async Task<string> AnalyzeWithVisionAsync(
        string prompt,
        IReadOnlyList<string> imagePaths,
        string runId,
        string modelId,
        string? reasoningEffort,
        string? runtimeInstanceId,
        MediaOperationContext context,
        CancellationToken cancellationToken)
    {
        context.Stage = "vision_model_preparation";
        await using var lease = await _scheduler.AcquireAsync(
            "vision",
            runId,
            MediaInferenceLeaseMode(runtimeInstanceId),
            cancellationToken).ConfigureAwait(false);
        if (runtimeInstanceId is null)
            context.ModelId = await _workers.PrepareLmModelAsync(modelId, modelId == _options.VisionModelId ? _options.VisionContextLength : 0, cancellationToken).ConfigureAwait(false);
        else
            context.ModelId = (await _modelRuntime.EnsureModelPreparedAsync(modelId, 0, null, runtimeInstanceId, cancellationToken).ConfigureAwait(false)).InstanceId;
        try
        {
            context.Stage = "vision_generation";
            return await _modelRuntime.AnalyzeImagesAsync(
                modelId,
                prompt,
                imagePaths,
                _modelRuntime.ResolveMediaReasoningEffort(modelId, "vision", reasoningEffort),
                runtimeInstanceId: runtimeInstanceId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ReasoningLoopDetectedException
            || exception is ModelGenerationTerminatedException { ProviderCode: "vision_output_limit" })
        {
            // A media tool is an evidence-producing substep. If the local vision
            // model circles in hidden reasoning, retry once with reasoning disabled
            // and a direct-result contract instead of turning the tool card and the
            // whole authoring run into a terminal failure.
            context.Stage = "vision_generation_recovery";
            return await _modelRuntime.AnalyzeImagesAsync(
                modelId,
                BuildVisionLoopRecoveryPrompt(prompt),
                imagePaths,
                reasoningEffort: _modelRuntime.ResolveMediaReasoningEffort(modelId, "vision", "none"),
                runtimeInstanceId: runtimeInstanceId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    internal static string BuildVisionLoopRecoveryPrompt(string prompt)
        => prompt + "\n\nAntworte jetzt direkt mit den belastbaren sichtbaren Befunden. Wiederhole keine Planung und stelle keine Rückfrage. "
            + "Markiere abgeschnittene oder verdeckte Bereiche als nicht beurteilbar und liefere mit den vorhandenen Bilddaten ein unmittelbar nutzbares Ergebnis.";

    internal static GpuLeaseMode MediaInferenceLeaseMode(string? runtimeInstanceId) => runtimeInstanceId switch
    {
        null => GpuLeaseMode.Exclusive,
        _ when runtimeInstanceId.EndsWith("@subagent", StringComparison.Ordinal) => GpuLeaseMode.CodingSecondary,
        _ => GpuLeaseMode.Shared,
    };

    private async Task<AgentToolExecutionResult> EmbedAsync(
        JsonElement arguments,
        string runId,
        CancellationToken cancellationToken)
    {
        var inputs = arguments.GetProperty("inputs").EnumerateArray().Select(static item => item.GetString()!).ToArray();
        var (modelId, vectors) = await CreateEmbeddingsWithLeaseAsync(
            inputs,
            runId,
            cancellationToken).ConfigureAwait(false);
        return Result(new
        {
            model = modelId,
            dimensions = vectors.Count > 0 ? vectors[0].Count : 0,
            vectors,
        });
    }

    private async Task<AgentToolExecutionResult> RetrieveAsync(
        JsonElement arguments,
        string runId,
        CancellationToken cancellationToken)
    {
        var query = arguments.GetProperty("query").GetString()!;
        var documents = arguments.GetProperty("documents").EnumerateArray().Select(static item => item.GetString()!).ToArray();
        var topK = Math.Min(GetInt(arguments, "topK", 5), documents.Length);
        var (modelId, vectors) = await CreateEmbeddingsWithLeaseAsync(
            [query, .. documents],
            runId,
            cancellationToken).ConfigureAwait(false);
        var queryVector = vectors[0];
        var matches = documents.Select((document, index) => new
        {
            index,
            score = CosineSimilarity(queryVector, vectors[index + 1]),
            document,
        })
            .OrderByDescending(static match => match.score)
            .Take(topK)
            .ToArray();
        return Result(new { model = modelId, matches });
    }

    private async Task<(string ModelId, IReadOnlyList<IReadOnlyList<double>> Vectors)> CreateEmbeddingsWithLeaseAsync(
        IReadOnlyList<string> inputs,
        string runId,
        CancellationToken cancellationToken)
    {
        await using var lease = await _scheduler.AcquireAsync(
            "embedding",
            runId,
            GpuLeaseMode.Exclusive,
            cancellationToken).ConfigureAwait(false);
        var modelId = await _workers.PrepareLmModelAsync(
            _options.EmbeddingModelId,
            8192,
            cancellationToken).ConfigureAwait(false);
        var vectors = await _modelRuntime.CreateEmbeddingsAsync(
            modelId,
            inputs,
            cancellationToken).ConfigureAwait(false);
        return (modelId, vectors);
    }

    private AgentToolExecutionResult Result(
        object value,
        IReadOnlyList<ArtifactDescriptor>? artifacts = null,
        string? modelId = null,
        bool succeeded = true,
        string? errorCode = null,
        string? errorMessage = null)
    {
        var json = JsonSerializer.Serialize(value, _jsonOptions);
        if (Encoding.UTF8.GetByteCount(json) > MaximumToolResultBytes)
        {
            throw new InvalidDataException("Server tool output exceeded its 512 KiB limit.");
        }

        using var document = JsonDocument.Parse(json);
        return new AgentToolExecutionResult(
            document.RootElement.Clone(),
            artifacts ?? [],
            modelId,
            succeeded,
            errorCode,
            errorMessage);
    }

    internal static TargetedWebFetchResult CreateTargetedFetchResult(
        WebFetchResponse response,
        JsonElement arguments)
    {
        ArgumentNullException.ThrowIfNull(response);
        var searchableContent = RemoveResearchBoilerplate(response.Content);
        var fragmentScope = response.FragmentStatus switch
        {
            "resolved" => " Der URL-Anker wurde aufgelöst; diese Textfenster stammen aus seinem HTML-Zielbereich.",
            "not_found" => " Der URL-Anker konnte nicht aufgelöst werden; die Textfenster beziehen sich auf die vollständige Seite.",
            "unsupported" => " Der URL-Anker wird für dieses Medienformat nicht aufgelöst; die Textfenster beziehen sich auf das vollständige Dokument.",
            _ => "",
        };
        var queries = ReadFetchQueries(arguments);
        if (queries.Length == 0)
        {
            var previewLength = Math.Min(
                searchableContent.Length,
                Math.Min(MaximumFetchPreviewCharacters, GetInt(arguments, "maximumCharacters", DefaultTargetedFetchCharacters)));
            return new TargetedWebFetchResult(
                response.Url,
                response.MediaType,
                "query_required",
                Found: false,
                SourceCharacters: response.Content.Length,
                Matches: [],
                MissingQueries: [],
                Preview: searchableContent[..previewLength].Trim(),
                RequiresTargetedFetch: true,
                Instruction: "Rufe web.fetch für dieselbe URL erneut mit query oder queries auf. Der vollständige Quelltext wird nicht in den Modellkontext geladen." + fragmentScope,
                response.IsUntrusted,
                response.RetrievedAt,
                response.RedirectChain,
                response.FragmentStatus);
        }

        var maximumResults = GetInt(arguments, "maximumResults", 8);
        var contextCharacters = GetInt(arguments, "contextCharacters", DefaultFetchContextCharacters);
        var maximumCharacters = GetInt(arguments, "maximumCharacters", DefaultTargetedFetchCharacters);
        maximumResults = Math.Clamp(maximumResults, 1, 20);
        contextCharacters = Math.Clamp(contextCharacters, 100, 2_000);
        maximumCharacters = Math.Clamp(maximumCharacters, 1_000, MaximumTargetedFetchCharacters);

        var candidates = new List<(TargetedWebFetchMatch Match, int Score, int QueryStart)>();
        foreach (var query in queries)
        {
            var searchStart = 0;
            var occurrence = 0;
            while (searchStart < searchableContent.Length && occurrence < 128)
            {
                var index = searchableContent.IndexOf(query, searchStart, StringComparison.OrdinalIgnoreCase);
                if (index < 0)
                {
                    break;
                }
                occurrence++;
                var start = AlignExcerptStart(searchableContent, Math.Max(0, index - contextCharacters));
                var end = AlignExcerptEnd(
                    searchableContent,
                    Math.Min(searchableContent.Length, index + query.Length + contextCharacters));
                // Offsets describe the exact emitted slice of the cleaned source, including
                // when alignment puts whitespace immediately before or after the match.
                while (start < index && char.IsWhiteSpace(searchableContent[start])) start++;
                while (end > index + query.Length && char.IsWhiteSpace(searchableContent[end - 1])) end--;
                var excerpt = searchableContent[start..end];
                if (excerpt.Length > 0)
                {
                    candidates.Add((
                        new TargetedWebFetchMatch(
                            query,
                            occurrence,
                            start,
                            end,
                            excerpt),
                        ScoreResearchWindow(excerpt, query), index));
                }
                searchStart = index + Math.Max(1, query.Length);
            }
        }

        var matches = new List<TargetedWebFetchMatch>();
        var matchedQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedCharacters = 0;
        var ranked = candidates.OrderByDescending(static item => item.Score)
            .ThenBy(static item => item.Match.StartCharacter).ToArray();
        while (matches.Count < maximumResults && emittedCharacters < maximumCharacters)
        {
            var remaining = maximumCharacters - emittedCharacters;
            var available = new List<(TargetedWebFetchMatch Match, int QueryStart, int Start, int End)>();
            foreach (var candidate in ranked)
            {
                if (candidate.Match.Query.Length > remaining) continue;
                var start = candidate.Match.StartCharacter;
                var end = candidate.Match.EndCharacter;
                var queryEnd = candidate.QueryStart + candidate.Match.Query.Length;
                foreach (var existing in matches)
                {
                    if (end <= existing.StartCharacter || start >= existing.EndCharacter) continue;
                    // Retain unused context around a full match. Never emit overlapping
                    // evidence again, and never cut through the phrase anchoring this window.
                    if (queryEnd <= existing.StartCharacter) end = Math.Min(end, existing.StartCharacter);
                    else if (candidate.QueryStart >= existing.EndCharacter) start = Math.Max(start, existing.EndCharacter);
                    else { end = start; break; }
                }
                if (start <= candidate.QueryStart && end >= queryEnd)
                    available.Add((candidate.Match, candidate.QueryStart, start, end));
            }
            if (available.Count == 0) break;

            var uncovered = available.Where(candidate => !matchedQueries.Contains(candidate.Match.Query)).ToArray();
            // The first candidate for each still-uncovered phrase is its best remaining
            // scored window. Repeated hits only use space after all possible phrases had a turn.
            var selected = uncovered.Length > 0 ? uncovered[0] : available[0];
            var pendingQueries = uncovered.Select(candidate => candidate.Match.Query).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var coverageSlots = Math.Min(pendingQueries, maximumResults - matches.Count);
            var budget = coverageSlots > 0
                ? Math.Min(remaining, Math.Max(selected.Match.Query.Length, remaining / coverageSlots))
                : remaining;
            if (budget < selected.Match.Query.Length) break;
            var length = Math.Min(selected.End - selected.Start, budget);
            var excerptStart = Math.Clamp(selected.QueryStart - (length - selected.Match.Query.Length) / 2,
                selected.Start, selected.End - length);
            var excerptEnd = excerptStart + length;
            while (excerptStart < selected.QueryStart && char.IsWhiteSpace(searchableContent[excerptStart])) excerptStart++;
            while (excerptEnd > selected.QueryStart + selected.Match.Query.Length && char.IsWhiteSpace(searchableContent[excerptEnd - 1])) excerptEnd--;
            var excerpt = searchableContent[excerptStart..excerptEnd];
            matches.Add(selected.Match with
            {
                StartCharacter = excerptStart,
                EndCharacter = excerptEnd,
                Text = excerpt,
            });
            emittedCharacters += excerpt.Length;
            foreach (var query in queries)
                if (excerpt.Contains(query, StringComparison.OrdinalIgnoreCase)) matchedQueries.Add(query);
        }

        var missingQueries = queries
            .Where(query => !matchedQueries.Contains(query))
            .ToArray();
        var found = matches.Count > 0;
        return new TargetedWebFetchResult(
            response.Url,
            response.MediaType,
            found ? "matches_found" : "not_present",
            found,
            response.Content.Length,
            matches,
            missingQueries,
            Preview: null,
            RequiresTargetedFetch: false,
            Instruction: (found
                ? "Verwende ausschließlich die gelieferten Trefferfenster als Webbeleg. Suche bei fehlendem Kontext mit einer weiteren konkreten Phrase."
                : "Keine der angeforderten Phrasen wurde in der Quelle gefunden. Wiederhole nicht dieselbe Suche; wähle eine andere Phrase oder Quelle.") + fragmentScope,
            response.IsUntrusted,
            response.RetrievedAt,
            response.RedirectChain,
            response.FragmentStatus);
    }

    internal static string RemoveResearchBoilerplate(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<string>();
        foreach (var rawLine in content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = Regex.Replace(rawLine, @"\s+", " ").Trim();
            if (line.Length == 0)
            {
                if (output.Count > 0 && output[^1].Length > 0)
                {
                    output.Add(string.Empty);
                }
                continue;
            }
            if (line.Length < 180 && ResearchBoilerplatePattern.IsMatch(line))
            {
                continue;
            }
            if (line.Length < 140 && !seen.Add(line))
            {
                continue;
            }
            output.Add(line);
        }
        return string.Join('\n', output).Trim();
    }

    private static int ScoreResearchWindow(string excerpt, string query)
    {
        var words = ResearchContentWordPattern.Count(excerpt);
        var sentences = excerpt.Count(static character => character is '.' or '!' or '?' or ';');
        var formulas = excerpt.Count(static character => character is '=' or '∑' or '∫' or '√' or '^')
            + ResearchFormulaPattern.Count(excerpt) * 2;
        var queryHits = Math.Max(1, Regex.Count(excerpt, Regex.Escape(query), RegexOptions.IgnoreCase));
        var boilerplate = ResearchBoilerplatePattern.Count(excerpt);
        return words + sentences * 8 + formulas * 10 + queryHits * 12 - boilerplate * 45;
    }

    private static string[] ReadFetchQueries(JsonElement arguments)
    {
        var values = new List<string>();
        if (GetString(arguments, "query") is { } query)
        {
            values.AddRange(query.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        }
        if (arguments.TryGetProperty("queries", out var queries)
            && queries.ValueKind == JsonValueKind.Array)
        {
            values.AddRange(queries.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString()!.Trim())
                .Where(static item => item.Length > 0));
        }
        return values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();
    }

    private static int AlignExcerptStart(string content, int start)
    {
        if (start <= 0)
        {
            return 0;
        }
        var lowerBound = Math.Max(0, start - 160);
        for (var index = start - 1; index >= lowerBound; index--)
        {
            if (IsExcerptBoundary(content[index]))
            {
                return Math.Min(content.Length, index + 1);
            }
        }
        return start;
    }

    private static int AlignExcerptEnd(string content, int end)
    {
        if (end >= content.Length)
        {
            return content.Length;
        }
        var upperBound = Math.Min(content.Length, end + 160);
        for (var index = end; index < upperBound; index++)
        {
            if (IsExcerptBoundary(content[index]))
            {
                return Math.Min(content.Length, index + 1);
            }
        }
        return end;
    }

    private static bool IsExcerptBoundary(char value) => value is '\r' or '\n' or '.' or '!' or '?';

    private static int GetInt(JsonElement value, string name, int fallback) =>
        value.TryGetProperty(name, out var property) && property.TryGetInt32(out var result) ? result : fallback;

    private static int? GetNullableInt(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.TryGetInt32(out var result) ? result : null;

    private static string? GetString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static double CosineSimilarity(IReadOnlyList<double> left, IReadOnlyList<double> right)
    {
        if (left.Count != right.Count || left.Count == 0)
        {
            throw new InvalidDataException("Embedding dimensions do not match.");
        }
        double dot = 0;
        double leftNorm = 0;
        double rightNorm = 0;
        for (var index = 0; index < left.Count; index++)
        {
            dot += left[index] * right[index];
            leftNorm += left[index] * left[index];
            rightNorm += right[index] * right[index];
        }
        return leftNorm == 0 || rightNorm == 0 ? 0 : dot / Math.Sqrt(leftNorm * rightNorm);
    }
}

public sealed record AgentToolExecutionResult(
    JsonElement Result,
    IReadOnlyList<ArtifactDescriptor> Artifacts,
    string? ModelId = null,
    bool Succeeded = true,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    /// <summary>Pictures the model gets to see together with this result.</summary>
    public IReadOnlyList<ConversationPicture>? Pictures { get; init; }

    /// <summary>What the model reads instead of <see cref="Result"/> when the journal needs more than the model does.</summary>
    public JsonElement? ModelResult { get; init; }
}

internal sealed record ResearchToolFailure(
    string ErrorCode,
    string Message,
    bool Retryable);

internal sealed record TargetedWebFetchResult(
    string Url,
    string MediaType,
    string State,
    bool Found,
    int SourceCharacters,
    IReadOnlyList<TargetedWebFetchMatch> Matches,
    IReadOnlyList<string> MissingQueries,
    string? Preview,
    bool RequiresTargetedFetch,
    string Instruction,
    bool IsUntrusted,
    DateTimeOffset RetrievedAt,
    IReadOnlyList<string> RedirectChain,
    string? FragmentStatus = null);

internal sealed record TargetedWebFetchMatch(
    string Query,
    int Occurrence,
    int StartCharacter,
    int EndCharacter,
    string Text);
