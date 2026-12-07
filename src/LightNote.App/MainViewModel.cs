using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LightNote.Core.Abstractions;
using LightNote.Core;
using LightNote.Core.Models;
using LightNote.Infrastructure.Storage;

namespace LightNote.App;

public sealed partial class MainViewModel(
    INoteRepository noteRepository,
    INotebookRepository notebookRepository,
    IAppLogger logger,
    AppDataPaths? paths = null,
    IAttachmentService? attachmentService = null,
    ITagRepository? tagRepository = null,
    INoteHistoryRepository? historyRepository = null,
    IRecoveryService? recoveryService = null) : ObservableObject
{
    private readonly AppDataPaths? _paths = paths;
    private const int NotePageSize = 50;
    private readonly Dictionary<string, Note> _knownNotes = [];
    private readonly Dictionary<string, PendingSave> _pendingSaves = [];
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private bool _suppressTitleChanges;
    private bool _isInitializing;
    private bool _showRecentNavigation;
    private bool _showTrashNavigation;
    private bool _showUnfiledNavigation;
    private bool _tagSectionExpanded;
    private readonly HashSet<string> _expandedNotebookGroupIds = [];
    private int _reloadGeneration;
    private NotebookListItem? _loadedNotesNotebook;
    private int _tagLoadGeneration;
    private int? _notesTotalCount;
    private CancellationTokenSource? _searchCancellation;

    public event EventHandler? SelectedNoteChanged;

    public event EventHandler? NewNotebookRequested;
    public event EventHandler<string>? NewNoteCreated;
    public event EventHandler? SidebarExpansionChanged;

    public bool TagSectionExpanded => _tagSectionExpanded;
    public string[] ExpandedNotebookGroupIds => _expandedNotebookGroupIds.Order().ToArray();

    /// <summary>某篇笔记的修改已写入本地数据库（用于触发保存后的快速同步）。</summary>
    public event EventHandler? NoteSaved;

    public ObservableCollection<NotebookListItem> Notebooks { get; } = [];

    public ObservableCollection<NoteListItem> Notes { get; } = [];

    [ObservableProperty]
    private NotebookListItem? _selectedNotebook;

    [ObservableProperty]
    private NoteListItem? _selectedNote;

    [ObservableProperty]
    private string _editableTitle = string.Empty;

    [ObservableProperty]
    private string _editorStatus = "正在初始化本地笔记…";

    [ObservableProperty]
    private bool _hasUnsavedChanges;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedTagsDisplay = string.Empty;

    [ObservableProperty]
    private string _syncStatus = "同步未配置";

    [ObservableProperty]
    private int _localOnlyNoteCount;

    [ObservableProperty]
    private bool _hasMoreNotes;

    [ObservableProperty]
    private bool _isLoadingMore;

    public bool HasNotes => Notes.Count > 0;

    // Notes in the trash are read-only; edits to them would be discarded.
    public bool IsEditorEnabled => SelectedNote is not null && !IsTrashSelected;

    public bool IsTrashSelected => SelectedNotebook?.Kind == NotebookKind.Trash;

    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchQuery);

    public string NotesHeading
    {
        get
        {
            if (IsSearchActive)
            {
                return SearchScopeName is { } scope
                    ? $"搜索“{SearchQuery.Trim()}”· {scope}"
                    : $"搜索“{SearchQuery.Trim()}”";
            }

            var name = SelectedNotebook?.Name ?? "最近笔记";
            return _notesTotalCount is int totalCount
                ? $"{name}（{totalCount}条）"
                : name;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _isInitializing = true;
        NoteListItem.DefaultAttachmentsDirectory = _paths?.AttachmentsDirectory;
        NoteListItem.DefaultThumbnailCacheDirectory = _paths?.ThumbnailCacheDirectory;
        await ReloadNotebooksAsync(cancellationToken: cancellationToken);
        SelectedNotebook = Notebooks.FirstOrDefault();
        _isInitializing = false;
        await ReloadNotesAsync(cancellationToken: cancellationToken);
    }

    public void ConfigureNavigation(bool showRecent, bool showTrash, bool showUnfiled = false)
    {
        _showRecentNavigation = showRecent;
        _showTrashNavigation = showTrash;
        _showUnfiledNavigation = showUnfiled;
    }

    public void ConfigureSidebarExpansion(bool tagsExpanded, IEnumerable<string>? expandedGroups)
    {
        _tagSectionExpanded = tagsExpanded;
        _expandedNotebookGroupIds.Clear();
        if (expandedGroups is not null)
        {
            _expandedNotebookGroupIds.UnionWith(expandedGroups);
        }
        UpdateSidebarVisibility();
    }

    public void ToggleSidebarExpansion(NotebookListItem item)
    {
        switch (item.Kind)
        {
            case NotebookKind.TagRoot:
                _tagSectionExpanded = !_tagSectionExpanded;
                break;
            case NotebookKind.User when item.Id is not null && item.HasChildren:
            case NotebookKind.Group when item.Id is not null:
                var expansionId = item.Kind == NotebookKind.User ? "book:" + item.Id : item.Id;
                if (!_expandedNotebookGroupIds.Remove(expansionId))
                {
                    _expandedNotebookGroupIds.Add(expansionId);
                }
                break;
            default:
                return;
        }
        UpdateSidebarVisibility();
        SidebarExpansionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSidebarVisibility()
    {
        var rows = Notebooks.ToDictionary(row => row.NavigationKey);
        foreach (var item in Notebooks)
        {
            item.IsExpanded = item.Kind == NotebookKind.TagRoot ? _tagSectionExpanded :
                item.Id is not null && _expandedNotebookGroupIds.Contains(item.Kind == NotebookKind.User ? "book:" + item.Id : item.Id);
            item.IsVisible = item.Kind == NotebookKind.Tag ? _tagSectionExpanded :
                item.ParentKey is null || !rows.TryGetValue(item.ParentKey, out var parent) || (parent.IsVisible && parent.IsExpanded);
        }
    }

    public async Task UpdateNavigationAsync(
        bool showRecent,
        bool showTrash,
        bool showUnfiled = false,
        CancellationToken cancellationToken = default)
    {
        ConfigureNavigation(showRecent, showTrash, showUnfiled);
        await ReloadNotebooksAsync(cancellationToken: cancellationToken);
        await ReloadNotesAsync(cancellationToken: cancellationToken);
    }

    public async Task CreateNotebookAsync(
        string name,
        CancellationToken cancellationToken = default,
        string? groupId = null,
        string? parentNotebookId = null)
    {
        var normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            return;
        }

        var existing = Notebooks.FirstOrDefault(item =>
            item.Kind == NotebookKind.User && (parentNotebookId is not null || item.GroupId == groupId) && item.ParentNotebookId == parentNotebookId &&
            string.Equals(item.Name, normalizedName, StringComparison.CurrentCultureIgnoreCase));
        if (existing is not null)
        {
            if (groupId is not null || parentNotebookId is not null)
            {
                throw new InvalidOperationException("笔记本名称已经存在。");
            }
            SelectedNotebook = existing;
            return;
        }

        if (groupId is not null && !Notebooks.Any(item => item.Kind == NotebookKind.Group && item.Id == groupId))
        {
            throw new InvalidOperationException("目标笔记本组已经不存在。");
        }

        var now = DateTimeOffset.UtcNow;
        var notebook = new Notebook
        {
            Id = Guid.NewGuid().ToString(),
            Name = normalizedName,
            ParentId = parentNotebookId,
            SortOrder = Notebooks.Count(item => item.Kind == NotebookKind.User),
            CreatedAt = now,
            UpdatedAt = now,
        };
        await notebookRepository.UpsertAsync(notebook, cancellationToken);
        if (groupId is not null)
        {
            await notebookRepository.AssignToGroupAsync(notebook.Id, groupId, cancellationToken);
        }
        await ReloadNotebooksAsync(notebook.Id, cancellationToken);
        SelectedNotebook = Notebooks.First(item => item.Id == notebook.Id);
        EditorStatus = $"已创建笔记本“{notebook.Name}”";
    }

    public async Task RenameNotebookAsync(
        string notebookId,
        string name,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            throw new InvalidOperationException("笔记本名称不能为空。");
        }

        var notebooks = await notebookRepository.ListAsync(cancellationToken);
        var notebook = notebooks.FirstOrDefault(item => item.Id == notebookId)
            ?? throw new InvalidOperationException("笔记本已经不存在。");
        var assignments = await notebookRepository.ListGroupAssignmentsAsync(cancellationToken);
        if (notebooks.Any(item => item.Id != notebookId && item.ParentId == notebook.ParentId &&
            assignments.GetValueOrDefault(item.Id) == assignments.GetValueOrDefault(notebook.Id) &&
            string.Equals(item.Name, normalizedName, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new InvalidOperationException("笔记本名称已经存在。");
        }

        await notebookRepository.UpsertAsync(notebook with
        {
            Name = normalizedName,
            UpdatedAt = DateTimeOffset.UtcNow,
        }, cancellationToken);
        await ReloadNotebooksAsync(cancellationToken: cancellationToken);
        await ReloadNotesAsync(SelectedNote?.Model.Id, cancellationToken);
        EditorStatus = $"笔记本已重命名为“{normalizedName}”";
    }

    public async Task DeleteNotebookAsync(string notebookId, CancellationToken cancellationToken = default)
    {
        if (!await FlushAllAsync())
        {
            throw new InvalidOperationException("当前笔记尚未保存，无法删除笔记本。");
        }

        var deletingCurrent = SelectedNotebook is { Kind: NotebookKind.User } selected && selected.Id == notebookId;
        var selectedNoteId = SelectedNote?.Model.Id;
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            await notebookRepository.DeleteKeepingNotesAsync(notebookId, cancellationToken);
            foreach (var id in _knownNotes.Values.Where(note => note.NotebookId == notebookId)
                         .Select(note => note.Id).ToArray())
            {
                var updated = await noteRepository.GetAsync(id, cancellationToken);
                if (updated is not null)
                {
                    _knownNotes[id] = updated;
                    Notes.FirstOrDefault(item => item.Model.Id == id)?.Update(updated);
                }
            }
        }
        finally
        {
            _saveGate.Release();
        }

        await ReloadNotebooksAsync(cancellationToken: cancellationToken);
        if (deletingCurrent)
        {
            _isInitializing = true;
            SelectedNotebook = Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.Unfiled)
                ?? Notebooks.First(item => item.Kind == NotebookKind.All);
            _isInitializing = false;
        }
        await ReloadNotesAsync(selectedNoteId, cancellationToken);
        EditorStatus = "笔记本已删除，笔记已保留并移到未归类";
        NoteSaved?.Invoke(this, EventArgs.Empty);
    }

    public async Task CreateNotebookGroupAsync(string name, CancellationToken cancellationToken = default, string? parentId = null)
    {
        var normalizedName = name.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            return;
        }

        var existing = Notebooks.FirstOrDefault(item =>
            item.Kind == NotebookKind.Group && item.GroupId == parentId &&
            string.Equals(item.Name, normalizedName, StringComparison.CurrentCultureIgnoreCase));
        if (existing is not null)
        {
            SelectedNotebook = existing;
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var group = new NotebookGroup
        {
            Id = Guid.NewGuid().ToString(),
            Name = normalizedName,
            ParentId = parentId,
            SortOrder = Notebooks.Count(item => item.Kind == NotebookKind.Group),
            CreatedAt = now,
            UpdatedAt = now,
        };
        await notebookRepository.UpsertGroupAsync(group, cancellationToken);
        if (parentId is not null) _expandedNotebookGroupIds.Add(parentId);
        await ReloadNotebooksAsync(group.Id, cancellationToken);
        SelectedNotebook = Notebooks.First(item => item.Id == group.Id && item.Kind == NotebookKind.Group);
        EditorStatus = $"已创建笔记本组“{group.Name}”";
    }

    public async Task RenameNotebookGroupAsync(
        string groupId,
        string name,
        CancellationToken cancellationToken = default)
    {
        var group = Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.Group && item.Id == groupId);
        var normalizedName = name.Trim();
        if (group is null || string.IsNullOrWhiteSpace(normalizedName) || group.Name == normalizedName)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        await notebookRepository.UpsertGroupAsync(new NotebookGroup
        {
            Id = groupId,
            Name = normalizedName,
            ParentId = group.GroupId,
            SortOrder = group.SortOrder,
            CreatedAt = now,
            UpdatedAt = now,
        }, cancellationToken);
        await ReloadNotebooksAsync(groupId, cancellationToken);
        EditorStatus = $"笔记本组已重命名为“{normalizedName}”";
    }

    public async Task DeleteNotebookGroupAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        await notebookRepository.DeleteGroupAsync(groupId, cancellationToken);
        await ReloadNotebooksAsync(cancellationToken: cancellationToken);
        await ReloadNotesAsync(cancellationToken: cancellationToken);
        EditorStatus = "笔记本组已删除，组内笔记本仍保留";
    }

    public async Task AssignNotebookToGroupAsync(
        string notebookId,
        string? groupId,
        CancellationToken cancellationToken = default)
    {
        await notebookRepository.AssignToGroupAsync(notebookId, groupId, cancellationToken);
        await ReloadNotebooksAsync(notebookId, cancellationToken);
        EditorStatus = groupId is null ? "笔记本已移出分组" : "笔记本分组已更新";
    }

    public async Task ReorderNotebooksAsync(
        string sourceNotebookId,
        string targetNotebookId,
        bool insertAfter,
        CancellationToken cancellationToken = default)
    {
        if (sourceNotebookId == targetNotebookId)
        {
            return;
        }

        var notebooks = (await notebookRepository.ListAsync(cancellationToken)).ToList();
        var assignments = (await notebookRepository.ListGroupAssignmentsAsync(cancellationToken)).ToDictionary(k => k.Key, v => v.Value);

        var source = notebooks.FirstOrDefault(n => n.Id == sourceNotebookId);
        var target = notebooks.FirstOrDefault(n => n.Id == targetNotebookId);
        if (source is null || target is null)
        {
            return;
        }

        if (source.ParentId != target.ParentId)
        {
            await notebookRepository.SetParentAsync(sourceNotebookId, target.ParentId, cancellationToken);
            source = source with { ParentId = target.ParentId };
        }
        assignments.TryGetValue(sourceNotebookId, out var sourceGroupId);
        assignments.TryGetValue(targetNotebookId, out var targetGroupId);

        if (target.ParentId is null && sourceGroupId != targetGroupId)
        {
            await notebookRepository.AssignToGroupAsync(sourceNotebookId, targetGroupId, cancellationToken);
            if (targetGroupId is null)
            {
                assignments.Remove(sourceNotebookId);
            }
            else
            {
                assignments[sourceNotebookId] = targetGroupId;
            }
        }

        var peers = notebooks
            .Where(n => n.ParentId == target.ParentId && (target.ParentId is not null || (assignments.TryGetValue(n.Id, out var g) ? g == targetGroupId : targetGroupId == null)))
            .OrderBy(n => n.SortOrder)
            .ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        peers.RemoveAll(n => n.Id == sourceNotebookId);
        var targetIndex = peers.FindIndex(n => n.Id == targetNotebookId);
        if (targetIndex < 0)
        {
            peers.Add(source);
        }
        else
        {
            var insertIndex = insertAfter ? targetIndex + 1 : targetIndex;
            if (insertIndex > peers.Count) insertIndex = peers.Count;
            peers.Insert(insertIndex, source);
        }

        for (var i = 0; i < peers.Count; i++)
        {
            var item = peers[i];
            if (item.SortOrder != i)
            {
                var updated = item with { SortOrder = i, UpdatedAt = DateTimeOffset.UtcNow };
                await notebookRepository.UpsertAsync(updated, cancellationToken);
            }
        }

        await ReloadNotebooksAsync(sourceNotebookId, cancellationToken);
        EditorStatus = "笔记本排序已更新";
    }

    public async Task ReorderNotebookGroupsAsync(
        string sourceGroupId,
        string targetGroupId,
        bool insertAfter,
        CancellationToken cancellationToken = default)
    {
        if (sourceGroupId == targetGroupId)
        {
            return;
        }

        var groups = (await notebookRepository.ListGroupsAsync(cancellationToken)).ToList();
        var source = groups.FirstOrDefault(g => g.Id == sourceGroupId);
        var target = groups.FirstOrDefault(g => g.Id == targetGroupId);
        if (source is null || target is null)
        {
            return;
        }

        if (source.ParentId != target.ParentId)
        {
            source = source with { ParentId = target.ParentId };
            await notebookRepository.UpsertGroupAsync(source, cancellationToken);
        }
        groups = groups.Where(g => g.ParentId == target.ParentId).ToList();
        groups.RemoveAll(g => g.Id == sourceGroupId);
        var targetIndex = groups.FindIndex(g => g.Id == targetGroupId);
        if (targetIndex < 0)
        {
            groups.Add(source);
        }
        else
        {
            var insertIndex = insertAfter ? targetIndex + 1 : targetIndex;
            if (insertIndex > groups.Count) insertIndex = groups.Count;
            groups.Insert(insertIndex, source);
        }

        for (var i = 0; i < groups.Count; i++)
        {
            var item = groups[i];
            if (item.SortOrder != i)
            {
                var updated = item with { SortOrder = i, UpdatedAt = DateTimeOffset.UtcNow };
                await notebookRepository.UpsertGroupAsync(updated, cancellationToken);
            }
        }

        await ReloadNotebooksAsync(sourceGroupId, cancellationToken);
        EditorStatus = "笔记本组排序已更新";
    }

    public async Task RefreshAfterSyncAsync(CancellationToken cancellationToken = default)
    {
        await ReloadNotebooksAsync(cancellationToken: cancellationToken);
        await ReloadNotesAsync(cancellationToken: cancellationToken, preserveLoadedWindow: true);
    }

    public async Task RefreshLocalScopeAsync(string noteId)
    {
        var stored = await noteRepository.GetAsync(noteId);
        if (stored is null) return;
        if (_knownNotes.TryGetValue(noteId, out var known))
        {
            _knownNotes[noteId] = known with { IsLocalOnly = stored.IsLocalOnly };
        }
        if (_pendingSaves.TryGetValue(noteId, out var pending))
        {
            pending.Note = pending.Note with { IsLocalOnly = stored.IsLocalOnly };
        }
        Notes.FirstOrDefault(item => item.Model.Id == noteId)?.UpdateLocalScope(stored.IsLocalOnly);
        LocalOnlyNoteCount = await noteRepository.CountLocalOnlyAsync();
    }

    public async Task<IReadOnlyList<string>> GetSelectedTagNamesAsync(
        CancellationToken cancellationToken = default)
    {
        var noteId = SelectedNote?.Model.Id;
        if (noteId is null || tagRepository is null)
        {
            return [];
        }

        var tags = await tagRepository.ListForNoteAsync(noteId, cancellationToken);
        return tags.Select(tag => tag.Name).ToArray();
    }

    public async Task SetSelectedTagsAsync(
        string commaSeparatedNames,
        CancellationToken cancellationToken = default)
    {
        var noteId = SelectedNote?.Model.Id;
        if (noteId is null || tagRepository is null || IsTrashSelected)
        {
            return;
        }

        var names = commaSeparatedNames.Split(
            [',', '，', ';', '；'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await tagRepository.SetForNoteAsync(noteId, names, cancellationToken);
        await LoadSelectedTagsAsync(noteId, cancellationToken);
        await ReloadNotebooksAsync(cancellationToken: cancellationToken);
        await ReloadNotesAsync(noteId, cancellationToken);
        EditorStatus = names.Length == 0 ? "已清除标签" : "标签已保存";
    }

    public async Task<IReadOnlyList<NoteVersion>> GetSelectedHistoryAsync(
        CancellationToken cancellationToken = default)
    {
        var noteId = SelectedNote?.Model.Id;
        return noteId is null || historyRepository is null
            ? []
            : await historyRepository.ListAsync(noteId, cancellationToken);
    }

    public async Task RestoreVersionAsync(
        string versionId,
        CancellationToken cancellationToken = default)
    {
        var noteId = SelectedNote?.Model.Id;
        if (noteId is null || historyRepository is null || IsTrashSelected)
        {
            return;
        }

        if (!await FlushAllAsync())
        {
            throw new InvalidOperationException("当前笔记尚未保存，无法恢复历史版本。");
        }

        var version = await historyRepository.GetAsync(versionId, cancellationToken);
        var current = await noteRepository.GetAsync(noteId, cancellationToken);
        if (version is null || current is null || version.NoteId != noteId)
        {
            throw new InvalidOperationException("所选历史版本已不存在。");
        }

        var restored = current with
        {
            Title = version.Title,
            BodyJson = version.BodyJson,
            BodyHtml = version.BodyHtml,
            BodyText = version.BodyText,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = current.Version + 1,
            SyncState = SyncState.Dirty,
        };
        await noteRepository.UpsertAsync(restored, cancellationToken, forceSnapshot: true);
        recoveryService?.ClearDraft(noteId);
        _knownNotes[noteId] = restored;
        await ReloadNotesAsync(noteId, cancellationToken);
        EditorStatus = $"已恢复到版本 {version.Version}";
    }

    public async Task MoveNoteAsync(
        string noteId,
        string? notebookId,
        CancellationToken cancellationToken = default)
    {
        if (IsTrashSelected)
        {
            return;
        }

        Note current;
        if (TryGetLatestNote(noteId, out var existing))
        {
            current = existing;
        }
        else
        {
            var fromRepo = await noteRepository.GetAsync(noteId, cancellationToken);
            if (fromRepo is null || fromRepo.DeletedAt is not null)
            {
                return;
            }
            current = fromRepo;
        }

        if (current.NotebookId == notebookId)
        {
            return;
        }

        QueueSave(current with
        {
            NotebookId = notebookId,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = current.Version + 1,
            SyncState = SyncState.Dirty,
        });
        CancelPendingDelay(noteId);
        await SavePendingAsync(noteId, cancellationToken: cancellationToken);
        await ReloadNotesAsync(noteId, cancellationToken: cancellationToken);
        var targetName = notebookId is null
            ? "未归档"
            : Notebooks.FirstOrDefault(item => item.Id == notebookId)?.Name ?? "目标笔记本";
        EditorStatus = $"笔记已移动到“{targetName}”";
    }

    public Task MoveSelectedNoteAsync(
        string? notebookId,
        CancellationToken cancellationToken = default)
    {
        var noteId = SelectedNote?.Model.Id;
        return noteId is null
            ? Task.CompletedTask
            : MoveNoteAsync(noteId, notebookId, cancellationToken);
    }

    public void ApplyEditorChange(
        string noteId,
        string bodyJson,
        string bodyHtml,
        string bodyText)
    {
        if (!TryGetLatestNote(noteId, out var current) || current.DeletedAt is not null)
        {
            return;
        }

        if (current.BodyJson == bodyJson && current.BodyHtml == bodyHtml && current.BodyText == bodyText)
        {
            return;
        }

        if (string.Equals(current.BodyText.Trim(), bodyText.Trim(), StringComparison.Ordinal))
        {
            try
            {
                using var currentDoc = JsonDocument.Parse(current.BodyJson);
                using var newDoc = JsonDocument.Parse(bodyJson);
                if (JsonElement.DeepEquals(currentDoc.RootElement, newDoc.RootElement))
                {
                    return;
                }
            }
            catch
            {
                // Fallback to strict comparison
            }
        }

        QueueSave(current with
        {
            BodyJson = bodyJson,
            BodyHtml = bodyHtml,
            BodyText = bodyText,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = current.Version + 1,
            SyncState = SyncState.Dirty,
        });
    }

    public void ApplyNoteTitleChange(string noteId, string value)
    {
        if (!TryGetLatestNote(noteId, out var current) || current.DeletedAt is not null)
        {
            return;
        }

        var normalizedTitle = string.IsNullOrWhiteSpace(value) ? "无标题笔记" : value.Trim();
        if (current.Title == normalizedTitle)
        {
            return;
        }

        QueueSave(current with
        {
            Title = normalizedTitle,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = current.Version + 1,
            SyncState = SyncState.Dirty,
        });
    }

    public async Task<bool> FlushAllAsync()
    {
        foreach (var pending in _pendingSaves.Values)
        {
            pending.DelayCancellation?.Cancel();
        }

        foreach (var noteId in _pendingSaves.Keys.ToArray())
        {
            await SavePendingAsync(noteId);
        }

        return !HasUnsavedChanges;
    }

    public async Task DeletePermanentlyAsync(CancellationToken cancellationToken = default)
    {
        var noteId = SelectedNote?.Model.Id;
        if (noteId is null || !IsTrashSelected)
        {
            return;
        }

        CancelPendingSave(noteId);
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            if (attachmentService is not null)
            {
                await attachmentService.DeleteForNoteAsync(noteId, cancellationToken);
            }

            await noteRepository.DeletePermanentlyAsync(noteId, cancellationToken);
            recoveryService?.ClearDraft(noteId);
            _pendingSaves.Remove(noteId);
            _knownNotes.Remove(noteId);
        }
        finally
        {
            _saveGate.Release();
        }

        await ReloadNotesAsync(cancellationToken: cancellationToken);
        EditorStatus = "笔记已永久删除";
        UpdateUnsavedState();
    }

    [RelayCommand]
    private Task NewNoteAsync() => CreateNoteInScopeAsync(SelectedNotebook);

    public Task CreateNoteInNotebookAsync(string? notebookId)
    {
        var target = notebookId is null
            ? Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.Unfiled)
                ?? Notebooks.First(item => item.Kind == NotebookKind.All)
            : Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.User && item.Id == notebookId)
                ?? throw new InvalidOperationException("目标笔记本已经不存在。");
        return CreateNoteInScopeAsync(target);
    }

    private async Task CreateNoteInScopeAsync(NotebookListItem? target)
    {
        if (IsSearchActive)
        {
            SearchQuery = string.Empty;
        }

        if (target?.Kind is NotebookKind.Trash)
        {
            target = Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.Recent)
                ?? Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.All)
                ?? Notebooks.First();
        }

        SelectedNotebook = target;
        var selectedTag = target?.Kind == NotebookKind.Tag ? target : null;
        var now = DateTimeOffset.UtcNow;
        var note = new Note
        {
            Id = Guid.NewGuid().ToString(),
            NotebookId = target?.Kind == NotebookKind.User ? target.Id : null,
            Title = "无标题笔记",
            BodyJson = "{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\"}]}",
            BodyHtml = "<p></p>",
            BodyText = string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };

        await noteRepository.UpsertAsync(note);
        if (selectedTag is not null && tagRepository is not null)
        {
            await tagRepository.SetForNoteAsync(note.Id, [selectedTag.Name]);
        }

        _knownNotes[note.Id] = note;
        NewNoteCreated?.Invoke(this, note.Id);
        await ReloadNotesAsync(note.Id);
        EditorStatus = "新笔记已创建并保存";
    }

    [RelayCommand]
    private void NewNotebook() => NewNotebookRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task SaveAsync()
    {
        var noteId = SelectedNote?.Model.Id;
        if (noteId is null)
        {
            return;
        }

        CancelPendingDelay(noteId);
        await SavePendingAsync(noteId);
        if (!_pendingSaves.ContainsKey(noteId))
        {
            EditorStatus = $"已保存 · {DateTime.Now:HH:mm:ss}";
        }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!HasMoreNotes || IsLoadingMore || SelectedNotebook is null)
        {
            return;
        }

        var generation = _reloadGeneration;
        var notebook = SelectedNotebook;
        IsLoadingMore = true;
        try
        {
            var page = await LoadNoteItemsAsync(
                notebook,
                Notes.Count,
                NotePageSize + 1,
                CancellationToken.None);
            if (generation != _reloadGeneration || SelectedNotebook != notebook)
            {
                return;
            }

            foreach (var item in page.Take(NotePageSize))
            {
                if (Notes.All(existing => existing.Model.Id != item.Model.Id))
                {
                    _knownNotes[item.Model.Id] = item.Model;
                    Notes.Add(item);
                }
            }

            HasMoreNotes = page.Count > NotePageSize;
            EditorStatus = HasMoreNotes
                ? $"已加载 {Notes.Count} 篇，仍有更多"
                : $"已加载全部 {Notes.Count} 篇";
        }
        catch (Exception exception)
        {
            logger.Error("Failed to load more notes.", exception);
            EditorStatus = "加载更多笔记失败，请查看日志";
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    public async Task DeleteNotesAsync(IReadOnlyList<string> noteIds)
    {
        if (IsTrashSelected || noteIds.Count == 0)
        {
            return;
        }

        foreach (var noteId in noteIds)
        {
            await SetDeletedStateAsync(noteId, DateTimeOffset.UtcNow);
        }

        await ReloadNotesAsync();
        EditorStatus = noteIds.Count > 1 ? $"{noteIds.Count} 篇笔记已移到回收站" : "笔记已移到回收站";
    }

    public async Task RestoreNotesAsync(IReadOnlyList<string> noteIds)
    {
        if (!IsTrashSelected || noteIds.Count == 0)
        {
            return;
        }

        foreach (var noteId in noteIds)
        {
            await SetDeletedStateAsync(noteId, null);
        }

        await ReloadNotesAsync();
        EditorStatus = noteIds.Count > 1 ? $"{noteIds.Count} 篇笔记已恢复" : "笔记已恢复";
    }

    public async Task DeleteNotesPermanentlyAsync(
        IReadOnlyList<string> noteIds,
        CancellationToken cancellationToken = default)
    {
        if (!IsTrashSelected || noteIds.Count == 0)
        {
            return;
        }

        foreach (var noteId in noteIds)
        {
            CancelPendingSave(noteId);
            await _saveGate.WaitAsync(cancellationToken);
            try
            {
                if (attachmentService is not null)
                {
                    await attachmentService.DeleteForNoteAsync(noteId, cancellationToken);
                }

                await noteRepository.DeletePermanentlyAsync(noteId, cancellationToken);
                recoveryService?.ClearDraft(noteId);
                _pendingSaves.Remove(noteId);
                _knownNotes.Remove(noteId);
            }
            finally
            {
                _saveGate.Release();
            }
        }

        await ReloadNotesAsync(cancellationToken: cancellationToken);
        EditorStatus = noteIds.Count > 1 ? $"{noteIds.Count} 篇笔记已永久删除" : "笔记已永久删除";
        UpdateUnsavedState();
    }

    public async Task MoveNotesAsync(
        IReadOnlyList<string> noteIds,
        string? notebookId,
        CancellationToken cancellationToken = default)
    {
        foreach (var noteId in noteIds)
        {
            await MoveNoteAsync(noteId, notebookId, cancellationToken);
        }

        if (noteIds.Count > 1)
        {
            var targetName = notebookId is null
                ? "未归档"
                : Notebooks.FirstOrDefault(item => item.Id == notebookId)?.Name ?? "目标笔记本";
            EditorStatus = $"{noteIds.Count} 篇笔记已移动到“{targetName}”";
        }
    }

    [RelayCommand]
    private async Task DeleteNoteAsync()
    {
        if (SelectedNote is null || IsTrashSelected)
        {
            return;
        }

        await SetDeletedStateAsync(SelectedNote.Model.Id, DateTimeOffset.UtcNow);
        await ReloadNotesAsync();
        EditorStatus = "笔记已移到回收站";
    }

    [RelayCommand]
    private async Task RestoreNoteAsync()
    {
        if (SelectedNote is null || !IsTrashSelected)
        {
            return;
        }

        await SetDeletedStateAsync(SelectedNote.Model.Id, null);
        await ReloadNotesAsync();
        EditorStatus = "笔记已恢复";
    }

    partial void OnSelectedNotebookChanged(NotebookListItem? value)
    {
        _notesTotalCount = null;
        OnPropertyChanged(nameof(IsTrashSelected));
        OnPropertyChanged(nameof(NotesHeading));
        if (!_isInitializing && value is not null)
        {
            if (IsSearchActive)
            {
                SearchQuery = string.Empty;
                return;
            }

            _ = ReloadNotesSafelyAsync();
        }
    }

    partial void OnSelectedNoteChanged(NoteListItem? value)
        => RefreshSelectedNoteState(value, preserveTitleDraft: false);

    private void RefreshSelectedNoteState(NoteListItem? value, bool preserveTitleDraft)
    {
        var storedTitle = string.IsNullOrWhiteSpace(EditableTitle) ? "无标题笔记" : EditableTitle.Trim();
        if (!preserveTitleDraft || value is null || value.Title != storedTitle)
        {
            _suppressTitleChanges = true;
            try { EditableTitle = value?.Title ?? string.Empty; }
            finally { _suppressTitleChanges = false; }
        }
        OnPropertyChanged(nameof(IsEditorEnabled));
        SelectedNoteChanged?.Invoke(this, EventArgs.Empty);
        if (value is null)
        {
            SelectedTagsDisplay = string.Empty;
        }
        else
        {
            _ = LoadSelectedTagsSafelyAsync(value.Model.Id);
        }
    }

    partial void OnSearchQueryChanged(string value)
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = new CancellationTokenSource();
        _notesTotalCount = null;
        OnPropertyChanged(nameof(IsSearchActive));
        OnPropertyChanged(nameof(NotesHeading));
        _ = ReloadSearchDebouncedAsync(_searchCancellation.Token);
    }

    partial void OnEditableTitleChanged(string value)
    {
        if (_suppressTitleChanges || SelectedNote is null || IsTrashSelected)
        {
            return;
        }

        var current = GetLatestNote(SelectedNote.Model.Id);
        var normalizedTitle = string.IsNullOrWhiteSpace(value) ? "无标题笔记" : value.Trim();
        if (current.Title == normalizedTitle)
        {
            return;
        }

        QueueSave(current with
        {
            Title = normalizedTitle,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = current.Version + 1,
            SyncState = SyncState.Dirty,
        });
    }

    private async Task ReloadSearchDebouncedAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (IsSearchActive)
            {
                EditorStatus = "正在搜索…";
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
            }

            await ReloadNotesAsync(cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            logger.Error("Failed to search notes.", exception);
            EditorStatus = "搜索失败，请查看日志";
        }
    }

    private async Task LoadSelectedTagsSafelyAsync(string noteId)
    {
        try
        {
            await LoadSelectedTagsAsync(noteId);
        }
        catch (Exception exception)
        {
            logger.Error($"Failed to load tags for note {noteId}.", exception);
        }
    }

    private async Task LoadSelectedTagsAsync(
        string noteId,
        CancellationToken cancellationToken = default)
    {
        if (tagRepository is null)
        {
            SelectedTagsDisplay = string.Empty;
            return;
        }

        var generation = Interlocked.Increment(ref _tagLoadGeneration);
        var tags = await tagRepository.ListForNoteAsync(noteId, cancellationToken);
        if (generation != _tagLoadGeneration || SelectedNote?.Model.Id != noteId)
        {
            return;
        }

        SelectedTagsDisplay = tags.Count == 0
            ? string.Empty
            : string.Join("  ", tags.Select(tag => $"#{tag.Name}"));
    }

    private async Task ReloadNotebooksAsync(
        string? preferredId = null,
        CancellationToken cancellationToken = default)
    {
        var notebooks = await notebookRepository.ListAsync(cancellationToken);
        var groups = await notebookRepository.ListGroupsAsync(cancellationToken);
        var groupAssignments = await notebookRepository.ListGroupAssignmentsAsync(cancellationToken);
        var tags = tagRepository is null
            ? []
            : await tagRepository.ListAsync(cancellationToken);
        var currentKind = SelectedNotebook?.Kind;
        var currentId = preferredId ?? SelectedNotebook?.Id;

        var wasInitializing = _isInitializing;
        _isInitializing = true;
        Notebooks.Clear();
        if (_showRecentNavigation)
        {
            Notebooks.Add(new NotebookListItem(null, "最近笔记", NotebookKind.Recent));
        }
        Notebooks.Add(new NotebookListItem(null, "全部笔记", NotebookKind.All));
        if (_showUnfiledNavigation)
        {
            Notebooks.Add(new NotebookListItem(null, "未归类", NotebookKind.Unfiled));
        }
        BuildNotebookTree(notebooks, groups, groupAssignments);
        if (tags.Count > 0)
        {
            Notebooks.Add(new NotebookListItem(null, "标签", NotebookKind.TagRoot));
        }
        foreach (var tag in tags)
        {
            Notebooks.Add(new NotebookListItem(tag.Id, tag.Name, NotebookKind.Tag));
        }
        if (_showTrashNavigation)
        {
            Notebooks.Add(new NotebookListItem(null, "回收站", NotebookKind.Trash));
        }
        UpdateGroupNoteCounts();
        UpdateSidebarVisibility();

        SelectedNotebook = Notebooks.FirstOrDefault(item =>
            item.Id == currentId && item.Kind is NotebookKind.User or NotebookKind.Tag or NotebookKind.Group)
            ?? Notebooks.FirstOrDefault(item => item.Kind == currentKind)
            ?? Notebooks[0];
        _isInitializing = wasInitializing;
    }

    private void UpdateGroupNoteCounts()
    {
        var totals = new Dictionary<string, int>();
        foreach (var row in Notebooks.Reverse())
        {
            var count = row.DirectNoteCount + totals.GetValueOrDefault(row.NavigationKey);
            if (row.Kind is NotebookKind.User or NotebookKind.Group) row.NoteCount = count;
            if (row.ParentKey is not null) totals[row.ParentKey] = totals.GetValueOrDefault(row.ParentKey) + count;
        }
    }

    private async Task ReloadNotesSafelyAsync()
    {
        try
        {
            await ReloadNotesAsync();
        }
        catch (Exception exception)
        {
            logger.Error("Failed to reload notes.", exception);
            EditorStatus = "无法加载笔记，请查看日志";
        }
    }

    private async Task ReloadNotesAsync(
        string? preferredNoteId = null,
        CancellationToken cancellationToken = default,
        bool preserveLoadedWindow = false)
    {
        var notebook = SelectedNotebook;
        if (notebook is null)
        {
            HasMoreNotes = false;
            _notesTotalCount = null;
            OnPropertyChanged(nameof(NotesHeading));
            return;
        }

        var generation = Interlocked.Increment(ref _reloadGeneration);
        var searchQuery = SearchQuery;
        var keepWindow = preserveLoadedWindow && _loadedNotesNotebook?.NavigationKey == notebook.NavigationKey;
        var windowSize = keepWindow ? Math.Max(NotePageSize, Notes.Count) : NotePageSize;
        var loadedItems = new List<NoteListItem>();
        var loadedIds = new HashSet<string>();
        var offset = 0;
        string? selectionToFind = null;
        bool hasMore;
        do
        {
            var pageSize = offset < windowSize ? Math.Min(NotePageSize, windowSize - offset) : NotePageSize;
            var page = await LoadNoteItemsAsync(notebook, offset, pageSize + 1, cancellationToken);
            if (generation != _reloadGeneration || SelectedNotebook != notebook || SearchQuery != searchQuery)
            {
                return;
            }

            foreach (var item in page.Take(pageSize))
            {
                if (loadedIds.Add(item.Model.Id)) loadedItems.Add(item);
            }
            offset += pageSize;
            hasMore = page.Count > pageSize;

            // New or reordered notes can push the selection beyond the previous window.
            if (keepWindow && hasMore && offset == windowSize &&
                SelectedNote?.Model.Id is { } outOfWindowId && !loadedIds.Contains(outOfWindowId))
            {
                var stored = await noteRepository.GetAsync(outOfWindowId, cancellationToken);
                var deletedOnly = notebook.Kind == NotebookKind.Trash && string.IsNullOrWhiteSpace(searchQuery);
                if (stored is not null && (stored.DeletedAt is not null) == deletedOnly)
                {
                    selectionToFind = outOfWindowId;
                }
            }
        } while (hasMore && (offset < windowSize ||
            (selectionToFind is not null && !loadedIds.Contains(selectionToFind))));

        if (selectionToFind is not null && !loadedIds.Contains(selectionToFind) && loadedItems.Count > windowSize)
        {
            loadedItems.RemoveRange(windowSize, loadedItems.Count - windowSize);
            hasMore = true;
        }

        var notebooksTask = notebookRepository.ListAsync(cancellationToken);
        var totalCountTask = CountNotesForHeadingAsync(notebook, cancellationToken);
        var localOnlyCountTask = noteRepository.CountLocalOnlyAsync(cancellationToken);
        var totalCount = await totalCountTask;
        var notebookCounts = (await notebooksTask).ToDictionary(item => item.Id, item => item.NoteCount);
        var localOnlyCount = await localOnlyCountTask;
        if (generation != _reloadGeneration || SelectedNotebook != notebook || SearchQuery != searchQuery)
        {
            return;
        }

        foreach (var item in Notebooks.Where(item => item.Kind == NotebookKind.User))
        {
            item.DirectNoteCount = notebookCounts.GetValueOrDefault(item.Id!);
        }
        UpdateGroupNoteCounts();

        var selectedId = preferredNoteId ?? (keepWindow || _loadedNotesNotebook == notebook ? SelectedNote?.Model.Id : null);
        _loadedNotesNotebook = notebook;
        var existingItems = Notes.ToDictionary(item => item.Model.Id);
        var refreshedItems = new List<NoteListItem>(loadedItems.Count);
        foreach (var incoming in loadedItems)
        {
            _knownNotes[incoming.Model.Id] = incoming.Model;
            if (existingItems.TryGetValue(incoming.Model.Id, out var existing))
            {
                existing.UpdateFrom(incoming);
                refreshedItems.Add(existing);
            }
            else refreshedItems.Add(incoming);
        }
        // Preserve the selected object: clearing the collection momentarily clears the bound title box.
        var refreshedIds = refreshedItems.Select(item => item.Model.Id).ToHashSet();
        for (var index = Notes.Count - 1; index >= 0; index--)
        {
            if (!refreshedIds.Contains(Notes[index].Model.Id)) Notes.RemoveAt(index);
        }
        for (var index = 0; index < refreshedItems.Count; index++)
        {
            var item = refreshedItems[index];
            var previousIndex = Notes.IndexOf(item);
            if (previousIndex < 0) Notes.Insert(index, item);
            else if (previousIndex != index) Notes.Move(previousIndex, index);
        }

        HasMoreNotes = hasMore;
        LocalOnlyNoteCount = localOnlyCount;
        _notesTotalCount = totalCount;
        OnPropertyChanged(nameof(NotesHeading));
        var selected = Notes.FirstOrDefault(item => item.Model.Id == selectedId) ?? Notes.FirstOrDefault();
        if (ReferenceEquals(SelectedNote, selected)) RefreshSelectedNoteState(selected, preserveTitleDraft: true);
        else SelectedNote = selected;
        OnPropertyChanged(nameof(HasNotes));
        EditorStatus = Notes.Count == 0
            ? IsSearchActive ? "没有找到匹配的笔记" : "这里还没有笔记"
            : IsSearchActive
                ? HasMoreNotes ? $"显示前 {Notes.Count} 篇搜索结果" : $"找到 {Notes.Count} 篇笔记"
                : HasMoreNotes ? $"已加载 {Notes.Count} 篇，仍有更多" : "本地数据已就绪";
    }

    private string GetNotebookName(string? notebookId)
    {
        if (string.IsNullOrWhiteSpace(notebookId))
        {
            return "未归类";
        }
        var match = Notebooks.FirstOrDefault(item => item.Kind == NotebookKind.User && item.Id == notebookId);
        return match?.Name ?? "未归类";
    }

    /// <summary>
    /// 选中笔记本、笔记本组或“未归类”时，搜索只在其中进行；其余视图（全部、最近、标签等）搜索全部笔记。
    /// </summary>
    private Task<(IReadOnlyList<string>? NotebookIds, bool UnfiledOnly)> GetSearchScopeAsync(
        NotebookListItem notebook, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<(IReadOnlyList<string>?, bool)>(notebook.Kind switch
        {
            NotebookKind.User or NotebookKind.Group => (ScopedNotebookIds(notebook), false),
            NotebookKind.Unfiled => (null, true),
            _ => (null, false),
        });
    }

    /// <summary>搜索范围的名称，仅在范围被限定时有值。</summary>
    private string? SearchScopeName => SelectedNotebook?.Kind is
        NotebookKind.User or NotebookKind.Group or NotebookKind.Unfiled
        ? SelectedNotebook.Name
        : null;

    private async Task<IReadOnlyList<NoteListItem>> LoadNoteItemsAsync(
        NotebookListItem notebook,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        if (IsSearchActive)
        {
            var query = SearchQuery.Trim();
            var (scopeNotebookIds, unfiledOnly) = await GetSearchScopeAsync(notebook, cancellationToken);
            var hits = await noteRepository.SearchAsync(
                query,
                limit,
                offset,
                cancellationToken,
                scopeNotebookIds,
                unfiledOnly);
            var rawNotes = hits.Select(hit =>
                _pendingSaves.TryGetValue(hit.Note.Id, out var pending)
                    ? pending.Note with { IsLocalOnly = hit.Note.IsLocalOnly }
                    : hit.Note).ToList();
            return hits.Select((hit, i) =>
            {
                var note = rawNotes[i];
                var nbName = GetNotebookName(note.NotebookId);
                return new NoteListItem(note, hit.Snippet, query, nbName, showNotebookBadge: true, _paths?.AttachmentsDirectory, _paths?.ThumbnailCacheDirectory);
            }).ToArray();
        }

        IReadOnlyList<Note> notes = notebook.Kind switch
        {
            NotebookKind.Recent => await noteRepository.ListRecentAsync(
                limit, offset, cancellationToken),
            NotebookKind.Tag when notebook.Id is not null =>
                await noteRepository.ListByTagAsync(
                    notebook.Id, limit, offset, cancellationToken),
            NotebookKind.User or NotebookKind.Group when notebook.Id is not null =>
                await noteRepository.ListByNotebookIdsAsync(
                    ScopedNotebookIds(notebook),
                    limit,
                    offset,
                    cancellationToken),
            _ => await noteRepository.ListAsync(
                notebook.Kind == NotebookKind.User ? notebook.Id : null,
                notebook.Kind is NotebookKind.All or NotebookKind.TagRoot or NotebookKind.Trash,
                notebook.Kind == NotebookKind.Trash,
                limit,
                offset,
                cancellationToken),
        };
        var resolvedNotes = notes.Select(storedNote =>
            _pendingSaves.TryGetValue(storedNote.Id, out var pending)
                ? pending.Note with { IsLocalOnly = storedNote.IsLocalOnly }
                : storedNote).ToList();
        var isMultiNotebook = resolvedNotes.Select(n => n.NotebookId ?? "").Distinct().Count() > 1;
        return resolvedNotes.Select(note =>
        {
            var nbName = GetNotebookName(note.NotebookId);
            return new NoteListItem(note, notebookName: nbName, showNotebookBadge: notebook.Kind == NotebookKind.Tag || isMultiNotebook, attachmentsDirectory: _paths?.AttachmentsDirectory, thumbnailCacheDirectory: _paths?.ThumbnailCacheDirectory);
        }).ToArray();
    }

    private async Task<int?> CountNotesForHeadingAsync(
        NotebookListItem notebook,
        CancellationToken cancellationToken)
    {
        return notebook.Kind switch
        {
            NotebookKind.All or NotebookKind.TagRoot =>
                await noteRepository.CountAsync(
                    null, allNotebooks: true, deletedOnly: false, cancellationToken: cancellationToken),
            NotebookKind.Unfiled =>
                await noteRepository.CountAsync(
                    null, allNotebooks: false, deletedOnly: false, cancellationToken: cancellationToken),
            NotebookKind.User or NotebookKind.Group when notebook.Id is not null =>
                await noteRepository.CountByNotebookIdsAsync(
                    ScopedNotebookIds(notebook),
                    cancellationToken),
            _ => null,
        };
    }

    private async Task SetDeletedStateAsync(string noteId, DateTimeOffset? deletedAt)
    {
        var current = GetLatestNote(noteId);
        QueueSave(current with
        {
            DeletedAt = deletedAt,
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = current.Version + 1,
            SyncState = SyncState.Dirty,
        });
        CancelPendingDelay(noteId);
        await SavePendingAsync(noteId);
    }

    private void QueueSave(Note note)
    {
        _knownNotes[note.Id] = note;
        Notes.FirstOrDefault(item => item.Model.Id == note.Id)?.Update(note);
        try
        {
            recoveryService?.SaveDraft(note);
        }
        catch (Exception exception)
        {
            logger.Error($"Failed to persist recovery draft for note {note.Id}.", exception);
        }

        if (!_pendingSaves.TryGetValue(note.Id, out var pending))
        {
            pending = new PendingSave(note);
            _pendingSaves[note.Id] = pending;
        }
        else
        {
            pending.Note = note;
            pending.Revision++;
            pending.IsDirty = true;
        }

        CancelPendingDelay(note.Id);
        pending.DelayCancellation = new CancellationTokenSource();
        var revision = pending.Revision;
        _ = DebounceSaveAsync(note.Id, revision, pending.DelayCancellation.Token);
        EditorStatus = "有未保存更改…";
        UpdateUnsavedState();
    }

    private async Task DebounceSaveAsync(string noteId, long revision, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            await SavePendingAsync(noteId, revision, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SavePendingAsync(
        string noteId,
        long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        if (!_pendingSaves.TryGetValue(noteId, out var pending) ||
            !pending.IsDirty ||
            expectedRevision is not null && pending.Revision != expectedRevision)
        {
            return;
        }

        var snapshot = pending.Note;
        var snapshotRevision = pending.Revision;
        if (SelectedNote?.Model.Id == noteId)
        {
            EditorStatus = "正在保存…";
        }

        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            // Another save or edit may have completed while this one waited for the gate.
            if (!_pendingSaves.TryGetValue(noteId, out pending) || !pending.IsDirty ||
                expectedRevision is not null && pending.Revision != expectedRevision)
            {
                return;
            }
            snapshot = pending.Note;
            snapshotRevision = pending.Revision;
            await Task.Run(() => noteRepository.UpsertAsync(snapshot, cancellationToken), cancellationToken);
            if (attachmentService is not null)
            {
                try
                {
                    await Task.Run(() => attachmentService.ReconcileReferencesAsync(
                        snapshot.Id,
                        snapshot.BodyHtml,
                        cancellationToken), cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.Error($"Failed to reconcile attachments for note {noteId}.", exception);
                }
            }

            // Completing an older disk write must not roll the visible note back over new typing.
            var visibleNote = _pendingSaves.TryGetValue(noteId, out var currentDraft) && currentDraft.IsDirty
                ? currentDraft.Note
                : snapshot;
            _knownNotes[noteId] = visibleNote;
            Notes.FirstOrDefault(item => item.Model.Id == noteId)?.Update(visibleNote);
            NoteSaved?.Invoke(this, EventArgs.Empty);

            if (_pendingSaves.TryGetValue(noteId, out var latest) && latest.Revision == snapshotRevision)
            {
                latest.IsDirty = false;
                latest.DelayCancellation?.Dispose();
                _pendingSaves.Remove(noteId);
                try
                {
                    recoveryService?.ClearDraft(noteId);
                }
                catch (Exception exception)
                {
                    logger.Error($"Failed to clear recovery draft for note {noteId}.", exception);
                }
                if (SelectedNote?.Model.Id == noteId)
                {
                    EditorStatus = $"已保存 · {DateTime.Now:HH:mm:ss}";
                }
            }

            SortNotes();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer draft or explicit flush superseded this debounced save.
        }
        catch (Exception exception)
        {
            logger.Error($"Failed to save note {noteId}.", exception);
            if (SelectedNote?.Model.Id == noteId)
            {
                EditorStatus = "保存失败 · 内容仍保留在内存中";
            }
        }
        finally
        {
            _saveGate.Release();
            UpdateUnsavedState();
        }
    }

    /// <summary>设置笔记排序（不触发重新加载，供启动时使用）。</summary>
    public void ConfigureNoteSort(bool byUpdated, bool descending)
    {
        noteRepository.SortOrder = new NoteSortOrder(byUpdated, descending);
        NoteListItem.ShowUpdatedTime = byUpdated;
    }

    public async Task ChangeNoteSortAsync(bool byUpdated, bool descending)
    {
        ConfigureNoteSort(byUpdated, descending);
        foreach (var item in Notes)
        {
            item.RefreshDateLabel();
        }

        await ReloadNotesAsync();
    }

    private void SortNotes()
    {
        var order = noteRepository.SortOrder;
        Func<NoteListItem, DateTimeOffset> key = order.ByUpdated
            ? item => item.Model.UpdatedAt
            : item => item.Model.CreatedAt;
        var sorted = (order.Descending
            ? Notes.OrderByDescending(key).ThenByDescending(item => item.Model.Id, StringComparer.Ordinal)
            : Notes.OrderBy(key).ThenBy(item => item.Model.Id, StringComparer.Ordinal))
            .ToArray();
        for (var targetIndex = 0; targetIndex < sorted.Length; targetIndex++)
        {
            var currentIndex = Notes.IndexOf(sorted[targetIndex]);
            if (currentIndex != targetIndex)
            {
                Notes.Move(currentIndex, targetIndex);
            }
        }
    }

    private Note GetLatestNote(string noteId) =>
        TryGetLatestNote(noteId, out var note)
            ? note
            : throw new InvalidOperationException($"Note {noteId} is not loaded.");

    private bool TryGetLatestNote(string noteId, out Note note)
    {
        if (_pendingSaves.TryGetValue(noteId, out var pending))
        {
            note = pending.Note;
            return true;
        }

        return _knownNotes.TryGetValue(noteId, out note!);
    }

    private void CancelPendingDelay(string noteId)
    {
        if (_pendingSaves.TryGetValue(noteId, out var pending))
        {
            pending.DelayCancellation?.Cancel();
            pending.DelayCancellation?.Dispose();
            pending.DelayCancellation = null;
        }
    }

    private void CancelPendingSave(string noteId)
    {
        CancelPendingDelay(noteId);
        _pendingSaves.Remove(noteId);
        UpdateUnsavedState();
    }

    private void UpdateUnsavedState() =>
        HasUnsavedChanges = _pendingSaves.Values.Any(pending => pending.IsDirty);

    private sealed class PendingSave(Note note)
    {
        public Note Note { get; set; } = note;

        public long Revision { get; set; } = 1;

        public bool IsDirty { get; set; } = true;

        public CancellationTokenSource? DelayCancellation { get; set; }
    }
}

public sealed class NoteListItem : ObservableObject
{
    private static readonly Regex ImgTagRegex = new(
        @"<img\b(?<attrs>[^>]*?)/?>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SrcAttrRegex = new(
        @"\bsrc\s*=\s*[""'](?<src>[^""']+)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WidthAttrRegex = new(
        @"\bwidth\s*=\s*[""']?(?<width>\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HeightAttrRegex = new(
        @"\bheight\s*=\s*[""']?(?<height>\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 缩略图尺寸变化时递增，使旧尺寸的磁盘缓存失效。
    private const string ThumbnailCacheVersion = "v2|";

    // One shared client: creating an HttpClient per remote thumbnail wastes sockets and handler setup.
    private static readonly System.Net.Http.HttpClient ThumbnailHttpClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly BoundedAsyncCache<ImageSource> ThumbnailCache = new(128, 3);

    public static string? DefaultAttachmentsDirectory { get; set; }
    public static string? DefaultThumbnailCacheDirectory { get; set; }

    private string? _previewOverride;
    private readonly string? _attachmentsDirectory;
    private readonly string? _thumbnailCacheDirectory;
    private ImageSource? _thumbnailSource;
    private int _thumbnailRevision;

    public NoteListItem(
        Note note,
        string? previewOverride = null,
        string matchQuery = "",
        string? notebookName = null,
        bool showNotebookBadge = false,
        string? attachmentsDirectory = null,
        string? thumbnailCacheDirectory = null)
    {
        Model = note;
        _previewOverride = previewOverride;
        MatchQuery = matchQuery;
        NotebookName = notebookName;
        ShowNotebookBadge = showNotebookBadge && !string.IsNullOrWhiteSpace(notebookName);
        _attachmentsDirectory = attachmentsDirectory ?? DefaultAttachmentsDirectory;
        _thumbnailCacheDirectory = thumbnailCacheDirectory ?? DefaultThumbnailCacheDirectory;
        RefreshThumbnail();
    }

    public Note Model { get; private set; }

    public string Title => Model.Title;

    public string TitleDisplay => Model.Title;

    public string Preview => NormalizePreview(_previewOverride ?? Model.BodyText);

    public string MatchQuery { get; private set; }

    public static bool ShowUpdatedTime { get; set; }

    public string UpdatedLabel => Model.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    /// <summary>卡片第四行的时间：与当前排序依据一致（创建时间或修改时间）。</summary>
    public string DateLabel =>
        (ShowUpdatedTime ? Model.UpdatedAt : Model.CreatedAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public void RefreshDateLabel() => OnPropertyChanged(nameof(DateLabel));

    public bool IsLocalOnly => Model.IsLocalOnly;

    public bool IsUnsynced => !IsLocalOnly && Model.SyncState == SyncState.Dirty;

    public string? NotebookName { get; private set; }

    public bool ShowNotebookBadge { get; private set; }

    public ImageSource? ThumbnailSource
    {
        get => _thumbnailSource;
        private set
        {
            if (SetProperty(ref _thumbnailSource, value))
            {
                OnPropertyChanged(nameof(HasThumbnail));
            }
        }
    }

    public bool HasThumbnail => ThumbnailSource is not null;

    private void RefreshThumbnail()
    {
        var revision = Interlocked.Increment(ref _thumbnailRevision);
        var attachDir = _attachmentsDirectory ?? DefaultAttachmentsDirectory;
        var cacheDir = _thumbnailCacheDirectory ?? DefaultThumbnailCacheDirectory;

        var (fastImage, needBg, src, cacheKey) = ResolveThumbnailFast(Model.BodyHtml, attachDir, cacheDir);
        if (fastImage is not null)
        {
            ThumbnailSource = fastImage;
            return;
        }

        if (!needBg || string.IsNullOrEmpty(src) || string.IsNullOrEmpty(cacheKey))
        {
            ThumbnailSource = null;
            return;
        }

        // If in test or no WPF application dispatcher, run synchronously
        if (Application.Current?.Dispatcher is null)
        {
            try
            {
                var img = ThumbnailCache.GetOrCreateAsync(cacheKey,
                    () => GenerateThumbnailFromSourceAsync(src, attachDir, cacheDir, cacheKey)).GetAwaiter().GetResult();
                ThumbnailSource = img;
            }
            catch
            {
                ThumbnailSource = null;
            }
            return;
        }

        _ = ApplyThumbnailAsync(src, attachDir, cacheDir, cacheKey, revision);
    }

    private async Task ApplyThumbnailAsync(string src, string? attachDir, string? cacheDir, string cacheKey, int revision)
    {
        try
        {
            var img = await ThumbnailCache.GetOrCreateAsync(cacheKey,
                () => GenerateThumbnailFromSourceAsync(src, attachDir, cacheDir, cacheKey)).ConfigureAwait(false);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (revision == Volatile.Read(ref _thumbnailRevision)) ThumbnailSource = img;
                });
            }
        }
        catch { /* A closed dispatcher must not turn a thumbnail into a window error. */ }
    }

    private static (ImageSource? Image, bool NeedBackground, string? Src, string? CacheKey) ResolveThumbnailFast(
        string? bodyHtml,
        string? attachmentsDirectory,
        string? cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(bodyHtml))
        {
            return (null, false, null, null);
        }

        foreach (Match match in ImgTagRegex.Matches(bodyHtml))
        {
            var attrs = match.Groups["attrs"].Value;
            var srcMatch = SrcAttrRegex.Match(attrs);
            if (!srcMatch.Success)
            {
                continue;
            }

            var src = srcMatch.Groups["src"].Value.Trim();
            if (string.IsNullOrEmpty(src))
            {
                continue;
            }

            var widthMatch = WidthAttrRegex.Match(attrs);
            var heightMatch = HeightAttrRegex.Match(attrs);
            if (widthMatch.Success && heightMatch.Success &&
                int.TryParse(widthMatch.Groups["width"].Value, out var w) &&
                int.TryParse(heightMatch.Groups["height"].Value, out var h))
            {
                if (w < 32 && h < 32)
                {
                    continue;
                }
            }

            var sourceScope = src.StartsWith("https://lightnote.attachments/", StringComparison.OrdinalIgnoreCase)
                ? attachmentsDirectory + "|" : "";
            var cacheKey = ComputeHash(ThumbnailCacheVersion + sourceScope + cacheDirectory + "|" + src);

            // 1. In-memory cache hit
            if (ThumbnailCache.TryGetValue(cacheKey, out var cached))
            {
                if (cached is not null)
                {
                    return (cached, false, null, null);
                }
                continue;
            }

            return (null, true, src, cacheKey);
        }

        return (null, false, null, null);
    }

    private static async Task<ImageSource?> GenerateThumbnailFromSourceAsync(
        string src,
        string? attachmentsDirectory,
        string? cacheDirectory,
        string cacheKey)
    {
        string? cachePath = cacheDirectory is not null ? Path.Combine(cacheDirectory, $"{cacheKey}.png") : null;
        if (cachePath is not null && File.Exists(cachePath))
        {
            try
            {
                return await Task.Run(() =>
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(cachePath, UriKind.Absolute);
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    return (ImageSource)bitmap;
                }).ConfigureAwait(false);
            }
            catch { try { File.Delete(cachePath); } catch { } }
        }

        if (src.StartsWith("https://lightnote.attachments/", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(attachmentsDirectory) || !Uri.TryCreate(src, UriKind.Absolute, out var uri))
            {
                return null;
            }

            var relativePath = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar);
            var root = Path.GetFullPath(attachmentsDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullPath = Path.GetFullPath(Path.Combine(root + Path.DirectorySeparatorChar, relativePath));
            if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
            if (!File.Exists(fullPath))
            {
                return null;
            }

            return await Task.Run(() => GenerateCroppedThumbnail(fullPath, null, cachePath)).ConfigureAwait(false);
        }

        if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var commaIndex = src.IndexOf(',');
            if (commaIndex < 0) return null;
            return await Task.Run(() => GenerateCroppedThumbnail(null,
                Convert.FromBase64String(src[(commaIndex + 1)..]), cachePath)).ConfigureAwait(false);
        }

        if (File.Exists(src))
        {
            return await Task.Run(() => GenerateCroppedThumbnail(src, null, cachePath)).ConfigureAwait(false);
        }

        if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var bytes = await ThumbnailHttpClient.GetByteArrayAsync(src).ConfigureAwait(false);
                return await Task.Run(() => GenerateCroppedThumbnail(null, bytes, cachePath)).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private static BitmapSource? GenerateCroppedThumbnail(string? sourceFilePath, byte[]? sourceBytes, string? cachePath)
    {
        try
        {
            using Stream stream = sourceBytes is not null ? new MemoryStream(sourceBytes)
                : new FileStream(sourceFilePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.None);

            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            var header = decoder.Frames[0];
            var sourceWidth = header.PixelWidth;
            var sourceHeight = header.PixelHeight;
            stream.Position = 0;
            var frame = new BitmapImage();
            frame.BeginInit();
            frame.CacheOption = BitmapCacheOption.OnLoad;
            frame.StreamSource = stream;
            if (sourceWidth <= sourceHeight) frame.DecodePixelWidth = Math.Min(192, sourceWidth);
            else frame.DecodePixelHeight = Math.Min(192, sourceHeight);
            frame.EndInit();
            frame.Freeze();
            int origW = frame.PixelWidth;
            int origH = frame.PixelHeight;
            if (origW <= 0 || origH <= 0)
            {
                return null;
            }

            int squareSize = Math.Min(origW, origH);
            int cropX = (origW - squareSize) / 2;
            int cropY = (origH - squareSize) / 2;

            var cropped = new CroppedBitmap(frame, new Int32Rect(cropX, cropY, squareSize, squareSize));

            // Keep the existing 192px center square, including its DPI.
            const int targetSize = 192;
            double scale = (double)targetSize / squareSize;

            BitmapSource finalBitmap;
            if (Math.Abs(scale - 1.0) > 0.001)
            {
                finalBitmap = new TransformedBitmap(cropped, new ScaleTransform(scale, scale));
            }
            else
            {
                finalBitmap = cropped;
            }

            // Materialize the small bitmap; a TransformedBitmap alone can retain its full source chain.
            var converted = new FormatConvertedBitmap(finalBitmap, PixelFormats.Pbgra32, null, 0);
            var stride = converted.PixelWidth * 4;
            var pixels = new byte[stride * converted.PixelHeight];
            converted.CopyPixels(pixels, stride, 0);
            finalBitmap = BitmapSource.Create(converted.PixelWidth, converted.PixelHeight,
                finalBitmap.DpiX, finalBitmap.DpiY, PixelFormats.Pbgra32, null, pixels, stride);
            finalBitmap.Freeze();

            if (!string.IsNullOrEmpty(cachePath))
            {
                try
                {
                    var dir = Path.GetDirectoryName(cachePath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var tempPath = $"{cachePath}.tmp_{Guid.NewGuid():N}";
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(finalBitmap));
                    using (var outStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        encoder.Save(outStream);
                    }
                    File.Move(tempPath, cachePath, overwrite: true);
                }
                catch
                {
                    // Ignore disk write errors
                }
            }

            return finalBitmap;
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeHash(string input)
    {
        using var md5 = MD5.Create();
        return Convert.ToHexString(md5.ComputeHash(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private static string NormalizePreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "空笔记";
        }

        var match = Regex.Match(text, @"^\s*\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}\s*");
        if (match.Success)
        {
            var contentAfterTimestamp = text[match.Length..].Trim();
            if (!string.IsNullOrWhiteSpace(contentAfterTimestamp))
            {
                text = contentAfterTimestamp;
            }
        }

        var normalized = string.Join(' ', text.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        return string.IsNullOrWhiteSpace(normalized) ? "空笔记" : normalized;
    }

    public void UpdateFrom(NoteListItem incoming)
    {
        _previewOverride = incoming._previewOverride;
        MatchQuery = incoming.MatchQuery;
        NotebookName = incoming.NotebookName;
        ShowNotebookBadge = incoming.ShowNotebookBadge;
        Update(incoming.Model);
        OnPropertyChanged(nameof(MatchQuery));
    }

    public void UpdateLocalScope(bool isLocalOnly)
    {
        if (Model.IsLocalOnly == isLocalOnly) return;
        Model = Model with { IsLocalOnly = isLocalOnly };
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(IsLocalOnly));
        OnPropertyChanged(nameof(IsUnsynced));
    }

    public void Update(Note updatedNote, string? notebookName = null, bool? showNotebookBadge = null)
    {
        Model = updatedNote;
        if (notebookName is not null)
        {
            NotebookName = notebookName;
        }
        if (showNotebookBadge.HasValue)
        {
            ShowNotebookBadge = showNotebookBadge.Value;
        }
        RefreshThumbnail();
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(TitleDisplay));
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(UpdatedLabel));
        OnPropertyChanged(nameof(DateLabel));
        OnPropertyChanged(nameof(NotebookName));
        OnPropertyChanged(nameof(ShowNotebookBadge));
        OnPropertyChanged(nameof(IsUnsynced));
        OnPropertyChanged(nameof(IsLocalOnly));
    }
}

public sealed record NotebookListItem(
    string? Id,
    string Name,
    NotebookKind Kind,
    string? GroupId = null,
    int SortOrder = 0) : INotifyPropertyChanged
{
    private int _noteCount;
    private bool _isVisible = true;
    private bool _isExpanded;

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpansionIconData)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpansionAction)));
        }
    }

    public string NavigationKey => Kind + ":" + Id;
    public string? ParentKey { get; init; }
    public string? ParentNotebookId { get; init; }
    public int Depth { get; init; }
    public int DirectNoteCount { get; set; }
    public bool HasChildren { get; init; }
    public bool CanExpand => Kind is NotebookKind.Group or NotebookKind.TagRoot || HasChildren;
    public bool ShowExpansionArrow => Kind == NotebookKind.TagRoot;
    public bool ShowNavigationIcon => Kind != NotebookKind.TagRoot;
    public string ExpansionIconData => IsExpanded ? "M6,8 L10,12 L14,8" : "M8,6 L12,10 L8,14";
    public string ExpansionAction => $"{(IsExpanded ? "折叠" : "展开")}{Name}";

    public event PropertyChangedEventHandler? PropertyChanged;

    public int NoteCount
    {
        get => _noteCount;
        set
        {
            if (_noteCount == value) return;
            _noteCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NoteCount)));
        }
    }

    public bool ShowNoteCount => Kind is NotebookKind.User or NotebookKind.Group;

    // NoteCount and PropertyChanged change over time; keep identity stable so the ListBox selection stays valid.
    public bool Equals(NotebookListItem? other)
        => other is not null && Kind == other.Kind && Id == other.Id && GroupId == other.GroupId;

    public override int GetHashCode() => HashCode.Combine(Kind, Id, GroupId);

    public string DisplayName => Name;

    public double Indent => Kind switch
    {
        NotebookKind.User when GroupId is not null => 18,
        NotebookKind.Tag => 14,
        _ => 0,
    };

    public System.Windows.Thickness IndentMargin => new(Depth > 0 ? Depth * 18 : Indent, 0, 0, 0);

    public string IconData => Kind switch
    {
        NotebookKind.Recent => "M10,2 A8,8 0 1 0 18,10 M10,5 V10 L14,12",
        NotebookKind.All => "M4,2 H16 V18 H4 Z M7,6 H13 M7,10 H13 M7,14 H13",
        NotebookKind.Group => "M2,6 H8 L10,8 H18 V17 H2 Z",
        NotebookKind.User when HasChildren => "M2,6 H8 L10,8 H18 V17 H2 Z",
        NotebookKind.Unfiled => "M4,3 H16 V17 H4 Z",
        NotebookKind.User => "M4,3 H14 A2,2 0 0 1 16,5 V17 H6 A2,2 0 0 1 4,15 Z M7,3 V17",
        NotebookKind.Tag => "M3,4 H11 L17,10 L11,16 H3 Z M7,8 A1,1 0 1 0 7.1,8",
        NotebookKind.Trash => "M3,5.5 H17 M7.5,5.5 V3 H12.5 V5.5 M4.8,5.5 L5.8,17 H14.2 L15.2,5.5 M8.5,8.5 V14 M11.5,8.5 V14",
        _ => "M4,3 H16 V17 H4 Z",
    };
}

public enum NotebookKind
{
    Recent,
    All,
    Group,
    Unfiled,
    User,
    Tag,
    Trash,
    TagRoot,
}
