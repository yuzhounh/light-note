using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LightNote.Core.Abstractions;
using LightNote.Core.Models;
using LightNote.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace LightNote.Infrastructure.Sync;

public sealed class FirebaseSyncService(
    AppDataPaths paths,
    SqliteConnectionFactory connectionFactory,
    HttpClient httpClient,
    IAppLogger logger) : IFirebaseSyncService
{
    // One commit carries up to this many documents and roughly this much JSON, well under Firestore's 500 writes / 10 MiB.
    private const int MaxBatchWrites = 100;
    private const int MaxBatchChars = 4_000_000;
    private const string WorkspaceOwnerKey = "workspace_sync_owner";
    private const string LegacySessionOwnerKey = "legacy_sync_session_owner";
    private const string PullCursorPrefix = "last_server_pull_v2";

    private readonly FirebaseConfigurationProvider _configurationProvider = new(paths);
    private readonly FirebaseSessionStore _sessionStore = new(paths);
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _attachmentSyncGate = new(1, 1);
    private readonly SemaphoreSlim _sessionRefreshGate = new(1, 1);
    private FirebaseSession? _session;
    private bool _savedSessionRejected;

    public bool IsConfigured => _configurationProvider.IsConfigured;

    public string ConfigurationPath => _configurationProvider.ConfigurationPath;

    public SyncResult? LastSyncResult { get; private set; }

    public FirebaseAccount? CurrentAccount
    {
        get
        {
            var session = _session ?? (_savedSessionRejected ? null : LoadSavedSession());
            return session is null
                ? null
                : new FirebaseAccount
                {
                    UserId = session.UserId,
                    Email = session.Email,
                    DisplayName = session.DisplayName,
                    PhotoUrl = session.PhotoUrl,
                };
        }
    }

    public async Task<FirebaseAccount?> RestoreSessionAsync(
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return null;
        }

        try
        {
            if (_session is null && (_savedSessionRejected || _sessionStore.Load() is null))
            {
                return null;
            }

            await EnsureFreshSessionAsync(cancellationToken);
            var configuration = _configurationProvider.Load();
            await PopulateProfileAsync(configuration, cancellationToken);
            return CurrentAccount;
        }
        catch (WorkspaceOwnerException exception)
        {
            logger.Error("The Firebase session cannot use this workspace.", exception);
            _session = null;
            _savedSessionRejected = true;
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.Error("Failed to restore the Firebase session.", exception);
            // A validated saved session remains available for later refresh attempts.
            return _session is null ? null : CurrentAccount;
        }
    }

    public async Task<FirebaseAccount> SignInAsync(
        string email,
        string password,
        CancellationToken cancellationToken = default)
    {
        var configuration = _configurationProvider.Load();
        var endpoint = $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithPassword?key={Uri.EscapeDataString(configuration.ApiKey)}";
        using var response = await httpClient.PostAsJsonAsync(endpoint, new
        {
            email = email.Trim(),
            password,
            returnSecureToken = true,
        }, cancellationToken);
        using var document = await ReadSuccessfulJsonAsync(response, cancellationToken);
        var root = document.RootElement;
        var session = new FirebaseSession
        {
            UserId = RequiredString(root, "localId"),
            Email = RequiredString(root, "email"),
            IdToken = RequiredString(root, "idToken"),
            RefreshToken = RequiredString(root, "refreshToken"),
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(ParseLong(root, "expiresIn")),
        };
        await AcceptSessionAsync(session, cancellationToken);
        return CurrentAccount!;
    }

    public string? GoogleClientId => _configurationProvider.LoadSafely()?.GoogleClientId;

    public async Task<FirebaseAccount> SignInWithGoogleAsync(
        string? clientId = null,
        string? clientSecret = null,
        Action<string>? openBrowserUrl = null,
        CancellationToken cancellationToken = default)
    {
        var configuration = _configurationProvider.Load();
        var effectiveClientId = !string.IsNullOrWhiteSpace(clientId)
            ? clientId.Trim()
            : configuration.GoogleClientId;
        var effectiveClientSecret = !string.IsNullOrWhiteSpace(clientSecret)
            ? clientSecret.Trim()
            : configuration.GoogleClientSecret;

        if (string.IsNullOrWhiteSpace(effectiveClientId))
        {
            throw new InvalidOperationException("未配置 Google 客户端 ID (Client ID)。");
        }

        if (effectiveClientId != configuration.GoogleClientId ||
            effectiveClientSecret != configuration.GoogleClientSecret)
        {
            _configurationProvider.SaveGoogleCredentials(effectiveClientId, effectiveClientSecret);
        }

        var verifierBytes = new byte[32];
        RandomNumberGenerator.Fill(verifierBytes);
        var codeVerifier = Base64UrlEncode(verifierBytes);
        var codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
        }
        var redirectUri = $"http://127.0.0.1:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        var state = Guid.NewGuid().ToString("N");
        var authUrl = $"https://accounts.google.com/o/oauth2/v2/auth?" +
            $"client_id={Uri.EscapeDataString(effectiveClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&response_type=code" +
            $"&scope=openid%20email%20profile" +
            $"&code_challenge={codeChallenge}" +
            $"&code_challenge_method=S256" +
            $"&state={state}";

        if (openBrowserUrl is not null)
        {
            openBrowserUrl(authUrl);
        }
        else
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = authUrl,
                UseShellExecute = true,
            });
        }

        HttpListenerContext context;
        using var reg = cancellationToken.Register(() =>
        {
            try { listener.Stop(); } catch { }
        });

        try
        {
            context = await listener.GetContextAsync();
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("用户取消了 Google 登录授权。", cancellationToken);
        }

        var request = context.Request;
        var response = context.Response;
        var code = request.QueryString["code"];
        var error = request.QueryString["error"];

        var html = error is not null
            ? """
              <!DOCTYPE html><html><head><meta charset="utf-8"><title>LightNote 授权结果</title></head>
              <body style="font-family:system-ui,-apple-system,sans-serif;display:flex;align-items:center;justify-content:center;height:80vh;text-align:center;background:#f8fafc;color:#1e293b;">
                <div style="background:white;padding:32px 48px;border-radius:12px;box-shadow:0 4px 6px -1px rgba(0,0,0,0.1);">
                  <h2 style="color:#ef4444;margin-bottom:8px;">Google 授权未完成</h2>
                  <p style="color:#64748b;margin:0;">您可以关闭此标签页并返回 LightNote 重新尝试。</p>
                </div>
              </body></html>
              """
            : """
              <!DOCTYPE html><html><head><meta charset="utf-8"><title>LightNote 授权结果</title></head>
              <body style="font-family:system-ui,-apple-system,sans-serif;display:flex;align-items:center;justify-content:center;height:80vh;text-align:center;background:#f8fafc;color:#1e293b;">
                <div style="background:white;padding:32px 48px;border-radius:12px;box-shadow:0 4px 6px -1px rgba(0,0,0,0.1);">
                  <h2 style="color:#2563eb;margin-bottom:8px;">Google 账号授权成功</h2>
                  <p style="color:#64748b;margin:0;">已成功验证，您可以关闭此浏览器标签页并返回 LightNote 继续使用。</p>
                </div>
              </body></html>
              """;

        var buffer = Encoding.UTF8.GetBytes(html);
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = buffer.Length;
        await response.OutputStream.WriteAsync(buffer, cancellationToken);
        response.OutputStream.Close();
        listener.Stop();

        if (error is not null)
        {
            throw new InvalidOperationException($"Google 登录失败：{error}");
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException("未从 Google 收到有效的授权码。");
        }

        var tokenParams = new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = effectiveClientId,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
            ["code_verifier"] = codeVerifier,
        };
        if (!string.IsNullOrWhiteSpace(effectiveClientSecret))
        {
            tokenParams["client_secret"] = effectiveClientSecret;
        }

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token")
        {
            Content = new FormUrlEncodedContent(tokenParams),
        };
        using var tokenResponse = await httpClient.SendAsync(tokenRequest, cancellationToken);
        using var tokenDoc = await ReadSuccessfulJsonAsync(tokenResponse, cancellationToken);
        var googleIdToken = RequiredString(tokenDoc.RootElement, "id_token");

        var idpEndpoint = $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithIdp?key={Uri.EscapeDataString(configuration.ApiKey)}";
        using var idpResponse = await httpClient.PostAsJsonAsync(idpEndpoint, new
        {
            postBody = $"id_token={Uri.EscapeDataString(googleIdToken)}&providerId=google.com",
            requestUri = "http://localhost",
            returnSecureToken = true,
        }, cancellationToken);
        using var idpDoc = await ReadSuccessfulJsonAsync(idpResponse, cancellationToken);
        var root = idpDoc.RootElement;
        var displayName = root.TryGetProperty("displayName", out var dnProp) && !string.IsNullOrWhiteSpace(dnProp.GetString())
            ? dnProp.GetString()
            : null;
        var photoUrl = root.TryGetProperty("photoUrl", out var puProp) && !string.IsNullOrWhiteSpace(puProp.GetString())
            ? puProp.GetString()
            : null;

        var session = new FirebaseSession
        {
            UserId = RequiredString(root, "localId"),
            Email = root.TryGetProperty("email", out var emailProp) && !string.IsNullOrWhiteSpace(emailProp.GetString())
                ? emailProp.GetString()!
                : RequiredString(root, "federatedId"),
            DisplayName = displayName,
            PhotoUrl = photoUrl,
            IdToken = RequiredString(root, "idToken"),
            RefreshToken = RequiredString(root, "refreshToken"),
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(ParseLong(root, "expiresIn")),
        };
        await AcceptSessionAsync(session, cancellationToken);
        await PopulateProfileAsync(configuration, cancellationToken);
        return CurrentAccount!;
    }

    private async Task PopulateProfileAsync(
        FirebaseConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (_session is null || (!string.IsNullOrWhiteSpace(_session.DisplayName) && !string.IsNullOrWhiteSpace(_session.PhotoUrl)))
        {
            return;
        }

        try
        {
            var endpoint = $"https://identitytoolkit.googleapis.com/v1/accounts:lookup?key={Uri.EscapeDataString(configuration.ApiKey)}";
            using var response = await httpClient.PostAsJsonAsync(endpoint, new
            {
                idToken = _session.IdToken,
            }, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return;
            }

            using var doc = await ReadSuccessfulJsonAsync(response, cancellationToken);
            if (doc.RootElement.TryGetProperty("users", out var users) && users.GetArrayLength() > 0)
            {
                var user = users[0];
                var fetchedDisplayName = user.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
                var fetchedPhotoUrl = user.TryGetProperty("photoUrl", out var pu) ? pu.GetString() : null;
                if (!string.IsNullOrWhiteSpace(fetchedDisplayName) || !string.IsNullOrWhiteSpace(fetchedPhotoUrl))
                {
                    _session = _session with
                    {
                        DisplayName = fetchedDisplayName ?? _session.DisplayName,
                        PhotoUrl = fetchedPhotoUrl ?? _session.PhotoUrl,
                    };
                    _sessionStore.Save(_session);
                }
            }
        }
        catch (Exception ex)
        {
            logger.Info($"Failed to populate profile: {ex.Message}");
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _sessionRefreshGate.WaitAsync(cancellationToken);
        try
        {
            var previous = _session ?? LoadSavedSession();
            if (previous is not null)
            {
                // Retain ownership evidence when signing out of a pre-upgrade session.
                await using var connection = await connectionFactory.OpenAsync(cancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT OR IGNORE INTO sync_metadata (key, value) VALUES ($key, $value);
                    """;
                command.Parameters.AddWithValue("$key", LegacySessionOwnerKey);
                command.Parameters.AddWithValue("$value", previous.UserId);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            _sessionStore.Clear();
            _session = null;
            _savedSessionRejected = false;
            LastSyncResult = null;
        }
        finally
        {
            _sessionRefreshGate.Release();
        }
    }

    private FirebaseSession? LoadSavedSession()
    {
        try { return _sessionStore.Load(); }
        catch { return null; }
    }

    private async Task AcceptSessionAsync(FirebaseSession session, CancellationToken cancellationToken)
    {
        await _sessionRefreshGate.WaitAsync(cancellationToken);
        try
        {
            var previous = _session ?? LoadSavedSession();
            await EnsureWorkspaceOwnerAsync(session.UserId, previous?.UserId, cancellationToken);
            _sessionStore.Save(session);
            _session = session;
            _savedSessionRejected = false;
        }
        finally
        {
            _sessionRefreshGate.Release();
        }
    }

    private async Task EnsureWorkspaceOwnerAsync(
        string userId, string? savedUserId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var owner = await ReadMetadataAsync(connection, transaction, WorkspaceOwnerKey, cancellationToken);
        if (owner == userId) return;
        if (owner is not null) throw new WorkspaceOwnerException("此 Windows 笔记库已绑定其他账号。请登录原账号同步。");

        var knownUsers = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(savedUserId)) knownUsers.Add(savedUserId);
        var previous = await ReadMetadataAsync(connection, transaction, LegacySessionOwnerKey, cancellationToken);
        if (!string.IsNullOrWhiteSpace(previous)) knownUsers.Add(previous);
        await using (var cursors = connection.CreateCommand())
        {
            cursors.Transaction = transaction;
            cursors.CommandText = """
                SELECT key FROM sync_metadata
                WHERE key GLOB 'last_server_pull:*' OR key GLOB 'last_server_pull_v2:*';
                """;
            await using var reader = await cursors.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var key = reader.GetString(0);
                var start = key.IndexOf(':') + 1;
                var end = key.LastIndexOf(':');
                if (end > start) knownUsers.Add(key[start..end]);
            }
        }

        if (knownUsers.Count > 1)
            throw new WorkspaceOwnerException("此 Windows 笔记库有多个账号的历史同步记录，无法安全确定归属，已停止同步。");
        if (knownUsers.Count == 1 && !knownUsers.Contains(userId))
            throw new WorkspaceOwnerException("此 Windows 笔记库属于原同步账号。请登录原账号同步。");
        if (knownUsers.Count == 0)
        {
            await using var history = connection.CreateCommand();
            history.Transaction = transaction;
            history.CommandText = """
                SELECT EXISTS(SELECT 1 FROM notes WHERE sync_state = 'clean')
                    OR EXISTS(SELECT 1 FROM attachments WHERE sync_state = 'clean')
                    OR EXISTS(SELECT 1 FROM sync_metadata
                              WHERE key = 'device_id' OR key GLOB 'attachments_requeued:*');
                """;
            if (Convert.ToInt64(await history.ExecuteScalarAsync(cancellationToken)) != 0)
                throw new WorkspaceOwnerException("此 Windows 笔记库有历史同步记录，但无法确认原账号，已停止同步。");
        }
        await WriteMetadataAsync(connection, transaction, WorkspaceOwnerKey, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<SyncResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        var text = await SyncTextAsync(cancellationToken);
        var attachments = await SyncAttachmentsAsync(cancellationToken);
        var result = text with
        {
            Uploaded = text.Uploaded + attachments.Uploaded,
            Downloaded = text.Downloaded + attachments.Downloaded,
            CompletedAt = attachments.CompletedAt,
            PendingAttachments = attachments.PendingAttachments,
        };
        LastSyncResult = result;
        return result;
    }

    public Task<SyncResult> SyncTextAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => SyncCoreAsync(attachmentsOnly: false, cancellationToken), cancellationToken);

    public Task<SyncResult> SyncAttachmentsAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => SyncCoreAsync(attachmentsOnly: true, cancellationToken), cancellationToken);

    private async Task<SyncResult> SyncCoreAsync(bool attachmentsOnly, CancellationToken cancellationToken)
    {
        var gate = attachmentsOnly ? _attachmentSyncGate : _syncGate;
        await gate.WaitAsync(cancellationToken);
        try
        {
            var configuration = _configurationProvider.Load();
            var session = await EnsureFreshSessionAsync(cancellationToken);
            var downloaded = 0;
            var conflicts = 0;
            var pendingDownloads = 0;

            if (!attachmentsOnly)
            {
                var notebookBatch = await QueryDocumentsAsync(
                    configuration,
                    session,
                    "notebooks",
                    await GetLastPullAsync(session.UserId, "notebooks", cancellationToken),
                    cancellationToken);
                foreach (var document in notebookBatch.Documents)
                {
                    EnsureCurrentSession(session, cancellationToken);
                    downloaded += await ApplyNotebookAsync(
                        document, cancellationToken);
                }
                await AdvanceLastPullAsync(
                    session.UserId, "notebooks", notebookBatch.Cursor, cancellationToken);

                var noteBatch = await QueryDocumentsAsync(
                    configuration,
                    session,
                    "notes",
                    await GetLastPullAsync(session.UserId, "notes", cancellationToken),
                    cancellationToken);
                foreach (var document in noteBatch.Documents)
                {
                    EnsureCurrentSession(session, cancellationToken);
                    var outcome = await ApplyNoteAsync(
                        document, cancellationToken);
                    downloaded += outcome.Applied ? 1 : 0;
                    conflicts += outcome.Conflict ? 1 : 0;
                }
                await AdvanceLastPullAsync(
                    session.UserId, "notes", noteBatch.Cursor, cancellationToken);
            }

            if (attachmentsOnly)
            {
                var attachmentBatch = await QueryDocumentsAsync(
                    configuration,
                    session,
                    "attachments",
                    await GetLastPullAsync(session.UserId, "attachments", cancellationToken),
                    cancellationToken);
                var attachments = await ReadPendingAttachmentDownloadsAsync(cancellationToken);
                foreach (var document in attachmentBatch.Documents)
                {
                    var id = DocumentId(document);
                    if (!attachments.TryGetValue(id, out var pending) ||
                        AcceptsRevision(GetDocumentRevision(document), GetDocumentRevision(pending)))
                        attachments[id] = document;
                }
                foreach (var document in attachments.Values)
                {
                    EnsureCurrentSession(session, cancellationToken);
                    downloaded += await ApplyAttachmentAsync(
                        configuration,
                        session,
                        document,
                        cancellationToken);
                }
                await AdvanceLastPullAsync(
                    session.UserId, "attachments", attachmentBatch.Cursor, cancellationToken);

                var repaired = await RepairMissingAttachmentFilesAsync(configuration, session, cancellationToken);
                downloaded += repaired.Downloaded;
                pendingDownloads = repaired.Pending + await CountPendingDownloadsAsync(cancellationToken);
                await RequeueAttachmentsForStorageAsync(configuration, cancellationToken);
            }
            var pushed = await PushOutboxAsync(configuration, session, attachmentsOnly, cancellationToken);
            var result = new SyncResult
            {
                Uploaded = pushed.Uploaded,
                Downloaded = downloaded + pushed.Downloaded,
                Conflicts = conflicts + pushed.Conflicts,
                CompletedAt = DateTimeOffset.UtcNow,
                PendingAttachments = attachmentsOnly ? pendingDownloads + await CountPendingAttachmentsAsync(cancellationToken) : 0,
            };
            if (!attachmentsOnly) LastSyncResult = result;
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<FirebaseSession> EnsureFreshSessionAsync(CancellationToken cancellationToken)
    {
        await _sessionRefreshGate.WaitAsync(cancellationToken);
        try { return await EnsureFreshSessionCoreAsync(cancellationToken); }
        finally { _sessionRefreshGate.Release(); }
    }

    private async Task<FirebaseSession> EnsureFreshSessionCoreAsync(CancellationToken cancellationToken)
    {
        var saved = _session ?? (_savedSessionRejected ? null : _sessionStore.Load());
        if (saved is null)
        {
            throw new InvalidOperationException("请先登录 Firebase 账户。");
        }

        await EnsureWorkspaceOwnerAsync(saved.UserId, saved.UserId, cancellationToken);
        var session = _session = saved;
        if (session.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
        {
            return session;
        }

        var configuration = _configurationProvider.Load();
        var endpoint = $"https://securetoken.googleapis.com/v1/token?key={Uri.EscapeDataString(configuration.ApiKey)}";
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = session.RefreshToken,
        });
        try
        {
            using var response = await httpClient.PostAsync(endpoint, content, cancellationToken);
            using var document = await ReadSuccessfulJsonAsync(response, cancellationToken);
            var root = document.RootElement;
            EnsureCurrentSession(session, cancellationToken);
            if (RequiredString(root, "user_id") != session.UserId)
                throw new WorkspaceOwnerException("登录续期返回了不同账号，已停止同步。");
            _session = session with
            {
                IdToken = RequiredString(root, "id_token"),
                RefreshToken = RequiredString(root, "refresh_token"),
                ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(ParseLong(root, "expires_in")),
            };
            _sessionStore.Save(_session);
            return _session;
        }
        catch (FirestoreRequestException exception) when (exception.IsRejectedRefreshCredential)
        {
            EnsureCurrentSession(session, cancellationToken);
            _sessionStore.Clear();
            _session = null;
            throw new InvalidOperationException("登录已失效，请重新登录。", exception);
        }
    }

    private async Task<(int Uploaded, int Downloaded, int Conflicts)> PushOutboxAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        bool attachmentsOnly,
        CancellationToken cancellationToken)
    {
        var items = await ListOutboxAsync(attachmentsOnly, cancellationToken);
        var uploaded = 0;
        var downloaded = 0;
        var conflicts = 0;
        Exception? firstError = null;
        // Notebooks and notes share one commit per batch. Attachments upload their file first and stay
        // per item; a failed batch is retried item by item so one bad document does not block the rest.
        var batch = new List<(OutboxItem Item, JsonObject Fields)>();
        var batchChars = 0;

        async Task PushOneAsync(OutboxItem item, JsonObject? fields)
        {
            try
            {
                EnsureCurrentSession(session, cancellationToken);
                fields ??= item.EntityType switch
                {
                    "notebook" => await ReadNotebookFieldsAsync(item.EntityId, cancellationToken),
                    "note" => await ReadNoteFieldsAsync(item.EntityId, cancellationToken),
                    "attachment" => await ReadAttachmentFieldsAsync(
                        configuration, session, item.EntityId, cancellationToken),
                    _ => null,
                };
                if (fields is null)
                {
                    await CompleteOutboxAsync(item, cancellationToken);
                    return;
                }

                EnsureCurrentSession(session, cancellationToken);
                var revisions = await CommitWritesAsync(configuration, session,
                    new JsonArray(CreateWrite(configuration, session, item, fields)), cancellationToken);
                EnsureCurrentSession(session, cancellationToken);
                await CompleteOutboxAsync(item, cancellationToken, revisions[0], fields);
                uploaded++;
            }
            catch (FirestoreRequestException exception) when (exception.IsWriteConflict)
            {
                try
                {
                    var merged = await ReconcileWriteConflictAsync(configuration, session, item, cancellationToken);
                    downloaded += merged.Downloaded;
                    conflicts += merged.Conflicts;
                }
                catch (Exception reconciliationError) when (reconciliationError is not OperationCanceledException)
                {
                    firstError ??= reconciliationError;
                    await RecordOutboxFailureAsync(item, reconciliationError.Message, cancellationToken);
                    logger.Error($"Failed to reconcile {item.EntityType} {item.EntityId}.", reconciliationError);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                firstError ??= exception;
                await RecordOutboxFailureAsync(item, exception.Message, cancellationToken);
                logger.Error($"Failed to sync {item.EntityType} {item.EntityId}.", exception);
            }
        }

        async Task FlushAsync()
        {
            var entries = batch.ToArray();
            batch.Clear();
            batchChars = 0;
            if (entries.Length == 0) return;
            if (entries.Length > 1)
            {
                try
                {
                    EnsureCurrentSession(session, cancellationToken);
                    var writes = new JsonArray(entries.Select(entry => (JsonNode?)CreateWrite(
                        configuration, session, entry.Item,
                        (JsonObject)entry.Fields.DeepClone())).ToArray());
                    var revisions = await CommitWritesAsync(configuration, session, writes, cancellationToken);
                    EnsureCurrentSession(session, cancellationToken);
                    for (var index = 0; index < entries.Length; index++)
                        await CompleteOutboxAsync(entries[index].Item, cancellationToken, revisions[index], entries[index].Fields);
                    uploaded += entries.Length;
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.Error($"Batch sync of {entries.Length} items failed; retrying them one by one.", exception);
                }
            }
            foreach (var entry in entries) await PushOneAsync(entry.Item, entry.Fields);
        }

        foreach (var item in items)
        {
            if (item.EntityType is not ("notebook" or "note"))
            {
                await FlushAsync();
                await PushOneAsync(item, null);
                continue;
            }
            JsonObject? fields;
            try
            {
                EnsureCurrentSession(session, cancellationToken);
                fields = item.EntityType == "notebook"
                    ? await ReadNotebookFieldsAsync(item.EntityId, cancellationToken)
                    : await ReadNoteFieldsAsync(item.EntityId, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                firstError ??= exception;
                await RecordOutboxFailureAsync(item, exception.Message, cancellationToken);
                logger.Error($"Failed to sync {item.EntityType} {item.EntityId}.", exception);
                continue;
            }
            if (fields is null)
            {
                await CompleteOutboxAsync(item, cancellationToken);
                continue;
            }
            var size = fields.ToJsonString().Length;
            if (batch.Count > 0 && (batch.Count >= MaxBatchWrites || batchChars + size > MaxBatchChars))
            {
                await FlushAsync();
            }
            batch.Add((item, fields));
            batchChars += size;
        }
        await FlushAsync();

        if (firstError is not null)
        {
            throw new InvalidOperationException("部分内容同步失败，稍后将自动重试。", firstError);
        }

        return (uploaded, downloaded, conflicts);
    }

    private void EnsureCurrentSession(FirebaseSession session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_session?.UserId != session.UserId)
            throw new OperationCanceledException("账户已变更，已停止本次同步。");
    }

    private async Task<QueryBatch> QueryDocumentsAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        string collection,
        DateTimeOffset? updatedAfter,
        CancellationToken cancellationToken)
    {
        var endpoint = $"{FirestoreBase(configuration)}/documents/users/{Uri.EscapeDataString(session.UserId)}:runQuery";
        var structuredQuery = new JsonObject
        {
            ["from"] = new JsonArray(new JsonObject { ["collectionId"] = collection }),
        };
        if (updatedAfter is not null)
        {
            structuredQuery["where"] = new JsonObject
            {
                ["fieldFilter"] = new JsonObject
                {
                    ["field"] = new JsonObject { ["fieldPath"] = "serverUpdatedAt" },
                    ["op"] = "GREATER_THAN_OR_EQUAL",
                    ["value"] = TimestampValue(updatedAfter.Value),
                },
            };
            structuredQuery["orderBy"] = new JsonArray(new JsonObject
            {
                ["field"] = new JsonObject { ["fieldPath"] = "serverUpdatedAt" },
                ["direction"] = "ASCENDING",
            });
        }

        var body = new JsonObject
        {
            ["structuredQuery"] = structuredQuery,
        };
        using var request = CreateAuthorizedRequest(HttpMethod.Post, endpoint, session.IdToken);
        request.Content = JsonContent.Create(body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        using var responseDocument = await ReadSuccessfulJsonAsync(response, cancellationToken);
        var documents = new List<JsonElement>();
        DateTimeOffset? cursor = updatedAfter;
        foreach (var result in responseDocument.RootElement.EnumerateArray())
        {
            if (result.TryGetProperty("document", out var document))
            {
                documents.Add(document.Clone());
                var serverUpdatedAt = GetServerUpdatedAt(document);
                if (serverUpdatedAt is not null && (cursor is null || serverUpdatedAt > cursor))
                {
                    cursor = serverUpdatedAt;
                }
            }
        }

        return new QueryBatch(documents, cursor);
    }

    private async Task<(int Downloaded, int Conflicts)> ReconcileWriteConflictAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        OutboxItem item,
        CancellationToken cancellationToken)
    {
        EnsureCurrentSession(session, cancellationToken);
        var endpoint = $"{FirestoreBase(configuration)}/documents/users/{Uri.EscapeDataString(session.UserId)}/" +
            $"{CollectionName(item.EntityType)}/{Uri.EscapeDataString(item.EntityId)}";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, endpoint, session.IdToken);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        EnsureCurrentSession(session, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // Allow a later create-only retry if the document still does not exist.
            await using var connection = await connectionFactory.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM sync_metadata WHERE key = $key AND value = $value;";
            command.Parameters.AddWithValue("$key", RevisionKey(item.EntityType, item.EntityId));
            command.Parameters.AddWithValue("$value", DbString(item.Revision?.Stored));
            await command.ExecuteNonQueryAsync(cancellationToken);
            throw new InvalidOperationException("云端记录已不存在，本机更改仍在等待同步。");
        }

        using var document = await ReadSuccessfulJsonAsync(response, cancellationToken);
        if (GetDocumentRevision(document.RootElement)?.UpdateTime is null)
            throw new InvalidDataException("云端记录缺少修订号，本机更改仍在等待同步。");
        if (item.EntityType == "note")
        {
            var merged = await ApplyNoteAsync(document.RootElement, cancellationToken);
            return (merged.Applied ? 1 : 0, merged.Conflict ? 1 : 0);
        }
        var downloaded = item.EntityType == "notebook"
            ? await ApplyNotebookAsync(document.RootElement, cancellationToken)
            : await ApplyAttachmentAsync(configuration, session, document.RootElement, cancellationToken);
        return (downloaded, 0);
    }

    private static JsonObject CreateWrite(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        OutboxItem item,
        JsonObject fields)
    {
        var documentName = $"projects/{configuration.ProjectId}/databases/{configuration.DatabaseId}/documents/users/{session.UserId}/{CollectionName(item.EntityType)}/{item.EntityId}";
        return new JsonObject
        {
            ["update"] = new JsonObject
            {
                ["name"] = documentName,
                ["fields"] = fields,
            },
            ["currentDocument"] = item.Revision?.UpdateTime is { } updateTime
                ? new JsonObject { ["updateTime"] = updateTime }
                : new JsonObject { ["exists"] = false },
            ["updateTransforms"] = new JsonArray(new JsonObject
            {
                ["fieldPath"] = "serverUpdatedAt",
                ["setToServerValue"] = "REQUEST_TIME",
            }),
        };
    }

    private async Task<ServerRevision[]> CommitWritesAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        JsonArray writes,
        CancellationToken cancellationToken)
    {
        var endpoint = $"{FirestoreBase(configuration)}/documents:commit";
        var body = new JsonObject { ["writes"] = writes };
        using var request = CreateAuthorizedRequest(HttpMethod.Post, endpoint, session.IdToken);
        request.Content = JsonContent.Create(body);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        using var result = await ReadSuccessfulJsonAsync(response, cancellationToken);
        if (!result.RootElement.TryGetProperty("writeResults", out var results) ||
            results.ValueKind != JsonValueKind.Array || results.GetArrayLength() != writes.Count)
            throw new InvalidDataException("云端未确认全部写入，本机更改仍在等待同步。");
        return results.EnumerateArray().Select(result =>
            GetDocumentRevision(result) is { UpdateTime: not null } revision
                ? revision
                : throw new InvalidDataException("云端写入确认缺少修订号，本机更改仍在等待同步。")).ToArray();
    }

    private async Task<JsonObject?> ReadNoteFieldsAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT notebook_id, title, body_json, body_html, body_text, is_pinned,
                   created_at, updated_at, deleted_at, version, purged_at
            FROM notes WHERE id = $id LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new JsonObject
        {
            ["notebookId"] = NullableStringValue(reader.IsDBNull(0) ? null : reader.GetString(0)),
            ["title"] = StringValue(reader.GetString(1)),
            ["bodyJson"] = StringValue(reader.GetString(2)),
            ["bodyHtml"] = StringValue(reader.GetString(3)),
            ["bodyText"] = StringValue(reader.GetString(4)),
            ["isPinned"] = BooleanValue(reader.GetInt64(5) == 1),
            ["createdAt"] = TimestampValue(ParseTimestamp(reader.GetString(6))),
            ["updatedAt"] = TimestampValue(ParseTimestamp(reader.GetString(7))),
            ["deletedAt"] = NullableTimestampValue(reader.IsDBNull(8) ? null : ParseTimestamp(reader.GetString(8))),
            ["version"] = IntegerValue(reader.GetInt64(9)),
            ["purgedAt"] = NullableTimestampValue(reader.IsDBNull(10) ? null : ParseTimestamp(reader.GetString(10))),
            ["deviceId"] = StringValue(await GetDeviceIdAsync(cancellationToken)),
            ["tags"] = StringArrayValue(await ListTagNamesAsync(id, cancellationToken)),
        };
    }

    private async Task<JsonObject?> ReadNotebookFieldsAsync(string id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, sort_order, created_at, updated_at, deleted_at
            FROM notebooks WHERE id = $id LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new JsonObject
        {
            ["name"] = StringValue(reader.GetString(0)),
            ["sortOrder"] = IntegerValue(reader.GetInt64(1)),
            ["createdAt"] = TimestampValue(ParseTimestamp(reader.GetString(2))),
            ["updatedAt"] = TimestampValue(ParseTimestamp(reader.GetString(3))),
            ["deletedAt"] = NullableTimestampValue(reader.IsDBNull(4) ? null : ParseTimestamp(reader.GetString(4))),
            ["deviceId"] = StringValue(await GetDeviceIdAsync(cancellationToken)),
        };
    }

    private async Task<JsonObject?> ReadAttachmentFieldsAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        string id,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT note_id, relative_path, mime_type, size, width, height, sha256,
                   created_at, deleted_at, updated_at
            FROM attachments WHERE id = $id LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var relativePath = reader.GetString(1);
        var mimeType = reader.GetString(2);
        var cloudPath = $"users/{session.UserId}/attachments/{reader.GetString(6)}/{Path.GetFileName(relativePath)}";
        var uploadFile = reader.IsDBNull(8);
        var fields = new JsonObject
        {
            ["noteId"] = StringValue(reader.GetString(0)),
            ["relativePath"] = StringValue(relativePath),
            ["cloudPath"] = StringValue(cloudPath),
            ["mimeType"] = StringValue(mimeType),
            ["size"] = IntegerValue(reader.GetInt64(3)),
            ["width"] = IntegerValue(reader.IsDBNull(4) ? 0 : reader.GetInt64(4)),
            ["height"] = IntegerValue(reader.IsDBNull(5) ? 0 : reader.GetInt64(5)),
            ["sha256"] = StringValue(reader.GetString(6)),
            ["createdAt"] = TimestampValue(ParseTimestamp(reader.GetString(7))),
            ["updatedAt"] = TimestampValue(ParseTimestamp(reader.GetString(9))),
            ["deletedAt"] = NullableTimestampValue(reader.IsDBNull(8) ? null : ParseTimestamp(reader.GetString(8))),
        };
        // A network request must never keep an attachments-table reader open.
        await reader.DisposeAsync();
        await command.DisposeAsync();
        await connection.DisposeAsync();
        if (uploadFile)
        {
            var localPath = ResolveAttachmentPath(relativePath);
            if (!File.Exists(localPath))
                throw new FileNotFoundException("本机附件缺失，未发布附件记录。", localPath);
            await UploadAttachmentAsync(configuration, session, cloudPath, mimeType, localPath, cancellationToken);
        }
        return fields;
    }

    private async Task UploadAttachmentAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        string cloudPath,
        string mimeType,
        string localPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuration.StorageBucket))
        {
            return;
        }

        var endpoint = $"https://firebasestorage.googleapis.com/v0/b/{Uri.EscapeDataString(configuration.StorageBucket)}/o?uploadType=media&name={Uri.EscapeDataString(cloudPath)}";
        using var request = CreateAuthorizedRequest(HttpMethod.Post, endpoint, session.IdToken);
        await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mimeType);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            // 不能当作成功：附件会保留在待同步队列里，开通 Storage 或修正规则后自动补传。
            throw new InvalidOperationException(
                $"Cloud Storage 未开启、存储桶不可用或规则拒绝（{(int)response.StatusCode}），图片暂未上传：{cloudPath}");
        }

        _ = await ReadSuccessfulJsonAsync(response, cancellationToken);
    }

    /// <summary>
    /// 早期版本在 Storage 不可用时会把附件当作已同步，这里对每个存储桶只补一次：
    /// 把现有未删除的附件重新放回待同步队列，让它们真正上传。
    /// </summary>
    private async Task RequeueAttachmentsForStorageAsync(
        FirebaseConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configuration.StorageBucket))
        {
            return;
        }

        var key = $"attachments_requeued:{configuration.StorageBucket}";
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "SELECT 1 FROM sync_metadata WHERE key = $key LIMIT 1;";
        check.Parameters.AddWithValue("$key", key);
        if (await check.ExecuteScalarAsync(cancellationToken) is not null)
        {
            return;
        }

        await using var enqueue = connection.CreateCommand();
        enqueue.Transaction = transaction;
        enqueue.CommandText = """
            INSERT INTO sync_outbox (
                id, entity_type, entity_id, operation, local_version,
                attempt_count, next_attempt_at, last_error)
            SELECT lower(hex(randomblob(16))), 'attachment', id, 'upsert', sync_revision, 0, NULL, NULL
            FROM attachments WHERE deleted_at IS NULL AND (cloud_path IS NULL OR cloud_path = '')
            ON CONFLICT(entity_type, entity_id) DO UPDATE SET
                operation = 'upsert', local_version = excluded.local_version, attempt_count = 0,
                next_attempt_at = NULL, last_error = NULL;
            """;
        await enqueue.ExecuteNonQueryAsync(cancellationToken);

        await using var mark = connection.CreateCommand();
        mark.Transaction = transaction;
        mark.CommandText = "INSERT INTO sync_metadata (key, value) VALUES ($key, '1');";
        mark.Parameters.AddWithValue("$key", key);
        await mark.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<int> ApplyNotebookAsync(
        JsonElement document,
        CancellationToken cancellationToken)
    {
        var id = DocumentId(document);
        var fields = document.GetProperty("fields");
        var remoteUpdatedAt = GetTimestamp(fields, "updatedAt");
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        using (var guard = connection.CreateCommand())
        {
            guard.CommandText = "SELECT COUNT(*) FROM windows_only_notebooks WHERE id=$id;";
            guard.Parameters.AddWithValue("$id", id);
            if (Convert.ToInt32(await guard.ExecuteScalarAsync(cancellationToken)) != 0) return 0;
        }
        await using var transaction = connection.BeginTransaction();
        var revision = GetDocumentRevision(document);
        var known = await ReadRevisionAsync(connection, transaction, "notebook", id, cancellationToken);
        var key = SqliteNotebookRepository.SyncBasePrefix + id;
        var baseline = await ReadMetadataAsync(connection, transaction, key, cancellationToken);
        var remote = ReadNotebookSyncFields(fields);
        if (!AcceptsRevision(revision, known))
        {
            if (baseline is null && revision is not null && revision == known)
            {
                await WriteMetadataAsync(connection, transaction, key, JsonSerializer.Serialize(remote), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            return 0;
        }
        var merged = remote;
        DateTimeOffset? localUpdatedAt = null;
        await using (var pending = connection.CreateCommand())
        {
            pending.Transaction = transaction;
            pending.CommandText = """
                SELECT name, sort_order, deleted_at, updated_at FROM notebooks
                WHERE id=$id AND EXISTS(
                    SELECT 1 FROM sync_outbox WHERE entity_type='notebook' AND entity_id=$id
                );
                """;
            pending.Parameters.AddWithValue("$id", id);
            await using var row = await pending.ExecuteReaderAsync(cancellationToken);
            if (await row.ReadAsync(cancellationToken))
            {
                var local = new NotebookSyncFields(row.GetString(0), row.GetInt64(1),
                    row.IsDBNull(2) ? null : ParseTimestamp(row.GetString(2)));
                var original = baseline is null ? null : JsonSerializer.Deserialize<NotebookSyncFields>(baseline);
                merged = new NotebookSyncFields(
                    original is null || local.Name != original.Name ? local.Name : remote.Name,
                    original is null || local.SortOrder != original.SortOrder ? local.SortOrder : remote.SortOrder,
                    original is null ? local.DeletedAt ?? remote.DeletedAt
                        : local.DeletedAt != original.DeletedAt ? local.DeletedAt : remote.DeletedAt);
                localUpdatedAt = ParseTimestamp(row.GetString(3));
            }
        }
        var keepOutbox = merged != remote;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO notebooks (id, name, sort_order, created_at, updated_at, deleted_at)
            VALUES ($id, $name, $sortOrder, $createdAt, $updatedAt, $deletedAt)
            ON CONFLICT(id) DO UPDATE SET
                name = excluded.name,
                sort_order = excluded.sort_order,
                updated_at = excluded.updated_at,
                deleted_at = excluded.deleted_at
            WHERE $authoritative OR excluded.updated_at > notebooks.updated_at;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", merged.Name);
        command.Parameters.AddWithValue("$sortOrder", merged.SortOrder);
        command.Parameters.AddWithValue("$createdAt", GetTimestamp(fields, "createdAt").ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", (keepOutbox && localUpdatedAt > remoteUpdatedAt
            ? localUpdatedAt.Value : remoteUpdatedAt).ToString("O"));
        command.Parameters.AddWithValue("$deletedAt", DbTimestamp(merged.DeletedAt));
        command.Parameters.AddWithValue("$authoritative", revision is not null);
        var applied = await command.ExecuteNonQueryAsync(cancellationToken);
        if (applied > 0)
        {
            await RememberRevisionAsync(connection, transaction, "notebook", id, revision, cancellationToken);
            await WriteMetadataAsync(connection, transaction, key, JsonSerializer.Serialize(remote), cancellationToken);
        }
        if (applied > 0 && !keepOutbox)
        {
            await using var removeOutbox = connection.CreateCommand();
            removeOutbox.Transaction = transaction;
            removeOutbox.CommandText = """
                DELETE FROM sync_outbox
                WHERE entity_type = 'notebook' AND entity_id = $id;
                """;
            removeOutbox.Parameters.AddWithValue("$id", id);
            await removeOutbox.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return applied > 0 ? 1 : 0;
    }

    private static NotebookSyncFields ReadNotebookSyncFields(JsonElement fields) => new(
        GetString(fields, "name"), GetInteger(fields, "sortOrder"), GetNullableTimestamp(fields, "deletedAt"));

    private sealed record NotebookSyncFields(string Name, long SortOrder, DateTimeOffset? DeletedAt);

    private async Task<(bool Applied, bool Conflict)> ApplyNoteAsync(
        JsonElement document,
        CancellationToken cancellationToken)
    {
        var id = DocumentId(document);
        var fields = document.GetProperty("fields");
        var remoteUpdatedAt = GetTimestamp(fields, "updatedAt");
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        using (var guard = connection.CreateCommand())
        {
            guard.CommandText = "SELECT COUNT(*) FROM windows_only_notes WHERE id=$id;";
            guard.Parameters.AddWithValue("$id", id);
            if (Convert.ToInt32(await guard.ExecuteScalarAsync(cancellationToken)) != 0) return (false, false);
        }
        await using var transaction = connection.BeginTransaction();
        var revision = GetDocumentRevision(document);
        var known = await ReadRevisionAsync(connection, transaction, "note", id, cancellationToken);
        if (!AcceptsRevision(revision, known)) return (false, false);
        LocalNote? local = null;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = """
                SELECT title, body_json, body_html, body_text, updated_at,
                       EXISTS(SELECT 1 FROM sync_outbox WHERE entity_type = 'note' AND entity_id = notes.id),
                       deleted_at IS NOT NULL, purged_at IS NOT NULL
                FROM notes WHERE id = $id LIMIT 1;
                """;
            select.Parameters.AddWithValue("$id", id);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                local = new LocalNote(
                    reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    ParseTimestamp(reader.GetString(4)), reader.GetInt64(5) == 1,
                    reader.GetInt64(6) == 1, reader.GetInt64(7) == 1);
            }
        }

        if (revision is null && local is not null && local.UpdatedAt >= remoteUpdatedAt) return (false, false);

        var deletedAt = GetNullableTimestamp(fields, "deletedAt");
        var purgedAt = GetNullableTimestamp(fields, "purgedAt");
        var firstReconciliation = known is null && revision is not null && deletedAt is null && purgedAt is null;
        var conflict = local is { IsPurged: false } && (local.IsDirty || firstReconciliation && !local.IsDeleted) &&
            (local.Title != GetString(fields, "title") || local.BodyJson != GetString(fields, "bodyJson") ||
             local.BodyHtml != GetString(fields, "bodyHtml") || local.BodyText != GetString(fields, "bodyText"));
        if (conflict)
        {
            await using var versionCommand = connection.CreateCommand();
            versionCommand.Transaction = transaction;
            versionCommand.CommandText = """
                INSERT INTO note_versions (
                    id, note_id, version, body_json, title, created_at,
                    source_device_id, body_html, body_text, is_conflict)
                VALUES (
                    $id, $noteId,
                    COALESCE((SELECT MAX(version) + 1 FROM note_versions WHERE note_id = $noteId), 1),
                    $bodyJson, $title, $createdAt, $deviceId, $bodyHtml, $bodyText, 1);
                """;
            versionCommand.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            versionCommand.Parameters.AddWithValue("$noteId", id);
            versionCommand.Parameters.AddWithValue("$bodyJson", local!.BodyJson);
            versionCommand.Parameters.AddWithValue("$title", local.Title);
            versionCommand.Parameters.AddWithValue("$createdAt", local.UpdatedAt.ToString("O"));
            versionCommand.Parameters.AddWithValue("$deviceId", GetOptionalString(fields, "deviceId") ?? "remote");
            versionCommand.Parameters.AddWithValue("$bodyHtml", local.BodyHtml);
            versionCommand.Parameters.AddWithValue("$bodyText", local.BodyText);
            await versionCommand.ExecuteNonQueryAsync(cancellationToken);

            await NoteVersionRetention.TrimAsync(connection, transaction, id, cancellationToken);
        }

        await using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO notes (
                id, notebook_id, title, body_json, body_html, body_text, is_pinned,
                created_at, updated_at, deleted_at, version, sync_state,
                purged_at, sync_revision)
            VALUES (
                $id, $notebookId, $title, $bodyJson, $bodyHtml, $bodyText, $isPinned,
                $createdAt, $updatedAt, $deletedAt, $version, 'clean',
                $purgedAt, 1)
            ON CONFLICT(id) DO UPDATE SET
                notebook_id = excluded.notebook_id, title = excluded.title,
                body_json = excluded.body_json, body_html = excluded.body_html,
                body_text = excluded.body_text, is_pinned = excluded.is_pinned,
                updated_at = excluded.updated_at, deleted_at = excluded.deleted_at,
                version = excluded.version, sync_state = 'clean',
                purged_at = excluded.purged_at;
            DELETE FROM sync_outbox WHERE entity_type = 'note' AND entity_id = $id;
            """;
        var rawNotebookId = GetOptionalString(fields, "notebookId");
        object dbNotebookId = DBNull.Value;
        if (!string.IsNullOrWhiteSpace(rawNotebookId))
        {
            await using var checkNotebook = connection.CreateCommand();
            checkNotebook.Transaction = transaction;
            checkNotebook.CommandText = "SELECT COUNT(*) FROM notebooks WHERE id = $nbId;";
            checkNotebook.Parameters.AddWithValue("$nbId", rawNotebookId);
            var exists = Convert.ToInt64(await checkNotebook.ExecuteScalarAsync(cancellationToken)) > 0;
            if (exists)
            {
                dbNotebookId = rawNotebookId;
            }
            else
            {
                logger.Info($"Note '{id}' references non-existent notebook '{rawNotebookId}', falling back to null to preserve note integrity.");
            }
        }

        upsert.Parameters.AddWithValue("$id", id);
        upsert.Parameters.AddWithValue("$notebookId", dbNotebookId);
        upsert.Parameters.AddWithValue("$title", GetString(fields, "title"));
        upsert.Parameters.AddWithValue("$bodyJson", GetString(fields, "bodyJson"));
        upsert.Parameters.AddWithValue("$bodyHtml", GetString(fields, "bodyHtml"));
        upsert.Parameters.AddWithValue("$bodyText", GetString(fields, "bodyText"));
        upsert.Parameters.AddWithValue("$isPinned", GetBoolean(fields, "isPinned") ? 1 : 0);
        upsert.Parameters.AddWithValue("$createdAt", GetTimestamp(fields, "createdAt").ToString("O"));
        upsert.Parameters.AddWithValue("$updatedAt", remoteUpdatedAt.ToString("O"));
        upsert.Parameters.AddWithValue("$deletedAt", DbTimestamp(deletedAt));
        upsert.Parameters.AddWithValue("$version", GetInteger(fields, "version"));
        upsert.Parameters.AddWithValue("$purgedAt", DbTimestamp(purgedAt));
        await upsert.ExecuteNonQueryAsync(cancellationToken);

        if (fields.TryGetProperty("tags", out var tagsValue))
        {
            await using var deleteTags = connection.CreateCommand();
            deleteTags.Transaction = transaction;
            deleteTags.CommandText = "DELETE FROM note_tags WHERE note_id = $noteId;";
            deleteTags.Parameters.AddWithValue("$noteId", id);
            await deleteTags.ExecuteNonQueryAsync(cancellationToken);
            foreach (var tagName in GetStringArray(tagsValue))
            {
                await using var tagCommand = connection.CreateCommand();
                tagCommand.Transaction = transaction;
                tagCommand.CommandText = """
                    INSERT INTO tags (id, name, created_at)
                    VALUES ($id, $name, $createdAt)
                    ON CONFLICT(name) DO NOTHING;
                    INSERT INTO note_tags (note_id, tag_id, created_at)
                    SELECT $noteId, id, $createdAt FROM tags WHERE name = $name COLLATE NOCASE;
                    """;
                tagCommand.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
                tagCommand.Parameters.AddWithValue("$name", tagName);
                tagCommand.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
                tagCommand.Parameters.AddWithValue("$noteId", id);
                await tagCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        await RememberRevisionAsync(connection, transaction, "note", id, revision, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (true, conflict);
    }

    private async Task<int> ApplyAttachmentAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        JsonElement document,
        CancellationToken cancellationToken)
    {
        var id = DocumentId(document);
        var fields = document.GetProperty("fields");
        var relativePath = GetString(fields, "relativePath");
        var deletedAt = GetNullableTimestamp(fields, "deletedAt");
        var remoteUpdatedAt = GetTimestamp(fields, "updatedAt");
        var revision = GetDocumentRevision(document);
        await using (var guardConnection = await connectionFactory.OpenAsync(cancellationToken))
        using (var guard = guardConnection.CreateCommand())
        {
            guard.CommandText = "SELECT COUNT(*) FROM windows_only_notes WHERE id=$id;";
            guard.Parameters.AddWithValue("$id", GetString(fields, "noteId"));
            if (Convert.ToInt32(await guard.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                await ClearPendingAttachmentDownloadAsync(guardConnection, null, id, cancellationToken);
                return 0;
            }
        }
        await using (var localConnection = await connectionFactory.OpenAsync(cancellationToken))
        await using (var localCommand = localConnection.CreateCommand())
        {
            var known = await ReadRevisionAsync(localConnection, null, "attachment", id, cancellationToken);
            if (!AcceptsRevision(revision, known))
            {
                await ClearPendingAttachmentDownloadAsync(localConnection, null, id, cancellationToken);
                return 0;
            }
            localCommand.CommandText = """
                SELECT updated_at,
                       EXISTS(SELECT 1 FROM sync_outbox
                              WHERE entity_type = 'attachment' AND entity_id = $id)
                FROM attachments WHERE id = $id LIMIT 1;
                """;
            localCommand.Parameters.AddWithValue("$id", id);
            await using var localReader = await localCommand.ExecuteReaderAsync(cancellationToken);
            if (revision is null && await localReader.ReadAsync(cancellationToken) &&
                localReader.GetInt64(1) == 1 &&
                ParseTimestamp(localReader.GetString(0)) >= remoteUpdatedAt)
            {
                return 0;
            }
        }

        if (deletedAt is null)
        {
            var destination = ResolveAttachmentPath(relativePath);
            if (!await DownloadAttachmentAsync(
                configuration,
                session,
                GetString(fields, "cloudPath"),
                destination,
                GetInteger(fields, "size"),
                GetString(fields, "sha256"),
                cancellationToken))
            {
                EnsureCurrentSession(session, cancellationToken);
                await using var pendingConnection = await connectionFactory.OpenAsync(cancellationToken);
                await using var pendingTransaction = pendingConnection.BeginTransaction();
                await WriteMetadataAsync(pendingConnection, pendingTransaction, AttachmentDownloadKey(id),
                    document.GetRawText(), cancellationToken);
                await pendingTransaction.CommitAsync(cancellationToken);
                return 0;
            }
        }

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        EnsureCurrentSession(session, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO attachments (
                id, note_id, relative_path, cloud_path, mime_type, size,
                width, height, sha256, created_at, deleted_at, sync_state,
                updated_at, purged_at, sync_revision)
            VALUES (
                $id, $noteId, $relativePath, $cloudPath, $mimeType, $size,
                $width, $height, $sha256, $createdAt, $deletedAt, 'clean',
                $updatedAt, NULL, 1)
            ON CONFLICT(id) DO UPDATE SET
                note_id = excluded.note_id, relative_path = excluded.relative_path,
                cloud_path = excluded.cloud_path,
                mime_type = excluded.mime_type, size = excluded.size,
                width = excluded.width, height = excluded.height,
                sha256 = excluded.sha256, updated_at = excluded.updated_at,
                deleted_at = excluded.deleted_at, purged_at = NULL,
                sync_state = 'clean';
            DELETE FROM sync_outbox WHERE entity_type = 'attachment' AND entity_id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$noteId", GetString(fields, "noteId"));
        command.Parameters.AddWithValue("$relativePath", relativePath);
        command.Parameters.AddWithValue("$cloudPath", GetString(fields, "cloudPath"));
        command.Parameters.AddWithValue("$mimeType", GetString(fields, "mimeType"));
        command.Parameters.AddWithValue("$size", GetInteger(fields, "size"));
        command.Parameters.AddWithValue("$width", GetInteger(fields, "width"));
        command.Parameters.AddWithValue("$height", GetInteger(fields, "height"));
        command.Parameters.AddWithValue("$sha256", GetString(fields, "sha256"));
        command.Parameters.AddWithValue("$createdAt", GetTimestamp(fields, "createdAt").ToString("O"));
        command.Parameters.AddWithValue("$deletedAt", DbTimestamp(deletedAt));
        command.Parameters.AddWithValue("$updatedAt", remoteUpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await RememberRevisionAsync(connection, transaction, "attachment", id, revision, cancellationToken);
        await ClearPendingAttachmentDownloadAsync(connection, transaction, id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return 1;
    }

    private async Task<bool> DownloadAttachmentAsync(
        FirebaseConfiguration configuration,
        FirebaseSession session,
        string cloudPath,
        string destination,
        long expectedSize,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        var temporaryPath = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (File.Exists(destination) && new FileInfo(destination).Length == expectedSize &&
                string.Equals(await ComputeSha256Async(destination, cancellationToken), expectedHash,
                    StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.IsNullOrWhiteSpace(configuration.StorageBucket)) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var endpoint = $"https://firebasestorage.googleapis.com/v0/b/{Uri.EscapeDataString(configuration.StorageBucket)}/o/{Uri.EscapeDataString(cloudPath)}?alt=media";
            using var request = CreateAuthorizedRequest(HttpMethod.Get, endpoint, session.IdToken);
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                logger.Info($"Cloud Storage 未开启或云端附件不存在（{(int)response.StatusCode}）：{cloudPath}");
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                _ = await ReadSuccessfulJsonAsync(response, cancellationToken);
            }

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             81920,
                             useAsync: true))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            var actualSize = new FileInfo(temporaryPath).Length;
            var actualHash = await ComputeSha256Async(temporaryPath, cancellationToken);
            if (actualSize != expectedSize ||
                !string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("同步附件的大小或 SHA-256 校验失败。");
            }

            File.Move(temporaryPath, destination, overwrite: true);
            return true;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or TaskCanceledException)
        {
            logger.Error($"附件暂未下载，将重试：{cloudPath}", exception);
            return false;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal const string AttachmentDownloadPrefix = "pending_attachment_download:";

    private static string AttachmentDownloadKey(string id) => AttachmentDownloadPrefix + id;

    private async Task<Dictionary<string, JsonElement>> ReadPendingAttachmentDownloadsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM sync_metadata WHERE key GLOB $keys;";
        command.Parameters.AddWithValue("$keys", AttachmentDownloadPrefix + "*");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var documents = new Dictionary<string, JsonElement>();
        while (await reader.ReadAsync(cancellationToken))
        {
            using var document = JsonDocument.Parse(reader.GetString(0));
            var root = document.RootElement.Clone();
            documents[DocumentId(root)] = root;
        }
        return documents;
    }

    private static async Task ClearPendingAttachmentDownloadAsync(SqliteConnection connection, SqliteTransaction? transaction,
        string id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM sync_metadata WHERE key = $key;";
        command.Parameters.AddWithValue("$key", AttachmentDownloadKey(id));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<int> CountPendingDownloadsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sync_metadata WHERE key GLOB $keys;";
        command.Parameters.AddWithValue("$keys", AttachmentDownloadPrefix + "*");
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private async Task<(int Downloaded, int Pending)> RepairMissingAttachmentFilesAsync(
        FirebaseConfiguration configuration, FirebaseSession session, CancellationToken cancellationToken)
    {
        // Earlier builds could remember a cloud revision before its file became available.
        var missing = new List<(string Destination, string CloudPath, long Size, string Hash)>();
        await using (var connection = await connectionFactory.OpenAsync(cancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT a.relative_path, a.cloud_path, a.size, a.sha256 FROM attachments a
                WHERE a.deleted_at IS NULL AND a.purged_at IS NULL
                  AND substr(a.cloud_path, 1, length($owned)) = $owned
                  AND a.note_id NOT IN (SELECT id FROM windows_only_notes)
                  AND NOT EXISTS (SELECT 1 FROM sync_metadata WHERE key = $prefix || a.id);
                """;
            command.Parameters.AddWithValue("$owned", $"users/{session.UserId}/attachments/");
            command.Parameters.AddWithValue("$prefix", AttachmentDownloadPrefix);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var destination = ResolveAttachmentPath(reader.GetString(0));
                var size = reader.GetInt64(2);
                var file = new FileInfo(destination);
                if (!file.Exists || file.Length != size)
                    missing.Add((destination, reader.GetString(1), size, reader.GetString(3)));
            }
        }

        var downloaded = 0;
        foreach (var file in missing)
        {
            EnsureCurrentSession(session, cancellationToken);
            if (await DownloadAttachmentAsync(configuration, session, file.CloudPath, file.Destination,
                    file.Size, file.Hash, cancellationToken))
                downloaded++;
        }
        return (downloaded, missing.Count - downloaded);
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

    private async Task<int> CountPendingAttachmentsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sync_eligible_outbox WHERE entity_type = 'attachment';";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private async Task<IReadOnlyList<OutboxItem>> ListOutboxAsync(bool attachmentsOnly, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT queued.id, entity_type, entity_id, local_version, attempt_count, metadata.value
            FROM sync_eligible_outbox AS queued
            LEFT JOIN sync_metadata AS metadata
                ON metadata.key = 'server_document:' || queued.entity_type || ':' || queued.entity_id
            WHERE (entity_type = 'attachment') = $attachmentsOnly
              AND (next_attempt_at IS NULL OR next_attempt_at <= $now)
            ORDER BY CASE entity_type WHEN 'notebook' THEN 0 WHEN 'note' THEN 1 ELSE 2 END, queue_order
            LIMIT 200;
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$attachmentsOnly", attachmentsOnly);
        var items = new List<OutboxItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new OutboxItem(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetInt32(4),
                reader.IsDBNull(5) ? null : ServerRevision.FromStored(reader.GetString(5))));
        }
        return items;
    }

    private async Task CompleteOutboxAsync(
        OutboxItem item, CancellationToken cancellationToken, ServerRevision? revision = null, JsonObject? fields = null)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM sync_outbox
            WHERE id = $id AND local_version = $version;
            UPDATE notes SET sync_state = 'clean'
            WHERE id = $entityId AND sync_revision = $version
              AND $entityType = 'note'
              AND NOT EXISTS (
                  SELECT 1 FROM sync_outbox
                  WHERE entity_type = 'note' AND entity_id = $entityId
              );
            UPDATE attachments SET sync_state = 'clean'
            WHERE id = $entityId AND sync_revision = $version
              AND $entityType = 'attachment'
              AND NOT EXISTS (
                  SELECT 1 FROM sync_outbox
                  WHERE entity_type = 'attachment' AND entity_id = $entityId
              );
            """;
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$version", item.LocalVersion);
        command.Parameters.AddWithValue("$entityId", item.EntityId);
        command.Parameters.AddWithValue("$entityType", item.EntityType);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await RememberRevisionAsync(connection, transaction, item.EntityType, item.EntityId, revision, cancellationToken);
        if (item.EntityType == "notebook" && fields is not null)
        {
            var uploaded = ReadNotebookSyncFields(JsonSerializer.SerializeToElement(fields));
            await WriteMetadataAsync(connection, transaction, SqliteNotebookRepository.SyncBasePrefix + item.EntityId,
                JsonSerializer.Serialize(uploaded), cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task RecordOutboxFailureAsync(
        OutboxItem item,
        string error,
        CancellationToken cancellationToken)
    {
        var minutes = Math.Min(60, Math.Pow(2, Math.Min(item.AttemptCount, 5)));
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE sync_outbox
            SET attempt_count = attempt_count + 1,
                next_attempt_at = $nextAttemptAt,
                last_error = $lastError
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$nextAttemptAt", DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("O"));
        command.Parameters.AddWithValue("$lastError", error.Length > 1000 ? error[..1000] : error);
        command.Parameters.AddWithValue("$id", item.Id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task RemoveOutboxAsync(
        string entityType,
        string entityId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sync_outbox WHERE entity_type = $type AND entity_id = $id;";
        command.Parameters.AddWithValue("$type", entityType);
        command.Parameters.AddWithValue("$id", entityId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<DateTimeOffset?> GetLastPullAsync(
        string userId,
        string collection,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM sync_metadata WHERE key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", $"{PullCursorPrefix}:{userId}:{collection}");
        var value = (string?)await command.ExecuteScalarAsync(cancellationToken);
        return value is null ? null : ParseTimestamp(value);
    }

    private async Task AdvanceLastPullAsync(
        string userId,
        string collection,
        DateTimeOffset? value,
        CancellationToken cancellationToken)
    {
        if (value is null)
        {
            return;
        }

        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO sync_metadata (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", $"{PullCursorPrefix}:{userId}:{collection}");
        command.Parameters.AddWithValue("$value", value.Value.ToUniversalTime().ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> ReadMetadataAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string key, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT value FROM sync_metadata WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task WriteMetadataAsync(SqliteConnection connection, SqliteTransaction transaction,
        string key, string value, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO sync_metadata (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string RevisionKey(string entityType, string id) => $"server_document:{entityType}:{id}";

    private static async Task<ServerRevision?> ReadRevisionAsync(
        SqliteConnection connection, SqliteTransaction? transaction,
        string entityType, string id, CancellationToken cancellationToken)
    {
        var value = await ReadMetadataAsync(connection, transaction, RevisionKey(entityType, id), cancellationToken);
        return value is null ? null : ServerRevision.FromStored(value);
    }

    private static async Task RememberRevisionAsync(SqliteConnection connection, SqliteTransaction transaction,
        string entityType, string id, ServerRevision? revision, CancellationToken cancellationToken)
    {
        if (revision is null) return;
        if (AcceptsRevision(revision, await ReadRevisionAsync(connection, transaction, entityType, id, cancellationToken)))
            await WriteMetadataAsync(connection, transaction, RevisionKey(entityType, id), revision.Value.Stored, cancellationToken);
    }

    private static bool AcceptsRevision(ServerRevision? incoming, ServerRevision? known) =>
        known is null || incoming is { } candidate &&
        (candidate.Timestamp > known.Value.Timestamp ||
         candidate.Timestamp == known.Value.Timestamp && candidate.UpdateTime is not null && known.Value.UpdateTime is null);

    private async Task<string> GetDeviceIdAsync(CancellationToken cancellationToken)
    {
        const string key = "device_id";
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = "SELECT value FROM sync_metadata WHERE key = $key LIMIT 1;";
        select.Parameters.AddWithValue("$key", key);
        var existing = (string?)await select.ExecuteScalarAsync(cancellationToken);
        if (existing is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }

        var deviceId = Guid.NewGuid().ToString();
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO sync_metadata (key, value) VALUES ($key, $value);";
        insert.Parameters.AddWithValue("$key", key);
        insert.Parameters.AddWithValue("$value", deviceId);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return deviceId;
    }

    private async Task<IReadOnlyList<string>> ListTagNamesAsync(
        string noteId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.name FROM tags AS t
            INNER JOIN note_tags AS nt ON nt.tag_id = t.id
            WHERE nt.note_id = $noteId
            ORDER BY t.name COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$noteId", noteId);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    private string ResolveAttachmentPath(string relativePath)
    {
        var root = Path.GetFullPath(paths.AttachmentsDirectory) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(
            paths.AttachmentsDirectory,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("同步附件路径超出数据目录。");
        }
        return candidate;
    }

    private static HttpRequestMessage CreateAuthorizedRequest(
        HttpMethod method,
        string endpoint,
        string idToken)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", idToken);
        return request;
    }

    private static async Task<JsonDocument> ReadSuccessfulJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var message = payload;
            string? status = null;
            try
            {
                using var error = JsonDocument.Parse(payload);
                if (error.RootElement.ValueKind == JsonValueKind.Object &&
                    error.RootElement.TryGetProperty("error", out var details) && details.ValueKind == JsonValueKind.Object)
                {
                    if (details.TryGetProperty("message", out var detail) && detail.ValueKind == JsonValueKind.String)
                        message = detail.GetString() ?? payload;
                    if (details.TryGetProperty("status", out var code) && code.ValueKind == JsonValueKind.String)
                        status = code.GetString();
                }
            }
            catch (JsonException)
            {
            }
            throw new FirestoreRequestException(response.StatusCode, status, message);
        }
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
    }

    private static string FirestoreBase(FirebaseConfiguration configuration) =>
        $"https://firestore.googleapis.com/v1/projects/{Uri.EscapeDataString(configuration.ProjectId)}/databases/{Uri.EscapeDataString(configuration.DatabaseId)}";

    private static string CollectionName(string entityType) => entityType switch
    {
        "note" => "notes",
        "notebook" => "notebooks",
        "attachment" => "attachments",
        _ => throw new InvalidOperationException($"未知同步实体：{entityType}"),
    };

    private static string DocumentId(JsonElement document) =>
        document.GetProperty("name").GetString()!.Split('/')[^1];

    private static JsonObject StringValue(string value) => new() { ["stringValue"] = value };

    private static JsonObject NullableStringValue(string? value) => value is null
        ? new JsonObject { ["nullValue"] = null }
        : StringValue(value);

    private static JsonObject IntegerValue(long value) => new() { ["integerValue"] = value.ToString(CultureInfo.InvariantCulture) };

    private static JsonObject BooleanValue(bool value) => new() { ["booleanValue"] = value };

    private static JsonObject StringArrayValue(IEnumerable<string> values) => new()
    {
        ["arrayValue"] = new JsonObject
        {
            ["values"] = new JsonArray(values.Select(value => (JsonNode)StringValue(value)).ToArray()),
        },
    };

    private static JsonObject TimestampValue(DateTimeOffset value) =>
        new() { ["timestampValue"] = value.ToUniversalTime().ToString("O") };

    private static JsonObject NullableTimestampValue(DateTimeOffset? value) => value is null
        ? new JsonObject { ["nullValue"] = null }
        : TimestampValue(value.Value);

    private static string RequiredString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException($"Firebase 响应缺少 {property}。");

    private static long ParseLong(JsonElement element, string property) =>
        long.Parse(RequiredString(element, property), CultureInfo.InvariantCulture);

    private static string GetString(JsonElement fields, string name) =>
        fields.GetProperty(name).GetProperty("stringValue").GetString() ?? string.Empty;

    private static string? GetOptionalString(JsonElement fields, string name)
    {
        if (!fields.TryGetProperty(name, out var value) || value.TryGetProperty("nullValue", out _))
        {
            return null;
        }
        return value.TryGetProperty("stringValue", out var text) ? text.GetString() : null;
    }

    private static long GetInteger(JsonElement fields, string name)
    {
        var value = fields.GetProperty(name).GetProperty("integerValue");
        return value.ValueKind == JsonValueKind.String
            ? long.Parse(value.GetString()!, CultureInfo.InvariantCulture)
            : value.GetInt64();
    }

    private static bool GetBoolean(JsonElement fields, string name) =>
        fields.GetProperty(name).GetProperty("booleanValue").GetBoolean();

    private static IReadOnlyList<string> GetStringArray(JsonElement value)
    {
        if (!value.TryGetProperty("arrayValue", out var array) ||
            !array.TryGetProperty("values", out var values))
        {
            return [];
        }
        return values.EnumerateArray()
            .Select(item => item.GetProperty("stringValue").GetString() ?? string.Empty)
            .Where(item => item.Length > 0)
            .ToArray();
    }

    private static DateTimeOffset GetTimestamp(JsonElement fields, string name) =>
        ParseTimestamp(fields.GetProperty(name).GetProperty("timestampValue").GetString()!);

    private static DateTimeOffset? GetNullableTimestamp(JsonElement fields, string name)
    {
        if (!fields.TryGetProperty(name, out var value) || value.TryGetProperty("nullValue", out _))
        {
            return null;
        }
        return ParseTimestamp(value.GetProperty("timestampValue").GetString()!);
    }

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static DateTimeOffset? GetServerUpdatedAt(JsonElement document)
    {
        if (document.TryGetProperty("fields", out var fields) &&
            fields.TryGetProperty("serverUpdatedAt", out var serverValue) &&
            serverValue.TryGetProperty("timestampValue", out var serverTimestamp) &&
            serverTimestamp.ValueKind == JsonValueKind.String)
        {
            return ParseTimestamp(serverTimestamp.GetString()!);
        }

        return document.TryGetProperty("updateTime", out var updateTime) &&
               updateTime.ValueKind == JsonValueKind.String
            ? ParseTimestamp(updateTime.GetString()!)
            : null;
    }

    private static ServerRevision? GetDocumentRevision(JsonElement document)
    {
        if (document.TryGetProperty("updateTime", out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString() is { } timestamp)
            return new ServerRevision(timestamp, true);
        return GetServerUpdatedAt(document) is { } serverTime ? new ServerRevision(serverTime.ToString("O"), false) : null;
    }

    private static object DbTimestamp(DateTimeOffset? value) =>
        value is null ? DBNull.Value : value.Value.ToUniversalTime().ToString("O");

    private static object DbString(string? value) => value is null ? DBNull.Value : value;

    private static string Base64UrlEncode(byte[] input) =>
        Convert.ToBase64String(input)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private sealed record OutboxItem(
        string Id,
        string EntityType,
        string EntityId,
        long LocalVersion,
        int AttemptCount,
        ServerRevision? Revision);

    private sealed record QueryBatch(
        IReadOnlyList<JsonElement> Documents,
        DateTimeOffset? Cursor);

    private readonly record struct ServerRevision(string Value, bool IsUpdateTime)
    {
        private const string FieldPrefix = "field:";
        public DateTimeOffset Timestamp => ParseTimestamp(Value);
        public string? UpdateTime => IsUpdateTime ? Value : null;
        public string Stored => IsUpdateTime ? Value : FieldPrefix + Value;

        public static ServerRevision FromStored(string value) => value.StartsWith(FieldPrefix, StringComparison.Ordinal)
            ? new ServerRevision(value[FieldPrefix.Length..], false)
            : new ServerRevision(value, true);
    }

    private sealed class WorkspaceOwnerException(string message) : InvalidOperationException(message);

    private sealed class FirestoreRequestException(HttpStatusCode status, string? code, string message)
        : HttpRequestException($"Firebase 请求失败（{(int)status}）：{message}", null, status)
    {
        public bool IsWriteConflict => StatusCode == HttpStatusCode.PreconditionFailed ||
            code is "FAILED_PRECONDITION" or "ALREADY_EXISTS";

        public bool IsRejectedRefreshCredential => (StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) &&
            (IsCredentialRejection(code) || IsCredentialRejection(message.Split(':', 2)[0].Trim()));

        private static bool IsCredentialRejection(string? reason) =>
            reason is "TOKEN_EXPIRED" or "INVALID_REFRESH_TOKEN" or "USER_DISABLED" or "USER_NOT_FOUND";
    }

    private sealed record LocalNote(
        string Title,
        string BodyJson,
        string BodyHtml,
        string BodyText,
        DateTimeOffset UpdatedAt,
        bool IsDirty,
        bool IsDeleted,
        bool IsPurged);
}
