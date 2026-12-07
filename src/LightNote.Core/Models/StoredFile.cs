namespace LightNote.Core.Models;

public sealed record StoredFile(string Id, string Name, string MimeType, long Size, string RelativePath,
    int Width = 0, int Height = 0, DateTimeOffset? OriginalCreatedAt = null, DateTimeOffset? OriginalModifiedAt = null)
{
    public string Url => "https://lightnote.attachments/" + RelativePath;
}

public sealed record PreservedDocument(string NoteId, string OriginalFileId, string Html,
    string MetadataJson, IReadOnlyDictionary<string, string> Resources);
