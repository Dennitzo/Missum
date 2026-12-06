using System.Text.Json.Nodes;

namespace Missum.Core.Company;

/// <summary>Who changes the company record. The three classes have separate write paths (plan section 5.3).</summary>
public enum CompanyActorClass
{
    /// <summary>The human owner, only through the user interface.</summary>
    Owner,
    /// <summary>The local model, only through the company.* tools.</summary>
    Model,
    /// <summary>Missum itself: runs, tool steps, evidence, checks, publication.</summary>
    Host,
}

[Flags]
public enum CompanyWriters
{
    None = 0,
    Owner = 1,
    Model = 2,
    Host = 4,
    OwnerHost = Owner | Host,
    ModelHost = Model | Host,
    All = Owner | Model | Host,
}

public sealed record CompanyActor(
    CompanyActorClass Class,
    string? Role = null,
    string? RunId = null,
    string? SessionId = null,
    string? Model = null)
{
    public static CompanyActor Owner { get; } = new(CompanyActorClass.Owner, "Inhaber");

    public static CompanyActor Host(string? role = null, string? runId = null, string? sessionId = null) =>
        new(CompanyActorClass.Host, role ?? "Missum", runId, sessionId);

    public static CompanyActor ModelRole(string role, string? runId = null, string? sessionId = null, string? model = null) =>
        new(CompanyActorClass.Model, role, runId, sessionId, model);

    public CompanyWriters AsWriter => Class switch
    {
        CompanyActorClass.Owner => CompanyWriters.Owner,
        CompanyActorClass.Model => CompanyWriters.Model,
        _ => CompanyWriters.Host,
    };

    public string Display => Class switch
    {
        CompanyActorClass.Owner => "Inhaber",
        CompanyActorClass.Model => string.IsNullOrWhiteSpace(Role) ? "Modell" : "Modell · " + Role,
        _ => string.IsNullOrWhiteSpace(Role) || Role == "Missum" ? "Host" : "Host · " + Role,
    };
}

public sealed record CompanyObject(
    string Id,
    string Kind,
    string Status,
    string Title,
    JsonObject Data,
    long CreatedSeq,
    long UpdatedSeq,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    CompanyActorClass CreatedBy,
    bool Archived)
{
    public string? Text(string field) =>
        Data.TryGetPropertyValue(field, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public double? Number(string field) =>
        Data.TryGetPropertyValue(field, out var node) && CompanyValidation.TryGetNumber(node, out var number) ? number : null;

    public bool Flag(string field) =>
        Data.TryGetPropertyValue(field, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    public IReadOnlyList<string> List(string field) =>
        Data.TryGetPropertyValue(field, out var node) && node is JsonArray array
            ? array.Select(static item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
                .Where(static item => item is not null).Select(static item => item!).ToArray()
            : [];
}

public sealed record CompanyLink(string FromId, string Relation, string ToId);

/// <summary>A link that a create request adds from the new object to an existing one.</summary>
public sealed record CompanyLinkTarget(string Relation, string ToId);

public sealed record CompanyJournalEntry(
    long Seq,
    DateTimeOffset At,
    CompanyActorClass ActorClass,
    string? ActorRole,
    string? RunId,
    string? SessionId,
    string? Model,
    string? ObjectId,
    string? Kind,
    string Operation,
    string? BeforeJson,
    string? AfterJson,
    string? Rationale,
    IReadOnlyList<string> Evidence,
    string? IdempotencyKey,
    string PrevHash,
    string Hash);

public sealed record CompanyCreateRequest(
    string Kind,
    string Title,
    JsonObject? Data = null,
    string? Status = null,
    IReadOnlyList<CompanyLinkTarget>? Links = null,
    string? Rationale = null,
    IReadOnlyList<string>? Evidence = null,
    string? IdempotencyKey = null);

/// <summary>Partial update. <see cref="Data"/> is a merge patch: a JSON null removes a field.</summary>
public sealed record CompanyUpdateRequest(
    string Id,
    string? Title = null,
    JsonObject? Data = null,
    string? Status = null,
    string? Rationale = null,
    IReadOnlyList<string>? Evidence = null,
    string? IdempotencyKey = null,
    bool Archive = false,
    IReadOnlyList<CompanyLinkTarget>? AddLinks = null,
    bool Restore = false);

public sealed record CompanyWriteResult(CompanyObject Value, long Seq, bool Replayed);

public sealed record CompanyEvidence(string Hash, string Kind, string StoredPath, long Size, DateTimeOffset At, string? Source);

public sealed record CompanyTraceStep(CompanyObject Value, string Relation, int Depth);

public sealed record CompanyChainStatus(bool Intact, long Entries, string Head, long? FirstBrokenSeq, string? Problem);

/// <summary>Validation errors are precise and in German, because the model reads them and must repair its call.</summary>
public sealed class CompanyValidationException(string message) : ArgumentException(message);
