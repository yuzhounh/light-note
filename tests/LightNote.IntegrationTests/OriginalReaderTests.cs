using System.Text;
using System.Text.Json;
using System.Windows;
using LightNote.App;
using LightNote.Core.Abstractions;
using LightNote.Core.Models;
using LightNote.Infrastructure.Storage;
using Microsoft.Web.WebView2.Core;

namespace LightNote.IntegrationTests;

public sealed class OriginalReaderTests
{
    public async Task VerifyAsync()
    {
        var app = new LightNote.App.App(runRuntimeStartup: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var directory = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "tmp", "Original Reader Tests", Guid.NewGuid().ToString("N")));
        var paths = new AppDataPaths(directory);
        var factory = new SqliteConnectionFactory(paths);
        var logger = new ProbeLogger();
        await new SqliteDatabaseInitializer(factory, logger).InitializeAsync();
        var notes = new SqliteNoteRepository(factory);
        var timestamp = DateTimeOffset.Parse("2020-01-02T03:04:05Z");
        await notes.UpsertAsync(new Note { Id = "reader", Title = "Synthetic reader", BodyHtml = "<p>Working copy</p>", BodyText = "Working copy",
            BodyJson = "{\"type\":\"doc\",\"content\":[]}", CreatedAt = timestamp, UpdatedAt = timestamp });
        var files = new AttachmentService(paths, factory);
        var css = await files.StoreFileAsync("reader", "style.css", "text/css", new MemoryStream(Encoding.UTF8.GetBytes(".sample{color:rgb(10,20,30);font-size:28px;font-weight:bold;background-image:url(pixel.png)}body[data-ran]{background:rgb(255,0,255)}")));
        var pixel = await files.StoreFileAsync("reader", "pixel.png", "image/png", new MemoryStream(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")));
        const string html = "<html><head><link rel='stylesheet' href='assets/style.css'></head><body><p class='sample'>原始正文</p><table style='width:333px;border-collapse:collapse;background:rgb(77,88,99)'><tr><td style='height:24px;padding:0'>table</td></tr></table><img src='assets/pixel.png'><script>document.body.setAttribute('data-ran','yes')</script></body></html>";
        var source = new PreservedDocumentService(factory, files);
        await source.SaveAsync("reader", new MemoryStream(Encoding.UTF8.GetBytes(html)), "original.html", html,
            new Dictionary<string, string> { ["assets/style.css"] = css.Id, ["assets/pixel.png"] = pixel.Id });
        var window = new OriginalDocumentWindow(paths, files, (await source.GetAsync("reader"))!) { ShowActivated = false };
        CoreWebView2Frame? frame = null;
        window.Reader.CoreWebView2InitializationCompleted += (_, _) =>
        {
            window.Reader.CoreWebView2.FrameCreated += (_, args) => { frame = args.Frame; Console.WriteLine("Original iframe created."); };
            window.Reader.CoreWebView2.NavigationStarting += (_, args) => Console.WriteLine("Original navigation: " + args.Uri[..Math.Min(args.Uri.Length, 120)]);
            window.Reader.CoreWebView2.FrameNavigationStarting += (_, args) => Console.WriteLine("Original frame navigation: " + args.Uri);
            window.Reader.CoreWebView2.NavigationCompleted += (_, args) => Console.WriteLine("Original navigation completed: " + args.WebErrorStatus);
            window.Reader.CoreWebView2.WebResourceRequested += (_, args) => Console.WriteLine("Original resource: " + args.Request.Uri[..Math.Min(args.Request.Uri.Length, 150)]);
        };
        try
        {
            window.Show();
            await window.Ready.WaitAsync(TimeSpan.FromSeconds(45));
            await WaitAsync(() => Task.FromResult(window.IsReady && frame is not null), "reader frame");
            // A sandboxed original is intentionally inaccessible to frame scripts. Verify its actual paint
            // through the WebView's preview API, without weakening the sandbox to inspect the DOM.
            await using var preview = new MemoryStream();
            await window.Reader.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, preview);
            using var bitmap = SkiaSharp.SKBitmap.Decode(preview.ToArray());
            var coloredText = 0; var scriptBackground = 0; var widestTableRow = 0;
            for (var y = 0; y < bitmap.Height; y++)
            {
                var tablePixels = 0;
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var color = bitmap.GetPixel(x, y);
                    if (color.Red == 10 && color.Green == 20 && color.Blue == 30) coloredText++;
                    if (color.Red == 255 && color.Green == 0 && color.Blue == 255) scriptBackground++;
                    if (color.Red == 77 && color.Green == 88 && color.Blue == 99) tablePixels++;
                }
                widestTableRow = Math.Max(widestTableRow, tablePixels);
            }
            Assert.True(coloredText > 5, "Original CSS text color was not rendered.");
            Assert.Equal(0, scriptBackground);
            var scale = System.Windows.Media.VisualTreeHelper.GetDpi(window.Reader).DpiScaleX;
            Assert.InRange(widestTableRow, (int)Math.Round(333 * scale) - 2, (int)Math.Round(333 * scale) + 2);
            Assert.Equal("\"\"", await window.Reader.CoreWebView2.ExecuteScriptAsync("document.querySelector('iframe').getAttribute('sandbox')"));
            Assert.Equal(timestamp, (await notes.GetAsync("reader"))!.UpdatedAt);
            Assert.Equal("<p>Working copy</p>", (await notes.GetAsync("reader"))!.BodyHtml);
            Console.WriteLine("Preserved reader passed: local CSS and image, source table width, blocked scripts, unchanged working copy and timestamps.");
        }
        catch
        {
            Console.Error.WriteLine($"Original ready={window.IsReady}, frame={frame is not null}, core={window.Reader.CoreWebView2 is not null}");
            if (window.Reader.CoreWebView2 is not null) Console.Error.WriteLine(await window.Reader.CoreWebView2.ExecuteScriptAsync("document.documentElement.outerHTML.slice(0,500)"));
            throw;
        }
        finally
        {
            window.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            app.Shutdown();
        }
    }

    private static async Task WaitAsync(Func<Task<bool>> condition, string message)
    {
        for (var attempt = 0; attempt < 150; attempt++)
        {
            try { if (await condition()) return; } catch { }
            await Task.Delay(30);
        }
        throw new InvalidOperationException("Timed out: " + message);
    }
    private sealed class ProbeLogger : IAppLogger { public void Info(string message) { } public void Error(string message, Exception exception) { } }
}
