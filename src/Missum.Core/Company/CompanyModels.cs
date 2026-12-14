using Missum.Core.Models;

namespace Missum.Core.Company;

/// <summary>A company of the mode „Unternehmen“. It belongs to exactly one project folder.</summary>
public sealed record CompanyProfile(
    Guid Id,
    string WorkspacePath,
    string Name,
    string Goal,
    bool IsRunning,
    string OverviewJson,
    string GoalsJson,
    string FolderSnapshot,
    DateTimeOffset? FolderCheckedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>One documented process step: when, why, what changed (git diff).</summary>
public sealed record CompanyProcessEntry(
    Guid Id,
    Guid CompanyId,
    long Sequence,
    DateTimeOffset CreatedAt,
    string Title,
    string Reason,
    string Summary,
    string ChangedFiles,
    string Diff,
    string? CommitId);

/// <summary>
/// A project the company works in through one of the other modes (ChatGPT, Codex, Claude Science): one of the user's
/// projects the user released to it, or one the company created in its own folder („eigen“, always released). Each
/// released project has exactly one fixed session „Unternehmensname - Projektname“ in its project group.
/// </summary>
public sealed record CompanyProject(
    Guid Id,
    Guid CompanyId,
    ChatMode Mode,
    string WorkspacePath,
    string Name,
    bool IsApproved,
    bool IsOwned,
    Guid? SessionId,
    string Goal,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public enum CompanyTaskStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    /// <summary>Stopped by a prompt in the chat tab, by „Unternehmen anhalten“ or by the end of the app; can be continued.</summary>
    Interrupted,
    Cancelled,
    /// <summary>Waiting when a prompt of the user took precedence; never ran.</summary>
    Discarded,
}

/// <summary>An order of the company to the fixed session of one of its projects, carried out like a prompt of the user.</summary>
public sealed record CompanyTask(
    Guid Id,
    Guid CompanyId,
    Guid? ProjectId,
    Guid SessionId,
    string Prompt,
    CompanyTaskStatus Status,
    string FinalAnswer,
    string? RequestId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt);

public interface ICompanyRepository
{
    Task<CompanyProfile?> FindByWorkspaceAsync(string workspacePath, CancellationToken cancellationToken = default);
    Task<CompanyProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CompanyProfile>> ListAsync(CancellationToken cancellationToken = default);
    /// <summary>Removes a company with its projects, orders and process entries. Files and chat sessions are not touched.</summary>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
    /// <summary>Projects of one company, or of all companies when <paramref name="companyId"/> is null.</summary>
    Task<IReadOnlyList<CompanyProject>> ListProjectsAsync(Guid? companyId, CancellationToken cancellationToken = default);
    Task<CompanyProject> SaveProjectAsync(CompanyProject project, CancellationToken cancellationToken = default);
    /// <summary>Removes a duplicate project record; its orders move to <paramref name="keptId"/>.</summary>
    Task DeleteProjectAsync(Guid id, Guid keptId, CancellationToken cancellationToken = default);
    Task<CompanyTask> SaveTaskAsync(CompanyTask task, CancellationToken cancellationToken = default);
    Task<CompanyTask?> GetTaskAsync(Guid id, CancellationToken cancellationToken = default);
    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<CompanyTask>> ListTasksAsync(Guid companyId, int limit = 50, CancellationToken cancellationToken = default);
    Task<CompanyProfile> SaveAsync(CompanyProfile company, CancellationToken cancellationToken = default);
    Task<CompanyProcessEntry> AppendProcessAsync(Guid companyId, string title, string reason, string summary,
        string changedFiles, string diff, string? commitId, CancellationToken cancellationToken = default);
    /// <summary>Newest first, without the diff text (see <see cref="GetProcessAsync"/>).</summary>
    Task<IReadOnlyList<CompanyProcessEntry>> ListProcessAsync(Guid companyId, int limit = 200, CancellationToken cancellationToken = default);
    Task<CompanyProcessEntry?> GetProcessAsync(Guid id, CancellationToken cancellationToken = default);
}
