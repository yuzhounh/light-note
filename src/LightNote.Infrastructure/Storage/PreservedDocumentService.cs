using System.Net;
using System.Text.Json;
using AngleSharp.Html.Parser;
using AngleSharp.Dom;
using LightNote.Core.Models;

namespace LightNote.Infrastructure.Storage;

// Originals are immutable from the editor. Saving a working copy never updates this table.
public sealed class PreservedDocumentService(SqliteConnectionFactory factory, LightNote.Core.Abstractions.IAttachmentService files)
{
    public async Task SaveAsync(string noteId, Stream originalBytes, string name, string html,
        IReadOnlyDictionary<string, string>? resources = null, string metadataJson = "{}", CancellationToken cancellationToken = default)
    {
        if (await GetAsync(noteId, cancellationToken) is not null) throw new InvalidOperationException("原文已保留，不能由编辑副本覆盖。");
        using var metadata = JsonDocument.Parse(metadataJson);
        resources ??= new Dictionary<string, string>();
        var ownedResources = new Dictionary<string, string>();
        foreach (var (source, fileId) in resources)
            ownedResources[source] = (await files.GetFileAsync(noteId, fileId, cancellationToken)
                ?? throw new InvalidDataException("原文资源不属于此笔记。")).Id;
        resources = ownedResources;
        var original = await files.StoreFileAsync(noteId, name, "text/html", originalBytes, retainOriginal: true, cancellationToken: cancellationToken);
        await using var connection = await factory.OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO preserved_documents(note_id,original_file_id,html,metadata_json,resources_json)
            VALUES($note,$file,$html,$meta,$resources);
            UPDATE attachments SET retained=1 WHERE note_id=$note AND id IN
                (SELECT value FROM json_each($resources));
            """;
        command.Parameters.AddWithValue("$note", noteId);
        command.Parameters.AddWithValue("$file", original.Id);
        command.Parameters.AddWithValue("$html", html);
        command.Parameters.AddWithValue("$meta", metadataJson);
        command.Parameters.AddWithValue("$resources", JsonSerializer.Serialize(resources));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<PreservedDocument?> GetAsync(string noteId, CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT original_file_id,html,metadata_json,resources_json FROM preserved_documents WHERE note_id=$id;";
        command.Parameters.AddWithValue("$id", noteId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PreservedDocument(noteId, reader.GetString(0), reader.GetString(1), reader.GetString(2),
                JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(3))!) : null;
    }

    public async Task<string> BuildReaderAsync(PreservedDocument document, CancellationToken cancellationToken = default)
    {
        foreach (var id in document.Resources.Values.Distinct())
            if (await files.GetFileAsync(document.NoteId, id, cancellationToken) is null) throw new InvalidDataException("原文资源缺失。");
        // Parse offline: no loader or script engine is configured. Change actual attributes,
        // never text that merely shows HTML/CSS examples inside a code block.
        using var parsed = new HtmlParser().ParseDocument(document.Html);
        foreach (var element in parsed.All)
        {
            foreach (var attribute in new[] { "src", "href", "poster", "background" })
                if (element.GetAttribute(attribute) is { } value && document.Resources.ContainsKey(value))
                    element.SetAttribute(attribute, ResourceUri(document, value).AbsoluteUri);
            if (element.GetAttribute("style") is { } style) element.SetAttribute("style", LocalizeCss(document, style));
            if (element.LocalName == "style") element.TextContent = LocalizeCss(document, element.TextContent);
        }
        foreach (var element in parsed.QuerySelectorAll("base,meta[http-equiv]")) element.Remove();
        // First policy remains restrictive even if the source contains its own meta policies.
        const string policy = "default-src 'none'; img-src https://lightnote.original data:; style-src 'unsafe-inline' https://lightnote.original; font-src https://lightnote.original data:; media-src https://lightnote.original; base-uri https://lightnote.original; form-action 'none'";
        var charset = parsed.CreateElement("meta"); charset.SetAttribute("charset", "utf-8");
        var security = parsed.CreateElement("meta"); security.SetAttribute("http-equiv", "Content-Security-Policy"); security.SetAttribute("content", policy);
        var baseElement = parsed.CreateElement("base"); baseElement.SetAttribute("href", ResourceUri(document, "./").AbsoluteUri);
        parsed.Head!.InsertBefore(baseElement, parsed.Head.FirstChild);
        parsed.Head.InsertBefore(security, parsed.Head.FirstChild);
        parsed.Head.InsertBefore(charset, parsed.Head.FirstChild);
        var content = "<!doctype html>" + parsed.DocumentElement.OuterHtml;
        return "<!doctype html><meta charset='utf-8'><style>html,body{margin:0;height:100%}iframe{border:0;width:100%;height:100%}</style>" +
            "<iframe title='原文' sandbox srcdoc=\"" + WebUtility.HtmlEncode(content) + "\"></iframe>";
    }

    public static Uri ResourceUri(PreservedDocument document, string source)
    {
        var root = new Uri("https://lightnote.original/doc/" + Uri.EscapeDataString(document.NoteId) + "/root/");
        if (Uri.TryCreate(source, UriKind.Absolute, out var absolute))
            return new Uri(root, "remote/" + Uri.EscapeDataString(absolute.Authority) + absolute.AbsolutePath + absolute.Query);
        return new Uri(root, source.Replace('\\', '/'));
    }

    public async Task ExportArchiveAsync(PreservedDocument document, string destination, CancellationToken cancellationToken = default)
    {
        var original = await files.GetFileAsync(document.NoteId, document.OriginalFileId, cancellationToken)
            ?? throw new InvalidDataException("原始文件缺失。");
        var metadata = new List<StoredFile> { original };
        foreach (var id in document.Resources.Values.Distinct())
            metadata.Add(await files.GetFileAsync(document.NoteId, id, cancellationToken) ?? throw new InvalidDataException("原文资源缺失。"));
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                using var zip = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, true);
                async Task AddFile(StoredFile file, string entryName)
                {
                    var entry = zip.CreateEntry(entryName);
                    await using var entryStream = entry.Open();
                    await using var input = File.OpenRead(files.ResolveFilePath(file.RelativePath));
                    await input.CopyToAsync(entryStream, cancellationToken);
                }
                await AddFile(original, "original/" + original.Name);
                foreach (var file in metadata.Skip(1)) await AddFile(file, "resources/" + file.Id + Path.GetExtension(file.RelativePath));
                var manifest = zip.CreateEntry("manifest.json");
                await using var stream = manifest.Open();
                await JsonSerializer.SerializeAsync(stream, new { Version = 1, Document = document, Files = metadata }, cancellationToken: cancellationToken);
            }
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string LocalizeCss(PreservedDocument document, string css) => System.Text.RegularExpressions.Regex.Replace(css,
        "url\\(\\s*(?<quote>['\"]?)(?<value>[^)'\"]+)\\k<quote>\\s*\\)", match =>
            document.Resources.ContainsKey(match.Groups["value"].Value.Trim())
                ? "url(\"" + ResourceUri(document, match.Groups["value"].Value.Trim()).AbsoluteUri + "\")" : match.Value,
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
}
