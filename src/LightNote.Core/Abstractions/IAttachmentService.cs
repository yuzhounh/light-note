using LightNote.Core.Models;

namespace LightNote.Core.Abstractions;

public interface IAttachmentService
{
    Task<StoredFile> StoreFileAsync(string noteId, string fileName, string mimeType, Stream content,
        bool isImage = false, bool retainOriginal = false, CancellationToken cancellationToken = default,
        DateTimeOffset? originalCreatedAt = null, DateTimeOffset? originalModifiedAt = null);
    Task<StoredFile?> GetFileAsync(string noteId, string fileId, CancellationToken cancellationToken = default);
    string ResolveFilePath(string relativePath);
    Task<AttachmentImportResult> ImportAsync(
        string noteId,
        string fileName,
        string declaredMimeType,
        byte[] content,
        CancellationToken cancellationToken = default);

    Task ReconcileReferencesAsync(
        string noteId,
        string bodyHtml,
        CancellationToken cancellationToken = default);

    Task DeleteForNoteAsync(string noteId, CancellationToken cancellationToken = default);

    Task PurgeExpiredAsync(CancellationToken cancellationToken = default);
}
