using Microsoft.Data.Sqlite;

namespace LightNote.Infrastructure.Storage;

public sealed partial class SqliteNotebookRepository
{
    private static async Task ValidateParentAsync(SqliteConnection connection, SqliteTransaction transaction,
        string id, string? parentId, bool group, CancellationToken cancellationToken)
    {
        if (parentId is null) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$parent", parentId);
        command.CommandText = group ? """
            WITH RECURSIVE parents(id,parent_id) AS (
                SELECT id,parent_id FROM notebook_groups WHERE id=$parent
                UNION SELECT g.id,g.parent_id FROM notebook_groups g JOIN parents p ON g.id=p.parent_id)
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM notebook_groups WHERE id=$parent) THEN 1
                WHEN EXISTS(SELECT 1 FROM parents WHERE id=$id) THEN 1 ELSE 0 END;
            """ : """
            WITH RECURSIVE parents(id) AS (SELECT $parent UNION
                SELECT p.parent_id FROM notebook_parents p JOIN parents a ON a.id=p.notebook_id)
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM notebooks WHERE id=$parent AND deleted_at IS NULL) THEN 1
                WHEN EXISTS(SELECT 1 FROM parents WHERE id=$id) THEN 1 ELSE 0 END;
            """;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0)
            throw new InvalidOperationException("目标目录不存在，或移动会形成循环。");
    }

    private static async Task SaveParentAsync(SqliteConnection connection, SqliteTransaction transaction,
        string id, string? parentId, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
        command.CommandText = "DELETE FROM notebook_parents WHERE notebook_id=$id;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (parentId is null) return;
        command.CommandText = """
            INSERT INTO notebook_parents(notebook_id,parent_id) VALUES($id,$parent);
            DELETE FROM notebook_group_memberships WHERE notebook_id=$id;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetParentAsync(string notebookId, string? parentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await ValidateParentAsync(connection, transaction, notebookId, parentId, false, cancellationToken);
        await SaveParentAsync(connection, transaction, notebookId, parentId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
