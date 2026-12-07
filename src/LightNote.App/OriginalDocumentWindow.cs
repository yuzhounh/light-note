using System.Windows;
using System.Windows.Controls;
using LightNote.Core.Abstractions;
using LightNote.Core.Models;
using LightNote.Infrastructure.Storage;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LightNote.App;

public sealed class OriginalDocumentWindow : Window
{
    public WebView2 Reader { get; } = new();
    public bool IsReady { get; private set; }
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Ready => _ready.Task;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _closed;

    public OriginalDocumentWindow(AppDataPaths paths, IAttachmentService files, PreservedDocument document)
    {
        Title = "原文 - Light Note"; Width = 1000; Height = 760;
        var service = new PreservedDocumentService(new SqliteConnectionFactory(paths), files);
        var cacheRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(paths.RootDirectory, "cache", "Original Readers"));
        var cache = System.IO.Path.Combine(cacheRoot, Guid.NewGuid().ToString("N"));
        var panel = new DockPanel();
        var save = new Button { Content = "保存原文归档…", Margin = new Thickness(12, 8, 12, 8), HorizontalAlignment = HorizontalAlignment.Right };
        save.Click += async (_, _) =>
        {
            try
            {
                var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "原文.zip", Filter = "原文归档 (*.zip)|*.zip" };
                if (dialog.ShowDialog(this) == true) await service.ExportArchiveAsync(document, dialog.FileName);
            }
            catch (Exception exception) { MessageDialog.Show(this, "原文归档未完成：" + exception.Message, "Light Note", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        DockPanel.SetDock(save, Dock.Top);
        panel.Children.Add(save); panel.Children.Add(Reader); Content = panel;
        SourceInitialized += (_, _) => WindowNativeHelper.ApplyNativeFrame(this);
        Closed += (_, _) =>
        {
            _closed = true; _lifetime.Cancel(); _ready.TrySetCanceled();
            Reader.Dispose();
            var resolved = System.IO.Path.GetFullPath(cache);
            if (resolved.StartsWith(cacheRoot + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                try { if (System.IO.Directory.Exists(resolved)) System.IO.Directory.Delete(resolved, true); }
                catch (System.IO.IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        };
        Loaded += async (_, _) =>
        {
            try
            {
                var cancellationToken = _lifetime.Token;
                System.IO.Directory.CreateDirectory(cache);
                var destinations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (source, id) in document.Resources)
                {
                    var uri = PreservedDocumentService.ResourceUri(document, source);
                    var destination = System.IO.Path.GetFullPath(System.IO.Path.Combine(cache,
                        Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')).Replace('/', System.IO.Path.DirectorySeparatorChar)));
                    if (!destination.StartsWith(cache + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                        destination.Equals(System.IO.Path.Combine(cache, "reader.html"), StringComparison.OrdinalIgnoreCase))
                        throw new System.IO.InvalidDataException("原文资源路径无效。");
                    if (destinations.TryGetValue(destination, out var prior) && prior != id)
                        throw new System.IO.InvalidDataException("原文资源路径重名，需先确认资源映射。");
                    destinations[destination] = id;
                    var file = await files.GetFileAsync(document.NoteId, id, cancellationToken) ?? throw new System.IO.InvalidDataException("原文资源缺失。");
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
                    if (file.MimeType == "text/css")
                    {
                        var css = await System.IO.File.ReadAllTextAsync(files.ResolveFilePath(file.RelativePath), cancellationToken);
                        await System.IO.File.WriteAllTextAsync(destination, PreservedDocumentService.LocalizeCss(document, css), cancellationToken);
                    }
                    else
                    {
                        await using var input = new System.IO.FileStream(files.ResolveFilePath(file.RelativePath), System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read, 81920, true);
                        await using var output = new System.IO.FileStream(destination, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.None, 81920, true);
                        await input.CopyToAsync(output, cancellationToken);
                    }
                }
                await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(cache, "reader.html"), await service.BuildReaderAsync(document));
                cancellationToken.ThrowIfCancellationRequested();
                await Reader.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(userDataFolder: paths.WebViewDataDirectory));
                cancellationToken.ThrowIfCancellationRequested();
                Reader.CoreWebView2.Settings.IsScriptEnabled = false;
                Reader.CoreWebView2.Settings.AreHostObjectsAllowed = false;
                Reader.CoreWebView2.SetVirtualHostNameToFolderMapping("lightnote.original", cache, CoreWebView2HostResourceAccessKind.Allow);
                Reader.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
                Reader.CoreWebView2.FrameNavigationStarting += (_, args) => args.Cancel = args.Uri is not ("about:blank" or "about:srcdoc");
                Reader.CoreWebView2.NavigationStarting += (_, args) => args.Cancel = args.Uri != "https://lightnote.original/reader.html";
                Reader.CoreWebView2.NavigationCompleted += (_, args) =>
                {
                    IsReady = args.IsSuccess;
                    if (args.IsSuccess) _ready.TrySetResult();
                    else _ready.TrySetException(new InvalidOperationException("原文加载失败：" + args.WebErrorStatus));
                };
                Reader.Source = new Uri("https://lightnote.original/reader.html");
            }
            catch (Exception exception)
            {
                if (_closed) { _ready.TrySetCanceled(); return; }
                _ready.TrySetException(exception);
                MessageDialog.Show(this, "原文未能打开：" + exception.Message, "Light Note", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
    }
}
