using System.Globalization;
using LightNote.Core.Abstractions;
using LightNote.Core.Models;
using Microsoft.Data.Sqlite;

namespace LightNote.Infrastructure.Storage;

public sealed partial class SqliteNotebookRepository(SqliteConnectionFactory connectionFactory) : INotebookRepository
{
    internal const string SyncBasePrefix = "notebook_sync_base:";

    public async Task<IReadOnlyList<Notebook>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT b.id, b.name, b.sort_order, b.created_at, b.updated_at, b.deleted_at,
                   COALESCE(c.note_count, 0), p.parent_id
            FROM notebooks b
            LEFT JOIN notebook_parents p ON p.notebook_id=b.id
            LEFT JOIN (
                SELECT notebook_id, COUNT(*) AS note_count
                FROM notes
                WHERE deleted_at IS NULL AND purged_at IS NULL
                GROUP BY notebook_id
            ) c ON c.notebook_id = b.id
            WHERE b.deleted_at IS NULL
            ORDER BY b.sort_order, b.name COLLATE NOCASE;
            """;

        var notebooks = new List<Notebook>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notebooks.Add(new Notebook
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                SortOrder = reader.GetInt32(2),
                CreatedAt = ParseUtc(reader.GetString(3)),
                UpdatedAt = ParseUtc(reader.GetString(4)),
                DeletedAt = reader.IsDBNull(5) ? null : ParseUtc(reader.GetString(5)),
                NoteCount = reader.GetInt32(6),
                ParentId = reader.IsDBNull(7) ? null : reader.GetString(7),
            });
        }

        return notebooks;
    }

    private static async Task CaptureSyncBaseAsync(SqliteConnection connection, SqliteTransaction transaction,
        string id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO sync_metadata (key,value)
            SELECT $key, json_object('Name', name, 'SortOrder', sort_order, 'DeletedAt', deleted_at)
            FROM notebooks
            WHERE id = $id AND NOT EXISTS (
                SELECT 1 FROM sync_outbox WHERE entity_type = 'notebook' AND entity_id = $id
            );
            """;
        command.Parameters.AddWithValue("$key", SyncBasePrefix + id);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertAsync(Notebook notebook, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await ValidateParentAsync(connection, transaction, notebook.Id, notebook.ParentId, false, cancellationToken);
        await CaptureSyncBaseAsync(connection, transaction, notebook.Id, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO notebooks (
                id, name, sort_order, created_at, updated_at, deleted_at, sync_revision)
            VALUES ($id, $name, $sortOrder, $createdAt, $updatedAt, $deletedAt, 1)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                sort_order = excluded.sort_order,
                updated_at = excluded.updated_at,
                deleted_at = excluded.deleted_at,
                sync_revision = notebooks.sync_revision + 1;
            """;
        command.Parameters.AddWithValue("$id", notebook.Id);
        command.Parameters.AddWithValue("$name", notebook.Name);
        command.Parameters.AddWithValue("$sortOrder", notebook.SortOrder);
        command.Parameters.AddWithValue("$createdAt", notebook.CreatedAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", notebook.UpdatedAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue(
            "$deletedAt",
            notebook.DeletedAt is null
                ? DBNull.Value
                : notebook.DeletedAt.Value.ToUniversalTime().ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using var outboxCommand = connection.CreateCommand();
        outboxCommand.Transaction = transaction;
        outboxCommand.CommandText = """
            INSERT INTO sync_outbox (
                id, entity_type, entity_id, operation, local_version,
                attempt_count, next_attempt_at, last_error)
            SELECT $id, 'notebook', id, 'upsert', sync_revision, 0, NULL, NULL
            FROM notebooks WHERE id = $entityId
            ON CONFLICT(entity_type, entity_id) DO UPDATE SET
                operation = 'upsert', local_version = excluded.local_version, attempt_count = 0,
                next_attempt_at = NULL, last_error = NULL;
            """;
        outboxCommand.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        outboxCommand.Parameters.AddWithValue("$entityId", notebook.Id);
        await outboxCommand.ExecuteNonQueryAsync(cancellationToken);
        await SaveParentAsync(connection, transaction, notebook.Id, notebook.ParentId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteKeepingNotesAsync(
        string notebookId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM notebooks WHERE id = $id AND deleted_at IS NULL;";
        command.Parameters.AddWithValue("$id", notebookId);
        if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 0)
        {
            return;
        }

        await CaptureSyncBaseAsync(connection, transaction, notebookId, cancellationToken);
        // Queue every affected note before removing the relation, including unloaded pages and trash.
        command.CommandText = """
            INSERT INTO sync_outbox (
                id, entity_type, entity_id, operation, local_version,
                attempt_count, next_attempt_at, last_error)
            SELECT lower(hex(randomblob(16))), 'note', id, 'upsert', sync_revision + 1, 0, NULL, NULL
            FROM notes WHERE notebook_id = $id
            ON CONFLICT(entity_type, entity_id) DO UPDATE SET
                operation = 'upsert', local_version = excluded.local_version,
                attempt_count = 0, next_attempt_at = NULL, last_error = NULL;

            UPDATE notes
            SET notebook_id = NULL, updated_at = $now,
                version = version + 1, sync_state = 'dirty', sync_revision = sync_revision + 1
            WHERE notebook_id = $id;

            INSERT OR IGNORE INTO notebook_group_memberships(notebook_id,group_id,created_at)
                SELECT p.notebook_id,m.group_id,m.created_at FROM notebook_parents p
                JOIN notebook_group_memberships m ON m.notebook_id=$id WHERE p.parent_id=$id;
            UPDATE notebook_parents SET parent_id=(SELECT parent_id FROM notebook_parents WHERE notebook_id=$id)
                WHERE parent_id=$id AND EXISTS(SELECT 1 FROM notebook_parents WHERE notebook_id=$id);
            DELETE FROM notebook_parents WHERE parent_id=$id OR notebook_id=$id;
            DELETE FROM notebook_group_memberships WHERE notebook_id = $id;
            UPDATE notebooks
            SET deleted_at = $now, updated_at = $now, sync_revision = sync_revision + 1
            WHERE id = $id;

            INSERT INTO sync_outbox (
                id, entity_type, entity_id, operation, local_version,
                attempt_count, next_attempt_at, last_error)
            SELECT lower(hex(randomblob(16))), 'notebook', id, 'upsert', sync_revision, 0, NULL, NULL
            FROM notebooks WHERE id = $id
            ON CONFLICT(entity_type, entity_id) DO UPDATE SET
                operation = 'upsert', local_version = excluded.local_version,
                attempt_count = 0, next_attempt_at = NULL, last_error = NULL;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<NotebookGroup>> ListGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, sort_order, created_at, updated_at, parent_id
            FROM notebook_groups
            ORDER BY sort_order, name COLLATE NOCASE;
            """;

        var groups = new List<NotebookGroup>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            groups.Add(new NotebookGroup
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                SortOrder = reader.GetInt32(2),
                CreatedAt = ParseUtc(reader.GetString(3)),
                UpdatedAt = ParseUtc(reader.GetString(4)),
                ParentId = reader.IsDBNull(5) ? null : reader.GetString(5),
            });
        }

        return groups;
    }

    public async Task<IReadOnlyDictionary<string, string>> ListGroupAssignmentsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT notebook_id, group_id FROM notebook_group_memberships;";

        var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            assignments[reader.GetString(0)] = reader.GetString(1);
        }

        return assignments;
    }

    public async Task UpsertGroupAsync(
        NotebookGroup group,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await ValidateParentAsync(connection, transaction, group.Id, group.ParentId, true, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO notebook_groups (id, name, sort_order, created_at, updated_at, parent_id)
            VALUES ($id, $name, $sortOrder, $createdAt, $updatedAt, $parent)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                sort_order = excluded.sort_order,
                updated_at = excluded.updated_at, parent_id = excluded.parent_id;
            """;
        command.Parameters.AddWithValue("$id", group.Id);
        command.Parameters.AddWithValue("$name", group.Name);
        command.Parameters.AddWithValue("$sortOrder", group.SortOrder);
        command.Parameters.AddWithValue("$createdAt", group.CreatedAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", group.UpdatedAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$parent", (object?)group.ParentId ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE notebook_groups SET parent_id=(SELECT parent_id FROM notebook_groups WHERE id=$groupId)
                WHERE parent_id=$groupId;
            UPDATE notebook_group_memberships SET group_id=(SELECT parent_id FROM notebook_groups WHERE id=$groupId)
                WHERE group_id=$groupId AND (SELECT parent_id FROM notebook_groups WHERE id=$groupId) IS NOT NULL;
            DELETE FROM notebook_group_memberships WHERE group_id = $groupId;
            DELETE FROM notebook_groups WHERE id = $groupId;
            """;
        command.Parameters.AddWithValue("$groupId", groupId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task AssignToGroupAsync(
        string notebookId,
        string? groupId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        if (groupId is null)
        {
            command.CommandText = "DELETE FROM notebook_group_memberships WHERE notebook_id = $notebookId;";
        }
        else
        {
            command.CommandText = """
                INSERT INTO notebook_group_memberships (notebook_id, group_id, created_at)
                VALUES ($notebookId, $groupId, $createdAt)
                ON CONFLICT(notebook_id) DO UPDATE SET
                    group_id = excluded.group_id,
                    created_at = excluded.created_at;
                """;
            command.Parameters.AddWithValue("$groupId", groupId);
            command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        }
        command.Parameters.AddWithValue("$notebookId", notebookId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "DELETE FROM notebook_parents WHERE notebook_id=$notebookId;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
