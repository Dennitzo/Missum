using Microsoft.Data.Sqlite;
using Missum.Core.Coding;
using Missum.Infrastructure.Storage;

namespace Missum.Infrastructure.Repositories;

public sealed partial class SqliteChatRepository
{
    // Every place the application database names a project folder. Paths are rewritten in code: SQLite compares
    // text by ASCII only, Windows compares folder names by more than that.
    private static readonly (string Table, string Column)[] WorkspaceColumns =
    [
        ("chat_sessions", "coding_workspace_path"), ("chat_session_groups", "workspace_path"), ("missum_ai_runs", "workspace_path"),
        ("research_projects", "workspace_path"), ("companies", "workspace_path"), ("company_projects", "workspace_path"),
    ];

    public Task<int> MoveWorkspaceAsync(string oldFolder, string newFolder, CancellationToken cancellationToken = default)
    {
        var oldRoot = SqliteDatabase.NormalizeWorkspaceProjectPath(oldFolder) ?? throw new ArgumentException("Der bisherige Projektordner ist kein vollständiger Pfad.", nameof(oldFolder));
        var newRoot = SqliteDatabase.NormalizeWorkspaceProjectPath(newFolder) ?? throw new ArgumentException("Der neue Projektordner ist kein vollständiger Pfad.", nameof(newFolder));
        var sessions = 0;
        return Run();

        async Task<int> Run()
        {
            await database.WriteAsync(async (connection, transaction, token) =>
            {
                sessions = 0;
                foreach (var (table, column) in WorkspaceColumns)
                {
                    var rows = new List<(long Row, string Path)>();
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = $"SELECT rowid,{column} FROM {table} WHERE {column} IS NOT NULL;";
                    await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                            if (ProjectFolderMove.Rebase(reader.GetString(1), oldRoot, newRoot) is { } moved) rows.Add((reader.GetInt64(0), moved));
                    // A company that already stands at the new place keeps it; the moved one then stays where it was.
                    command.CommandText = $"UPDATE OR IGNORE {table} SET {column}=$path WHERE rowid=$row;";
                    foreach (var (row, path) in rows)
                    {
                        command.Parameters.Clear();
                        command.Parameters.AddWithValue("$path", path);
                        command.Parameters.AddWithValue("$row", row);
                        var changed = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                        if (table == "chat_sessions") sessions += changed;
                    }
                }
                await RenameMovedGroupsAsync(connection, transaction, oldRoot, newRoot, token).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            return sessions;
        }
    }

    /// <summary>
    /// A project in the sidebar is named after its folder and exists once per mode and folder: the moved ones take
    /// the new folder's name unless the user's sessions were regrouped under another, and two that now name the same
    /// folder become one.
    /// </summary>
    private static async Task RenameMovedGroupsAsync(SqliteConnection connection, SqliteTransaction transaction, string oldRoot, string newRoot, CancellationToken token)
    {
        var groups = new List<(string Id, string Name, string Path, string Mode)>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id,name,workspace_path,chat_mode FROM chat_session_groups WHERE workspace_path IS NOT NULL ORDER BY created_at,id;";
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                groups.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            if (ProjectFolderMove.Rebase(group.Path, newRoot, newRoot) is null) continue;
            command.Parameters.Clear();
            if (kept.TryGetValue(group.Mode + "|" + group.Path, out var first))
            {
                command.CommandText = "UPDATE chat_sessions SET session_group_id=$kept WHERE session_group_id=$id; DELETE FROM chat_session_groups WHERE id=$id;";
                command.Parameters.AddWithValue("$kept", first);
                command.Parameters.AddWithValue("$id", group.Id);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                continue;
            }
            kept[group.Mode + "|" + group.Path] = group.Id;
            var before = oldRoot + group.Path[newRoot.Length..];
            if (!string.Equals(group.Name, SqliteDatabase.WorkspaceProjectName(before), StringComparison.Ordinal)) continue;
            command.CommandText = "UPDATE chat_session_groups SET name=$name WHERE id=$id;";
            command.Parameters.AddWithValue("$name", SqliteDatabase.WorkspaceProjectName(group.Path));
            command.Parameters.AddWithValue("$id", group.Id);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }
}
