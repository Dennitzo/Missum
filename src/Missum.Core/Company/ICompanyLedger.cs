using System.Text.Json.Nodes;

namespace Missum.Core.Company;

/// <summary>
/// The company record (“Firmenakte”) of one company. Every write stores the new state and one hash-chained
/// journal row in the same transaction. Nothing is deleted; objects are archived or superseded.
/// </summary>
public interface ICompanyLedger : IAsyncDisposable
{
    string CompanyId { get; }

    string DirectoryPath { get; }

    Task<CompanyWriteResult> CreateAsync(CompanyCreateRequest request, CompanyActor actor, CancellationToken cancellationToken = default);

    Task<CompanyWriteResult> UpdateAsync(CompanyUpdateRequest request, CompanyActor actor, CancellationToken cancellationToken = default);

    Task<long> LinkAsync(CompanyLink link, CompanyActor actor, string? rationale = null, CancellationToken cancellationToken = default);

    /// <summary>Journals an observation that has no object state of its own (e.g. a refused tool call).</summary>
    Task<long> RecordAsync(string operation, string? objectId, CompanyActor actor, string? rationale, JsonObject? details = null,
        IReadOnlyList<string>? evidence = null, string? idempotencyKey = null, CancellationToken cancellationToken = default);

    Task<CompanyObject?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanyObject>> ListAsync(string kind, bool includeArchived = false, string? status = null, int limit = 500, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanyObject>> SearchAsync(string text, string? kind = null, int limit = 10, CancellationToken cancellationToken = default);

    Task<CompanyQueryResult> QueryAsync(CompanyQuery query, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanyLink>> LinksAsync(string id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CompanyJournalEntry>> JournalAsync(long afterSeq = 0, int limit = 200, string? objectId = null, bool newestFirst = false, CancellationToken cancellationToken = default);

    /// <summary>Follows references and links upwards: content → commit → task → initiative → decision → directive.</summary>
    Task<IReadOnlyList<CompanyTraceStep>> TraceAsync(string id, int maximumDepth = 12, CancellationToken cancellationToken = default);

    Task<CompanyChainStatus> VerifyChainAsync(CancellationToken cancellationToken = default);

    /// <summary>Stores a file content-addressed in the evidence store and returns its hash record.</summary>
    Task<CompanyEvidence> StoreEvidenceAsync(ReadOnlyMemory<byte> content, string kind, string? source, CancellationToken cancellationToken = default);

    Task<string?> ReadMetaAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Writes a meta value; journaled unless the key starts with "_" (internal cursors and timestamps).</summary>
    Task WriteMetaAsync(string key, string? value, CompanyActor actor, CancellationToken cancellationToken = default);

    Task RecordMetricValueAsync(string metricId, DateOnly day, double value, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<(DateOnly Day, double Value)>> MetricHistoryAsync(string metricId, int days, CancellationToken cancellationToken = default);

    Task BindSessionAsync(string sessionId, string taskId, string? areaId, string? role, CancellationToken cancellationToken = default);

    Task<(string TaskId, string? AreaId, string? Role)?> SessionBindingAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<string> BackupAsync(CancellationToken cancellationToken = default);
}
