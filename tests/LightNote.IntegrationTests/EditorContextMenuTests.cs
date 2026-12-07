using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LightNote.App;
using LightNote.Core.Abstractions;
using LightNote.Infrastructure.Storage;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Clipboard = System.Windows.Clipboard;

namespace LightNote.IntegrationTests;

public sealed class EditorContextMenuTests
{
    public async Task VerifyAsync()
    {
        var app = new LightNote.App.App(runRuntimeStartup: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var paths = new AppDataPaths(Path.Combine(Directory.GetCurrentDirectory(), "tmp", "editor-context-menu", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(paths.AttachmentsDirectory);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
            4, 4, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, Enumerable.Repeat((byte)255, 64).ToArray(), 16)));
        using (var imageFile = File.Create(Path.Combine(paths.AttachmentsDirectory, "test.png"))) encoder.Save(imageFile);
        var clipboard = new DataObject();
        if (Clipboard.GetDataObject() is { } oldClipboard)
            foreach (var format in oldClipboard.GetFormats(autoConvert: false))
                if (oldClipboard.GetData(format, autoConvert: false) is { } data) clipboard.SetData(format, data);
        var web = new WebView2();
        var owner = new Window { Title = "LightNote 编辑菜单验证", Width = 900, Height = 650, Content = web, ShowActivated = false };
        ContextMenu? opened = null;
        var external = new List<string>();
        var logger = new ProbeLogger();
        var fileFactory = new SqliteConnectionFactory(paths);
        await new SqliteDatabaseInitializer(fileFactory, logger).InitializeAsync();
        await new SqliteNoteRepository(fileFactory).UpsertAsync(new LightNote.Core.Models.Note
        {
            Id = "native-menu-test", Title = "synthetic", BodyHtml = "<p></p>", BodyJson = "{}", BodyText = "",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
        });
        var fileService = new AttachmentService(paths, fileFactory);
        var openedFiles = new List<string>();
        var requests = 0;
        owner.Show();
        try
        {
            await web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(userDataFolder: paths.WebViewDataDirectory));
            web.CoreWebView2.SetVirtualHostNameToFolderMapping("lightnote.editor", Path.Combine(AppContext.BaseDirectory, "Editor"), CoreWebView2HostResourceAccessKind.DenyCors);
            web.CoreWebView2.SetVirtualHostNameToFolderMapping("lightnote.attachments", paths.AttachmentsDirectory, CoreWebView2HostResourceAccessKind.DenyCors);
            typeof(MainWindow).Assembly.GetType("LightNote.App.EditorContextMenu", throwOnError: true)!
                .GetMethod("Attach", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [web, owner, paths, logger, (Action<string>)(uri => external.Add(uri))]);
            typeof(MainWindow).Assembly.GetType("LightNote.App.NoteFileController", throwOnError: true)!
                .GetMethod("Attach", BindingFlags.Public | BindingFlags.Static)!
                .Invoke(null, [web, owner, paths, fileService, logger, (Func<string?>)(() => "native-menu-test"), (Func<bool>)(() => true), (Action<string>)(path => openedFiles.Add(path))]);
            web.CoreWebView2.NewWindowRequested += (_, args) => { args.Handled = true; external.Add(args.Uri); };
            web.CoreWebView2.ContextMenuRequested += (_, _) => requests++;
            web.Source = new Uri("https://lightnote.editor/index.html");
            await WaitAsync(async () => await Script("Boolean(window.lightNoteEditor)") == "true", "editor bridge");
            web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "note.load", payload = new
            {
                id = "native-menu-test", title = "menu", html = "<p>alpha beta</p><p><a href=\"https://example.com\">Example</a></p>" +
                    "<img src=\"https://lightnote.attachments/test.png\" width=\"200px\" data-image-width-mode=\"manual\" data-image-base-width=\"200\">",
                readOnly = false,
            } }));
            await WaitAsync(async () => await Script("Boolean(document.querySelector('.tiptap')?.editor?.isEditable)") == "true", "editable note");
            await Script("window.menuEditor = document.querySelector('.tiptap').editor; menuEditor.commands.setTextSelection({from:1,to:6})");
            var menu = await OpenAsync(".tiptap p");
            Assert.True(Find(menu, "复制").IsEnabled);
            Assert.Equal("Ctrl+K", Find(menu, "添加链接…").InputGestureText);
            Assert.DoesNotContain(menu.Items.OfType<MenuItem>(), item => item.Header?.ToString()?.Contains("刷新") == true);
            Assert.Equal("5", await Script("menuEditor.state.selection.to-menuEditor.state.selection.from"));
            Choose(menu, "复制");
            await WaitAsync(() => Task.FromResult(Clipboard.ContainsText() && Clipboard.GetText() == "alpha"), "native copy");

            Clipboard.SetText("Z");
            await Script("menuEditor.commands.setTextSelection(6)");
            menu = await OpenAsync(".tiptap p", rightEdge: true);
            Assert.True(Find(menu, "粘贴").IsEnabled);
            Choose(menu, "粘贴");
            await WaitAsync(async () => (await Script("menuEditor.getText()")).Contains("Z"), "native paste");

            Clipboard.SetText("**literal**");
            menu = await OpenAsync(".tiptap p", rightEdge: true);
            Choose(menu, "粘贴为纯文本");
            await WaitAsync(async () => (await Script("menuEditor.getText()")).Contains("**literal**"), "plain paste");
            Assert.Equal("false", await Script("Boolean(document.querySelector('.tiptap strong'))"));

            menu = await OpenAsync(".tiptap a");
            Assert.True(Find(menu, "编辑链接…").IsEnabled);
            Choose(menu, "用默认浏览器打开");
            await WaitAsync(() => Task.FromResult(external.Count == 1), "external link callback");
            Assert.Equal("https://example.com", external[0]);

            // Exercise the actual WPF dialog through both native menus and Ctrl+K.
            await Script("menuEditor.commands.setTextSelection({from:1,to:6})");
            menu = await OpenAsync(".tiptap p");
            var addDialog = HandleLinkDialog("www.example.org", "", "添加链接", "alpha");
            Choose(menu, "添加链接…");
            await addDialog;
            await WaitAsync(async () => await Script("document.querySelector('.tiptap a').getAttribute('href')") == "\"https://www.example.org\"", "selected text link");
            Assert.Equal("alpha", JsonSerializer.Deserialize<string>(await Script("document.querySelector('.tiptap a').textContent")));
            await Script("menuEditor.commands.setTextSelection(2);menuEditor.commands.focus()");
            var longUrl = "https://example.net/" + new string('a', 150);
            var editDialog = HandleLinkDialog(longUrl, "", "编辑链接", "alpha");
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                new { type = "rawKeyDown", key = "k", code = "KeyK", windowsVirtualKeyCode = 75, modifiers = 2 }));
            await editDialog;
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                new { type = "keyUp", key = "k", code = "KeyK", windowsVirtualKeyCode = 75, modifiers = 2 }));
            await WaitAsync(async () => JsonSerializer.Deserialize<string>(await Script("document.querySelector('.tiptap a').getAttribute('href')")) == longUrl, "long URL edit");
            await Script("menuEditor.commands.focus();menuEditor.commands.setTextSelection(menuEditor.state.doc.child(0).nodeSize-1)");
            var emailDialog = HandleLinkDialog("jxbaby2026@gmail.com", "联系我", "添加链接", "");
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                new { type = "rawKeyDown", key = "k", code = "KeyK", windowsVirtualKeyCode = 75, modifiers = 2 }));
            await emailDialog;
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                new { type = "keyUp", key = "k", code = "KeyK", windowsVirtualKeyCode = 75, modifiers = 2 }));
            await WaitAsync(async () => await Script("Boolean(document.querySelector('.tiptap a[href=\"mailto:jxbaby2026@gmail.com\"]'))") == "true", "email insertion");

            var file = await fileService.StoreFileAsync("native-menu-test", "原始报告.csv", "text/csv", new MemoryStream(System.Text.Encoding.UTF8.GetBytes("a,b\n1,2")));
            web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "file.created", payload = new
            {
                noteId = "native-menu-test", file = new { id = file.Id, src = file.Url, name = file.Name, mimeType = file.MimeType, size = file.Size },
            } }));
            await WaitAsync(async () => await Script("Boolean(document.querySelector('.file-attachment'))") == "true", "file card insertion");
            menu = await OpenAsync(".file-attachment");
            Assert.True(Find(menu, "附件另存为…").IsEnabled);
            Choose(menu, "打开附件副本");
            await WaitAsync(() => Task.FromResult(openedFiles.Count == 1), "owned file open callback");
            Assert.Equal(file.Name, Path.GetFileName(openedFiles[0]));
            Assert.NotEqual(fileService.ResolveFilePath(file.RelativePath), openedFiles[0]);
            await File.WriteAllTextAsync(openedFiles[0], "edited outside LightNote");
            Assert.Equal("a,b\n1,2", await File.ReadAllTextAsync(fileService.ResolveFilePath(file.RelativePath)));
            menu = await OpenAsync(".file-attachment");
            Choose(menu, "移除附件");
            await WaitAsync(async () => await Script("Boolean(document.querySelector('.file-attachment'))") == "false", "file card removal");
            await Script("menuEditor.commands.undo()");
            Assert.Equal("true", await Script("Boolean(document.querySelector('.file-attachment'))"));

            menu = await OpenAsync(".tiptap img");
            Assert.True(Find(menu, "复制图片").IsEnabled);
            Assert.True(Find(menu, "图片另存为…").IsEnabled);
            Choose(menu, "复制图片");
            await WaitAsync(() => Task.FromResult(Clipboard.ContainsImage()), "native image copy");
            await Script("window.__openMathModal({isExisting:false,isBlock:false,latex:'x^2',pos:1,to:1})");
            await WaitAsync(async () => await Script("Boolean(document.querySelector('.math-modal-input'))") == "true", "formula dialog");
            Clipboard.SetText("y^2");
            menu = await OpenAsync(".math-modal-input");
            Assert.True(Find(menu, "粘贴").IsEnabled);
            Choose(menu, "粘贴");
            await WaitAsync(async () => (await Script("document.querySelector('.math-modal-input').value")).Contains("y^2"), "formula-field native paste");
            await Script("[...document.querySelectorAll('.math-modal-footer button')].find(b=>b.textContent==='取消').click();menuEditor.commands.setTextSelection(1);menuEditor.commands.focus()");
            opened = null;
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                new { type = "rawKeyDown", key = "F10", code = "F10", windowsVirtualKeyCode = 121, modifiers = 8 }));
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(
                new { type = "keyUp", key = "F10", code = "F10", windowsVirtualKeyCode = 121, modifiers = 8 }));
            await WaitAsync(() => { opened = ((FrameworkElement)web).ContextMenu; return Task.FromResult(opened?.IsOpen == true && opened.IsVisible); }, "keyboard context menu");
            Assert.Equal("全选", Find(opened!, "全选").Header);
            opened!.IsOpen = false;
            Assert.Empty(logger.Errors);
            Console.WriteLine("Native editor menus: file card/open/save availability/remove/undo, links, Ctrl+K, clipboard, images and formulas passed.");
        }
        finally
        {
            if (opened?.IsOpen == true) opened.IsOpen = false;
            web.Dispose();
            owner.Close();
            Clipboard.SetDataObject(clipboard, copy: true);
            app.Shutdown();
        }

        Task<string> Script(string code) => web.CoreWebView2.ExecuteScriptAsync(code);

        Task HandleLinkDialog(string address, string label, string title, string expectedText)
        {
            var done = new TaskCompletionSource();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            var attempts = 0;
            timer.Tick += (_, _) =>
            {
                if (System.Windows.Application.Current.Windows.OfType<LinkDialog>().FirstOrDefault() is not { } dialog)
                {
                    if (++attempts < 150) return;
                    timer.Stop();
                    done.SetException(new InvalidOperationException("Link dialog did not open."));
                    return;
                }
                timer.Stop();
                try
                {
                    Assert.Equal(title, dialog.Title);
                    var addressBox = (TextBox)dialog.FindName("AddressBox");
                    var labelBox = (TextBox)dialog.FindName("LabelBox");
                    Assert.Equal(expectedText, labelBox.Text);
                    Assert.Equal(expectedText.Length > 0 || title == "编辑链接", labelBox.IsReadOnly);
                    addressBox.Text = address;
                    if (!labelBox.IsReadOnly) labelBox.Text = label;
                    ((Button)dialog.FindName("AcceptButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    done.SetResult();
                }
                catch (Exception exception) { dialog.Close(); done.SetException(exception); }
            };
            timer.Start();
            return done.Task;
        }

        async Task<ContextMenu> OpenAsync(string selector, bool rightEdge = false)
        {
            opened = null;
            owner.Activate();
            web.Focus();
            var json = await Script($$"""
                (()=>{const r=document.querySelector({{JsonSerializer.Serialize(selector)}}).getBoundingClientRect();
                  return {x:{{(rightEdge ? "r.right-10" : "r.left+10")}}, y:r.top+Math.min(10,r.height/2)};})()
                """);
            using var point = JsonDocument.Parse(json);
            var x = point.RootElement.GetProperty("x").GetDouble();
            var y = point.RootElement.GetProperty("y").GetDouble();
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(
                new { type = "mousePressed", x, y, button = "right", buttons = 2, clickCount = 1 }));
            await web.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(
                new { type = "mouseReleased", x, y, button = "right", buttons = 0, clickCount = 1 }));
            try { await WaitAsync(() => { opened = ((FrameworkElement)web).ContextMenu; return Task.FromResult(opened?.IsOpen == true && opened.IsVisible); }, "native WPF context menu"); }
            catch
            {
                Console.Error.WriteLine($"Context requests={requests}, menu loaded={opened is not null}, open={opened?.IsOpen}, active={owner.IsActive}");
                Console.Error.WriteLine(await Script("JSON.stringify(window.lightNoteEditor.contextMenu.read())"));
                throw;
            }
            Assert.True(opened!.IsVisible);
            return opened!;
        }
    }

    private static MenuItem Find(ContextMenu menu, string label) => menu.Items.OfType<MenuItem>().Single(item => item.Header?.ToString() == label);

    private static void Choose(ContextMenu menu, string label)
    {
        var item = Find(menu, label);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        menu.IsOpen = false;
    }

    private static async Task WaitAsync(Func<Task<bool>> ready, string operation)
    {
        for (var attempt = 0; attempt < 150; attempt++)
        {
            if (await ready()) return;
            await Task.Delay(20);
        }
        throw new InvalidOperationException("Timed out waiting for " + operation);
    }

    private sealed class ProbeLogger : IAppLogger
    {
        public List<string> Errors { get; } = [];
        public void Info(string message) { }
        public void Error(string message, Exception exception) { Errors.Add(message); Console.Error.WriteLine(exception); }
    }
}
