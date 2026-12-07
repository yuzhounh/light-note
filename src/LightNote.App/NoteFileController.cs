using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LightNote.Core.Abstractions;
using LightNote.Infrastructure.Storage;
using Microsoft.Web.WebView2.Wpf;

namespace LightNote.App;

internal sealed class NoteFileController(WebView2 web, Window owner, AppDataPaths paths, IAttachmentService files,
    IAppLogger logger, Func<string?> noteId, Func<bool> editable, Action<string>? openFile,
    Func<string, Task>? refreshLocalScope)
{
    private static readonly ConditionalWeakTable<WebView2, NoteFileController> Controllers = new();
    private bool _picking;
    public static void Attach(WebView2 web, Window owner, AppDataPaths paths, IAttachmentService files,
        IAppLogger logger, Func<string?> noteId, Func<bool> editable, Action<string>? openFile = null,
        Func<string, Task>? refreshLocalScope = null)
    {
        var controller = new NoteFileController(web, owner, paths, files, logger, noteId, editable, openFile, refreshLocalScope);
        Controllers.Add(web, controller);
        web.CoreWebView2.WebMessageReceived += async (_, args) =>
        {
            if (!args.Source.StartsWith("https://lightnote.editor/", StringComparison.OrdinalIgnoreCase)) return;
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            if (!message.RootElement.TryGetProperty("type", out var type)) return;
            try
            {
                var command = type.GetString();
                if (command == "original.availability") await controller.RefreshOriginalAsync();
                else if (command == "file.pick") await controller.PickAsync();
                else if (command == "original.view") await controller.ViewOriginalAsync();
                else if (command is "file.open" or "file.save")
                {
                    var payload = message.RootElement.GetProperty("payload");
                    if (payload.TryGetProperty("noteId", out var requested) && requested.GetString() != noteId()) return;
                    await controller.ExecuteAsync(command, payload.GetProperty("id").GetString()!);
                }
            }
            catch (Exception exception) { controller.Report(exception); }
        };
    }

    public static Task ExecuteAsync(WebView2 web, string command, string id) => Controllers.TryGetValue(web, out var c)
        ? c.ExecuteAsync(command, id) : Task.CompletedTask;

    private async Task RefreshOriginalAsync()
    {
        var id = noteId();
        if (owner.FindName("OriginalButton") is not Button button) return;
        button.IsEnabled = false;
        if (id is null) return;
        var document = await new PreservedDocumentService(new SqliteConnectionFactory(paths), files).GetAsync(id);
        if (id == noteId()) button.IsEnabled = document is not null;
    }

    private async Task PickAsync()
    {
        var id = noteId();
        if (_picking || id is null || !editable()) return;
        _picking = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Title = "添加文件附件", Multiselect = true, Filter = "所有文件|*.*" };
            if (dialog.ShowDialog(owner) != true || id != noteId()) return;
            var refresh = refreshLocalScope;
            foreach (var path in dialog.FileNames)
            {
                await using var input = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, 81920, true);
                var info = new System.IO.FileInfo(path);
                var file = await files.StoreFileAsync(id, System.IO.Path.GetFileName(path), MimeType(path), input,
                    originalCreatedAt: info.CreationTimeUtc, originalModifiedAt: info.LastWriteTimeUtc);
                if (refresh is not null)
                {
                    try { await refresh(id); }
                    catch (Exception exception) { logger.Error("Failed to refresh local-only note status.", exception); }
                    refresh = null;
                }
                if (id != noteId()) return;
                web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "file.created", payload = new
                {
                    noteId = id, file = new { id = file.Id, src = file.Url, name = file.Name, mimeType = file.MimeType, size = file.Size },
                } }));
            }
        }
        finally { _picking = false; }
    }

    private async Task ExecuteAsync(string command, string fileId)
    {
        var id = noteId();
        if (id is null) return;
        var file = await files.GetFileAsync(id, fileId) ?? throw new System.IO.FileNotFoundException("附件不存在。");
        var path = files.ResolveFilePath(file.RelativePath);
        if (command == "file.save")
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = file.Name, Filter = "所有文件|*.*" };
            if (dialog.ShowDialog(owner) == true) System.IO.File.Copy(path, dialog.FileName, true);
        }
        else
        {
            // Open a named working copy: external programs must never edit content-addressed originals.
            var folder = System.IO.Path.Combine(paths.RootDirectory, "cache", "Opened Attachments", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(folder);
            var name = string.Concat(file.Name.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            if (name is "." or ".." or "") name = "附件.bin";
            var copy = System.IO.Path.Combine(folder, name);
            System.IO.File.Copy(path, copy, true);
            if (openFile is not null) openFile(copy);
            else Process.Start(new ProcessStartInfo(copy) { UseShellExecute = true });
        }
    }

    private async Task ViewOriginalAsync()
    {
        var id = noteId();
        if (id is null) return;
        var original = await new PreservedDocumentService(new SqliteConnectionFactory(paths), files).GetAsync(id);
        if (id != noteId() || original is null) return;
        new OriginalDocumentWindow(paths, files, original) { Owner = owner }.Show();
    }

    private void Report(Exception exception)
    {
        logger.Error("File attachment action failed.", exception);
        MessageDialog.Show(owner, "附件操作未完成：" + exception.Message, "Light Note", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private static string MimeType(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".txt" => "text/plain", ".csv" => "text/csv", ".mp3" => "audio/mpeg", ".wav" => "audio/wav",
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".svg" => "image/svg+xml", ".css" => "text/css",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".zip" => "application/zip", _ => "application/octet-stream",
    };
}
