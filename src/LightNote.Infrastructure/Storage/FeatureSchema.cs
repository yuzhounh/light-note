using Microsoft.Data.Sqlite;

namespace LightNote.Infrastructure.Storage;

internal static class FeatureSchema
{
    internal static async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE saved_group_memberships AS SELECT * FROM notebook_group_memberships;
            DROP TABLE notebook_group_memberships;
            CREATE TABLE notebook_groups_new (
                id TEXT PRIMARY KEY, name TEXT NOT NULL, sort_order INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
                parent_id TEXT NULL REFERENCES notebook_groups_new(id), CHECK(parent_id IS NULL OR parent_id <> id));
            INSERT INTO notebook_groups_new(id,name,sort_order,created_at,updated_at)
                SELECT id,name,sort_order,created_at,updated_at FROM notebook_groups;
            DROP TABLE notebook_groups;
            ALTER TABLE notebook_groups_new RENAME TO notebook_groups;
            CREATE UNIQUE INDEX ux_groups_sibling_name ON notebook_groups(COALESCE(parent_id,''),name COLLATE NOCASE);
            CREATE TABLE notebook_group_memberships (
                notebook_id TEXT PRIMARY KEY REFERENCES notebooks(id) ON DELETE CASCADE,
                group_id TEXT NOT NULL REFERENCES notebook_groups(id) ON DELETE CASCADE, created_at TEXT NOT NULL);
            INSERT INTO notebook_group_memberships SELECT * FROM saved_group_memberships;
            DROP TABLE saved_group_memberships;
            CREATE INDEX ix_notebook_group_memberships_group ON notebook_group_memberships(group_id, notebook_id);
            CREATE TABLE notebook_parents (
                notebook_id TEXT PRIMARY KEY REFERENCES notebooks(id), parent_id TEXT NOT NULL REFERENCES notebooks(id),
                CHECK(notebook_id <> parent_id));
            CREATE INDEX ix_notebook_parents_parent ON notebook_parents(parent_id);
            ALTER TABLE attachments ADD COLUMN file_name TEXT NULL;
            ALTER TABLE attachments ADD COLUMN retained INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE attachments ADD COLUMN kind TEXT NOT NULL DEFAULT 'image';
            ALTER TABLE attachments ADD COLUMN original_created_at TEXT NULL;
            ALTER TABLE attachments ADD COLUMN original_modified_at TEXT NULL;
            DROP INDEX ux_attachments_note_sha256;
            CREATE UNIQUE INDEX ux_attachments_note_hash_name ON attachments(note_id,sha256,COALESCE(file_name,''));
            CREATE TABLE local_note_features(note_id TEXT PRIMARY KEY REFERENCES notes(id) ON DELETE CASCADE);
            CREATE TABLE preserved_documents (
                note_id TEXT PRIMARY KEY REFERENCES notes(id) ON DELETE CASCADE,
                original_file_id TEXT NOT NULL REFERENCES attachments(id), html TEXT NOT NULL,
                metadata_json TEXT NOT NULL, resources_json TEXT NOT NULL);
            CREATE VIEW windows_only_notebooks AS
                WITH RECURSIVE nested_groups(id) AS (
                    SELECT id FROM notebook_groups WHERE parent_id IS NOT NULL
                    UNION SELECT g.id FROM notebook_groups g JOIN nested_groups p ON g.parent_id=p.id),
                nested_books(id) AS (
                    SELECT notebook_id FROM notebook_parents
                    UNION SELECT notebook_id FROM notebook_group_memberships WHERE group_id IN (SELECT id FROM nested_groups)
                    UNION SELECT p.notebook_id FROM notebook_parents p JOIN nested_books b ON p.parent_id=b.id)
                SELECT id FROM nested_books;
            CREATE VIEW windows_only_notes AS
                SELECT note_id AS id FROM local_note_features
                UNION SELECT id FROM notes WHERE notebook_id IN (SELECT id FROM windows_only_notebooks);
            CREATE VIEW sync_eligible_outbox AS SELECT o.*,o.rowid AS queue_order FROM sync_outbox o
                WHERE NOT (o.entity_type='notebook' AND o.entity_id IN (SELECT id FROM windows_only_notebooks))
                  AND NOT (o.entity_type='note' AND o.entity_id IN (SELECT id FROM windows_only_notes))
                  AND NOT (o.entity_type='attachment' AND o.entity_id IN
                    (SELECT id FROM attachments WHERE note_id IN (SELECT id FROM windows_only_notes)));
            INSERT INTO schema_migrations(id,applied_at) VALUES ('0008_windows_content',strftime('%Y-%m-%dT%H:%M:%fZ','now'));
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
