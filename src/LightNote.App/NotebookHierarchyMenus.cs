using System.Windows;
using System.Windows.Controls;

namespace LightNote.App;

public partial class MainWindow
{
    private void AddHierarchyMenus(ContextMenu menu, NotebookListItem item)
    {
        if (item.Kind is not (NotebookKind.Group or NotebookKind.User) || item.Id is null) return;
        var create = new MenuItem { Header = item.Kind == NotebookKind.Group ? "新建子笔记本组…" : "新建子笔记本…" };
        create.Click += async (_, _) => await PromptHierarchyAsync(create.Header.ToString()!, async name =>
        {
            if (item.Kind == NotebookKind.Group) await _viewModel.CreateNotebookGroupAsync(name, parentId: item.Id);
            else await _viewModel.CreateChildNotebookAsync(item.Id, name);
        });
        menu.Items.Add(create);
        var move = new MenuItem { Header = item.Kind == NotebookKind.Group ? "移动到其他组内" : "移动到其他笔记本内" };
        void AddDestination(string label, string? parentId, bool enabled = true)
        {
            var entry = new MenuItem { Header = label, IsEnabled = enabled };
            entry.Click += async (_, _) =>
            {
                try
                {
                    if (item.Kind == NotebookKind.Group) await _viewModel.MoveGroupIntoAsync(item.Id, parentId);
                    else await _viewModel.MoveNotebookIntoAsync(item.Id, parentId);
                }
                catch (Exception exception) { MessageDialog.Show(this, exception.Message, "移动目录", MessageBoxButton.OK, MessageBoxImage.Information); }
            };
            move.Items.Add(entry);
        }
        AddDestination("移到顶层", null, item.ParentKey is not null);
        foreach (var target in _viewModel.Notebooks.Where(candidate => candidate.Kind == item.Kind && candidate.Id != item.Id))
        {
            var ancestor = target;
            var visited = new HashSet<string>();
            while (ancestor.ParentKey is not null && visited.Add(ancestor.NavigationKey))
            {
                if (ancestor.ParentKey == item.NavigationKey) break;
                ancestor = _viewModel.Notebooks.FirstOrDefault(row => row.NavigationKey == ancestor.ParentKey) ?? ancestor;
            }
            if (ancestor.ParentKey == item.NavigationKey) continue;
            AddDestination(SidebarPath(target), target.Id);
        }
        menu.Items.Add(move);
    }

    private string SidebarPath(NotebookListItem item)
    {
        var names = new List<string> { item.Name };
        var visited = new HashSet<string>();
        while (item.ParentKey is not null && visited.Add(item.NavigationKey))
        {
            var parent = _viewModel.Notebooks.FirstOrDefault(row => row.NavigationKey == item.ParentKey);
            if (parent is null) break;
            names.Insert(0, parent.Name); item = parent;
        }
        return string.Join(" / ", names);
    }

    private async Task PromptHierarchyAsync(string title, Func<string, Task> action)
    {
        if (_notebookDialogOpen) return;
        _notebookDialogOpen = true;
        try
        {
            var dialog = new TextPromptDialog(title.TrimEnd('…'), "输入名称：") { Owner = this };
            if (dialog.ShowDialog() == true) await action(dialog.Value);
        }
        catch (Exception exception) { MessageDialog.Show(this, exception.Message, title, MessageBoxButton.OK, MessageBoxImage.Information); }
        finally { _notebookDialogOpen = false; }
    }
}
