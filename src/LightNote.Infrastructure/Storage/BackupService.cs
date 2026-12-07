using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LightNote.Core.Abstractions;
using LightNote.Infrastructure.Sync;
using Microsoft.Data.Sqlite;

namespace LightNote.Infrastructure.Storage;

public sealed class BackupService(
    AppDataPaths paths,
    SqliteConnectionFactory connectionFactory) : IBackupService
{
    private const int MaximumArchiveEntries = 100000;
    private const long MaximumExpandedBytes = 20L * 1024 * 1024 * 1024;

    public async Task<string> CreateAsync(CancellationToken cancellationToken = default)
        => await CreateArchiveAsync("LightNote-backup", cancellationToken);

    public async Task<string> CreateAutomaticAsync(CancellationToken cancellationToken = default)
        => await CreateArchiveAsync("LightNote-auto", cancellationToken);

    private async Task<string> CreateArchiveAsync(
        string fileNamePrefix,
        CancellationToken cancellationToken)
    {
        paths.EnsureCreated();
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(),
            "LightNote.Backup",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var databaseCopy = Path.Combine(temporaryDirectory, "lightnote.db");
            await using (var source = await connectionFactory.OpenAsync(cancellationToken))
            await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databaseCopy,
                Pooling = false,
            }.ToString()))
            {
                await destination.OpenAsync(cancellationToken);
                source.BackupDatabase(destination);
            }

            var archivePath = Path.Combine(
                paths.BackupsDirectory,
                $"{fileNamePrefix}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip");
            var temporaryArchivePath = $"{archivePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                var files = new List<BackupManifestEntry>();
                await using (var archiveStream = new FileStream(
                                 temporaryArchivePath,
                                 FileMode.CreateNew,
                                 FileAccess.ReadWrite,
                                 FileShare.None,
                                 81920,
                                 useAsync: true))
                using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    files.Add(await AddFileAsync(archive, databaseCopy, "lightnote.db", cancellationToken));

                    if (Directory.Exists(paths.AttachmentsDirectory))
                    {
                        foreach (var attachmentPath in Directory.EnumerateFiles(
                                     paths.AttachmentsDirectory,
                                     "*",
                                     SearchOption.AllDirectories))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var relativePath = Path.GetRelativePath(paths.AttachmentsDirectory, attachmentPath)
                                .Replace(Path.DirectorySeparatorChar, '/');
                            var entryName = $"attachments/{relativePath}";
                            files.Add(await AddFileAsync(archive, attachmentPath, entryName, cancellationToken));
                        }
                    }

                    await using var snapshot = await OpenSnapshotAsync(databaseCopy, cancellationToken);
                    var packaged = files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    await ValidateAttachmentCoverageAsync(snapshot, packaged.Contains, cancellationToken);

                    var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                    await using var manifestStream = manifestEntry.Open();
                    await JsonSerializer.SerializeAsync(
                        manifestStream,
                        new BackupManifest(
                            "LightNote Backup",
                            2,
                            typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "unknown",
                            DateTimeOffset.UtcNow,
                            files),
                        cancellationToken: cancellationToken);
                }

                await ValidateArchiveStructureAsync(temporaryArchivePath, cancellationToken);
                File.Move(temporaryArchivePath, archivePath, overwrite: false);
                return archivePath;
            }
            finally
            {
                if (File.Exists(temporaryArchivePath))
                {
                    File.Delete(temporaryArchivePath);
                }
            }
        }
        finally
        {
            if (Directory.Exists(temporaryDirectory))
            {
                Directory.Delete(temporaryDirectory, recursive: true);
            }
        }
    }

    public async Task RestoreAsync(
        string archivePath,
        string emptyTargetDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("找不到备份文件。", archivePath);
        }

        var targetRoot = Path.GetFullPath(emptyTargetDirectory);
        if (Directory.Exists(targetRoot) && Directory.EnumerateFileSystemEntries(targetRoot).Any())
        {
            throw new InvalidOperationException("恢复目标目录必须为空。");
        }

        var parentDirectory = Directory.GetParent(targetRoot)?.FullName
            ?? throw new InvalidOperationException("恢复目标目录不能是磁盘根目录。");
        var stagingDirectory = Path.Combine(
            parentDirectory,
            $".lightnote-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        try
        {
            BackupManifest manifest;
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                manifest = await ReadManifestAsync(archive, cancellationToken);
                ValidateArchiveLimits(archive);
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.Equals(entry.FullName, "manifest.json", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var destinationPath = ResolveArchiveDestination(stagingDirectory, entry.FullName);
                    if (entry.FullName.EndsWith('/'))
                    {
                        Directory.CreateDirectory(destinationPath);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                    await using var source = entry.Open();
                    await using var destination = new FileStream(
                        destinationPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        81920,
                        useAsync: true);
                    await source.CopyToAsync(destination, cancellationToken);
                }
            }

            await ValidateRestoredContentAsync(stagingDirectory, manifest, cancellationToken);
            if (Directory.Exists(targetRoot))
            {
                Directory.Delete(targetRoot, recursive: false);
            }

            Directory.Move(stagingDirectory, targetRoot);
        }
        finally
        {
            if (Directory.Exists(stagingDirectory))
            {
                Directory.Delete(stagingDirectory, recursive: true);
            }
        }
    }

    private static async Task<BackupManifestEntry> AddFileAsync(
        ZipArchive archive,
        string sourcePath,
        string entryName,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            useAsync: true);
        await using var destination = entry.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long length = 0;
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            hash.AppendData(buffer, 0, count);
            length += count;
        }
        return new BackupManifestEntry(entryName, length, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    private static async Task ValidateArchiveStructureAsync(
        string archivePath,
        CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        ValidateArchiveLimits(archive);
        _ = await ReadManifestAsync(archive, cancellationToken);
        if (archive.GetEntry("lightnote.db") is null)
        {
            throw new InvalidDataException("备份中缺少数据库文件。");
        }
    }

    private static void ValidateArchiveLimits(ZipArchive archive)
    {
        if (archive.Entries.Count > MaximumArchiveEntries ||
            archive.Entries.Sum(entry => entry.Length) > MaximumExpandedBytes)
        {
            throw new InvalidDataException("备份条目数或解压后大小超过安全限制。");
        }
    }

    private static async Task<BackupManifest> ReadManifestAsync(
        ZipArchive archive,
        CancellationToken cancellationToken)
    {
        var entry = archive.GetEntry("manifest.json")
            ?? throw new InvalidDataException("备份中缺少 manifest.json。");
        await using var stream = entry.Open();
        var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(
            stream,
            cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("备份 manifest 无效。");
        if (string.Equals(manifest.Format, "lightnote-backup", StringComparison.Ordinal))
            throw new InvalidDataException("这是网页或 Android 完整备份，请在对应版本恢复。");
        if (!string.Equals(manifest.Format, "LightNote Backup", StringComparison.Ordinal) ||
            manifest.Version is < 1 or > 2)
        {
            throw new InvalidDataException("备份格式或版本不受支持。");
        }

        return manifest;
    }

    private static string ResolveArchiveDestination(string rootDirectory, string entryName)
    {
        var root = Path.GetFullPath(rootDirectory) + Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(
            rootDirectory,
            entryName.Replace('/', Path.DirectorySeparatorChar)));
        if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("备份中包含不安全的路径。");
        }

        return destination;
    }

    private static async Task ValidateRestoredContentAsync(
        string stagingDirectory,
        BackupManifest manifest,
        CancellationToken cancellationToken)
    {
        var databasePath = Path.Combine(stagingDirectory, "lightnote.db");
        if (!File.Exists(databasePath))
        {
            throw new InvalidDataException("备份中缺少数据库文件。");
        }

        if (manifest.Version >= 2)
        {
            foreach (var file in manifest.Files ?? [])
            {
                var path = ResolveArchiveDestination(stagingDirectory, file.Path);
                if (!File.Exists(path) ||
                    new FileInfo(path).Length != file.Size ||
                    !string.Equals(
                        await ComputeSha256Async(path, cancellationToken),
                        file.Sha256,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"备份文件校验失败：{file.Path}");
                }
            }
        }

        await using var connection = await OpenSnapshotAsync(databasePath, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        var result = (string?)await command.ExecuteScalarAsync(cancellationToken);
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"备份数据库完整性检查失败：{result ?? "无结果"}");
        }
        await ValidateAttachmentCoverageAsync(connection,
            entry => File.Exists(ResolveArchiveDestination(stagingDirectory, entry)), cancellationToken);
    }

    private static async Task<SqliteConnection> OpenSnapshotAsync(string databasePath, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ValidateAttachmentCoverageAsync(SqliteConnection connection,
        Func<string, bool> contains, CancellationToken cancellationToken)
    {
        await using var query = connection.CreateCommand();
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        query.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) tables.Add(reader.GetString(0));

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (tables.Contains("attachments"))
        {
            query.CommandText = """
                SELECT relative_path FROM attachments WHERE deleted_at IS NULL;
                """;
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) referenced.Add(reader.GetString(0).Replace('\\', '/'));
        }
        if (tables.Contains("sync_metadata"))
        {
            query.CommandText = """
                SELECT json_extract(value, '$.fields.relativePath.stringValue')
                FROM sync_metadata WHERE key GLOB $pending AND json_valid(value);
                """;
            query.Parameters.AddWithValue("$pending", FirebaseSyncService.AttachmentDownloadPrefix + "*");
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (!reader.IsDBNull(0)) referenced.Add(reader.GetString(0).Replace('\\', '/'));
        }

        // Older archives have fewer tables. Include document and history references even
        // when an attachment has already been soft-deleted in the attachment catalogue.
        var bodies = new List<string>();
        async Task<bool> HasColumnAsync(string table, string column)
        {
            query.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = $column;";
            query.Parameters.Clear();
            query.Parameters.AddWithValue("$table", table);
            query.Parameters.AddWithValue("$column", column);
            return Convert.ToInt64(await query.ExecuteScalarAsync(cancellationToken)) > 0;
        }

        var hasPurge = tables.Contains("notes") && await HasColumnAsync("notes", "purged_at");
        if (tables.Contains("notes") && await HasColumnAsync("notes", "body_html"))
            bodies.Add(hasPurge ? "SELECT body_html FROM notes WHERE purged_at IS NULL" : "SELECT body_html FROM notes");
        if (tables.Contains("note_versions") && await HasColumnAsync("note_versions", "body_html"))
            bodies.Add(hasPurge
                ? "SELECT v.body_html FROM note_versions v JOIN notes n ON n.id=v.note_id WHERE n.purged_at IS NULL"
                : "SELECT body_html FROM note_versions");
        if (tables.Contains("preserved_documents")) bodies.Add("SELECT html FROM preserved_documents");
        if (bodies.Count > 0)
        {
            query.Parameters.Clear();
            query.CommandText = string.Join(" UNION ALL ", bodies);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (!reader.IsDBNull(0)) referenced.UnionWith(AttachmentService.ExtractReferencedPaths(reader.GetString(0)));
        }

        var missing = referenced.Where(path => !contains("attachments/" + path)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidDataException($"完整备份缺少 {missing.Length} 个附件：{string.Join("、", missing.Take(3))}。");
        }
    }

    private sealed record BackupManifest(
        [property: JsonPropertyName("format")] string Format,
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("appVersion")] string? AppVersion,
        [property: JsonPropertyName("createdAtUtc")] DateTimeOffset CreatedAtUtc,
        [property: JsonPropertyName("files")] IReadOnlyList<BackupManifestEntry>? Files);

    private sealed record BackupManifestEntry(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("sha256")] string Sha256);
}
