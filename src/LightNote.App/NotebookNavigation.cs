using LightNote.Core.Models;

namespace LightNote.App;

public sealed partial class MainViewModel
{
    private void BuildNotebookTree(IReadOnlyList<Notebook> books, IReadOnlyList<NotebookGroup> groups,
        IReadOnlyDictionary<string, string> assignments)
    {
        var groupIds = groups.Select(g => g.Id).ToHashSet();
        var bookIds = books.Select(b => b.Id).ToHashSet();
        var visitedGroups = new HashSet<string>();
        var visitedBooks = new HashSet<string>();
        void Book(Notebook book, int depth, string? parentKey, string? groupId)
        {
            if (!visitedBooks.Add(book.Id)) return;
            var row = new NotebookListItem(book.Id, book.Name, NotebookKind.User, groupId, book.SortOrder)
            {
                Depth = depth, ParentKey = parentKey, ParentNotebookId = book.ParentId,
                HasChildren = books.Any(b => b.ParentId == book.Id), DirectNoteCount = book.NoteCount,
            };
            Notebooks.Add(row);
            foreach (var child in books.Where(b => b.ParentId == book.Id)) Book(child, depth + 1, row.NavigationKey, groupId);
        }
        void Group(NotebookGroup group, int depth, string? parentKey)
        {
            if (!visitedGroups.Add(group.Id)) return;
            var row = new NotebookListItem(group.Id, group.Name, NotebookKind.Group, group.ParentId, group.SortOrder)
                { Depth = depth, ParentKey = parentKey };
            Notebooks.Add(row);
            foreach (var child in groups.Where(g => g.ParentId == group.Id)) Group(child, depth + 1, row.NavigationKey);
            foreach (var book in books.Where(b => (b.ParentId is null || !bookIds.Contains(b.ParentId)) && assignments.GetValueOrDefault(b.Id) == group.Id))
                Book(book, depth + 1, row.NavigationKey, group.Id);
        }
        foreach (var group in groups.Where(g => g.ParentId is null || !groupIds.Contains(g.ParentId))) Group(group, 0, null);
        foreach (var book in books.Where(b => (b.ParentId is null || !bookIds.Contains(b.ParentId)) && !groupIds.Contains(assignments.GetValueOrDefault(b.Id) ?? "")))
            Book(book, 0, null, null);
        // Keep damaged/orphaned legacy records discoverable instead of silently hiding them.
        foreach (var group in groups) if (!visitedGroups.Contains(group.Id)) Group(group, 0, null);
        foreach (var book in books) if (!visitedBooks.Contains(book.Id)) Book(book, 0, null, null);
    }

    private string[] ScopedNotebookIds(NotebookListItem item)
    {
        var index = Notebooks.IndexOf(item);
        if (index < 0) return [];
        item = Notebooks[index];
        var descendants = Notebooks.Skip(index + 1).TakeWhile(row => row.Depth > item.Depth);
        return (item.Kind == NotebookKind.User ? new[] { item }.Concat(descendants) : descendants)
            .Where(row => row.Kind == NotebookKind.User && row.Id is not null).Select(row => row.Id!).ToArray();
    }

    public async Task CreateChildNotebookAsync(string parentId, string name, CancellationToken cancellationToken = default)
    {
        await CreateNotebookAsync(name, cancellationToken, parentNotebookId: parentId);
        _expandedNotebookGroupIds.Add("book:" + parentId);
        UpdateSidebarVisibility();
        SidebarExpansionChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task MoveNotebookIntoAsync(string id, string? parentId, CancellationToken cancellationToken = default)
    {
        await notebookRepository.SetParentAsync(id, parentId, cancellationToken);
        await ReloadNotebooksAsync(id, cancellationToken);
        if (parentId is not null) _expandedNotebookGroupIds.Add("book:" + parentId);
        UpdateSidebarVisibility();
    }

    public async Task MoveGroupIntoAsync(string id, string? parentId, CancellationToken cancellationToken = default)
    {
        var group = (await notebookRepository.ListGroupsAsync(cancellationToken)).Single(g => g.Id == id);
        await notebookRepository.UpsertGroupAsync(group with { ParentId = parentId }, cancellationToken);
        await ReloadNotebooksAsync(id, cancellationToken);
        if (parentId is not null) _expandedNotebookGroupIds.Add(parentId);
        UpdateSidebarVisibility();
    }
}
