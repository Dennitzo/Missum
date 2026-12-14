using System.Globalization;
using Missum.Core.Company;
using Missum.Core.Models;
using Missum.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace Missum.Infrastructure.Repositories;

public sealed class SqliteCompanyRepository(SqliteDatabase database) : ICompanyRepository
{
    private const string CompanySql =
        "SELECT id,workspace_path,name,goal,is_running,overview_json,goals_json,folder_snapshot,folder_checked_at,created_at,updated_at FROM companies";

    public async Task<CompanyProfile?> FindByWorkspaceAsync(string workspacePath, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = CompanySql + " WHERE workspace_path=$path;";
        command.Parameters.AddWithValue("$path", workspacePath);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            reader.GetInt64(4) != 0, reader.GetString(5), reader.GetString(6), reader.GetString(7),
            reader.IsDBNull(8) ? null : Parse(reader.GetString(8)), Parse(reader.GetString(9)), Parse(reader.GetString(10)));
    }

    public async Task<CompanyProfile?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var found = await QueryCompaniesAsync(" WHERE id=$id;", command => command.Parameters.AddWithValue("$id", id.ToString("D")), cancellationToken)
            .ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    public Task<IReadOnlyList<CompanyProfile>> ListAsync(CancellationToken cancellationToken = default) =>
        QueryCompaniesAsync(" ORDER BY updated_at DESC;", static _ => { }, cancellationToken);

    private async Task<IReadOnlyList<CompanyProfile>> QueryCompaniesAsync(string where, Action<SqliteCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = CompanySql + where;
        bind(command);
        var result = new List<CompanyProfile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4) != 0, reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : Parse(reader.GetString(8)), Parse(reader.GetString(9)), Parse(reader.GetString(10))));
        return result;
    }

    private const string ProjectSql =
        "SELECT id,company_id,chat_mode,workspace_path,name,is_approved,is_owned,session_id,goal,created_at,updated_at FROM company_projects";

    public async Task<IReadOnlyList<CompanyProject>> ListProjectsAsync(Guid? companyId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = ProjectSql + " WHERE ($company IS NULL OR company_id=$company) ORDER BY chat_mode, name COLLATE NOCASE;";
        command.Parameters.AddWithValue("$company", companyId is { } id ? id.ToString("D") : DBNull.Value);
        var result = new List<CompanyProject>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), Enum.Parse<ChatMode>(reader.GetString(2), ignoreCase: true),
                reader.GetString(3), reader.GetString(4), reader.GetInt64(5) != 0, reader.GetInt64(6) != 0,
                reader.IsDBNull(7) ? null : Guid.Parse(reader.GetString(7)), reader.GetString(8), Parse(reader.GetString(9)), Parse(reader.GetString(10))));
        return result;
    }

    public async Task<CompanyProject> SaveProjectAsync(CompanyProject project, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project.WorkspacePath);
        if (project.Mode is not (ChatMode.General or ChatMode.Coding or ChatMode.ClaudeScience))
            throw new ArgumentException("Unternehmensprojekte gibt es nur in ChatGPT, Codex und Claude Science.", nameof(project));
        var saved = project with { UpdatedAt = DateTimeOffset.UtcNow };
        await database.WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO company_projects(id,company_id,chat_mode,workspace_path,name,is_approved,is_owned,session_id,goal,created_at,updated_at)
                VALUES($id,$company,$mode,$path,$name,$approved,$owned,$session,$goal,$created,$updated)
                ON CONFLICT(id) DO UPDATE SET workspace_path=excluded.workspace_path,name=excluded.name,is_approved=excluded.is_approved,
                    is_owned=excluded.is_owned,session_id=excluded.session_id,goal=excluded.goal,updated_at=excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$id", saved.Id.ToString("D"));
            command.Parameters.AddWithValue("$company", saved.CompanyId.ToString("D"));
            command.Parameters.AddWithValue("$mode", saved.Mode.ToString().ToLowerInvariant());
            command.Parameters.AddWithValue("$path", saved.WorkspacePath);
            command.Parameters.AddWithValue("$name", saved.Name);
            command.Parameters.AddWithValue("$approved", saved.IsApproved ? 1 : 0);
            command.Parameters.AddWithValue("$owned", saved.IsOwned ? 1 : 0);
            command.Parameters.AddWithValue("$session", saved.SessionId is { } session ? session.ToString("D") : DBNull.Value);
            command.Parameters.AddWithValue("$goal", saved.Goal);
            command.Parameters.AddWithValue("$created", Format(saved.CreatedAt));
            command.Parameters.AddWithValue("$updated", Format(saved.UpdatedAt));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        database.WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // Spelled out, so nothing is left when foreign keys are not enforced on this connection.
            command.CommandText = "DELETE FROM company_tasks WHERE company_id=$id; DELETE FROM company_projects WHERE company_id=$id; "
                + "DELETE FROM company_process_entries WHERE company_id=$id; DELETE FROM companies WHERE id=$id;";
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken);

    public Task DeleteProjectAsync(Guid id, Guid keptId, CancellationToken cancellationToken = default) =>
        database.WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE company_tasks SET project_id=$kept WHERE project_id=$id; DELETE FROM company_projects WHERE id=$id;";
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.Parameters.AddWithValue("$kept", keptId.ToString("D"));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken);

    private const string TaskSql =
        "SELECT id,company_id,project_id,session_id,prompt,status,final_answer,request_id,created_at,updated_at,finished_at FROM company_tasks";

    public async Task<CompanyTask> SaveTaskAsync(CompanyTask task, CancellationToken cancellationToken = default)
    {
        var saved = task with { UpdatedAt = DateTimeOffset.UtcNow };
        await database.WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO company_tasks(id,company_id,project_id,session_id,prompt,status,final_answer,request_id,created_at,updated_at,finished_at)
                VALUES($id,$company,$project,$session,$prompt,$status,$answer,$request,$created,$updated,$finished)
                ON CONFLICT(id) DO UPDATE SET status=excluded.status,final_answer=excluded.final_answer,request_id=excluded.request_id,
                    session_id=excluded.session_id,updated_at=excluded.updated_at,finished_at=excluded.finished_at;
                """;
            command.Parameters.AddWithValue("$id", saved.Id.ToString("D"));
            command.Parameters.AddWithValue("$company", saved.CompanyId.ToString("D"));
            command.Parameters.AddWithValue("$project", saved.ProjectId is { } project ? project.ToString("D") : DBNull.Value);
            command.Parameters.AddWithValue("$session", saved.SessionId.ToString("D"));
            command.Parameters.AddWithValue("$prompt", saved.Prompt);
            command.Parameters.AddWithValue("$status", saved.Status.ToString().ToLowerInvariant());
            command.Parameters.AddWithValue("$answer", saved.FinalAnswer);
            command.Parameters.AddWithValue("$request", (object?)saved.RequestId ?? DBNull.Value);
            command.Parameters.AddWithValue("$created", Format(saved.CreatedAt));
            command.Parameters.AddWithValue("$updated", Format(saved.UpdatedAt));
            command.Parameters.AddWithValue("$finished", saved.FinishedAt is { } at ? Format(at) : DBNull.Value);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    public async Task<CompanyTask?> GetTaskAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var found = await QueryTasksAsync(" WHERE id=$id;", command => command.Parameters.AddWithValue("$id", id.ToString("D")), cancellationToken)
            .ConfigureAwait(false);
        return found.Count == 0 ? null : found[0];
    }

    public Task<IReadOnlyList<CompanyTask>> ListTasksAsync(Guid companyId, int limit = 50, CancellationToken cancellationToken = default) =>
        QueryTasksAsync(" WHERE company_id=$company ORDER BY created_at DESC LIMIT $limit;", command =>
        {
            command.Parameters.AddWithValue("$company", companyId.ToString("D"));
            command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        }, cancellationToken);

    private async Task<IReadOnlyList<CompanyTask>> QueryTasksAsync(string where, Action<SqliteCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = TaskSql + where;
        bind(command);
        var result = new List<CompanyTask>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)),
                Guid.Parse(reader.GetString(3)), reader.GetString(4), Enum.Parse<CompanyTaskStatus>(reader.GetString(5), ignoreCase: true),
                reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), Parse(reader.GetString(8)), Parse(reader.GetString(9)),
                reader.IsDBNull(10) ? null : Parse(reader.GetString(10))));
        return result;
    }

    public async Task<CompanyProfile> SaveAsync(CompanyProfile company, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(company.WorkspacePath);
        var saved = company with { UpdatedAt = DateTimeOffset.UtcNow };
        await database.WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO companies(id,workspace_path,name,goal,is_running,overview_json,goals_json,folder_snapshot,folder_checked_at,created_at,updated_at)
                VALUES($id,$path,$name,$goal,$running,$overview,$goals,$snapshot,$checked,$created,$updated)
                ON CONFLICT(id) DO UPDATE SET name=excluded.name,goal=excluded.goal,is_running=excluded.is_running,
                    overview_json=excluded.overview_json,goals_json=excluded.goals_json,folder_snapshot=excluded.folder_snapshot,
                    folder_checked_at=excluded.folder_checked_at,updated_at=excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$id", saved.Id.ToString("D"));
            command.Parameters.AddWithValue("$path", saved.WorkspacePath);
            command.Parameters.AddWithValue("$name", saved.Name);
            command.Parameters.AddWithValue("$goal", saved.Goal);
            command.Parameters.AddWithValue("$running", saved.IsRunning ? 1 : 0);
            command.Parameters.AddWithValue("$overview", saved.OverviewJson);
            command.Parameters.AddWithValue("$goals", saved.GoalsJson);
            command.Parameters.AddWithValue("$snapshot", saved.FolderSnapshot);
            command.Parameters.AddWithValue("$checked", saved.FolderCheckedAt is { } at ? Format(at) : DBNull.Value);
            command.Parameters.AddWithValue("$created", Format(saved.CreatedAt));
            command.Parameters.AddWithValue("$updated", Format(saved.UpdatedAt));
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    public async Task<CompanyProcessEntry> AppendProcessAsync(Guid companyId, string title, string reason, string summary,
        string changedFiles, string diff, string? commitId, CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var sequence = await database.WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO company_process_entries(id,company_id,sequence,created_at,title,reason,summary,changed_files,diff,commit_id)
                VALUES($id,$company,(SELECT COALESCE(MAX(sequence),0)+1 FROM company_process_entries WHERE company_id=$company),
                    $created,$title,$reason,$summary,$files,$diff,$commit)
                RETURNING sequence;
                """;
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.Parameters.AddWithValue("$company", companyId.ToString("D"));
            command.Parameters.AddWithValue("$created", Format(now));
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$reason", reason);
            command.Parameters.AddWithValue("$summary", summary);
            command.Parameters.AddWithValue("$files", changedFiles);
            command.Parameters.AddWithValue("$diff", diff);
            command.Parameters.AddWithValue("$commit", (object?)commitId ?? DBNull.Value);
            return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }, cancellationToken).ConfigureAwait(false);
        return new(id, companyId, sequence, now, title, reason, summary, changedFiles, diff, commitId);
    }

    public async Task<IReadOnlyList<CompanyProcessEntry>> ListProcessAsync(Guid companyId, int limit = 200, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,company_id,sequence,created_at,title,reason,summary,changed_files,'',commit_id
            FROM company_process_entries WHERE company_id=$company ORDER BY sequence DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$company", companyId.ToString("D"));
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
        var result = new List<CompanyProcessEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result.Add(Read(reader));
        return result;
    }

    public async Task<CompanyProcessEntry?> GetProcessAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,company_id,sequence,created_at,title,reason,summary,changed_files,diff,commit_id
            FROM company_process_entries WHERE id=$id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    private static CompanyProcessEntry Read(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetInt64(2), Parse(reader.GetString(3)),
        reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9));

    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
