using Missum.Core.Models;

namespace Missum.Infrastructure.Repositories;

public sealed partial class SqliteChatRepository
{
    public async Task<IReadOnlyList<RemovedModeCleanup>> ListRemovedModeCleanupAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, session_id, workspace_path FROM removed_mode_cleanup;";
        var result = new List<RemovedModeCleanup>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            result.Add(new(
                reader.GetString(0),
                reader.IsDBNull(1) || !Guid.TryParse(reader.GetString(1), out var id) ? null : id,
                reader.IsDBNull(2) ? null : reader.GetString(2)));
        return result;
    }

    public Task CompleteRemovedModeCleanupAsync(CancellationToken cancellationToken = default) =>
        database.WriteAsync(async (connection, transaction, token) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM removed_mode_cleanup;";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }, cancellationToken);
}
