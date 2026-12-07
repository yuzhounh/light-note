using System.Security.Cryptography;
using LightNote.Core.Models;

namespace LightNote.Infrastructure.Storage;

public sealed partial class AttachmentService
{
    public string ResolveFilePath(string relativePath) => ResolveAttachmentPath(relativePath);

    public async Task<StoredFile> StoreFileAsync(string noteId, string fileName, string mimeType, Stream content,
        bool isImage = false, bool retainOriginal = false, CancellationToken cancellationToken = default,
        DateTimeOffset? originalCreatedAt = null, DateTimeOffset? originalModifiedAt = null)
    {
        await EnsureNoteExistsAsync(noteId, cancellationToken);
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("附件名称不能为空。", nameof(fileName));
        mimeType = System.Text.RegularExpressions.Regex.IsMatch(mimeType ?? "", @"^[a-zA-Z0-9.+-]+/[a-zA-Z0-9.+-]+$") ? mimeType! : "application/octet-stream";
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension.Length is < 2 or > 16 || !extension.Skip(1).All(char.IsAsciiLetterOrDigit)) extension = ".bin";
        Directory.CreateDirectory(paths.AttachmentsDirectory);
        var temporary = Path.Combine(paths.AttachmentsDirectory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                int count;
                while ((count = await content.ReadAsync(buffer, cancellationToken)) != 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    hash.AppendData(buffer, 0, count);
                    size += count;
                }
            }
            var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            var relative = $"{digest[..2]}/{digest}{extension}";
            var fullPath = ResolveAttachmentPath(relative);
            await _fileGate.WaitAsync(cancellationToken);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                if (!File.Exists(fullPath)) File.Move(temporary, fullPath);
            }
            finally { _fileGate.Release(); }
            int width = 0, height = 0;
            if (isImage)
            {
                using var codec = SkiaSharp.SKCodec.Create(fullPath);
                if (codec is not null) { width = codec.Info.Width; height = codec.Info.Height; }
            }
            await using var connection = await connectionFactory.OpenAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id, relative_path FROM attachments WHERE note_id=$note AND sha256=$hash AND file_name=$name LIMIT 1;
                """;
            command.Parameters.AddWithValue("$note", noteId);
            command.Parameters.AddWithValue("$hash", digest);
            command.Parameters.AddWithValue("$name", name);
            string id = Guid.NewGuid().ToString();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                if (await reader.ReadAsync(cancellationToken)) { id = reader.GetString(0); relative = reader.GetString(1); }
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$path", relative);
            command.Parameters.AddWithValue("$mime", string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
            command.Parameters.AddWithValue("$size", size);
            command.Parameters.AddWithValue("$width", width);
            command.Parameters.AddWithValue("$height", height);
            command.Parameters.AddWithValue("$retained", retainOriginal);
            command.Parameters.AddWithValue("$kind", isImage ? "image" : retainOriginal ? "original" : "file");
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$originalCreated", (object?)originalCreatedAt?.ToUniversalTime().ToString("O") ?? DBNull.Value);
            command.Parameters.AddWithValue("$originalModified", (object?)originalModifiedAt?.ToUniversalTime().ToString("O") ?? DBNull.Value);
            command.CommandText = """
                INSERT INTO attachments(id,note_id,relative_path,mime_type,size,width,height,sha256,created_at,updated_at,
                    sync_state,sync_revision,file_name,retained,kind,original_created_at,original_modified_at)
                VALUES($id,$note,$path,$mime,$size,$width,$height,$hash,$now,$now,'dirty',1,$name,$retained,$kind,$originalCreated,$originalModified)
                ON CONFLICT(id) DO UPDATE SET deleted_at=NULL,purged_at=NULL,
                    retained=MAX(attachments.retained,excluded.retained),file_name=COALESCE(attachments.file_name,excluded.file_name);
                INSERT OR IGNORE INTO local_note_features(note_id) VALUES($note);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (await GetFileAsync(noteId, id, cancellationToken))!;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<StoredFile?> GetFileAsync(string noteId, string fileId, CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,COALESCE(file_name,relative_path),mime_type,size,relative_path,COALESCE(width,0),COALESCE(height,0),original_created_at,original_modified_at
            FROM attachments WHERE note_id=$note AND purged_at IS NULL AND
                (id=$id OR EXISTS(SELECT 1 FROM attachments source WHERE source.id=$id
                    AND source.relative_path=attachments.relative_path AND COALESCE(source.file_name,'')=COALESCE(attachments.file_name,'')))
            ORDER BY id=$id DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", fileId);
        command.Parameters.AddWithValue("$note", noteId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredFile(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4), reader.GetInt32(5), reader.GetInt32(6),
                reader.IsDBNull(7) ? null : DateTimeOffset.Parse(reader.GetString(7)), reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8)))
            : null;
    }

    private static async Task CloneReferencesAsync(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, string noteId, IReadOnlyCollection<string> paths,
        string now, CancellationToken cancellationToken)
    {
        if (paths.Count == 0) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$note", noteId); command.Parameters.AddWithValue("$now", now);
        var parameters = paths.Select((path, index) =>
        {
            var name = "$ref" + index; command.Parameters.AddWithValue(name, path); return name;
        }).ToArray();
        var list = string.Join(',', parameters);
        command.CommandText = $$"""
            INSERT OR IGNORE INTO attachments(id,note_id,relative_path,mime_type,size,width,height,sha256,
                created_at,updated_at,sync_state,sync_revision,file_name,retained,kind,original_created_at,original_modified_at)
            SELECT lower(hex(randomblob(16))),$note,relative_path,mime_type,size,width,height,sha256,
                $now,$now,'dirty',1,file_name,0,kind,original_created_at,original_modified_at
            FROM (SELECT a.*,ROW_NUMBER() OVER(PARTITION BY sha256,COALESCE(file_name,'') ORDER BY id) AS ordinal
                FROM attachments a WHERE relative_path IN ({{list}}) AND purged_at IS NULL) source
            WHERE ordinal=1 AND NOT EXISTS(SELECT 1 FROM attachments own WHERE own.note_id=$note
                AND own.sha256=source.sha256 AND COALESCE(own.file_name,'')=COALESCE(source.file_name,''));
            INSERT OR IGNORE INTO local_note_features(note_id) SELECT $note WHERE EXISTS(
                SELECT 1 FROM attachments WHERE relative_path IN ({{list}}) AND
                    (kind <> 'image' OR note_id IN (SELECT note_id FROM local_note_features)));
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
