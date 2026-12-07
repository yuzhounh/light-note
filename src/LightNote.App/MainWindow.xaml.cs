using System.IO;
using Path = System.IO.Path;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Text.Json;
using System.ComponentModel;
using LightNote.Core.Abstractions;
using LightNote.Core.Models;
using LightNote.Infrastructure.Settings;
using LightNote.Infrastructure.Storage;
using Microsoft.Web.WebView2.Core;
using Button = System.Windows.Controls.Button;

namespace LightNote.App;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    public static readonly DependencyProperty IsSidebarContextTargetProperty = DependencyProperty.RegisterAttached(
        "IsSidebarContextTarget", typeof(bool), typeof(MainWindow), new PropertyMetadata(false));

    public static bool GetIsSidebarContextTarget(DependencyObject target) =>
        (bool)target.GetValue(IsSidebarContextTargetProperty);

    public static void SetIsSidebarContextTarget(DependencyObject target, bool value) =>
        target.SetValue(IsSidebarContextTargetProperty, value);

    private const string EditorHostName = "lightnote.editor";
    private const string AttachmentHostName = "lightnote.attachments";
    private readonly MainViewModel _viewModel;
    private readonly AppDataPaths _paths;
    private readonly IAppLogger _logger;
    private readonly IAttachmentService _attachmentService;
    private readonly IBackupService _backupService;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IDatabaseIntegrityChecker _integrityChecker;
    private readonly INoteExportService _exportService;
    private readonly INoteImportService _importService;
    private readonly IFirebaseSyncService _syncService;
    private readonly AppSettingsService _settingsService;
    private readonly ThemeService _themeService;
    private readonly SemaphoreSlim _editorTransitionGate = new(1, 1);
    private static readonly HttpClient AvatarHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly System.Windows.Threading.DispatcherTimer _syncTimer = new()
    {
        Interval = TimeSpan.FromMinutes(1),
    };
    /// <summary>保存笔记后稍作等待（期间继续输入会重新计时）再上传，避免等满一分钟的定时同步。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _postSaveSyncTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(350),
    };
    private DateTime _lastSyncStartedUtc = DateTime.MinValue;
    private readonly System.Windows.Threading.DispatcherTimer _layoutSaveTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(450),
    };
    private bool _editorReady;
    private bool _editorReportsPendingEdits;
    private long _pendingEditorRevision;
    private long _capturedEditorRevision;
    private string? _pendingFocusNoteId;
    private bool _allowClose;
    private bool _isExiting;
    private bool _closingInProgress;
    private bool _notebookDialogOpen;
    private bool _syncInProgress;
    private bool _syncAgain;
    private bool _attachmentSyncInProgress;
    private bool _attachmentSyncAgain;
    private CancellationTokenSource _backgroundSyncCancellation = new();
    private string _textSyncStatus = "文字待同步";
    private string? _attachmentSyncStatus;
    private bool _windowLoaded;
    private AppSettings _settings;

    public MainWindow(
        MainViewModel viewModel,
        AppDataPaths paths,
        IAppLogger logger,
        IAttachmentService attachmentService,
        IBackupService backupService,
        SqliteConnectionFactory connectionFactory,
        IDatabaseIntegrityChecker integrityChecker,
        INoteExportService exportService,
        INoteImportService importService,
        IFirebaseSyncService syncService,
        AppSettingsService settingsService,
        ThemeService themeService)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _paths = paths;
        _logger = logger;
        _attachmentService = attachmentService;
        _backupService = backupService;
        _connectionFactory = connectionFactory;
        _integrityChecker = integrityChecker;
        _exportService = exportService;
        _importService = importService;
        _syncService = syncService;
        _settingsService = settingsService;
        _themeService = themeService;
        _settings = settingsService.Load();
        AccountSettingsVersionText.Text = $"Light Note {typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "unknown"}";
        _viewModel.ConfigureNavigation(
            _settings.ShowRecentNavigation,
            _settings.ShowTrashNavigation,
            _settings.ShowUnfiledNavigation);
        _viewModel.ConfigureNoteSort(_settings.NoteSortByUpdated, _settings.NoteSortDescending);
        _viewModel.ConfigureSidebarExpansion(
            _settings.TagSectionExpanded, _settings.ExpandedNotebookGroupIds);
        _viewModel.SidebarExpansionChanged += OnSidebarExpansionChanged;
        ApplyNoteListDensity(_settings.NoteListDensity);
        ApplyWindowSettings();
        if (_syncService.CurrentAccount is { } cachedAccount)
        {
            UpdateAccountDisplay(cachedAccount);
        }
        else
        {
            UpdateAccountDisplay(null);
        }
        DataContext = viewModel;
        _viewModel.SelectedNoteChanged += OnSelectedNoteChanged;
        _viewModel.NewNoteCreated += (_, id) => _pendingFocusNoteId = id;
        _viewModel.NewNotebookRequested += OnNewNotebookRequested;
        Loaded += OnLoaded;
        Closing += OnClosing;
        SizeChanged += OnWindowLayoutChanged;
        LocationChanged += OnWindowLayoutChanged;
        StateChanged += OnWindowLayoutChanged;
        _layoutSaveTimer.Tick += (_, _) =>
        {
            _layoutSaveTimer.Stop();
            if (_windowLoaded && WindowState != WindowState.Minimized)
            {
                SaveWindowSettings();
            }
        };
        _syncTimer.Tick += async (_, _) => await RunSyncAsync(silent: true);
        // 笔记列表滚动到接近底部（或内容不足一屏）时自动加载下一批
        NoteListBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnNoteListScrollChanged));
        _postSaveSyncTimer.Tick += async (_, _) =>
        {
            _postSaveSyncTimer.Stop();
            await RunSyncAsync(silent: true);
        };
        _viewModel.NoteSaved += (_, _) =>
        {
            if (_syncService.CurrentAccount is not null)
            {
                _postSaveSyncTimer.Stop();
                _postSaveSyncTimer.Start();
            }
        };
        // 切回窗口时，如果距上次同步已超过 20 秒，立即同步一次，及时拿到其他设备的修改
        Activated += async (_, _) =>
        {
            if (_syncService.CurrentAccount is not null &&
                DateTime.UtcNow - _lastSyncStartedUtc > TimeSpan.FromSeconds(20))
            {
                await RunSyncAsync(silent: true);
            }
        };
        Closed += (_, _) =>
        {
            _backgroundSyncCancellation.Cancel();
            _syncTimer.Stop();
            _postSaveSyncTimer.Stop();
            _layoutSaveTimer.Stop();
            EditorWebView.Dispose();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        _windowLoaded = true;

        try
        {
            await _viewModel.InitializeAsync();
            await InitializeEditorAsync();
            await InitializeSyncAsync();
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to initialize the main window.", exception);
            _viewModel.EditorStatus = "初始化失败，请查看日志";
        }
    }

    private async Task InitializeEditorAsync()
    {
        _viewModel.EditorStatus = "正在启动 WebView2…";
        try
        {
            _ = CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            var choice = MessageDialog.Show(this,
                "Light Note 需要 Microsoft Edge WebView2 Runtime 才能显示编辑器。是否打开微软官方下载页？",
                "缺少 WebView2 Runtime",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (choice == MessageBoxResult.Yes)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "https://developer.microsoft.com/microsoft-edge/webview2/#download-section",
                    UseShellExecute = true,
                });
            }

            throw;
        }

        var environment = await CoreWebView2Environment.CreateAsync(
            userDataFolder: _paths.WebViewDataDirectory);
        EditorWebView.DefaultBackgroundColor = _themeService.IsDark
            ? System.Drawing.Color.FromArgb(32, 35, 40)
            : System.Drawing.Color.White;
        await EditorWebView.EnsureCoreWebView2Async(environment);
        EditorWebView.CoreWebView2.Profile.PreferredColorScheme = _themeService.IsDark
            ? CoreWebView2PreferredColorScheme.Dark
            : CoreWebView2PreferredColorScheme.Light;

        var editorDirectory = System.IO.Path.Combine(AppContext.BaseDirectory, "Editor");
        if (!System.IO.Directory.Exists(editorDirectory))
        {
            throw new System.IO.DirectoryNotFoundException($"Editor resources were not found: {editorDirectory}");
        }

        EditorWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            EditorHostName,
            editorDirectory,
            CoreWebView2HostResourceAccessKind.DenyCors);
        EditorWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
            AttachmentHostName,
            _paths.AttachmentsDirectory,
            CoreWebView2HostResourceAccessKind.DenyCors);
        EditorWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
        EditorWebView.CoreWebView2.NewWindowRequested += OnNewWindowRequested;
        EditorWebView.CoreWebView2.NavigationStarting += OnNavigationStarting;
        EditorContextMenu.Attach(EditorWebView, this, _paths, _logger, OpenUriInExternalBrowser);
        NoteFileController.Attach(EditorWebView, this, _paths, _attachmentService, _logger,
            () => _viewModel.SelectedNote?.Model.Id, () => _viewModel.IsEditorEnabled,
            refreshLocalScope: _viewModel.RefreshLocalScopeAsync);
        EditorWebView.CoreWebView2.NavigationCompleted += (_, args) =>
        {
            if (args.IsSuccess)
            {
                _logger.Info("Local editor resources loaded in WebView2.");
                PostEditorMessage(new { type = "theme.changed", payload = new { isDark = _themeService.IsDark } });
                PostEditorSettings();
            }
            else
            {
                _viewModel.EditorStatus = $"编辑器加载失败：{args.WebErrorStatus}";
                _logger.Error(
                    "WebView2 failed to load local editor resources.",
                    new InvalidOperationException(args.WebErrorStatus.ToString()));
            }
        };
        EditorWebView.Source = new Uri($"https://{EditorHostName}/index.html");
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            if (!message.RootElement.TryGetProperty("type", out var typeElement))
            {
                return;
            }

            switch (typeElement.GetString())
            {
                case "editor.ready":
                    _editorReady = true;
                    _pendingEditorRevision = 0;
                    _capturedEditorRevision = 0;
                    _editorReportsPendingEdits = message.RootElement.TryGetProperty("payload", out var editorCapabilities)
                        && ReadBoolean(editorCapabilities, "pendingEdits");
                    _viewModel.EditorStatus = "编辑器已就绪";
                    _logger.Info("WebView2 editor bridge is ready.");
                    SendSelectedNote();
                    break;
                case "note.loaded":
                    if (!_viewModel.HasUnsavedChanges)
                    {
                        _viewModel.EditorStatus = "本地数据已就绪";
                    }

                    if (_pendingFocusNoteId is not null &&
                        message.RootElement.TryGetProperty("payload", out var loadedPayload) &&
                        loadedPayload.TryGetProperty("id", out var loadedId) &&
                        loadedId.GetString() == _pendingFocusNoteId)
                    {
                        _pendingFocusNoteId = null;
                        FocusEditor("start");
                    }
                    break;
                case "note.editPending":
                    if (message.RootElement.TryGetProperty("payload", out var pendingEdit) &&
                        pendingEdit.TryGetProperty("revision", out var newRevision) && newRevision.TryGetInt64(out var revision))
                    {
                        _pendingEditorRevision = Math.Max(_pendingEditorRevision, revision);
                    }
                    break;
                case "note.changed":
                    HandleNoteChanged(message.RootElement);
                    break;
                case "editor.state":
                    HandleEditorState(message.RootElement);
                    break;
                case "editor.focusTitle":
                    TitleBox.Focus();
                    TitleBox.CaretIndex = TitleBox.Text.Length;
                    break;
                case "attachment.create":
                    await HandleAttachmentCreateAsync(message.RootElement);
                    break;
                case "clipboard.source.request":
                    HandleClipboardSourceRequest(message.RootElement);
                    break;
            }
        }
        catch (Exception exception)
        {
            _logger.Error("Invalid message received from the editor.", exception);
            _viewModel.EditorStatus = "编辑器消息解析失败";
        }
    }

    /// <summary>编辑器刚发生一次外部粘贴：后台读取剪贴板来源并回复给编辑器，不阻塞 UI。</summary>
    private async void HandleClipboardSourceRequest(JsonElement message)
    {
        try
        {
            if (!_settings.RecordPasteSource ||
                !message.TryGetProperty("payload", out var payload) ||
                !payload.TryGetProperty("requestId", out var requestId))
            {
                return;
            }

            var requestIdText = requestId.GetString();
            // 截图工具等会对剪贴板做延迟渲染，UI 线程直接读会被卡到对方响应为止。
            var source = await ClipboardSourceReader.TryReadInBackgroundAsync(TimeSpan.FromSeconds(2));
            PostEditorMessage(new
            {
                type = "clipboard.source",
                payload = new { requestId = requestIdText, label = source?.Label, url = source?.Url },
            });
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to read the clipboard source.", exception);
        }
    }

    private void SendSelectedNote()
    {
        var note = _viewModel.SelectedNote?.Model;
        if (!_editorReady || EditorWebView.CoreWebView2 is null)
        {
            return;
        }

        if (note is null)
        {
            EditorWebView.CoreWebView2.PostWebMessageAsJson("{\"type\":\"editor.clear\"}");
            return;
        }

        using var bodyJson = JsonDocument.Parse(note.BodyJson);
        var message = JsonSerializer.Serialize(new
        {
            type = "note.load",
            payload = new
            {
                id = note.Id,
                title = note.Title,
                json = bodyJson.RootElement,
                html = note.BodyHtml,
                text = note.BodyText,
                readOnly = note.DeletedAt is not null,
            },
        });
        EditorWebView.CoreWebView2.PostWebMessageAsJson(message);
    }

    private void HandleNoteChanged(JsonElement message)
    {
        if (!message.TryGetProperty("payload", out var payload))
        {
            return;
        }

        ApplyEditorPayload(payload);
    }

    private void ApplyEditorPayload(JsonElement payload)
    {
        if (payload.TryGetProperty("isDirty", out var isDirtyElement) && !isDirtyElement.GetBoolean())
        {
            return;
        }

        if (!payload.TryGetProperty("id", out var idElement) ||
            string.IsNullOrWhiteSpace(idElement.GetString()))
        {
            return;
        }

        var bodyJson = payload.TryGetProperty("json", out var jsonElement)
            ? jsonElement.GetRawText()
            : "{\"type\":\"doc\",\"content\":[]}";
        var bodyHtml = payload.TryGetProperty("html", out var htmlElement)
            ? htmlElement.GetString() ?? string.Empty
            : string.Empty;
        var bodyText = payload.TryGetProperty("text", out var textElement)
            ? textElement.GetString() ?? string.Empty
            : string.Empty;
        _viewModel.ApplyEditorChange(idElement.GetString()!, bodyJson, bodyHtml, bodyText);
        if (payload.TryGetProperty("revision", out var captured) && captured.TryGetInt64(out var revision))
        {
            _capturedEditorRevision = Math.Max(_capturedEditorRevision, revision);
        }
    }

    private async Task HandleAttachmentCreateAsync(JsonElement message)
    {
        if (!message.TryGetProperty("payload", out var payload))
        {
            return;
        }

        var requestId = payload.TryGetProperty("requestId", out var requestElement)
            ? requestElement.GetString() ?? string.Empty
            : string.Empty;
        var noteId = payload.TryGetProperty("noteId", out var noteElement)
            ? noteElement.GetString() ?? string.Empty
            : string.Empty;
        try
        {
            var fileName = payload.TryGetProperty("fileName", out var nameElement)
                ? nameElement.GetString() ?? "image"
                : "image";
            var mimeType = payload.TryGetProperty("mimeType", out var mimeElement)
                ? mimeElement.GetString() ?? "application/octet-stream"
                : "application/octet-stream";
            var base64 = payload.TryGetProperty("dataBase64", out var dataElement)
                ? dataElement.GetString() ?? string.Empty
                : string.Empty;
            if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(noteId) ||
                base64.Length == 0 || base64.Length > 28_000_000)
            {
                throw new System.IO.InvalidDataException("图片消息缺少必要内容或超过 20 MB 限制。");
            }

            var imported = await Task.Run(() => _attachmentService.ImportAsync(
                noteId,
                fileName,
                mimeType,
                Convert.FromBase64String(base64)));
            var escapedPath = string.Join(
                "/",
                imported.RelativePath.Split('/').Select(Uri.EscapeDataString));
            PostEditorMessage(new
            {
                type = "attachment.created",
                payload = new
                {
                    requestId,
                    noteId,
                    id = imported.Id,
                    url = $"https://{AttachmentHostName}/{escapedPath}",
                    width = imported.Width,
                    height = imported.Height,
                },
            });
            _viewModel.EditorStatus = "图片已保存到本地";
            _attachmentSyncAgain = true;
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to import an editor image.", exception);
            PostEditorMessage(new
            {
                type = "attachment.error",
                payload = new
                {
                    requestId,
                    message = exception is NotSupportedException or System.IO.InvalidDataException
                        ? exception.Message
                        : "图片保存失败，请查看日志。",
                },
            });
            _viewModel.EditorStatus = "图片保存失败";
        }
    }

    private void HandleEditorState(JsonElement message)
    {
        if (!message.TryGetProperty("payload", out var state))
        {
            return;
        }

        SetFormattingButtonState(BoldButton, ReadBoolean(state, "bold"));
        SetFormattingButtonState(ItalicButton, ReadBoolean(state, "italic"));
        SetFormattingButtonState(UnderlineButton, ReadBoolean(state, "underline"));
        SetFormattingButtonState(StrikeButton, ReadBoolean(state, "strike"));
        SetFormattingButtonState(HighlightButton, ReadBoolean(state, "highlight"));
        SetFormattingButtonState(BulletListButton, ReadBoolean(state, "bulletList"));
        SetFormattingButtonState(OrderedListButton, ReadBoolean(state, "orderedList"));

        var block = state.TryGetProperty("block", out var blockElement)
            ? blockElement.GetString()
            : "p";
        SetFormattingButtonState(ParagraphButton, block == "p");
        SetFormattingButtonState(Heading1Button, block == "h1");
        SetFormattingButtonState(Heading2Button, block == "h2");
        SetFormattingButtonState(QuoteButton, block == "blockquote");
        SetFormattingButtonState(CodeBlockButton, block == "pre");
    }

    private void OnEditorCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string command } || !_editorReady)
        {
            return;
        }

        if (command == "insertTable")
        {
            TableInsertPopup.Show((Button)sender, (rows, cols) =>
            {
                PostEditorMessage(new { type = "editor.command", payload = new { command, value = new { rows, cols } } });
                EditorWebView.Focus();
            });
            return;
        }
        PostEditorMessage(new { type = "editor.command", payload = new { command } });
        EditorWebView.Focus();
    }

    private void OnEditorFontFamilyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_editorReady || FontFamilyBox.SelectedItem is not ComboBoxItem { Tag: string fontFamily })
        {
            return;
        }

        PostEditorMessage(new
        {
            type = "editor.command",
            payload = new { command = "fontFamily", value = fontFamily },
        });
    }

    private void OnEditorFontSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_editorReady || FontSizeBox.SelectedItem is not ComboBoxItem { Tag: string fontSize })
        {
            return;
        }

        PostEditorMessage(new
        {
            type = "editor.command",
            payload = new { command = "fontSize", value = fontSize },
        });
    }

    // Picking a font or size returns the keyboard to the text, so typing does not change the font.
    private void OnEditorToolbarDropDownClosed(object? sender, EventArgs e)
    {
        if (_editorReady && _viewModel.IsEditorEnabled)
        {
            FocusEditor(null);
        }
    }

    private void PostEditorMessage(object message)
    {
        EditorWebView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void OnTitlePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed)
        {
            return;
        }

        if ((e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None) || e.Key == Key.Enter)
        {
            e.Handled = true;
            FocusEditor();
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        OpenUriInExternalBrowser(e.Uri);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Uri) ||
            e.Uri.StartsWith($"https://{EditorHostName}/", StringComparison.OrdinalIgnoreCase) ||
            e.Uri.StartsWith($"https://{AttachmentHostName}/", StringComparison.OrdinalIgnoreCase) ||
            e.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        e.Cancel = true;
        OpenUriInExternalBrowser(e.Uri);
    }

    private void OpenUriInExternalBrowser(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var target) ||
            target.Scheme is not ("http" or "https" or "mailto"))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = uri,
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            _logger.Error($"Failed to open external link: {uri}", exception);
        }
    }

    public async void FocusEditor(string? position = "start")
    {
        EditorWebView.Focus();
        if (!_editorReady || EditorWebView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var script = string.IsNullOrWhiteSpace(position)
                ? "window.lightNoteEditor ? window.lightNoteEditor.focus() : (document.querySelector('.ProseMirror')?.focus())"
                : $"window.lightNoteEditor ? window.lightNoteEditor.focus('{position}') : (document.querySelector('.ProseMirror')?.focus())";
            await EditorWebView.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to focus editor via script.", exception);
        }
    }

    private void SetFormattingButtonState(Button button, bool isActive)
    {
        if (isActive)
        {
            button.SetResourceReference(Control.BackgroundProperty, "ToolbarActiveBackgroundBrush");
            button.SetResourceReference(Control.ForegroundProperty, "ToolbarActiveForegroundBrush");
            button.SetResourceReference(Control.BorderBrushProperty, "ToolbarActiveBorderBrush");
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.SetResourceReference(Control.ForegroundProperty, "TextBrush");
            button.BorderBrush = Brushes.Transparent;
        }
    }

    private static bool ReadBoolean(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property) &&
        property.ValueKind is JsonValueKind.True;

    private async void OnSelectedNoteChanged(object? sender, EventArgs e)
    {
        var requestedNoteId = _viewModel.SelectedNote?.Model.Id;
        await _editorTransitionGate.WaitAsync();
        try
        {
            await CaptureEditorSnapshotAsync();
            if (_viewModel.SelectedNote?.Model.Id == requestedNoteId)
            {
                SendSelectedNote();
            }
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to switch the editor note.", exception);
            _viewModel.EditorStatus = "切换笔记失败，请查看日志";
        }
        finally
        {
            _editorTransitionGate.Release();
        }
    }

    private async Task CaptureEditorSnapshotAsync()
    {
        if (!_editorReady || EditorWebView.CoreWebView2 is null)
        {
            return;
        }

        var result = await EditorWebView.CoreWebView2.ExecuteScriptAsync(
            "window.lightNoteEditor ? window.lightNoteEditor.getSnapshot() : null");
        if (string.IsNullOrWhiteSpace(result) || result == "null")
        {
            return;
        }

        using var snapshot = JsonDocument.Parse(result);
        if (snapshot.RootElement.ValueKind == JsonValueKind.Object)
        {
            ApplyEditorPayload(snapshot.RootElement);
        }
    }

    public void ExitApplication()
    {
        _isExiting = true;
        _allowClose = false;
        Close();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        if (_closingInProgress)
        {
            return;
        }

        if (!_isExiting)
        {
            Hide();
            try
            {
                await CaptureEditorSnapshotAsync();
                await _viewModel.FlushAllAsync();
                SaveWindowSettings();
            }
            catch (Exception ex)
            {
                _logger.Error("Failed while flushing on minimize to tray.", ex);
            }
            return;
        }

        _closingInProgress = true;
        try
        {
            await CaptureEditorSnapshotAsync();
            var saved = await _viewModel.FlushAllAsync();
            if (!saved)
            {
                var choice = MessageDialog.Show(
                    "仍有内容未能保存。是否放弃未保存内容并退出？",
                    "Light Note",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (choice != MessageBoxResult.Yes)
                {
                    _isExiting = false;
                    return;
                }
            }

            SaveWindowSettings();
            _allowClose = true;
            // 不能在 Closing 回调内直接 Close()：此时窗口仍处于“正在关闭”状态，
            // VerifyNotClosing 会抛 InvalidOperationException。托盘启动、从未显示过的实例
            // 因为两个 await 都同步返回，必然走到这里，退出会失败并弹“退出前保存失败”。
            // 先让本次 Closing 返回，再由 Dispatcher 在本次事件处理完后走正常关闭。
            _ = Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    Close();
                    System.Windows.Application.Current.Shutdown();
                }),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed while saving before exit.", exception);
            MessageDialog.Show(
                "退出前保存失败，Light Note 将保持打开。详情已写入日志。",
                "Light Note",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _closingInProgress = false;
        }
    }

    private async void OnNewNotebookClick(object sender, RoutedEventArgs e) =>
        await ShowNewNotebookDialogAsync();

    private async void OnNewNotebookGroupClick(object sender, RoutedEventArgs e) =>
        await ShowNewNotebookGroupDialogAsync();

    private void OnAccountButtonClick(object sender, RoutedEventArgs e)
    {
        ConfigureAccountPopup();
        var leftInset = SidebarFooter.TranslatePoint(new Point(0, 0), SidebarPanel).X;
        AccountPopupCard.Width = Math.Max(0, SidebarPanel.ActualWidth - (leftInset * 2));
        AccountPopup.IsOpen = true;
    }

    private void ConfigureAccountPopup()
    {
        var account = _syncService.CurrentAccount;
        var isSignedIn = account is not null;

        if (isSignedIn && account is not null)
        {
            var displayName = !string.IsNullOrWhiteSpace(account.DisplayName)
                ? account.DisplayName
                : account.Email.Split('@')[0];

            AccountPopupDisplayNameText.Text = displayName;
            AccountPopupEmailText.Text = account.Email;
            AccountPrimaryText.Text = "立即同步";
            AccountPopupSignOutButton.Visibility = Visibility.Visible;
            AccountSignOutSeparator.Visibility = Visibility.Visible;
            AccountPopupSyncCard.Visibility = Visibility.Visible;

            var result = _syncService.LastSyncResult;
            if (result is not null)
            {
                AccountPopupSyncStatsText.Text = $"已同步： 上传 {result.Uploaded}，更新 {result.Downloaded}";
                AccountPopupLastSyncTimeText.Text = $"上次同步： {result.CompletedAt.ToLocalTime():HH:mm:ss}";
            }
            else
            {
                AccountPopupSyncStatsText.Text = "已就绪";
                AccountPopupLastSyncTimeText.Text = "上次同步： 尚未同步";
            }
        }
        else
        {
            AccountPopupDisplayNameText.Text = "Google 账户";
            AccountPopupEmailText.Text = "登录后可在设备之间同步笔记";
            AccountPrimaryText.Text = "Google 登录";
            AccountPopupSignOutButton.Visibility = Visibility.Collapsed;
            AccountSignOutSeparator.Visibility = Visibility.Collapsed;
            AccountPopupSyncCard.Visibility = Visibility.Collapsed;
        }

        UpdateAvatarImages(account);
        AutoStartCheckMark.Visibility = StartupRegistrationService.IsEnabled() ? Visibility.Visible : Visibility.Collapsed;
        AccountSettingsVersionText.Text = $"v{GetType().Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";
        UpdateThemeMenu();
    }

    private bool _avatarRefreshedThisSession;

    private void UpdateAvatarImages(FirebaseAccount? account)
    {
        var avatarCachePath = Path.Combine(_paths.RootDirectory, "avatar_cache.jpg");

        if (account is null)
        {
            SidebarAvatarImage.Source = null;
            SidebarAvatarInitial.Text = "G";
            SidebarAvatarInitial.Visibility = Visibility.Visible;
            AccountPopupAvatarImage.Source = null;
            AccountPopupAvatarInitial.Text = "G";
            AccountPopupAvatarInitial.Visibility = Visibility.Visible;
            return;
        }

        var initial = !string.IsNullOrWhiteSpace(account.DisplayName)
            ? account.DisplayName.Trim()[0].ToString().ToUpperInvariant()
            : account.Email[0].ToString().ToUpperInvariant();

        SidebarAvatarInitial.Text = initial;
        AccountPopupAvatarInitial.Text = initial;

        // 1. If a local cached avatar image exists, load it immediately from disk.
        if (File.Exists(avatarCachePath))
        {
            try
            {
                var bitmap = LoadBitmapFromPath(avatarCachePath);
                if (bitmap is not null)
                {
                    SidebarAvatarImage.Source = bitmap;
                    AccountPopupAvatarImage.Source = bitmap;
                    SidebarAvatarInitial.Visibility = Visibility.Collapsed;
                    AccountPopupAvatarInitial.Visibility = Visibility.Collapsed;

                    // Silent background refresh once per session if photo URL is present
                    if (!_avatarRefreshedThisSession &&
                        !string.IsNullOrWhiteSpace(account.PhotoUrl) &&
                        Uri.TryCreate(account.PhotoUrl, UriKind.Absolute, out var photoUri))
                    {
                        _avatarRefreshedThisSession = true;
                        _ = DownloadAndCacheAvatarAsync(photoUri, avatarCachePath, initial, updateUi: false);
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.Info($"Failed to load cached avatar: {ex.Message}");
            }
        }

        // 2. If user has a PhotoUrl, keep initials collapsed (do not show transitional letter)
        // and fetch photo in background.
        if (!string.IsNullOrWhiteSpace(account.PhotoUrl) &&
            Uri.TryCreate(account.PhotoUrl, UriKind.Absolute, out var newPhotoUri))
        {
            SidebarAvatarInitial.Visibility = Visibility.Collapsed;
            AccountPopupAvatarInitial.Visibility = Visibility.Collapsed;
            _avatarRefreshedThisSession = true;
            _ = DownloadAndCacheAvatarAsync(newPhotoUri, avatarCachePath, initial, updateUi: true);
            return;
        }

        // 3. Fallback: Only show initial if user has no photo URL
        SidebarAvatarImage.Source = null;
        AccountPopupAvatarImage.Source = null;
        SidebarAvatarInitial.Visibility = Visibility.Visible;
        AccountPopupAvatarInitial.Visibility = Visibility.Visible;
    }

    private static BitmapImage? LoadBitmapFromPath(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0)
        {
            return null;
        }

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = new MemoryStream(bytes);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private async Task DownloadAndCacheAvatarAsync(Uri photoUri, string cachePath, string fallbackInitial, bool updateUi)
    {
        try
        {
            var bytes = await AvatarHttpClient.GetByteArrayAsync(photoUri);
            if (bytes.Length > 0)
            {
                if (File.Exists(cachePath))
                {
                    try
                    {
                        var existingBytes = await File.ReadAllBytesAsync(cachePath);
                        if (bytes.AsSpan().SequenceEqual(existingBytes))
                        {
                            return;
                        }
                    }
                    catch
                    {
                        // Proceed to overwrite
                    }
                }

                var tempPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(tempPath, bytes);
                File.Move(tempPath, cachePath, overwrite: true);

                await Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        var bitmap = LoadBitmapFromPath(cachePath);
                        if (bitmap is not null)
                        {
                            SidebarAvatarImage.Source = bitmap;
                            AccountPopupAvatarImage.Source = bitmap;
                            SidebarAvatarInitial.Visibility = Visibility.Collapsed;
                            AccountPopupAvatarInitial.Visibility = Visibility.Collapsed;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Info($"Failed to decode updated avatar: {ex.Message}");
                    }
                });
                return;
            }
        }
        catch (Exception ex)
        {
            _logger.Info($"Failed to download user avatar image: {ex.Message}");
        }

        if (updateUi)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (SidebarAvatarImage.Source is null)
                {
                    SidebarAvatarInitial.Text = fallbackInitial;
                    SidebarAvatarInitial.Visibility = Visibility.Visible;
                    AccountPopupAvatarInitial.Text = fallbackInitial;
                    AccountPopupAvatarInitial.Visibility = Visibility.Visible;
                }
            });
        }
    }

    private void OnAccountPopupPrimaryClick(object sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = false;
        OnSyncClick(sender, e);
    }

    private void OnAccountPopupImportClick(object sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = false;
        OnImportClick(sender, e);
    }

    private void OnAccountPopupExportClick(object sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = false;
        OnExportNoteClick(sender, e);
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        var current = StartupRegistrationService.IsEnabled();
        StartupRegistrationService.SetEnabled(!current);
        AutoStartCheckMark.Visibility = !current ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnAccountPopupSignOutClick(object sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = false;
        OnSignOutClick(sender, e);
    }

    private void OnAccountPopupSettingsClick(object sender, RoutedEventArgs e)
    {
        AccountPopup.IsOpen = false;
        OpenSettings(SettingsSection.General);
    }

    private void OnThemeModeClick(object sender, RoutedEventArgs e)
    {
        UpdateThemeMenu();
        AccountThemeMenu.PlacementTarget = ThemeModeButton;
        AccountThemeMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
        AccountThemeMenu.IsOpen = true;
    }

    private void UpdateThemeMenu()
    {
        AccountThemeCurrentText.Text = _settings.Theme switch
        {
            "light" => "浅色",
            "dark" => "深色",
            _ => "系统",
        };
        ThemeSystemMenuItem.IsChecked = _settings.Theme == "system";
        ThemeLightMenuItem.IsChecked = _settings.Theme == "light";
        ThemeDarkMenuItem.IsChecked = _settings.Theme == "dark";
    }

    private void OnAccountThemeOptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string theme } || theme == _settings.Theme)
        {
            return;
        }

        try
        {
            _settings = _settings with { Theme = theme };
            _settingsService.Save(_settings);
            ApplyTheme();
            UpdateThemeMenu();
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to save the color mode.", exception);
            MessageDialog.Show(this, $"外观主题未能保存：{exception.Message}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnSidebarContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu)
        {
            UpdateSidebarContextMenuChecks(menu);
        }
    }

    private void OnSidebarContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        ContextMenu? menu = null;
        FrameworkElement target = SidebarPanel;
        var source = e.OriginalSource as DependencyObject;
        while (source is not null && source != SidebarPanel)
        {
            // Preserve native text editing and menus inside the account popup; scrollbars have no actions.
            if (source is System.Windows.Controls.Primitives.TextBoxBase or
                System.Windows.Controls.Primitives.ScrollBar || source == AccountPopupCard)
            {
                e.Handled = source is not System.Windows.Controls.Primitives.TextBoxBase;
                return;
            }

            if (source is ListBoxItem { DataContext: NotebookListItem item } row)
            {
                target = row;
                menu = CreateNotebookContextMenu(item);
                break;
            }

            if (source is Button button)
            {
                if (button != SidebarSettingsButton && button != AccountButton)
                {
                    // The account popup's theme selector owns its own menu.
                    e.Handled = button.ContextMenu is null;
                    return;
                }
                target = button;
                menu = new ContextMenu();
                if (button == SidebarSettingsButton)
                {
                    menu.Items.Add(CreateNotebookMenuItem("打开设置", null, OnSettingsClick));
                }
                else if (button == AccountButton)
                {
                    menu.Items.Add(CreateNotebookMenuItem(
                        _syncService.CurrentAccount is null ? "Google 登录" : "立即同步", null, OnAccountPopupPrimaryClick));
                    ((MenuItem)menu.Items[0]).IsEnabled = !_syncInProgress;
                    if (_syncService.CurrentAccount is not null)
                    {
                        menu.Items.Add(new Separator());
                        var signOut = CreateNotebookMenuItem("退出登录", null, OnAccountPopupSignOutClick);
                        signOut.IsEnabled = !_syncInProgress;
                        menu.Items.Add(signOut);
                    }
                }
                break;
            }

            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        // Suppress the inherited background menu for every object, including objects without actions.
        e.Handled = true;
        menu ??= target == SidebarPanel ? SidebarPanel.ContextMenu : null;
        if (menu is null || menu.Items.Count == 0)
        {
            return;
        }

        target.ContextMenu = menu;
        menu.PlacementTarget = target;
        menu.Placement = e.CursorLeft < 0
            ? System.Windows.Controls.Primitives.PlacementMode.Bottom
            : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        if (target is ListBoxItem)
        {
            SetIsSidebarContextTarget(target, true);
            menu.Closed += (_, _) => SetIsSidebarContextTarget(target, false);
        }
        menu.IsOpen = true;
    }

    private void UpdateSidebarContextMenuChecks(ItemsControl menu)
    {
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            UpdateSidebarContextMenuChecks(item);
            item.IsChecked = item.Tag?.ToString() switch
            {
                "navigation:recent" => _settings.ShowRecentNavigation,
                "navigation:trash" => _settings.ShowTrashNavigation,
                "navigation:unfiled" => _settings.ShowUnfiledNavigation,
                _ => false,
            };
        }
    }

    private async void OnNavigationMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag } item)
        {
            return;
        }

        _settings = tag switch
        {
            "navigation:recent" => _settings with { ShowRecentNavigation = item.IsChecked },
            "navigation:trash" => _settings with { ShowTrashNavigation = item.IsChecked },
            "navigation:unfiled" => _settings with { ShowUnfiledNavigation = item.IsChecked },
            _ => _settings,
        };

        try
        {
            _settingsService.Save(_settings);
            await _viewModel.UpdateNavigationAsync(
                _settings.ShowRecentNavigation,
                _settings.ShowTrashNavigation,
                _settings.ShowUnfiledNavigation);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to update sidebar navigation.", exception);
            MessageDialog.Show(this, "无法更新导航显示设置，请查看日志。", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnPaneSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        QueueLayoutSave();

    private bool _isCompactMode;
    private double _savedNotebookWidth = 220;

    private void UpdateCompactMode()
    {
        if (!_windowLoaded || WindowState == WindowState.Minimized) return;

        if (ActualWidth < 740)
        {
            if (!_isCompactMode)
            {
                _isCompactMode = true;
                if (NotebookColumn.ActualWidth > 50)
                {
                    _savedNotebookWidth = NotebookColumn.ActualWidth;
                }
                NotebookColumn.MinWidth = 0;
                NotebookColumn.Width = new GridLength(0);
                NotebookSplitterColumn.Width = new GridLength(0);
                NotebookSplitter.Visibility = Visibility.Collapsed;
                SidebarPanel.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            if (_isCompactMode)
            {
                _isCompactMode = false;
                NotebookColumn.MinWidth = 170;
                NotebookColumn.Width = new GridLength(_savedNotebookWidth > 50 ? _savedNotebookWidth : 220);
                NotebookSplitterColumn.Width = new GridLength(7);
                NotebookSplitter.Visibility = Visibility.Visible;
                SidebarPanel.Visibility = Visibility.Visible;
            }
        }
    }

    private void OnWindowLayoutChanged(object? sender, EventArgs e)
    {
        UpdateCompactMode();
        QueueLayoutSave();
    }

    private void QueueLayoutSave()
    {
        if (!_windowLoaded)
        {
            return;
        }

        _layoutSaveTimer.Stop();
        _layoutSaveTimer.Start();
    }

    private void OnNotePreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item)
        {
            if (!item.IsSelected)
            {
                NoteListBox.SelectedItems.Clear();
                item.IsSelected = true;
            }

            item.Focus();
            item.ContextMenu ??= CreateNoteContextMenu();
        }
    }

    private void OnNotebookPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Opening a menu must not select a different notebook or switch the editor.
        // ContextMenuOpening handles both the subsequent right-button release and keyboard invocation.
        e.Handled = true;
    }

    private Point _noteDragStartPoint;
    private bool _isNoteDragging;
    private Point _notebookDragStartPoint;
    private bool _isNotebookDragging;
    private ListBoxItem? _notebookRowClickCandidate;
    private ListBoxItem? _lastDropTargetItem;

    private ListBoxItem? _collapseSelectionItem;

    private void OnNotePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _noteDragStartPoint = e.GetPosition(this);
        _isNoteDragging = false;
        _collapseSelectionItem = null;

        // 在已多选的笔记上按下（不带 Ctrl/Shift）时先保留选区，以便整批拖动；
        // 若松开前没有拖动，再收缩为只选这一篇。
        if (sender is ListBoxItem { IsSelected: true } item &&
            NoteListBox.SelectedItems.Count > 1 &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.None)
        {
            _collapseSelectionItem = item;
            item.Focus();
            e.Handled = true;
        }
    }

    private void OnNotePreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && item == _collapseSelectionItem)
        {
            _collapseSelectionItem = null;
            NoteListBox.SelectedItems.Clear();
            item.IsSelected = true;
        }
    }

    private void OnNoteListOptionsClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = NoteListOptionsButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        menu.Items.Add(CreateOptionHeader("排序依据"));
        menu.Items.Add(CreateOptionItem("创建时间", !_settings.NoteSortByUpdated,
            async () => await ApplyNoteSortAsync(byUpdated: false, _settings.NoteSortDescending)));
        menu.Items.Add(CreateOptionItem("修改时间", _settings.NoteSortByUpdated,
            async () => await ApplyNoteSortAsync(byUpdated: true, _settings.NoteSortDescending)));
        menu.Items.Add(CreateOptionItem("逆序", _settings.NoteSortDescending,
            async () => await ApplyNoteSortAsync(_settings.NoteSortByUpdated, !_settings.NoteSortDescending)));
        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuSeparatorStyle") });
        menu.Items.Add(CreateOptionHeader("卡片密度"));
        menu.Items.Add(CreateOptionItem("紧凑", _settings.NoteListDensity == "compact",
            () => SetNoteListDensity("compact")));
        menu.Items.Add(CreateOptionItem("舒适", _settings.NoteListDensity == "comfortable",
            () => SetNoteListDensity("comfortable")));
        menu.Items.Add(CreateOptionItem("宽松", _settings.NoteListDensity == "spacious",
            () => SetNoteListDensity("spacious")));
        menu.IsOpen = true;
    }

    private static MenuItem CreateOptionHeader(string text) =>
        new() { Header = text, IsEnabled = false, FontWeight = FontWeights.SemiBold };

    private static MenuItem CreateOptionItem(string header, bool isChecked, Action onClick)
    {
        var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = isChecked };
        item.Click += (_, _) => onClick();
        return item;
    }

    private async Task ApplyNoteSortAsync(bool byUpdated, bool descending)
    {
        _settings = _settings with { NoteSortByUpdated = byUpdated, NoteSortDescending = descending };
        _settingsService.Save(_settings);
        try
        {
            await _viewModel.ChangeNoteSortAsync(byUpdated, descending);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to change note sort order.", exception);
            MessageDialog.Show("无法更改排序方式，请查看日志。", "Light Note", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetNoteListDensity(string density)
    {
        _settings = _settings with { NoteListDensity = density };
        _settingsService.Save(_settings);
        ApplyNoteListDensity(density);
    }

    private static void ApplyNoteListDensity(string density)
    {
        // (卡片上下内边距, 标题到摘要, 摘要到日期行, 摘要行高, 缩略图边长)
        var (padding, summaryGap, footerGap, lineHeight, thumb) = density switch
        {
            "compact" => (8d, 3d, 4d, 17d, 56d),
            "spacious" => (16d, 8d, 12d, 22d, 88d),
            _ => (12d, 6d, 8d, 20d, 72d),
        };
        var resources = Application.Current.Resources;
        resources["NoteCardPadding"] = new Thickness(10, padding, 10, padding);
        resources["NoteSummaryMargin"] = new Thickness(0, summaryGap, 0, 0);
        resources["NoteFooterMargin"] = new Thickness(0, footerGap, 0, 0);
        resources["NoteSummaryLineHeight"] = lineHeight;
        resources["NoteSummaryMaxHeight"] = lineHeight * 2;
        resources["NoteThumbSize"] = thumb;
    }

    private List<string> GetSelectedNoteIds() =>
        NoteListBox.SelectedItems
            .OfType<NoteListItem>()
            .Select(note => note.Model.Id)
            .ToList();

    private void OnNoteListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var count = NoteListBox.SelectedItems.Count;
        if (count > 1)
        {
            _viewModel.EditorStatus = $"已选择 {count} 篇笔记";
        }
    }

    private async void OnNoteListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && NoteListBox.SelectedItems.Count > 1)
        {
            var primary = _viewModel.SelectedNote;
            NoteListBox.SelectedItems.Clear();
            if (primary is not null)
            {
                NoteListBox.SelectedItem = primary;
            }

            e.Handled = true;
            return;
        }

        if (e.Key != Key.Delete || NoteListBox.SelectedItems.Count == 0)
        {
            return;
        }

        e.Handled = true;
        if (_viewModel.IsTrashSelected)
        {
            await PermanentlyDeleteSelectedNotesAsync();
        }
        else
        {
            await _viewModel.DeleteNotesAsync(GetSelectedNoteIds());
        }
    }

    private void OnNotePreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _isNoteDragging)
        {
            return;
        }

        var currentPoint = e.GetPosition(this);
        var diff = _noteDragStartPoint - currentPoint;
        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            if (sender is ListBoxItem item && item.DataContext is NoteListItem noteItem)
            {
                _isNoteDragging = true;
                _collapseSelectionItem = null;
                try
                {
                    var dragIds = NoteListBox.SelectedItems.Contains(noteItem)
                        ? GetSelectedNoteIds()
                        : [noteItem.Model.Id];
                    var data = new DataObject("LightNote.NoteId", noteItem.Model.Id);
                    data.SetData("LightNote.NoteIds", dragIds.ToArray());
                    data.SetData("LightNote.NoteTitle", noteItem.Title);
                    DragDrop.DoDragDrop(item, data, DragDropEffects.Move);
                }
                finally
                {
                    _isNoteDragging = false;
                    ClearDropIndicators();
                }
            }
        }
    }

    private void OnNotebookPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _notebookRowClickCandidate = null;
        if (sender is ListBoxItem { DataContext: NotebookListItem { Kind: NotebookKind.TagRoot } header })
        {
            _viewModel.ToggleSidebarExpansion(header);
            e.Handled = true;
            return;
        }
        _notebookDragStartPoint = e.GetPosition(this);
        _isNotebookDragging = false;
        if (sender is ListBoxItem { DataContext: NotebookListItem { CanExpand: true } } row
            && e.ClickCount <= 1 && !HasSidebarButtonAncestor(e.OriginalSource as DependencyObject))
            _notebookRowClickCandidate = row;
    }

    private static bool HasSidebarButtonAncestor(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is Button) return true;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void OnNotebookMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var candidate = _notebookRowClickCandidate;
        _notebookRowClickCandidate = null;
        var distance = e.GetPosition(this) - _notebookDragStartPoint;
        if (ReferenceEquals(sender, candidate) && !_isNotebookDragging &&
            Math.Abs(distance.X) <= SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(distance.Y) <= SystemParameters.MinimumVerticalDragDistance &&
            candidate?.DataContext is NotebookListItem item)
        {
            _viewModel.ToggleSidebarExpansion(item);
            e.Handled = true;
        }
    }

    private void OnSidebarExpansionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: NotebookListItem item })
        {
            _viewModel.ToggleSidebarExpansion(item);
            e.Handled = true;
        }
    }

    private void OnSidebarExpansionChanged(object? sender, EventArgs e)
    {
        try
        {
            _settings = _settings with
            {
                TagSectionExpanded = _viewModel.TagSectionExpanded,
                ExpandedNotebookGroupIds = _viewModel.ExpandedNotebookGroupIds,
            };
            _settingsService.Save(_settings);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to save sidebar expansion state.", exception);
            _viewModel.EditorStatus = "折叠状态未能保存，下次启动可能恢复默认状态";
        }
    }

    private void OnNotebookPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _isNotebookDragging)
        {
            return;
        }

        var currentPoint = e.GetPosition(this);
        var diff = _notebookDragStartPoint - currentPoint;
        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            if (sender is ListBoxItem item && item.DataContext is NotebookListItem notebookItem)
            {
                if (notebookItem.Kind is not (NotebookKind.User or NotebookKind.Group))
                {
                    return;
                }

                _isNotebookDragging = true;
                _notebookRowClickCandidate = null;
                try
                {
                    var data = new DataObject();
                    if (notebookItem.Kind == NotebookKind.User && notebookItem.Id is not null)
                    {
                        data.SetData("LightNote.NotebookId", notebookItem.Id);
                        data.SetData("LightNote.NotebookItem", notebookItem);
                    }
                    else if (notebookItem.Kind == NotebookKind.Group && notebookItem.Id is not null)
                    {
                        data.SetData("LightNote.GroupId", notebookItem.Id);
                        data.SetData("LightNote.GroupItem", notebookItem);
                    }

                    DragDrop.DoDragDrop(item, data, DragDropEffects.Move);
                }
                finally
                {
                    _isNotebookDragging = false;
                    ClearDropIndicators();
                }
            }
        }
    }

    private void OnNotebookDragOver(object sender, DragEventArgs e)
    {
        if (sender is not ListBoxItem targetItem || targetItem.DataContext is not NotebookListItem target)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        // Scenario 1: Dragging a Note
        if (e.Data.GetDataPresent("LightNote.NoteId"))
        {
            if (target.Kind is NotebookKind.User or NotebookKind.All)
            {
                e.Effects = DragDropEffects.Move;
                SetDropTargetIndicator(targetItem, DropIndicator.Highlight);
            }
            else
            {
                e.Effects = DragDropEffects.None;
                ClearDropIndicators();
            }
            e.Handled = true;
            return;
        }

        // Scenario 2: Dragging a User Notebook
        if (e.Data.GetDataPresent("LightNote.NotebookId"))
        {
            var sourceId = (string)e.Data.GetData("LightNote.NotebookId");
            var sourceItem = e.Data.GetData("LightNote.NotebookItem") as NotebookListItem;

            // Target is a Group: "笔记本可以拖动放置某个笔记本组"
            if (target.Kind == NotebookKind.Group)
            {
                if (sourceItem?.GroupId != target.Id)
                {
                    e.Effects = DragDropEffects.Move;
                    SetDropTargetIndicator(targetItem, DropIndicator.Highlight);
                }
                else
                {
                    e.Effects = DragDropEffects.None;
                    ClearDropIndicators();
                }
                e.Handled = true;
                return;
            }

            // Target is All: remove from group
            if (target.Kind == NotebookKind.All)
            {
                if (sourceItem?.GroupId != null)
                {
                    e.Effects = DragDropEffects.Move;
                    SetDropTargetIndicator(targetItem, DropIndicator.Highlight);
                }
                else
                {
                    e.Effects = DragDropEffects.None;
                    ClearDropIndicators();
                }
                e.Handled = true;
                return;
            }

            // Target is another User Notebook: "笔记本组或者笔记本也都可以拖动进行排序"
            if (target.Kind == NotebookKind.User && target.Id != sourceId)
            {
                e.Effects = DragDropEffects.Move;
                var pos = e.GetPosition(targetItem);
                var insertAfter = pos.Y > targetItem.ActualHeight / 2;
                SetDropTargetIndicator(targetItem, insertAfter ? DropIndicator.BottomLine : DropIndicator.TopLine);
                e.Handled = true;
                return;
            }

            e.Effects = DragDropEffects.None;
            ClearDropIndicators();
            e.Handled = true;
            return;
        }

        // Scenario 3: Dragging a Notebook Group
        if (e.Data.GetDataPresent("LightNote.GroupId"))
        {
            var sourceGroupId = (string)e.Data.GetData("LightNote.GroupId");
            if (target.Kind == NotebookKind.Group && target.Id != sourceGroupId)
            {
                e.Effects = DragDropEffects.Move;
                var pos = e.GetPosition(targetItem);
                var insertAfter = pos.Y > targetItem.ActualHeight / 2;
                SetDropTargetIndicator(targetItem, insertAfter ? DropIndicator.BottomLine : DropIndicator.TopLine);
                e.Handled = true;
                return;
            }

            e.Effects = DragDropEffects.None;
            ClearDropIndicators();
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.None;
        ClearDropIndicators();
        e.Handled = true;
    }

    private void OnNotebookDragLeave(object sender, DragEventArgs e)
    {
        if (sender is ListBoxItem item && item == _lastDropTargetItem)
        {
            DropHelper.SetIndicator(item, DropIndicator.None);
            _lastDropTargetItem = null;
        }
    }

    private async void OnNotebookDrop(object sender, DragEventArgs e)
    {
        ClearDropIndicators();
        if (sender is not ListBoxItem targetItem || targetItem.DataContext is not NotebookListItem target)
        {
            return;
        }

        try
        {
            // Drop Scenario 1: Note dropped onto Notebook
            if (e.Data.GetDataPresent("LightNote.NoteId"))
            {
                var noteIds = e.Data.GetData("LightNote.NoteIds") as string[]
                    ?? [(string)e.Data.GetData("LightNote.NoteId")];
                string? targetNotebookId = target.Kind == NotebookKind.User ? target.Id : null;
                await _viewModel.MoveNotesAsync(noteIds, targetNotebookId);
                e.Handled = true;
                return;
            }

            // Drop Scenario 2: Notebook dropped
            if (e.Data.GetDataPresent("LightNote.NotebookId"))
            {
                var sourceId = (string)e.Data.GetData("LightNote.NotebookId");
                var sourceItem = e.Data.GetData("LightNote.NotebookItem") as NotebookListItem;

                // A. Dropped onto a Group -> assign to group
                if (target.Kind == NotebookKind.Group && target.Id is not null)
                {
                    if (sourceItem?.GroupId != target.Id)
                    {
                        await _viewModel.AssignNotebookToGroupAsync(sourceId, target.Id);
                    }
                    e.Handled = true;
                    return;
                }

                // B. Dropped onto All -> unassign group
                if (target.Kind == NotebookKind.All)
                {
                    if (sourceItem?.GroupId != null)
                    {
                        await _viewModel.AssignNotebookToGroupAsync(sourceId, null);
                    }
                    e.Handled = true;
                    return;
                }

                // C. Dropped onto another User Notebook -> reorder
                if (target.Kind == NotebookKind.User && target.Id is not null && target.Id != sourceId)
                {
                    var pos = e.GetPosition(targetItem);
                    var insertAfter = pos.Y > targetItem.ActualHeight / 2;
                    await _viewModel.ReorderNotebooksAsync(sourceId, target.Id, insertAfter);
                    e.Handled = true;
                    return;
                }
            }

            // Drop Scenario 3: Notebook Group dropped
            if (e.Data.GetDataPresent("LightNote.GroupId"))
            {
                var sourceGroupId = (string)e.Data.GetData("LightNote.GroupId");
                if (target.Kind == NotebookKind.Group && target.Id is not null && target.Id != sourceGroupId)
                {
                    var pos = e.GetPosition(targetItem);
                    var insertAfter = pos.Y > targetItem.ActualHeight / 2;
                    await _viewModel.ReorderNotebookGroupsAsync(sourceGroupId, target.Id, insertAfter);
                    e.Handled = true;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to handle drop operation.", ex);
        }
    }

    private void SetDropTargetIndicator(ListBoxItem item, DropIndicator indicator)
    {
        if (_lastDropTargetItem != null && _lastDropTargetItem != item)
        {
            DropHelper.SetIndicator(_lastDropTargetItem, DropIndicator.None);
        }
        _lastDropTargetItem = item;
        DropHelper.SetIndicator(item, indicator);
    }

    private void ClearDropIndicators()
    {
        if (_lastDropTargetItem != null)
        {
            DropHelper.SetIndicator(_lastDropTargetItem, DropIndicator.None);
            _lastDropTargetItem = null;
        }
    }

    private ContextMenu? CreateNotebookContextMenu(NotebookListItem item)
    {
        var menu = new ContextMenu();
        AddHierarchyMenus(menu, item);
        if (item.Kind == NotebookKind.Group)
        {
            menu.Items.Add(CreateNotebookMenuItem("在此组新建笔记本…", item.Id, OnNewNotebookInGroupClick));
            menu.Items.Add(CreateNotebookMenuItem("重命名笔记本组…", item.Id, OnRenameNotebookGroupClick));
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateNotebookMenuItem("删除笔记本组…", item.Id, OnDeleteNotebookGroupClick));
        }
        else if (item.Kind == NotebookKind.User && item.Id is not null)
        {
            menu.Items.Add(CreateNotebookMenuItem("在此笔记本新建笔记", item, OnNewSidebarNoteClick));
            menu.Items.Add(CreateNotebookMenuItem("重命名笔记本…", item.Id, OnRenameNotebookClick));
            var move = new MenuItem { Header = "移动到笔记本组" };
            if (item.GroupId is not null)
            {
                move.Items.Add(CreateNotebookMenuItem("移出当前组", new NotebookGroupAssignment(item.Id, null),
                    OnAssignNotebookGroupClick));
            }

            foreach (var group in _viewModel.Notebooks.Where(candidate =>
                         candidate.Kind == NotebookKind.Group && candidate.Id != item.GroupId))
            {
                move.Items.Add(CreateNotebookMenuItem(
                    SidebarPath(group),
                    new NotebookGroupAssignment(item.Id, group.Id),
                    OnAssignNotebookGroupClick));
            }
            if (move.Items.Count > 0)
            {
                menu.Items.Add(move);
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateNotebookMenuItem("删除笔记本…", item.Id, OnDeleteNotebookClick));
        }
        else
        {
            if (item.Kind is NotebookKind.All or NotebookKind.Unfiled)
            {
                menu.Items.Add(CreateNotebookMenuItem(
                    item.Kind == NotebookKind.Unfiled ? "新建未归类笔记" : "新建笔记", item, OnNewSidebarNoteClick));
            }
            else
            {
                menu.Items.Add(CreateNotebookMenuItem($"打开{item.Name}", item, OnOpenSidebarViewClick));
            }

            var navigationTag = item.Kind switch
            {
                NotebookKind.Recent => "navigation:recent",
                NotebookKind.Unfiled => "navigation:unfiled",
                NotebookKind.Trash => "navigation:trash",
                _ => null,
            };
            if (navigationTag is not null)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(CreateNotebookMenuItem("隐藏此入口", navigationTag, OnNavigationMenuItemClick));
            }
        }

        return menu.Items.Count > 0 ? menu : null;
    }

    private static MenuItem CreateNotebookMenuItem(
        string header,
        object? tag,
        RoutedEventHandler clickHandler)
    {
        var item = new MenuItem { Header = header, Tag = tag };
        item.Click += clickHandler;
        return item;
    }

    private ContextMenu CreateNoteContextMenu()
    {
        var menu = new ContextMenu();
        menu.Opened += OnNoteContextMenuOpened;
        menu.Items.Add(CreateNoteMenuItem("移动到笔记本…", "normal", OnMoveNoteClick));
        menu.Items.Add(CreateNoteMenuItem("编辑标签…", "normal-single", OnEditTagsClick));
        menu.Items.Add(CreateNoteMenuItem("历史版本…", "single", OnHistoryClick));
        menu.Items.Add(CreateNoteMenuItem("导出…", "single", OnExportNoteClick));
        menu.Items.Add(new Separator
        {
            Tag = "normal",
            Style = (Style)FindResource("MenuSeparatorStyle"),
        });
        menu.Items.Add(CreateNoteMenuItem("移到回收站", "normal", OnDeleteNoteMenuClick));
        menu.Items.Add(CreateNoteMenuItem("恢复笔记", "trash", OnRestoreNoteMenuClick));
        menu.Items.Add(CreateNoteMenuItem("永久删除", "trash", OnPermanentDeleteClick));
        menu.Items.Add(new Separator
        {
            Tag = "single",
            Style = (Style)FindResource("MenuSeparatorStyle"),
        });
        // 只读信息块：字数统计、创建与编辑时间；文本在菜单打开时刷新
        var infoItem = new MenuItem
        {
            Tag = "single-info",
            IsHitTestVisible = false,
            Focusable = false,
            MinHeight = 0,
            Padding = new Thickness(14, 6, 14, 8),
            Header = new TextBlock
            {
                FontSize = 12.5,
                LineHeight = 26,
                Foreground = (Brush)FindResource("MutedTextBrush"),
            },
        };
        infoItem.SetResourceReference(FrameworkElement.StyleProperty, "CompactMenuItemStyle");
        menu.Items.Add(infoItem);
        return menu;
    }

    private static MenuItem CreateNoteMenuItem(
        string header,
        string? tag,
        RoutedEventHandler clickHandler)
    {
        var item = new MenuItem { Header = header, Tag = tag };
        item.SetResourceReference(FrameworkElement.StyleProperty, "CompactMenuItemStyle");
        item.Click += clickHandler;
        return item;
    }

    private void OnNoteContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            return;
        }

        var isMulti = NoteListBox.SelectedItems.Count > 1;
        var note = _viewModel.SelectedNote?.Model;
        foreach (var element in menu.Items.OfType<FrameworkElement>())
        {
            if (element is MenuItem { Tag: "single-info", Header: TextBlock infoText })
            {
                infoText.Text = note is null
                    ? string.Empty
                    : NoteInfoFormatter.Format(note.BodyText, note.CreatedAt, note.UpdatedAt);
                element.Visibility = isMulti || note is null ? Visibility.Collapsed : Visibility.Visible;
                continue;
            }

            element.Visibility = element.Tag?.ToString() switch
            {
                "normal" => _viewModel.IsTrashSelected ? Visibility.Collapsed : Visibility.Visible,
                "normal-single" => _viewModel.IsTrashSelected || isMulti ? Visibility.Collapsed : Visibility.Visible,
                "single" => isMulti || note is null ? Visibility.Collapsed : Visibility.Visible,
                "trash" => _viewModel.IsTrashSelected ? Visibility.Visible : Visibility.Collapsed,
                _ => Visibility.Visible,
            };
        }
    }

    private async void OnDeleteNoteMenuClick(object sender, RoutedEventArgs e) =>
        await _viewModel.DeleteNotesAsync(GetSelectedNoteIds());

    private async void OnRestoreNoteMenuClick(object sender, RoutedEventArgs e) =>
        await _viewModel.RestoreNotesAsync(GetSelectedNoteIds());

    private async void OnNewNotebookRequested(object? sender, EventArgs e) =>
        await ShowNewNotebookDialogAsync();

    private async Task ShowNewNotebookDialogAsync(string? groupId = null)
    {
        if (_notebookDialogOpen)
        {
            return;
        }

        _notebookDialogOpen = true;
        try
        {
            var dialog = new TextPromptDialog("新建笔记本", "输入笔记本名称：") { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                await _viewModel.CreateNotebookAsync(dialog.Value, groupId: groupId);
            }
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to create a notebook.", exception);
            MessageDialog.Show(this, $"无法创建笔记本：{exception.Message}", "Light Note", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _notebookDialogOpen = false;
        }
    }

    private async Task ShowNewNotebookGroupDialogAsync()
    {
        var dialog = new TextPromptDialog("新建笔记本组", "输入笔记本组名称：") { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await _viewModel.CreateNotebookGroupAsync(dialog.Value);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to create a notebook group.", exception);
            MessageDialog.Show(this, "无法创建笔记本组；名称可能已经存在。", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnRenameNotebookGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string groupId })
        {
            return;
        }

        var group = _viewModel.Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.Group && item.Id == groupId);
        if (group is null)
        {
            return;
        }

        var dialog = new TextPromptDialog("重命名笔记本组", "输入新的组名称：", group.Name) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            try
            {
                await _viewModel.RenameNotebookGroupAsync(groupId, dialog.Value);
            }
            catch (Exception exception)
            {
                _logger.Error("Failed to rename a notebook group.", exception);
                MessageDialog.Show(this, "无法重命名笔记本组；名称可能已经存在。", "Light Note",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private async void OnDeleteNotebookGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string groupId })
        {
            return;
        }

        var group = _viewModel.Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.Group && item.Id == groupId);
        if (group is null || MessageDialog.Show(this,
                $"删除笔记本组“{group.Name}”？组内笔记本和笔记都会保留，笔记本将显示在组外。",
                "Light Note", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await CaptureEditorSnapshotAsync();
            if (!await _viewModel.FlushAllAsync())
            {
                throw new InvalidOperationException("当前笔记尚未保存。");
            }
            await _viewModel.DeleteNotebookGroupAsync(groupId);
        }
        catch (Exception exception)
        {
            ShowSidebarOperationError("删除笔记本组", exception);
        }
    }

    private async void OnAssignNotebookGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: NotebookGroupAssignment assignment })
        {
            try
            {
                await _viewModel.AssignNotebookToGroupAsync(assignment.NotebookId, assignment.GroupId);
            }
            catch (Exception exception)
            {
                ShowSidebarOperationError("移动笔记本", exception);
            }
        }
    }

    private async void OnNewNotebookInGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string groupId })
        {
            await ShowNewNotebookDialogAsync(groupId);
        }
    }

    private void OnOpenSidebarViewClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: NotebookListItem target })
        {
            _viewModel.SelectedNotebook = _viewModel.Notebooks.FirstOrDefault(item =>
                item.Kind == target.Kind && item.Id == target.Id);
        }
    }

    private async void OnNewSidebarNoteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: NotebookListItem target })
        {
            return;
        }
        try
        {
            await CaptureEditorSnapshotAsync();
            if (!await _viewModel.FlushAllAsync())
            {
                throw new InvalidOperationException("当前笔记尚未保存。");
            }
            if (target.Kind == NotebookKind.User)
            {
                await _viewModel.CreateNoteInNotebookAsync(target.Id);
            }
            else
            {
                OnOpenSidebarViewClick(sender, e);
                await _viewModel.NewNoteCommand.ExecuteAsync(null);
            }
        }
        catch (Exception exception)
        {
            ShowSidebarOperationError("新建笔记", exception);
        }
    }

    private async void OnRenameNotebookClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string notebookId })
        {
            return;
        }
        var notebook = _viewModel.Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.User && item.Id == notebookId);
        if (notebook is null)
        {
            return;
        }
        var dialog = new TextPromptDialog("重命名笔记本", "输入新的笔记本名称：", notebook.Name) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            try
            {
                await _viewModel.RenameNotebookAsync(notebookId, dialog.Value);
            }
            catch (Exception exception)
            {
                ShowSidebarOperationError("重命名笔记本", exception);
            }
        }
    }

    private async void OnDeleteNotebookClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string notebookId })
        {
            return;
        }
        var notebook = _viewModel.Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.User && item.Id == notebookId);
        if (notebook is null || MessageDialog.Show(this,
                $"删除笔记本“{notebook.Name}”？其中的笔记会保留，并移到“未归类”；回收站里的笔记保持原有状态。",
                "Light Note", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }
        try
        {
            await CaptureEditorSnapshotAsync();
            await _viewModel.DeleteNotebookAsync(notebookId);
        }
        catch (Exception exception)
        {
            ShowSidebarOperationError("删除笔记本", exception);
        }
    }

    private void ShowSidebarOperationError(string operation, Exception exception)
    {
        _logger.Error($"Failed sidebar operation: {operation}.", exception);
        MessageDialog.Show(this, $"无法{operation}：{exception.Message}", "Light Note",
            MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private async void OnNoteMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: NoteListItem item } || item.Model.DeletedAt is not null)
        {
            return;
        }

        try
        {
            var existingWindow = Application.Current.Windows
                .OfType<NoteWindow>()
                .FirstOrDefault(w => w.NoteId == item.Model.Id);
            if (existingWindow is not null)
            {
                if (existingWindow.WindowState == WindowState.Minimized)
                {
                    existingWindow.WindowState = WindowState.Normal;
                }
                existingWindow.Activate();
                return;
            }

            await CaptureEditorSnapshotAsync();
            await _viewModel.FlushAllAsync();
            var window = new NoteWindow(
                item.Model,
                _viewModel,
                _paths,
                _logger,
                _attachmentService,
                _themeService,
                _settingsService);
            window.Show();
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to open a note window.", exception);
            MessageDialog.Show(this, "无法在独立窗口打开笔记，请查看日志。", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnPermanentDeleteClick(object sender, RoutedEventArgs e) =>
        await PermanentlyDeleteSelectedNotesAsync();

    private async Task PermanentlyDeleteSelectedNotesAsync()
    {
        var ids = GetSelectedNoteIds();
        if (ids.Count == 0)
        {
            return;
        }

        var message = ids.Count == 1
            ? $"永久删除“{_viewModel.SelectedNote?.Title}”？此操作无法撤销。"
            : $"永久删除选中的 {ids.Count} 篇笔记？此操作无法撤销。";
        var choice = MessageDialog.Show(
            message,
            "Light Note",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (choice == MessageBoxResult.Yes)
        {
            await _viewModel.DeleteNotesPermanentlyAsync(ids);
        }
    }

    private async void OnEditTagsClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedNote is null)
        {
            return;
        }

        try
        {
            var existingTags = await _viewModel.GetSelectedTagNamesAsync();
            var dialog = new TextPromptDialog(
                "编辑标签",
                "用中文或英文逗号分隔标签名称；清空输入可移除全部标签：",
                string.Join(", ", existingTags),
                allowEmpty: true)
            {
                Owner = this,
            };
            if (dialog.ShowDialog() == true)
            {
                await _viewModel.SetSelectedTagsAsync(dialog.Value);
            }
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to edit note tags.", exception);
            MessageDialog.Show("无法保存标签，请查看日志。", "Light Note", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnMoveNoteClick(object sender, RoutedEventArgs e)
    {
        var note = _viewModel.SelectedNote?.Model;
        if (note is null)
        {
            return;
        }

        try
        {
            var destinations = new[] { new MoveDestination(null, "未归档") }
                .Concat(_viewModel.Notebooks
                    .Where(item => item.Kind == NotebookKind.User)
                    .Select(item => new MoveDestination(item.Id, item.Name)))
                .ToArray();
            var ids = GetSelectedNoteIds();
            var currentNotebookId = ids.Count > 1 ? null : note.NotebookId;
            var dialog = new MoveNoteDialog(destinations, currentNotebookId) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                await _viewModel.MoveNotesAsync(ids, dialog.SelectedNotebookId);
            }
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to move a note.", exception);
            MessageDialog.Show("无法移动笔记，请查看日志。", "Light Note", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedNote is null || _viewModel.IsTrashSelected)
        {
            return;
        }

        try
        {
            await CaptureEditorSnapshotAsync();
            if (!await _viewModel.FlushAllAsync())
            {
                throw new InvalidOperationException("当前更改尚未保存。");
            }

            var versions = await _viewModel.GetSelectedHistoryAsync();
            if (versions.Count == 0)
            {
                MessageDialog.Show(this, "这篇笔记还没有历史版本。", "Light Note",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new HistoryDialog(versions, _viewModel.SelectedNote.Model) { Owner = this };
            if (dialog.ShowDialog() == true && dialog.SelectedVersionId is not null)
            {
                await _viewModel.RestoreVersionAsync(dialog.SelectedVersionId);
            }
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to restore note history.", exception);
            MessageDialog.Show(this, "无法读取或恢复历史版本，请查看日志。", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task CreateBackupAsync(Window? owner = null)
    {
        owner ??= this;
        try
        {
            await CaptureEditorSnapshotAsync();
            if (!await _viewModel.FlushAllAsync())
            {
                throw new InvalidOperationException("仍有笔记未能保存。");
            }

            var backupPath = await _backupService.CreateAsync();
            MessageDialog.Show(owner, $"备份已创建：\n{backupPath}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to create a backup.", exception);
            MessageDialog.Show(owner, "备份失败，请查看日志。", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnBackupClick(object sender, RoutedEventArgs e) =>
        await CreateBackupAsync(this);

    private async Task ImportAsync(Window? owner = null)
    {
        owner ??= this;
        var sourceDialog = new ImportSourceDialog { Owner = owner };
        if (sourceDialog.ShowDialog() != true)
        {
            return;
        }

        IReadOnlyList<string> sourcePaths;
        string? sourceRoot = null;
        string? importNotebookName = null;
        var prefixRelativeDirectory = false;
        try
        {
            if (sourceDialog.SelectedSourceKind == ImportSourceKind.Folder)
            {
                var folderDialog = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "选择包含笔记文件的文件夹",
                    Multiselect = false,
                };
                if (folderDialog.ShowDialog(owner) != true)
                {
                    return;
                }

                sourceRoot = folderDialog.FolderName;
                sourcePaths = System.IO.Directory.EnumerateFiles(sourceRoot, "*", System.IO.SearchOption.AllDirectories)
                    .Where(IsSupportedImportPath)
                    .ToArray();
                sourcePaths = RemovePairedHtmlFiles(sourcePaths);
                prefixRelativeDirectory = true;
                if (sourcePaths.Count == 0)
                {
                    MessageDialog.Show(owner, "该文件夹中没有可导入的 ENEX、Google Keep JSON、CSV、Markdown、文本或 HTML 文件。", "Light Note",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                importNotebookName = System.IO.Path.GetFileName(sourceRoot.TrimEnd(
                    System.IO.Path.DirectorySeparatorChar,
                    System.IO.Path.AltDirectorySeparatorChar));
            }
            else
            {
                var fileDialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择要导入的笔记文件",
                    Filter = "支持的笔记 (*.enex;*.json;*.csv;*.md;*.txt;*.html)|*.enex;*.json;*.csv;*.md;*.markdown;*.txt;*.html;*.htm|ENEX (*.enex)|*.enex|Google Keep JSON (*.json)|*.json|所有文件 (*.*)|*.*",
                    Multiselect = true,
                    CheckFileExists = true,
                };
                if (fileDialog.ShowDialog(owner) != true)
                {
                    return;
                }
                sourcePaths = fileDialog.FileNames;
            }

            await CaptureEditorSnapshotAsync();
            if (!await _viewModel.FlushAllAsync())
            {
                throw new InvalidOperationException("当前笔记尚未保存，已取消导入。");
            }
            if (sourceRoot is not null)
            {
                await _viewModel.CreateNotebookAsync(
                    string.IsNullOrWhiteSpace(importNotebookName) ? "导入的笔记" : importNotebookName);
            }

            var result = await _importService.ImportAsync(new NoteImportRequest
            {
                SourcePaths = sourcePaths,
                NotebookId = _viewModel.SelectedNotebook?.Kind == NotebookKind.User
                    ? _viewModel.SelectedNotebook.Id
                    : null,
                SourceRoot = sourceRoot,
                PrefixRelativeDirectory = prefixRelativeDirectory,
            });
            await _viewModel.RefreshAfterSyncAsync();

            foreach (var failure in result.Failures)
            {
                _logger.Error($"Import failed for {failure.SourcePath}.", new System.IO.InvalidDataException(failure.Message));
            }

            var details = new List<string>
            {
                $"成功导入 {result.ImportedCount} 篇，失败 {result.FailedCount} 篇。",
            };
            if (result.Warnings.Count > 0)
            {
                details.Add($"提示：{string.Join("；", result.Warnings.Take(3))}");
            }
            if (result.Failures.Count > 0)
            {
                details.Add("失败文件：" + string.Join("；", result.Failures.Take(5).Select(failure =>
                    $"{System.IO.Path.GetFileName(failure.SourcePath)}（{failure.Message}）")));
            }
            MessageDialog.Show(owner, string.Join(Environment.NewLine + Environment.NewLine, details), "导入完成",
                MessageBoxButton.OK,
                result.FailedCount == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to import notes.", exception);
            MessageDialog.Show(owner, $"导入失败：{exception.Message}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnImportClick(object sender, RoutedEventArgs e) =>
        await ImportAsync(this);

    private static bool IsSupportedImportPath(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant()
            is ".md" or ".markdown" or ".txt" or ".html" or ".htm" or ".enex" or ".json" or ".csv";

    private static IReadOnlyList<string> RemovePairedHtmlFiles(IReadOnlyList<string> paths)
    {
        var jsonStems = paths
            .Where(path => System.IO.Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
            .Select(path => System.IO.Path.ChangeExtension(path, null))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return paths.Where(path =>
            System.IO.Path.GetExtension(path).ToLowerInvariant() is not (".html" or ".htm") ||
            !jsonStems.Contains(System.IO.Path.ChangeExtension(path, null)))
            .ToArray();
    }

    private async Task RestoreBackupAsync(Window? owner = null)
    {
        owner ??= this;
        var archiveDialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 Light Note 备份",
            Filter = "Light Note 备份 (*.zip)|*.zip",
            CheckFileExists = true,
        };
        if (archiveDialog.ShowDialog(owner) != true)
        {
            return;
        }

        var folderDialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择一个空目录保存恢复的数据",
            Multiselect = false,
        };
        if (folderDialog.ShowDialog(owner) != true)
        {
            return;
        }

        try
        {
            await _backupService.RestoreAsync(archiveDialog.FileName, folderDialog.FolderName);
            MessageDialog.Show(owner, $"备份已安全恢复到：\n{folderDialog.FolderName}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to restore a backup.", exception);
            MessageDialog.Show(owner, $"恢复失败：{exception.Message}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e) =>
        await RestoreBackupAsync(this);

    private async Task ExportCurrentNoteAsync(Window? owner = null)
    {
        owner ??= this;
        var note = _viewModel.SelectedNote?.Model;
        if (note is null || _viewModel.IsTrashSelected)
        {
            return;
        }

        try
        {
            await CaptureEditorSnapshotAsync();
            if (!await _viewModel.FlushAllAsync())
            {
                throw new InvalidOperationException("当前笔记尚未保存。");
            }

            note = _viewModel.SelectedNote?.Model ?? note;
            var safeTitle = string.Concat(note.Title.Select(character =>
                System.IO.Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出笔记",
                FileName = string.IsNullOrWhiteSpace(safeTitle) ? "Light Note 笔记" : safeTitle,
                Filter = "网页 (*.html)|*.html|Markdown (*.md)|*.md|纯文本 (*.txt)|*.txt",
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(owner) != true)
            {
                return;
            }

            var format = dialog.FilterIndex switch
            {
                2 => LightNote.Core.Models.NoteExportFormat.Markdown,
                3 => LightNote.Core.Models.NoteExportFormat.PlainText,
                _ => LightNote.Core.Models.NoteExportFormat.Html,
            };
            await _exportService.ExportAsync(note, format, dialog.FileName);
            MessageDialog.Show(owner, $"笔记已导出：\n{dialog.FileName}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to export a note.", exception);
            MessageDialog.Show(owner, "导出失败，请查看日志。", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnExportNoteClick(object sender, RoutedEventArgs e) =>
        await ExportCurrentNoteAsync(this);

    private void OnOpenLogsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _paths.EnsureCreated();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _paths.LogsDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            _logger.Error("Failed to open the logs directory.", exception);
            MessageDialog.Show(this, $"无法打开日志目录：\n{_paths.LogsDirectory}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) =>
        OpenSettings(SettingsSection.General);

    private void OnDataSafetyClick(object sender, RoutedEventArgs e) =>
        OpenSettings(SettingsSection.Safety);

    private void OpenSettings(SettingsSection initialSection)
    {
        var dialog = new SettingsDialog(
            _settings,
            _paths,
            _connectionFactory,
            _integrityChecker,
            _backupService,
            _viewModel.SyncStatus,
            _viewModel.SelectedNote is not null && !_viewModel.IsTrashSelected,
            initialSection,
            _syncService.CurrentAccount?.Email,
            onImportAsync: ImportAsync,
            onExportCurrentNoteAsync: ExportCurrentNoteAsync,
            onCreateBackupAsync: CreateBackupAsync,
            onRestoreBackupAsync: RestoreBackupAsync)
        {
            Owner = this,
        };
        dialog.ShowDialog();

        if (dialog.SettingsSaved)
        {
            try
            {
                _settings = dialog.Settings;
                _settingsService.Save(_settings);
                ApplyTheme();
                PostEditorSettings();
                _viewModel.ConfigureNavigation(
                    _settings.ShowRecentNavigation,
                    _settings.ShowTrashNavigation,
                    _settings.ShowUnfiledNavigation);
            }
            catch (Exception exception)
            {
                _logger.Error("Failed to save application settings.", exception);
                MessageDialog.Show(this, $"设置未能保存：{exception.Message}", "Light Note",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        switch (dialog.RequestedAction)
        {
            case SettingsAction.Import:
                OnImportClick(this, new RoutedEventArgs());
                break;
            case SettingsAction.ExportCurrentNote:
                OnExportNoteClick(this, new RoutedEventArgs());
                break;
            case SettingsAction.CreateBackup:
                OnBackupClick(this, new RoutedEventArgs());
                break;
            case SettingsAction.RestoreBackup:
                OnRestoreBackupClick(this, new RoutedEventArgs());
                break;
        }
    }

    /// <summary>把编辑器相关设置（目前是 Markdown 自动排版开关）发给网页编辑器。</summary>
    private void PostEditorSettings() =>
        PostEditorMessage(new
        {
            type = "editor.settings",
            payload = new
            {
                markdownAutoFormat = _settings.MarkdownAutoFormat,
                recordPasteSource = _settings.RecordPasteSource,
            },
        });

    private void ApplyTheme()
    {
        _themeService.Apply(_settings.Theme);
        EditorWebView.DefaultBackgroundColor = _themeService.IsDark
            ? System.Drawing.Color.FromArgb(32, 35, 40)
            : System.Drawing.Color.White;
        if (EditorWebView.CoreWebView2 is not null)
        {
            EditorWebView.CoreWebView2.Profile.PreferredColorScheme = _themeService.IsDark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;
            PostEditorMessage(new { type = "theme.changed", payload = new { isDark = _themeService.IsDark } });
        }
        WindowNativeHelper.ApplyNativeFrame(this);
    }

    public void ShowAndActivate()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void ApplyWindowSettings()
    {
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(_settings.WindowWidth, Math.Max(MinWidth, workArea.Width - 40));
        Height = Math.Min(_settings.WindowHeight, Math.Max(MinHeight, workArea.Height - 40));
        _savedNotebookWidth = _settings.NotebookPaneWidth > 50 ? _settings.NotebookPaneWidth : 220;
        NotebookColumn.Width = new GridLength(_savedNotebookWidth);
        NoteListColumn.Width = new GridLength(_settings.NoteListPaneWidth);

        if (double.IsFinite(_settings.WindowLeft) && double.IsFinite(_settings.WindowTop) &&
            _settings.WindowLeft < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80 &&
            _settings.WindowTop < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 80 &&
            _settings.WindowLeft + Width > SystemParameters.VirtualScreenLeft + 80 &&
            _settings.WindowTop + Height > SystemParameters.VirtualScreenTop + 80)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = _settings.WindowLeft;
            Top = _settings.WindowTop;
        }

        if (_settings.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveWindowSettings()
    {
        var bounds = WindowState == WindowState.Maximized ? RestoreBounds : new Rect(Left, Top, Width, Height);
        var nbWidth = _isCompactMode ? _savedNotebookWidth : NotebookColumn.ActualWidth;
        _settings = _settings with
        {
            WindowLeft = bounds.Left,
            WindowTop = bounds.Top,
            WindowWidth = bounds.Width,
            WindowHeight = bounds.Height,
            WindowMaximized = WindowState == WindowState.Maximized,
            NotebookPaneWidth = nbWidth > 50 ? nbWidth : _savedNotebookWidth,
            NoteListPaneWidth = NoteListColumn.ActualWidth,
        };
        _settingsService.Save(_settings);
    }

    private async Task InitializeSyncAsync()
    {
        if (!_syncService.IsConfigured)
        {
            _viewModel.SyncStatus = "同步未配置";
            UpdateAccountDisplay(null);
            return;
        }

        var account = await _syncService.RestoreSessionAsync();
        if (account is null)
        {
            _viewModel.SyncStatus = "登录同步";
            UpdateAccountDisplay(null);
            return;
        }

        _viewModel.SyncStatus = $"同步：{account.Email}";
        UpdateAccountDisplay(account);
        _syncTimer.Start();
        await RunSyncAsync(silent: true);
    }

    private async void OnSyncClick(object sender, RoutedEventArgs e)
    {
        if (!_syncService.IsConfigured)
        {
            MessageDialog.Show(this,
                $"Firebase 尚未配置。配置文件稍后应放在：\n{_syncService.ConfigurationPath}\n\n" +
                "需要 projectId 与 apiKey（storageBucket 仅图片同步需要，可选）。",
                "Light Note",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (_syncService.CurrentAccount is null)
        {
            if (string.IsNullOrWhiteSpace(_syncService.GoogleClientId))
            {
                var dialog = new FirebaseSignInDialog(_syncService, _logger) { Owner = this };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }
            }
            else
            {
                try
                {
                    _viewModel.SyncStatus = "正在打开 Google 登录…";
                    var account = await _syncService.SignInWithGoogleAsync();
                    _viewModel.SyncStatus = $"同步：{account.Email}";
                    UpdateAccountDisplay(account);
                    _syncTimer.Start();
                    Activate();
                    Focus();
                }
                catch (OperationCanceledException)
                {
                    _viewModel.SyncStatus = "Google 登录";
                    return;
                }
                catch (Exception exception)
                {
                    _logger.Error("Google sign-in failed.", exception);
                    _viewModel.SyncStatus = "登录未完成";
                    MessageDialog.Show(this, $"Google 登录失败：{exception.Message}", "Light Note",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            var activeAccount = _syncService.CurrentAccount;
            if (activeAccount is not null)
            {
                _viewModel.SyncStatus = $"同步：{activeAccount.Email}";
                UpdateAccountDisplay(activeAccount);
                _syncTimer.Start();
            }
        }

        await RunSyncAsync(silent: false);
    }

    private async void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _backgroundSyncCancellation.Cancel();
            _backgroundSyncCancellation = new CancellationTokenSource();
            _attachmentSyncStatus = null;
            _textSyncStatus = "文字待同步";
            await _syncService.SignOutAsync();
            _syncTimer.Stop();
            _viewModel.SyncStatus = "登录同步";
            var avatarCachePath = Path.Combine(_paths.RootDirectory, "avatar_cache.jpg");
            if (File.Exists(avatarCachePath))
            {
                try { File.Delete(avatarCachePath); } catch { }
            }
            UpdateAccountDisplay(null);
        }
        catch (Exception exception)
        {
            _logger.Error("Firebase sign-out failed.", exception);
            MessageDialog.Show(this, $"退出登录失败：{exception.Message}", "Light Note",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdateAccountDisplay(FirebaseAccount? account)
    {
        if (account is null)
        {
            AccountButtonText.Text = "Google 登录";
            AccountButton.ToolTip = "登录 Google 账户以同步笔记";
        }
        else
        {
            var displayName = !string.IsNullOrWhiteSpace(account.DisplayName)
                ? account.DisplayName
                : account.Email.Split('@')[0];
            AccountButtonText.Text = displayName;
            AccountButton.ToolTip = $"{displayName} ({account.Email})\n点击打开账户菜单";
        }

        UpdateAvatarImages(account);

        if (IsLoaded)
        {
            ConfigureAccountPopup();
        }
    }

    private async Task RunSyncAsync(bool silent)
    {
        if (_syncService.CurrentAccount is null)
        {
            return;
        }
        if (_syncInProgress)
        {
            _syncAgain = true;
            return;
        }

        _syncInProgress = true;
        _lastSyncStartedUtc = DateTime.UtcNow;
        try
        {
            do
            {
                _syncAgain = false;
                if (!silent || !_editorReportsPendingEdits || _pendingEditorRevision > _capturedEditorRevision)
                    await CaptureEditorSnapshotAsync();
                if (!await _viewModel.FlushAllAsync())
                    throw new InvalidOperationException("仍有内容未能保存，已暂停同步。");
                _textSyncStatus = "文字同步中…";
                UpdateBackgroundSyncStatus();
                var result = await _syncService.SyncTextAsync(_backgroundSyncCancellation.Token);
                // The one-minute background sync usually changes nothing locally; skip the full list reload then.
                if (result.Downloaded > 0 || result.Conflicts > 0)
                    await _viewModel.RefreshAfterSyncAsync();
                _textSyncStatus = result.Conflicts > 0
                    ? $"文字已同步 · {result.Conflicts} 个冲突副本"
                    : $"文字已同步 · {result.CompletedAt.ToLocalTime():HH:mm}";
                UpdateBackgroundSyncStatus();
                ConfigureAccountPopup();
                _ = RunAttachmentSyncAsync();
            } while (_syncAgain && !_backgroundSyncCancellation.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (_backgroundSyncCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _logger.Error("Firebase sync failed.", exception);
            if (!UpdateExpiredSyncAccount())
            {
                _textSyncStatus = "文字待同步 · 将自动重试";
                UpdateBackgroundSyncStatus();
            }
            if (!silent)
            {
                MessageDialog.Show(this, $"同步失败：{exception.Message}", "Light Note",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            _syncInProgress = false;
        }
    }

    private async Task RunAttachmentSyncAsync()
    {
        if (_attachmentSyncInProgress || _syncService.CurrentAccount is null) return;
        _attachmentSyncInProgress = true;
        var accountId = _syncService.CurrentAccount.UserId;
        try
        {
            do
            {
                _attachmentSyncAgain = false;
                _attachmentSyncStatus = "图片同步中…";
                UpdateBackgroundSyncStatus();
                var result = await _syncService.SyncAttachmentsAsync(_backgroundSyncCancellation.Token);
                if (_syncService.CurrentAccount?.UserId != accountId) return;
                if (result.Downloaded > 0) await _viewModel.RefreshAfterSyncAsync();
                _attachmentSyncStatus = result.PendingAttachments > 0 ? "图片待重试" : "图片已同步";
                UpdateBackgroundSyncStatus();
            } while (_attachmentSyncAgain && !_backgroundSyncCancellation.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (_backgroundSyncCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _logger.Error("Background attachment sync failed.", exception);
            if (!UpdateExpiredSyncAccount() && _syncService.CurrentAccount?.UserId == accountId)
            {
                _attachmentSyncStatus = "图片待重试";
                UpdateBackgroundSyncStatus();
            }
        }
        finally { _attachmentSyncInProgress = false; }
    }

    private void UpdateBackgroundSyncStatus() => _viewModel.SyncStatus =
        _attachmentSyncStatus is null ? _textSyncStatus : $"{_textSyncStatus} · {_attachmentSyncStatus}";

    private bool UpdateExpiredSyncAccount()
    {
        if (_syncService.CurrentAccount is not null) return false;
        _syncTimer.Stop();
        _attachmentSyncStatus = null;
        _textSyncStatus = "文字待同步";
        _viewModel.SyncStatus = "登录同步";
        UpdateAccountDisplay(null);
        return true;
    }

    private void OnNoteListScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer scrollViewer || scrollViewer.ViewportHeight <= 0)
        {
            return;
        }

        var nearBottom = scrollViewer.VerticalOffset + scrollViewer.ViewportHeight >=
                         scrollViewer.ExtentHeight - 160;
        if (nearBottom && _viewModel.HasMoreNotes && !_viewModel.IsLoadingMore &&
            _viewModel.LoadMoreCommand.CanExecute(null))
        {
            _viewModel.LoadMoreCommand.Execute(null);
        }
    }

    private void OnFindExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
        e.Handled = true;
    }

    private void OnSearchBoxPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!SearchBox.IsKeyboardFocused && string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Focus();
            SearchBox.CaretIndex = 0;
            e.Handled = true;
        }
    }

    private void OnSearchBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;

        SearchBox.Clear();
        NoteListBox.Focus();
        e.Handled = true;
    }

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnSearchBoxGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.CaretIndex = 0;
        }
    }

    private sealed record NotebookGroupAssignment(string NotebookId, string? GroupId);
}
