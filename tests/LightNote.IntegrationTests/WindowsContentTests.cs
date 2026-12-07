using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LightNote.App;
using LightNote.Core.Abstractions;
using LightNote.Core.Models;
using LightNote.Infrastructure.Settings;
using LightNote.Infrastructure.Storage;
using LightNote.Infrastructure.Sync;

namespace LightNote.IntegrationTests;

public sealed class WindowsContentTests : IDisposable
{
    private readonly string _root = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "tmp", "Windows Content Tests", Guid.NewGuid().ToString("N")));
    private readonly ProbeLogger _logger = new();
    private AppDataPaths Paths => new(_root);
    private SqliteConnectionFactory Factory => new(Paths);
    private async Task Initialize() => await new SqliteDatabaseInitializer(Factory, _logger).InitializeAsync();
    private static Notebook Book(string id, string? parent = null, string name = "Notebook") => new()
        { Id = id, ParentId = parent, Name = name, CreatedAt = DateTimeOffset.Parse("2015-01-02T03:04:05Z"), UpdatedAt = DateTimeOffset.Parse("2020-03-04T05:06:07Z") };
    private static NotebookGroup Group(string id, string? parent = null, string name = "Folder") => new()
        { Id = id, ParentId = parent, Name = name, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
    private static Note Note(string id, string? book = null) => new()
        { Id = id, NotebookId = book, Title = id, BodyJson = "{\"type\":\"doc\",\"content\":[]}", BodyHtml = "<p>synthetic body</p>", BodyText = "synthetic body",
          CreatedAt = DateTimeOffset.Parse("2015-01-02T03:04:05Z"), UpdatedAt = DateTimeOffset.Parse("2020-03-04T05:06:07Z") };

    [Fact]
    public async Task NestedDirectoriesPreserveSiblingNamesCountsScopesAndExpansionAcrossReload()
    {
        await Initialize();
        var books = new SqliteNotebookRepository(Factory);
        var notes = new SqliteNoteRepository(Factory);
        await books.UpsertGroupAsync(Group("root", name: "Source"));
        await books.UpsertGroupAsync(Group("child", "root"));
        await books.UpsertGroupAsync(Group("other", name: "Other"));
        await books.UpsertGroupAsync(Group("same", "other"));
        await books.UpsertGroupAsync(Group("empty", "child", "Empty"));
        await books.UpsertAsync(Book("a"));
        await books.AssignToGroupAsync("a", "child");
        await books.UpsertAsync(Book("b", "a"));
        await books.UpsertAsync(Book("c", "b"));
        await notes.UpsertAsync(Note("own", "a"));
        await notes.UpsertAsync(Note("deep", "c"));
        var view = new MainViewModel(notes, books, _logger);
        view.ConfigureSidebarExpansion(false, ["root", "child", "book:a", "book:b"]);
        await view.InitializeAsync();
        NotebookListItem Row(string id) => view.Notebooks.Single(x => x.Id == id);
        Assert.Equal(2, Row("root").NoteCount);
        Assert.Equal(2, Row("a").NoteCount);
        Assert.Equal(1, Row("b").NoteCount);
        Assert.Equal(4, Row("c").Depth);
        Assert.True(Row("c").IsVisible);
        Assert.True(Row("empty").IsVisible);
        view.ToggleSidebarExpansion(Row("root"));
        Assert.False(Row("c").IsVisible);
        Assert.Equal(2, Row("root").NoteCount);
        view.ToggleSidebarExpansion(Row("root"));
        view.SelectedNotebook = Row("a");
        await view.RefreshAfterSyncAsync();
        Assert.Equal(2, view.Notes.Count);
        view.SearchQuery = "synthetic";
        await Task.Delay(350);
        Assert.Equal(2, view.Notes.Count);
        Assert.Equal("a", (await books.ListAsync()).Single(x => x.Id == "b").ParentId);
        Assert.Equal(Book("a").CreatedAt, (await books.ListAsync()).Single(x => x.Id == "a").CreatedAt);
        await Assert.ThrowsAsync<InvalidOperationException>(() => view.CreateChildNotebookAsync("a", "Notebook"));
        await view.FlushAllAsync();
    }

    [Fact]
    public async Task ReparentingSelectedNotebookKeepsItsSearchScopeSeparateFromItsNewSiblings()
    {
        await Initialize(); var books = new SqliteNotebookRepository(Factory); var notes = new SqliteNoteRepository(Factory);
        await books.UpsertAsync(Book("a", name: "A"));
        await books.UpsertAsync(Book("selected", "a", "B"));
        await books.UpsertAsync(Book("x", name: "X"));
        await books.UpsertAsync(Book("y", "x", "Y"));
        await books.UpsertAsync(Book("sibling", "y", "Z"));
        await notes.UpsertAsync(Note("wanted", "selected")); await notes.UpsertAsync(Note("unwanted", "sibling"));
        var view = new MainViewModel(notes, books, _logger); await view.InitializeAsync();
        view.SelectedNotebook = view.Notebooks.Single(item => item.Id == "selected");
        await view.MoveNotebookIntoAsync("selected", "y");
        await view.RefreshAfterSyncAsync();
        Assert.Equal("wanted", Assert.Single(view.Notes).Model.Id);
        view.SearchQuery = "synthetic"; await Task.Delay(350);
        Assert.Equal("wanted", Assert.Single(view.Notes).Model.Id);
        await view.FlushAllAsync();
    }

    [Fact]
    public async Task CyclesAreRejectedAndDeletingContainersPromotesChildrenWithoutDeletingNotes()
    {
        await Initialize();
        var books = new SqliteNotebookRepository(Factory);
        var notes = new SqliteNoteRepository(Factory);
        await books.UpsertGroupAsync(Group("root", name: "Root"));
        await books.UpsertGroupAsync(Group("child", "root", "Child"));
        await books.UpsertAsync(Book("a"));
        await books.AssignToGroupAsync("a", "child");
        await books.UpsertAsync(Book("b", "a"));
        await notes.UpsertAsync(Note("own", "a"));
        await notes.UpsertAsync(Note("child-note", "b"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => books.SetParentAsync("a", "b"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => books.UpsertGroupAsync(Group("root", "child", "Root")));
        await books.DeleteGroupAsync("child");
        Assert.Equal("root", (await books.ListGroupAssignmentsAsync())["a"]);
        await books.DeleteKeepingNotesAsync("a");
        Assert.Null((await books.ListAsync()).Single(x => x.Id == "b").ParentId);
        Assert.Equal("root", (await books.ListGroupAssignmentsAsync())["b"]);
        Assert.Null((await notes.GetAsync("own"))!.NotebookId);
        Assert.Equal("b", (await notes.GetAsync("child-note"))!.NotebookId);
        await using var connection = await Factory.OpenAsync();
        using var check = connection.CreateCommand(); check.CommandText = "PRAGMA foreign_key_check;";
        Assert.Null(await check.ExecuteScalarAsync());
    }

    [Fact]
    public async Task FilesKeepOriginalBytesNamesOwnershipAndHrefReferences()
    {
        await Initialize();
        var notes = new SqliteNoteRepository(Factory);
        await notes.UpsertAsync(Note("one")); await notes.UpsertAsync(Note("two"));
        var files = new AttachmentService(Paths, Factory);
        var bytes = Encoding.UTF8.GetBytes("原始 CSV,不压缩\r\n123,456\r\n");
        var first = await files.StoreFileAsync("one", "报告.csv", "text/csv", new MemoryStream(bytes),
            originalModifiedAt: DateTimeOffset.Parse("2018-03-04T12:34:56+08:00"));
        var repeat = await files.StoreFileAsync("one", "报告.csv", "text/csv", new MemoryStream(bytes));
        var alias = await files.StoreFileAsync("one", "另一个名称.csv", "text/csv", new MemoryStream(bytes));
        Assert.Equal(first.Id, repeat.Id); Assert.NotEqual(first.Id, alias.Id);
        Assert.Equal(first.RelativePath, alias.RelativePath);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(files.ResolveFilePath(first.RelativePath)));
        Assert.Null(await files.GetFileAsync("two", first.Id));
        Assert.Equal(DateTimeOffset.Parse("2018-03-04T04:34:56Z"), (await files.GetFileAsync("one", first.Id))!.OriginalModifiedAt);
        await files.ReconcileReferencesAsync("one", $"<a href=\"{first.Url}\">附件</a>");
        await using var connection = await Factory.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT deleted_at IS NULL FROM attachments WHERE id=$id;";
        command.Parameters.AddWithValue("$id", first.Id); Assert.Equal(1L, await command.ExecuteScalarAsync());
        // One shared path must keep both aliases alive; only loss of the last reference permits collection.
        command.Parameters["$id"].Value = alias.Id; Assert.Equal(1L, await command.ExecuteScalarAsync());
        await files.ReconcileReferencesAsync("one", "<p>no attachments</p>");
        Assert.Equal(0L, await command.ExecuteScalarAsync());
        Assert.Equal(Note("one").UpdatedAt, (await notes.GetAsync("one"))!.UpdatedAt);
    }

    [Fact]
    public async Task CopyingFileCardsAcrossNotesCreatesOwnedReferencesAndKeepsSharedBytesAlive()
    {
        await Initialize(); var notes = new SqliteNoteRepository(Factory);
        await notes.UpsertAsync(Note("from")); await notes.UpsertAsync(Note("to"));
        var files = new AttachmentService(Paths, Factory);
        var file = await files.StoreFileAsync("from", "shared.csv", "text/csv", new MemoryStream(Encoding.UTF8.GetBytes("shared original")));
        Assert.Null(await files.GetFileAsync("to", file.Id));
        await files.ReconcileReferencesAsync("to", $"<a data-type=\"file-attachment\" data-id=\"{file.Id}\" href=\"{file.Url}\">shared.csv</a>");
        var owned = await files.GetFileAsync("to", file.Id);
        Assert.NotNull(owned); Assert.NotEqual(file.Id, owned.Id);
        await files.ReconcileReferencesAsync("from", "<p>cut from original note</p>");
        await using var connection = await Factory.OpenAsync(); using var command = connection.CreateCommand();
        command.CommandText = "UPDATE attachments SET deleted_at='2000-01-01T00:00:00Z' WHERE note_id='from';";
        await command.ExecuteNonQueryAsync();
        await files.PurgeExpiredAsync();
        Assert.Null(await files.GetFileAsync("from", file.Id));
        Assert.Equal("shared original", await File.ReadAllTextAsync(files.ResolveFilePath(owned.RelativePath)));
        Assert.Equal(Note("to").UpdatedAt, (await notes.GetAsync("to"))!.UpdatedAt);
    }

    [Fact]
    public async Task OriginalDocumentSurvivesWorkingEditsCollectionAndBackupRestore()
    {
        await Initialize();
        var notes = new SqliteNoteRepository(Factory); await notes.UpsertAsync(Note("one"));
        var files = new AttachmentService(Paths, Factory);
        var source = new PreservedDocumentService(Factory, files);
        var image = await files.StoreFileAsync("one", "pixel.svg", "image/svg+xml", new MemoryStream(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'/>")));
        const string html = "<html><head><style>p{color:red}</style></head><body><p>原文  两空格</p><pre>url('assets/pixel.svg') &lt;img src='assets/pixel.svg'&gt;</pre><img src='assets/pixel.svg'></body></html>";
        var raw = Encoding.Unicode.GetBytes(html);
        await source.SaveAsync("one", new MemoryStream(raw), "original.html", html,
            new Dictionary<string, string> { ["assets/pixel.svg"] = image.Id }, "{\"sourceTime\":\"2020-03-04 13:06:07\"}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.SaveAsync("one", new MemoryStream(raw), "other.html", "changed"));
        await notes.UpsertAsync((await notes.GetAsync("one"))! with { BodyHtml = "<p>edited copy</p>" });
        await files.ReconcileReferencesAsync("one", "<p>edited copy</p>");
        var preserved = (await source.GetAsync("one"))!;
        Assert.Equal(html, preserved.Html);
        var original = (await files.GetFileAsync("one", preserved.OriginalFileId))!;
        Assert.Equal(raw, await File.ReadAllBytesAsync(files.ResolveFilePath(original.RelativePath)));
        Assert.True(File.Exists(files.ResolveFilePath(image.RelativePath)));
        Assert.Contains("sandbox", await source.BuildReaderAsync(preserved));
        Assert.Contains(System.Net.WebUtility.HtmlEncode("url('assets/pixel.svg')"), await source.BuildReaderAsync(preserved));
        Assert.Equal(Note("one").UpdatedAt, (await notes.GetAsync("one"))!.UpdatedAt);
        var archive = Path.Combine(_root, "original.zip"); await source.ExportArchiveAsync(preserved, archive);
        using (var zip = ZipFile.OpenRead(archive))
        {
            using var input = zip.GetEntry("original/original.html")!.Open();
            using var copy = new MemoryStream(); await input.CopyToAsync(copy); Assert.Equal(raw, copy.ToArray());
            Assert.Contains(zip.Entries, entry => entry.Name == "manifest.json");
        }
        var backup = new BackupService(Paths, Factory);
        var backupPath = await backup.CreateAsync();
        var restored = new AppDataPaths(Path.Combine(_root, "Restored"));
        await backup.RestoreAsync(backupPath, restored.RootDirectory);
        var restoredFactory = new SqliteConnectionFactory(restored);
        var restoredFiles = new AttachmentService(restored, restoredFactory);
        Assert.Equal(html, (await new PreservedDocumentService(restoredFactory, restoredFiles).GetAsync("one"))!.Html);
        Assert.True(File.Exists(restoredFiles.ResolveFilePath(original.RelativePath)));
        await notes.DeletePermanentlyAsync("one");
        Assert.Null(await source.GetAsync("one"));
        await files.DeleteForNoteAsync("one");
        await using (var connection = await Factory.OpenAsync())
        {
            using var age = connection.CreateCommand();
            age.CommandText = "UPDATE attachments SET deleted_at='2000-01-01T00:00:00Z' WHERE note_id='one';";
            await age.ExecuteNonQueryAsync();
        }
        await files.PurgeExpiredAsync();
        Assert.False(File.Exists(files.ResolveFilePath(original.RelativePath)));
        Assert.True(File.Exists(restoredFiles.ResolveFilePath(original.RelativePath)));
    }

    [Fact]
    public async Task NewFormatsAndNestedBooksStayOutOfCloudUploadsAndRejectLegacyRemoteEdits()
    {
        await Initialize();
        var books = new SqliteNotebookRepository(Factory); var notes = new SqliteNoteRepository(Factory);
        await books.UpsertAsync(Book("a")); await books.UpsertAsync(Book("b", "a"));
        await notes.UpsertAsync(Note("normal", "a")); await notes.UpsertAsync(Note("nested", "b")); await notes.UpsertAsync(Note("files"));
        var view = new MainViewModel(notes, books, _logger);
        await view.InitializeAsync();
        var fileItem = view.Notes.Single(item => item.Model.Id == "files");
        Assert.False(fileItem.IsLocalOnly);
        Assert.Equal(1, view.LocalOnlyNoteCount);
        await new AttachmentService(Paths, Factory).StoreFileAsync("files", "sound.mp3", "audio/mpeg", new MemoryStream([1, 2, 3, 4]));
        await view.RefreshLocalScopeAsync("files");
        Assert.True(fileItem.IsLocalOnly);
        Assert.False(fileItem.IsUnsynced);
        Assert.Equal(2, view.LocalOnlyNoteCount);
        Assert.False((await notes.GetAsync("normal"))!.IsLocalOnly);
        Assert.True((await notes.GetAsync("nested"))!.IsLocalOnly);
        var search = await notes.SearchAsync("synthetic");
        Assert.Contains(search, result => result.Note.Id == "files" && result.Note.IsLocalOnly && result.Snippet.Contains("synthetic"));
        var service = new FirebaseSyncService(Paths, Factory, new HttpClient(), _logger);
        var list = (Task)typeof(FirebaseSyncService).GetMethod("ListOutboxAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [false, CancellationToken.None])!;
        await list;
        var items = (System.Collections.IEnumerable)list.GetType().GetProperty("Result")!.GetValue(list)!;
        var ids = items.Cast<object>().Select(item => (string)item.GetType().GetProperty("EntityId")!.GetValue(item)!).ToArray();
        Assert.Contains("normal", ids); Assert.DoesNotContain("nested", ids); Assert.DoesNotContain("files", ids); Assert.DoesNotContain("b", ids);
        using var remote = JsonDocument.Parse("{\"name\":\"projects/test/databases/(default)/documents/notes/files\",\"fields\":{\"updatedAt\":{\"timestampValue\":\"2099-01-01T00:00:00Z\"}}}");
        var apply = (Task<(bool, bool)>)typeof(FirebaseSyncService).GetMethod("ApplyNoteAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [remote.RootElement, CancellationToken.None])!;
        Assert.Equal((false, false), await apply);
        Assert.Equal("<p>synthetic body</p>", (await notes.GetAsync("files"))!.BodyHtml);
        using var remoteBook = JsonDocument.Parse("{\"name\":\"projects/test/databases/(default)/documents/notebooks/b\",\"fields\":{\"updatedAt\":{\"timestampValue\":\"2099-01-01T00:00:00Z\"}}}");
        var applyBook = (Task<int>)typeof(FirebaseSyncService).GetMethod("ApplyNotebookAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [remoteBook.RootElement, CancellationToken.None])!;
        Assert.Equal(0, await applyBook);
        Assert.Equal("a", (await books.ListAsync()).Single(book => book.Id == "b").ParentId);
    }

    [Fact]
    public async Task LargeOriginalImagesBypassDailyCompressionAndTwentyMegabyteLimit()
    {
        await Initialize(); var notes = new SqliteNoteRepository(Factory); await notes.UpsertAsync(Note("large"));
        var settings = new AppSettingsService(Paths); settings.Save(new AppSettings { CompressImages = true });
        var files = new AttachmentService(Paths, Factory, settings);
        await using var source = new PaddedImageStream();
        var image = await files.StoreFileAsync("large", "large.png", "image/png", source, isImage: true, retainOriginal: true);
        Assert.True(image.Size > 20 * 1024 * 1024);
        Assert.Equal(source.Length, image.Size); Assert.Equal(1, image.Width);
        await using var stored = File.OpenRead(files.ResolveFilePath(image.RelativePath));
        await using var expected = new PaddedImageStream();
        Assert.Equal(await System.Security.Cryptography.SHA256.HashDataAsync(expected), await System.Security.Cryptography.SHA256.HashDataAsync(stored));
        await files.ReconcileReferencesAsync("large", "<p>working copy without the original image</p>");
        Assert.True(File.Exists(files.ResolveFilePath(image.RelativePath)));
    }

    [Fact]
    public async Task SchemaUpgradeKeepsLegacyNotesTimesGroupsAndImageReferences()
    {
        await using (var connection = await Factory.OpenAsync())
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE schema_migrations(id TEXT PRIMARY KEY,applied_at TEXT NOT NULL);
                INSERT INTO schema_migrations VALUES
                    ('0001_initial','old'),('0002_attachment_dedup_per_note','old'),('0003_search_and_tags','old'),
                    ('0004_history_content','old'),('0005_firebase_sync','old'),('0006_reliable_sync','old'),('0007_notebook_groups','old');
                CREATE TABLE notebooks(id TEXT PRIMARY KEY,name TEXT,sort_order INTEGER,created_at TEXT,updated_at TEXT,deleted_at TEXT);
                CREATE TABLE notes(id TEXT PRIMARY KEY,notebook_id TEXT REFERENCES notebooks(id),title TEXT,body_html TEXT,created_at TEXT,updated_at TEXT,deleted_at TEXT,purged_at TEXT);
                CREATE TABLE attachments(id TEXT PRIMARY KEY,note_id TEXT REFERENCES notes(id),relative_path TEXT,sha256 TEXT,mime_type TEXT,size INTEGER,width INTEGER,height INTEGER,created_at TEXT,updated_at TEXT,sync_revision INTEGER,sync_state TEXT,deleted_at TEXT,purged_at TEXT);
                CREATE UNIQUE INDEX ux_attachments_note_sha256 ON attachments(note_id,sha256);
                CREATE TABLE notebook_groups(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE UNIQUE,sort_order INTEGER,created_at TEXT,updated_at TEXT);
                CREATE TABLE notebook_group_memberships(notebook_id TEXT PRIMARY KEY REFERENCES notebooks(id),group_id TEXT REFERENCES notebook_groups(id),created_at TEXT);
                CREATE INDEX ix_notebook_group_memberships_group ON notebook_group_memberships(group_id,notebook_id);
                CREATE TABLE sync_outbox(id TEXT,entity_type TEXT,entity_id TEXT,local_version INTEGER,attempt_count INTEGER,next_attempt_at TEXT);
                INSERT INTO notebooks VALUES('book','Original notebook',0,'created','modified',NULL);
                INSERT INTO notes VALUES('note','book','Original title','<p>original</p>','created','modified',NULL,NULL);
                INSERT INTO notebook_groups VALUES('group','Original group',0,'group-created','group-modified');
                INSERT INTO notebook_group_memberships VALUES('book','group','membership-created');
                INSERT INTO attachments(id,note_id,relative_path,sha256,mime_type,size) VALUES('image','note','ab/original.png','digest','image/png',100);
                """;
            await command.ExecuteNonQueryAsync();
        }
        await Initialize(); await Initialize();
        await using var upgraded = await Factory.OpenAsync();
        using var read = upgraded.CreateCommand();
        read.CommandText = "SELECT title || '|' || body_html || '|' || created_at || '|' || updated_at FROM notes WHERE id='note';";
        Assert.Equal("Original title|<p>original</p>|created|modified", await read.ExecuteScalarAsync());
        read.CommandText = "SELECT group_id || '|' || created_at FROM notebook_group_memberships WHERE notebook_id='book';";
        Assert.Equal("group|membership-created", await read.ExecuteScalarAsync());
        read.CommandText = "SELECT relative_path FROM attachments WHERE id='image';";
        Assert.Equal("ab/original.png", await read.ExecuteScalarAsync());
        read.CommandText = "PRAGMA foreign_key_check;"; Assert.Null(await read.ExecuteScalarAsync());
    }

    [Fact]
    public async Task GenericFilesExportAlongsideHtmlAndMarkdownWithoutEmbeddingLargeData()
    {
        await Initialize(); var notes = new SqliteNoteRepository(Factory); await notes.UpsertAsync(Note("file"));
        var files = new AttachmentService(Paths, Factory); var bytes = Encoding.UTF8.GetBytes("original attachment");
        var file = await files.StoreFileAsync("file", "document.txt", "text/plain", new MemoryStream(bytes));
        var note = Note("file") with
        {
            BodyJson = JsonSerializer.Serialize(new { type = "doc", content = new[] { new { type = "fileAttachment", attrs = new { id = file.Id, src = file.Url, name = file.Name } } } }),
            BodyHtml = $"<a data-type=\"file-attachment\" href=\"{file.Url}\">document.txt</a>",
        };
        var export = new NoteExportService(Paths);
        await export.ExportAsync(note, NoteExportFormat.Html, Path.Combine(_root, "export.html"));
        await export.ExportAsync(note, NoteExportFormat.Markdown, Path.Combine(_root, "export.md"));
        Assert.DoesNotContain("base64", await File.ReadAllTextAsync(Path.Combine(_root, "export.html")));
        Assert.Contains("document.txt", await File.ReadAllTextAsync(Path.Combine(_root, "export.md")));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Directory.GetFiles(Path.Combine(_root, "export_files")).Single()));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var allowed = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "tmp", "Windows Content Tests")) + Path.DirectorySeparatorChar;
        if (_root.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) && Directory.Exists(_root)) Directory.Delete(_root, true);
    }
    private sealed class ProbeLogger : IAppLogger { public void Info(string message) { } public void Error(string message, Exception exception) { } }
    private sealed class PaddedImageStream : Stream
    {
        private readonly byte[] _header = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => 21 * 1024 * 1024;
        public override long Position { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = (int)Math.Min(buffer.Length, Length - Position);
            var destination = buffer[..count]; destination.Clear();
            if (Position < _header.Length) _header.AsSpan((int)Position, Math.Min(count, _header.Length - (int)Position)).CopyTo(destination);
            Position += count; return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
