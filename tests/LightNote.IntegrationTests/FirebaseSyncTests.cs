using System.Net;
using System.Text;
using System.Text.Json;
using LightNote.Core.Abstractions;
using LightNote.Core.Models;
using LightNote.Infrastructure.Storage;
using LightNote.Infrastructure.Sync;

namespace LightNote.IntegrationTests;

public sealed class FirebaseSyncTests : IDisposable
{
    private readonly string _testDirectory = Path.Combine(
        Path.GetTempPath(),
        "LightNote.Firebase.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task FailedAttachmentDownloadRemainsPendingAndRetriesWithoutANewServerRevision()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Remote image", "Remote body");
        await notes.UpsertAsync(note);
        var handler = new RecordingFirebaseHandler { RemoteAttachmentResponse = BuildAttachmentChange(note.Id) };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");

        var first = await service.SyncAttachmentsAsync();
        var file = Path.Combine(paths.AttachmentsDirectory, "audit-image.png");
        Assert.Equal(0, first.Downloaded);
        Assert.Equal(1, first.PendingAttachments);
        Assert.False(File.Exists(file));

        // An incremental query may omit the failed revision once the cursor advances.
        handler.RemoteAttachmentResponse = null;
        handler.AttachmentAvailable = true;
        var retried = await service.SyncAttachmentsAsync();
        Assert.Equal(1, retried.Downloaded);
        Assert.Equal(0, retried.PendingAttachments);
        Assert.Equal(2, handler.AttachmentDownloads);
        Assert.Equal(OnePixelPng, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task AttachmentWithAnOldCleanReceiptIsRepairedWhenItsLocalFileIsMissing()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Remote image", "Remote body");
        await notes.UpsertAsync(note);
        var handler = new RecordingFirebaseHandler
        {
            RemoteAttachmentResponse = BuildAttachmentChange(note.Id), AttachmentAvailable = true,
        };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        await service.SyncAttachmentsAsync();
        var file = Path.Combine(paths.AttachmentsDirectory, "audit-image.png");
        File.Delete(file);
        handler.RemoteAttachmentResponse = null;

        var repaired = await service.SyncAttachmentsAsync();
        Assert.Equal(1, repaired.Downloaded);
        Assert.Equal(0, repaired.PendingAttachments);
        Assert.Equal(OnePixelPng, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public async Task OfflineNotebookRenameIsMergedWithNewRemoteOrderingAndUploaded()
    {
        var (paths, factory, _) = await CreateServicesAsync();
        const string latest = "2026-12-06T12:00:00.000002Z";
        static string Folder(string order, string revision) =>
            BuildDocumentChange("notebooks", "fixture-book", revision, new()
            {
                ["name"] = new { stringValue = "Original name" },
                ["sortOrder"] = new { integerValue = order },
            });
        var handler = new RecordingFirebaseHandler { RemoteNotebookResponse = Folder("0", "2026-12-06T12:00:00.000001Z") };
        var repository = new SqliteNotebookRepository(factory);
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        await service.SyncTextAsync();
        var current = Assert.Single(await repository.ListAsync());
        await repository.UpsertAsync(current with { Name = "Offline rename", UpdatedAt = DateTimeOffset.UtcNow });
        handler.RemoteNotebookResponse = Folder("4", latest);

        Assert.Equal(1, (await service.SyncTextAsync()).Uploaded);
        var merged = Assert.Single(await repository.ListAsync());
        Assert.Equal("Offline rename", merged.Name);
        Assert.Equal(4, merged.SortOrder);
        using var commit = JsonDocument.Parse(Assert.Single(handler.CommittedBodies));
        var write = commit.RootElement.GetProperty("writes")[0];
        Assert.Equal(latest, write.GetProperty("currentDocument").GetProperty("updateTime").GetString());
        var fields = write.GetProperty("update").GetProperty("fields");
        Assert.Equal("Offline rename", fields.GetProperty("name").GetProperty("stringValue").GetString());
        Assert.Equal("4", fields.GetProperty("sortOrder").GetProperty("integerValue").GetString());
    }

    [Fact]
    public async Task SignInAndSyncUploadOutboxIdempotently()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var now = DateTimeOffset.UtcNow;
        var notebook = new Notebook
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Cloud",
            SortOrder = 0,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await new SqliteNotebookRepository(factory).UpsertAsync(notebook);
        var note = CreateNote("Sync me", "offline body") with { NotebookId = notebook.Id };
        await notes.UpsertAsync(note);
        await new SqliteTagRepository(factory).SetForNoteAsync(note.Id, ["sync", "local"]);
        await new AttachmentService(paths, factory).ImportAsync(
            note.Id,
            "pixel.png",
            "image/png",
            OnePixelPng);

        var handler = new RecordingFirebaseHandler();
        var service = new FirebaseSyncService(
            paths,
            factory,
            new HttpClient(handler),
            new NullLogger());
        var account = await service.SignInAsync("test@example.com", "password123");
        var first = await service.SyncAsync();
        var second = await service.SyncAsync();

        Assert.Equal("user-1", account.UserId);
        Assert.Equal(3, first.Uploaded);
        Assert.Equal(0, second.Uploaded);
        // The notebook and note share one commit; the attachment follows its storage upload.
        Assert.Equal(2, handler.PatchedDocuments.Count);
        var uploadedNote = JsonDocument.Parse(handler.CommittedBodies
            .Single(body => body.Contains($"/notes/{note.Id}", StringComparison.Ordinal)));
        using (uploadedNote)
        {
            var writes = uploadedNote.RootElement.GetProperty("writes").EnumerateArray().ToArray();
            Assert.Equal(2, writes.Length);
            Assert.EndsWith($"/notebooks/{notebook.Id}", writes[0].GetProperty("update").GetProperty("name").GetString());
            var uploadedTags = writes.Single(write => write.GetProperty("update").GetProperty("name").GetString()!
                    .EndsWith($"/notes/{note.Id}", StringComparison.Ordinal))
                .GetProperty("update").GetProperty("fields").GetProperty("tags").GetProperty("arrayValue")
                .GetProperty("values").EnumerateArray().Select(value => value.GetProperty("stringValue").GetString()!).ToArray();
            Assert.Equal(["local", "sync"], uploadedTags);
        }
        Assert.Single(handler.StorageUploads);
        Assert.DoesNotContain(
            "test-id-token",
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(paths.FirebaseSessionPath)),
            StringComparison.Ordinal);
        Assert.Equal(SyncState.Clean, (await notes.GetAsync(note.Id))?.SyncState);
    }

    [Fact]
    public async Task RejectedBatchCommitIsRetriedOneDocumentAtATime()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var first = CreateNote("First", "first body");
        var second = CreateNote("Second", "second body");
        await notes.UpsertAsync(first);
        await notes.UpsertAsync(second);

        var handler = new RecordingFirebaseHandler { RejectBatchCommits = true };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        var result = await service.SyncAsync();

        Assert.Equal(1, handler.RejectedBatches);
        Assert.Equal(2, result.Uploaded);
        Assert.Equal(2, handler.PatchedDocuments.Count);
        Assert.Equal(SyncState.Clean, (await notes.GetAsync(first.Id))?.SyncState);
        Assert.Equal(SyncState.Clean, (await notes.GetAsync(second.Id))?.SyncState);
    }

    [Fact]
    public async Task NewerRemoteNotePreservesDirtyLocalVersionAsConflict()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var local = CreateNote("Local title", "local body");
        await notes.UpsertAsync(local);
        var remoteUpdatedAt = local.UpdatedAt.AddMinutes(5);
        var handler = new RecordingFirebaseHandler
        {
            RemoteNoteResponse = BuildRemoteNote(local.Id, remoteUpdatedAt),
        };
        var service = new FirebaseSyncService(
            paths,
            factory,
            new HttpClient(handler),
            new NullLogger());
        await service.SignInAsync("test@example.com", "password123");

        var result = await service.SyncAsync();
        var stored = await notes.GetAsync(local.Id);
        var history = await new SqliteNoteHistoryRepository(factory).ListAsync(local.Id);

        Assert.Equal(1, result.Downloaded);
        Assert.Equal(1, result.Conflicts);
        Assert.Equal("Remote title", stored?.Title);
        Assert.Equal("remote body", stored?.BodyText);
        Assert.Contains(history, version => version.IsConflict && version.Title == "Local title");
    }

    [Fact]
    public async Task NewerLocalNoteIsNotOverwrittenByOlderRemoteNoteAndPushesOutbox()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var local = CreateNote("Local newer title", "local newer body");
        await notes.UpsertAsync(local);
        var remoteUpdatedAt = local.UpdatedAt.AddMinutes(-5);
        var handler = new RecordingFirebaseHandler
        {
            RemoteNoteResponse = BuildRemoteNote(local.Id, remoteUpdatedAt, title: "Remote older title"),
        };
        var service = new FirebaseSyncService(
            paths,
            factory,
            new HttpClient(handler),
            new NullLogger());
        await service.SignInAsync("test@example.com", "password123");

        var result = await service.SyncAsync();
        var stored = await notes.GetAsync(local.Id);

        Assert.Equal(0, result.Downloaded);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal(1, result.Uploaded);
        Assert.Equal("Local newer title", stored?.Title);
        Assert.Equal("local newer body", stored?.BodyText);
        Assert.Equal(SyncState.Clean, stored?.SyncState);
    }

    [Fact]
    public async Task NewerServerRevisionAppliesDeletionWithAnOlderClientClockAndRejectsStaleSnapshots()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var id = Guid.NewGuid().ToString();
        var fastClock = DateTimeOffset.UtcNow.AddDays(3);
        var slowClock = fastClock.AddDays(-6);
        var previous = BuildRemoteNote(id, fastClock, serverRevision: "2026-12-06T05:01:00.000001Z");
        var handler = new RecordingFirebaseHandler { RemoteNoteResponse = previous };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        await service.SyncTextAsync();

        handler.RemoteNoteResponse = BuildRemoteNote(id, slowClock, deleted: true, serverRevision: "2026-12-06T05:01:00.000002Z");
        Assert.Equal(1, (await service.SyncTextAsync()).Downloaded);
        Assert.Equal(slowClock, (await notes.GetAsync(id))?.DeletedAt);

        handler.RemoteNoteResponse = previous;
        Assert.Equal(0, (await service.SyncTextAsync()).Downloaded);
        Assert.Equal(slowClock, (await notes.GetAsync(id))?.DeletedAt);
        Assert.Empty(handler.CommittedBodies);
    }

    [Fact]
    public async Task ConcurrentRemoteEditRejectsWindowsWriteAndPreservesTheLocalEdit()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var id = Guid.NewGuid().ToString();
        var clientTime = DateTimeOffset.UtcNow;
        const string baseRevision = "2026-12-06T05:01:00.000001Z";
        var handler = new RecordingFirebaseHandler
        {
            RemoteNoteResponse = BuildRemoteNote(id, clientTime, serverRevision: baseRevision),
        };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        await service.SyncTextAsync();
        var downloaded = (await notes.GetAsync(id))!;
        await notes.UpsertAsync(downloaded with
        {
            Title = "Local pending edit",
            BodyText = "Local pending body",
            UpdatedAt = clientTime.AddHours(3),
        });
        await notes.UpsertAsync(CreateNote("Independent queued note", "Still uploads"));
        handler.PointNoteResponse = BuildRemoteNote(id, clientTime.AddHours(-3), title: "Concurrent cloud edit",
            serverRevision: "2026-12-06T05:01:00.000002Z");

        var synced = await service.SyncTextAsync();

        Assert.Equal(1, synced.Uploaded);
        Assert.Equal(1, synced.Downloaded);
        Assert.Equal(1, synced.Conflicts);
        Assert.Equal(2, handler.RejectedPreconditions);
        Assert.Equal(1, handler.PointReads);
        Assert.Equal("Concurrent cloud edit", (await notes.GetAsync(id))?.Title);
        Assert.Contains(await new SqliteNoteHistoryRepository(factory).ListAsync(id),
            version => version.IsConflict && version.Title == "Local pending edit" && version.BodyText == "Local pending body");
        Assert.Single(handler.CommittedBodies);
        Assert.DoesNotContain($"/notes/{id}", handler.CommittedBodies[0]);
        foreach (var rejected in handler.PreconditionBodies)
        {
            using var body = JsonDocument.Parse(rejected);
            var write = body.RootElement.GetProperty("writes").EnumerateArray().Single(entry =>
                entry.GetProperty("update").GetProperty("name").GetString()!.EndsWith($"/notes/{id}", StringComparison.Ordinal));
            Assert.Equal(baseRevision, write.GetProperty("currentDocument").GetProperty("updateTime").GetString());
        }
    }

    [Fact]
    public async Task SwitchingAccountsCannotClaimAnotherAccountsWindowsNotesOrOutbox()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Account A private note", "Account A pending body");
        await notes.UpsertAsync(note);
        var handler = new RecordingFirebaseHandler();
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("a@example.com", "password");
        await service.SignOutAsync();

        handler.PasswordUserId = "user-b";
        var reopened = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        var rejected = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => reopened.SignInAsync("b@example.com", "password"));
        Assert.Contains("已绑定其他账号", rejected.Message);
        Assert.Null(reopened.CurrentAccount);
        Assert.False(File.Exists(paths.FirebaseSessionPath));
        Assert.Empty(handler.CommittedBodies);
        Assert.Equal("Account A pending body", (await notes.GetAsync(note.Id))?.BodyText);

        handler.PasswordUserId = "user-1";
        await reopened.SignInAsync("a@example.com", "password");
        Assert.Equal(1, (await reopened.SyncTextAsync()).Uploaded);
        using var body = JsonDocument.Parse(Assert.Single(handler.CommittedBodies));
        var write = body.RootElement.GetProperty("writes")[0];
        Assert.False(write.GetProperty("currentDocument").GetProperty("exists").GetBoolean());
        Assert.Contains("/users/user-1/", write.GetProperty("update").GetProperty("name").GetString());
    }

    [Fact]
    public async Task LegacyWindowsCursorsAreOwnershipEvidenceEvenAfterSignOut()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Prior account note", "Prior account pending body");
        await notes.UpsertAsync(note);
        await using (var connection = await factory.OpenAsync())
        await using (var evidence = connection.CreateCommand())
        {
            evidence.CommandText = """
                INSERT INTO sync_metadata (key, value)
                VALUES ('last_server_pull:user-1:notes', '2026-12-06T05:00:00.0000000+00:00');
                """;
            await evidence.ExecuteNonQueryAsync();
        }
        var handler = new RecordingFirebaseHandler { PasswordUserId = "user-b" };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        var rejected = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => service.SignInAsync("b@example.com", "password"));
        Assert.Contains("属于原同步账号", rejected.Message);
        Assert.Empty(handler.CommittedBodies);
        Assert.Equal("Prior account pending body", (await notes.GetAsync(note.Id))?.BodyText);

        handler.PasswordUserId = "user-1";
        await service.SignInAsync("a@example.com", "password");
        Assert.Equal(1, (await service.SyncTextAsync()).Uploaded);
    }

    [Fact]
    public async Task APreviouslyUsedWindowsWorkspaceWithoutAccountEvidenceCannotBeClaimed()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Unidentified legacy note", "Pending local body");
        await notes.UpsertAsync(note);
        await using (var connection = await factory.OpenAsync())
        await using (var evidence = connection.CreateCommand())
        {
            evidence.CommandText = """
                INSERT INTO sync_metadata (key, value) VALUES ('device_id', 'old-device');
                """;
            await evidence.ExecuteNonQueryAsync();
        }
        var handler = new RecordingFirebaseHandler();
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        var rejected = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => service.SignInAsync("test@example.com", "password"));
        Assert.Contains("无法确认原账号", rejected.Message);
        Assert.False(File.Exists(paths.FirebaseSessionPath));
        Assert.Empty(handler.CommittedBodies);
        Assert.Equal("Pending local body", (await notes.GetAsync(note.Id))?.BodyText);
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("timeout")]
    [InlineData("service-unavailable")]
    public async Task RestorePreservesTheSavedLoginAndSyncsAfterRefreshRecovers(string transientError)
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var handler = new RecordingFirebaseHandler { PasswordExpiry = "1" };
        var first = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await first.SignInAsync("test@example.com", "password");
        await notes.UpsertAsync(CreateNote("Edited offline", "Keep until reconnected"));
        handler.RefreshReply = () => transientError switch
        {
            "offline" => throw new HttpRequestException("Network disconnected"),
            "timeout" => throw new TaskCanceledException("The HTTP request timed out"),
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        };
        var reopened = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        Assert.Equal("user-1", (await reopened.RestoreSessionAsync())?.UserId);
        Assert.True(File.Exists(paths.FirebaseSessionPath));

        handler.RefreshReply = null;
        Assert.Equal(1, (await reopened.SyncTextAsync()).Uploaded);
        Assert.Equal(2, handler.RefreshRequests);
        Assert.Equal(1, handler.PasswordSignIns);
    }

    [Fact]
    public async Task FirebaseCredentialRejectionRequiresSignInAgain()
    {
        var (paths, factory, _) = await CreateServicesAsync();
        var handler = new RecordingFirebaseHandler { PasswordExpiry = "1" };
        var first = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await first.SignInAsync("test@example.com", "password");
        handler.RefreshReply = () => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"message":"INVALID_REFRESH_TOKEN","status":"INVALID_ARGUMENT"}}"""),
        };
        var reopened = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        Assert.Null(await reopened.RestoreSessionAsync());
        Assert.Null(reopened.CurrentAccount);
        Assert.False(File.Exists(paths.FirebaseSessionPath));
        Assert.Empty(handler.CommittedBodies);
    }

    [Fact]
    public async Task DelayedAttachmentUploadAllowsLocalImageEditing()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Editing during upload", "local text");
        await notes.UpsertAsync(note);
        var attachments = new AttachmentService(paths, factory);
        var image = await attachments.ImportAsync(note.Id, "capture.png", "image/png", OnePixelPng);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new RecordingFirebaseHandler
        {
            OnStorageUpload = () => { entered.TrySetResult(); return release.Task; },
        };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        var sync = service.SyncAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Bound the failing reproduction to one second instead of freezing a UI for 30 seconds.
            await using (var connection = await factory.OpenAsync())
            await using (var command = connection.CreateCommand())
            {
                command.CommandTimeout = 1;
                command.CommandText = "UPDATE attachments SET width = width WHERE note_id = $noteId;";
                command.Parameters.AddWithValue("$noteId", note.Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
            await attachments.ImportAsync(note.Id, "another-capture.png", "image/png", OnePixelPng);
            await attachments.ReconcileReferencesAsync(note.Id, $"<img src=\"https://lightnote.attachments/{image.RelativePath}\">");
            await notes.UpsertAsync(note with { BodyText = "typed while uploading", UpdatedAt = DateTimeOffset.UtcNow });
            Assert.Equal("typed while uploading", (await notes.GetAsync(note.Id))!.BodyText);
            var textSync = await service.SyncTextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, textSync.Uploaded);
            Assert.Contains(handler.CommittedBodies, body => body.Contains("typed while uploading", StringComparison.Ordinal));
            Assert.False(sync.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await sync.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task UploadUsesTheCompressedLocalAttachment()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Compressed screenshot", "local text");
        await notes.UpsertAsync(note);
        var settings = new LightNote.Infrastructure.Settings.AppSettingsService(paths);
        settings.Save(new LightNote.Infrastructure.Settings.AppSettings { CompressImages = true });
        var original = ImageCompressorTests.CreateNoisyImage(1080, 2400, SkiaSharp.SKEncodedImageFormat.Png, 100);
        var image = await new AttachmentService(paths, factory, settings).ImportAsync(note.Id, "capture.png", "image/png", original);
        var saved = await File.ReadAllBytesAsync(Path.Combine(paths.AttachmentsDirectory, image.RelativePath));
        Assert.True(saved.Length <= original.Length);
        Assert.Equal(1080, image.Width);
        Assert.Equal(2400, image.Height);
        var handler = new RecordingFirebaseHandler();
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        await service.SyncAsync();
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(saved)), Assert.Single(handler.StorageUploadHashes));
    }

    [Fact]
    public async Task SyncKeepsAttachmentQueuedWhenCloudStorageBucketNotFound()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Storage offline note", "content");
        await notes.UpsertAsync(note);
        await new AttachmentService(paths, factory).ImportAsync(
            note.Id,
            "test.png",
            "image/png",
            OnePixelPng);

        var handler = new RecordingFirebaseHandler
        {
            StorageShouldReturnNotFound = true,
        };
        var service = new FirebaseSyncService(
            paths,
            factory,
            new HttpClient(handler),
            new NullLogger());
        await service.SignInAsync("test@example.com", "password123");

        // Storage 不可用时不能把附件当作已同步：同步报告部分失败，附件仍留在待同步队列。
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SyncAsync());
        Assert.Empty(handler.StorageUploads);

        await using var connection = await factory.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sync_outbox WHERE entity_type = 'attachment';";
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task WebEditWithPreservedTagNamesRetainsDesktopTags()
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var note = CreateNote("Desktop", "desktop body");
        await notes.UpsertAsync(note);
        var tags = new SqliteTagRepository(factory);
        await tags.SetForNoteAsync(note.Id, ["研究", "desktop"]);
        var handler = new RecordingFirebaseHandler
        {
            RemoteNoteResponse = BuildRemoteNote(note.Id, DateTimeOffset.UtcNow.AddMinutes(5),
                title: "Web edit", tags: ["研究", "desktop"]),
        };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        await service.SyncAsync();

        Assert.Equal("Web edit", (await notes.GetAsync(note.Id))?.Title);
        Assert.Equal(["desktop", "研究"], (await tags.ListForNoteAsync(note.Id)).Select(tag => tag.Name));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WebDeletionFieldsProduceMatchingDesktopVisibility(bool deleted, bool purged)
    {
        var (paths, factory, notes) = await CreateServicesAsync();
        var id = Guid.NewGuid().ToString();
        var handler = new RecordingFirebaseHandler
        {
            RemoteNoteResponse = BuildRemoteNote(id, DateTimeOffset.UtcNow,
                deleted: deleted, purged: purged),
        };
        var service = new FirebaseSyncService(paths, factory, new HttpClient(handler), new NullLogger());
        await service.SignInAsync("test@example.com", "password123");
        await service.SyncAsync();

        var active = await notes.ListAsync(null, allNotebooks: true, deletedOnly: false);
        var trash = await notes.ListAsync(null, allNotebooks: true, deletedOnly: true);
        Assert.Equal(!deleted && !purged, active.Any(note => note.Id == id));
        Assert.Equal(deleted && !purged, trash.Any(note => note.Id == id));
        Assert.Equal(purged, await notes.GetAsync(id) is null);
    }

    [Fact]
    public async Task SignInWithGoogleSavesSessionAndReturnsAccount()
    {
        var (paths, factory, _) = await CreateServicesAsync();
        var handler = new RecordingFirebaseHandler();
        var service = new FirebaseSyncService(
            paths,
            factory,
            new HttpClient(handler),
            new NullLogger());

        var account = await service.SignInWithGoogleAsync(
            clientId: "test-client-id.apps.googleusercontent.com",
            clientSecret: "test-secret",
            openBrowserUrl: url =>
            {
                Task.Run(async () =>
                {
                    await Task.Delay(50);
                    var uri = new Uri(url);
                    var redirectUri = System.Web.HttpUtility.ParseQueryString(uri.Query)["redirect_uri"]!;
                    var state = System.Web.HttpUtility.ParseQueryString(uri.Query)["state"]!;
                    using var client = new HttpClient();
                    await client.GetAsync($"{redirectUri}?code=google-auth-code&state={state}");
                });
            });

        Assert.Equal("user-google-1", account.UserId);
        Assert.Equal("user@gmail.com", account.Email);
        Assert.Equal(account, service.CurrentAccount);
        Assert.Equal("test-client-id.apps.googleusercontent.com", service.GoogleClientId);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_testDirectory))
        {
            Directory.Delete(_testDirectory, recursive: true);
        }
    }

    private async Task<(AppDataPaths Paths, SqliteConnectionFactory Factory, INoteRepository Notes)>
        CreateServicesAsync()
    {
        var paths = new AppDataPaths(_testDirectory);
        paths.EnsureCreated();
        await File.WriteAllTextAsync(paths.FirebaseConfigurationPath, """
            {
              "projectId": "test-project",
              "apiKey": "test-api-key",
              "storageBucket": "test-project.firebasestorage.app"
            }
            """);
        var factory = new SqliteConnectionFactory(paths);
        await new SqliteDatabaseInitializer(factory, new NullLogger()).InitializeAsync();
        return (paths, factory, new SqliteNoteRepository(factory));
    }

    private static Note CreateNote(string title, string body) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Title = title,
        BodyJson = "{\"type\":\"doc\"}",
        BodyHtml = $"<p>{body}</p>",
        BodyText = body,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static string BuildRemoteNote(string id, DateTimeOffset updatedAt, string title = "Remote title",
        string[]? tags = null, bool deleted = false, bool purged = false, string? serverRevision = null)
    {
        var fields = new Dictionary<string, object>
        {
            ["notebookId"] = new { nullValue = (object?)null },
            ["title"] = new { stringValue = title },
            ["bodyJson"] = new { stringValue = "{\"type\":\"doc\"}" },
            ["bodyHtml"] = new { stringValue = "<p>remote body</p>" },
            ["bodyText"] = new { stringValue = "remote body" },
            ["isPinned"] = new { booleanValue = false },
            ["createdAt"] = new { timestampValue = updatedAt.AddHours(-1).ToString("O") },
            ["updatedAt"] = new { timestampValue = updatedAt.ToString("O") },
            ["deletedAt"] = deleted ? (object)new { timestampValue = updatedAt.ToString("O") }
                : new { nullValue = (object?)null },
            ["purgedAt"] = purged ? (object)new { timestampValue = updatedAt.ToString("O") }
                : new { nullValue = (object?)null },
            ["version"] = new { integerValue = "2" },
            ["deviceId"] = new { stringValue = "remote-device" },
            ["tags"] = new { arrayValue = new { values = (tags ?? []).Select(name => new { stringValue = name }).ToArray() } },
        };
        var document = new Dictionary<string, object>
        {
            ["name"] = $"projects/test-project/databases/(default)/documents/users/user-1/notes/{id}",
            ["fields"] = fields,
        };
        if (serverRevision is not null)
        {
            document["updateTime"] = serverRevision;
            fields["serverUpdatedAt"] = new { timestampValue = serverRevision };
        }
        return JsonSerializer.Serialize(new[] { new { document } });
    }

    private static byte[] OnePixelPng => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9WlQ0T8AAAAASUVORK5CYII=");

    private static string BuildAttachmentChange(string noteId) =>
        BuildDocumentChange("attachments", "fixture-image", "2026-12-06T12:00:00.000001Z", new()
        {
            ["noteId"] = new { stringValue = noteId },
            ["relativePath"] = new { stringValue = "audit-image.png" },
            ["cloudPath"] = new { stringValue = "users/user-1/attachments/audit-image.png" },
            ["mimeType"] = new { stringValue = "image/png" },
            ["size"] = new { integerValue = OnePixelPng.Length.ToString() },
            ["width"] = new { integerValue = "1" },
            ["height"] = new { integerValue = "1" },
            ["sha256"] = new { stringValue = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(OnePixelPng)) },
        });

    private static string BuildDocumentChange(string collection, string id, string revision, Dictionary<string, object> fields)
    {
        fields["createdAt"] = new { timestampValue = "2026-12-06T11:00:00Z" };
        fields["updatedAt"] = new { timestampValue = "2026-12-06T11:00:00Z" };
        fields["serverUpdatedAt"] = new { timestampValue = revision };
        fields["deletedAt"] = new { nullValue = (object?)null };
        return JsonSerializer.Serialize(new[]
        {
            new { document = new
            {
                name = $"projects/audit/databases/(default)/documents/users/user-1/{collection}/{id}", updateTime = revision, fields,
            } },
        });
    }

    private sealed class RecordingFirebaseHandler : HttpMessageHandler
    {
        public List<string> PatchedDocuments { get; } = [];
        public List<string> CommittedBodies { get; } = [];

        public List<string> StorageUploads { get; } = [];
        public List<string> StorageUploadHashes { get; } = [];

        public string? RemoteNoteResponse { get; set; }
        public string? RemoteAttachmentResponse { get; set; }
        public string? RemoteNotebookResponse { get; set; }
        public bool AttachmentAvailable { get; set; }
        public int AttachmentDownloads { get; private set; }
        public string? PointNoteResponse { get; set; }
        public string PasswordUserId { get; set; } = "user-1";
        public string PasswordExpiry { get; init; } = "3600";
        public int PasswordSignIns { get; private set; }
        public int RefreshRequests { get; private set; }
        public Func<HttpResponseMessage>? RefreshReply { get; set; }
        public List<string> PreconditionBodies { get; } = [];
        public int RejectedPreconditions => PreconditionBodies.Count;
        public int PointReads { get; private set; }

        public bool StorageShouldReturnNotFound { get; init; }

        public bool RejectBatchCommits { get; init; }

        public int RejectedBatches { get; private set; }

        public Func<Task>? OnStorageUpload { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("signInWithPassword", StringComparison.Ordinal))
            {
                PasswordSignIns++;
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    localId = PasswordUserId,
                    email = "test@example.com",
                    idToken = "test-id-token",
                    refreshToken = "test-refresh-token",
                    expiresIn = PasswordExpiry,
                }));
            }

            if (url.Contains("securetoken.googleapis.com", StringComparison.Ordinal))
            {
                RefreshRequests++;
                return RefreshReply?.Invoke() ?? JsonResponse("""
                    {"user_id":"user-1","id_token":"restored-test-id-token","refresh_token":"restored-test-refresh","expires_in":"3600"}
                    """);
            }

            if (url.Contains("oauth2.googleapis.com/token", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "id_token":"google-test-id-token",
                      "access_token":"google-test-access-token",
                      "expires_in":3600
                    }
                    """);
            }

            if (url.Contains("signInWithIdp", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "localId":"user-google-1",
                      "email":"user@gmail.com",
                      "idToken":"firebase-google-id-token",
                      "refreshToken":"firebase-google-refresh-token",
                      "expiresIn":"3600"
                    }
                    """);
            }

            if (url.Contains(":runQuery", StringComparison.Ordinal))
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var query = JsonDocument.Parse(body);
                var collection = query.RootElement.GetProperty("structuredQuery").GetProperty("from")[0].GetProperty("collectionId").GetString();
                var documents = collection switch
                {
                    "notes" => RemoteNoteResponse,
                    "attachments" => RemoteAttachmentResponse,
                    "notebooks" => RemoteNotebookResponse,
                    _ => null
                };
                return JsonResponse(documents ?? "[]");
            }

            if (url.Contains("/documents:commit", StringComparison.Ordinal) &&
                request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var commit = JsonDocument.Parse(body);
                var writes = commit.RootElement.GetProperty("writes");
                if (RejectBatchCommits && writes.GetArrayLength() > 1)
                {
                    RejectedBatches++;
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("{\"error\":{\"message\":\"batch rejected\"}}"),
                    };
                }
                if (PointNoteResponse is not null)
                {
                    using var lookup = JsonDocument.Parse(PointNoteResponse);
                    var current = lookup.RootElement[0].GetProperty("document");
                    foreach (var write in writes.EnumerateArray())
                    {
                        if (write.GetProperty("update").GetProperty("name").GetString() != current.GetProperty("name").GetString()) continue;
                        var condition = write.GetProperty("currentDocument");
                        if (condition.TryGetProperty("updateTime", out var revision) &&
                            revision.GetString() == current.GetProperty("updateTime").GetString()) continue;
                        PreconditionBodies.Add(body);
                        return new HttpResponseMessage(HttpStatusCode.BadRequest)
                        {
                            Content = new StringContent("""{"error":{"status":"FAILED_PRECONDITION","message":"stale revision"}}"""),
                        };
                    }
                }
                PatchedDocuments.Add(url);
                CommittedBodies.Add(body);
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    writeResults = Enumerable.Range(0, writes.GetArrayLength())
                        .Select(_ => new { updateTime = DateTimeOffset.UtcNow.ToString("O") }),
                }));
            }

            if (PointNoteResponse is not null && url.Contains("/notes/", StringComparison.Ordinal) &&
                request.Method == HttpMethod.Get)
            {
                PointReads++;
                using var lookup = JsonDocument.Parse(PointNoteResponse);
                return JsonResponse(lookup.RootElement[0].GetProperty("document").GetRawText());
            }

            if (url.Contains("firebasestorage.googleapis.com", StringComparison.Ordinal) &&
                request.Method == HttpMethod.Get)
            {
                AttachmentDownloads++;
                return AttachmentAvailable
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(OnePixelPng) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.Contains("firebasestorage.googleapis.com", StringComparison.Ordinal) &&
                request.Method == HttpMethod.Post)
            {
                if (StorageShouldReturnNotFound)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{\"error\":{\"code\":404,\"message\":\"Not Found.\"}}"),
                    };
                }

                if (OnStorageUpload is not null) await OnStorageUpload();
                StorageUploadHashes.Add(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                    await request.Content!.ReadAsByteArrayAsync(cancellationToken))));
                StorageUploads.Add(url);
                return JsonResponse("{}");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\":{\"message\":\"not found\"}}"),
            };
        }

        private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    private sealed class NullLogger : IAppLogger
    {
        public void Info(string message)
        {
        }

        public void Error(string message, Exception exception)
        {
        }
    }
}
