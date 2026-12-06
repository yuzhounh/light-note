import { ATTACHMENT_URL_PREFIX } from '../sync/attachmentPaths.js'
import { queueOutbox } from '../sync/syncStore.js'
import { attachmentPaths, blobDigest, remapAttachments } from './backupArchive.js'

const IMAGE_EXTENSIONS = {
  'image/png': 'png', 'image/jpeg': 'jpg', 'image/webp': 'webp', 'image/gif': 'gif',
}

export async function copyDeviceNotes({ source, target, ids, notebookId, owner, fetchAttachment }) {
  if (source.name === target.name) throw new Error('请选择账号里的目标笔记本。')
  const selected = [...new Set(ids)]
  const { notes, history } = await source.transaction('r', source.notes, source.note_versions, async () => {
    const notes = await source.notes.bulkGet(selected)
    const history = await source.note_versions.where('note_id').anyOf(selected).toArray()
    return { notes, history }
  })
  if (notes.some(note => !note || note.is_deleted || note.purged_at)) throw new Error('所选笔记已变化，请重新选择。')

  const assets = new Map()
  for (const path of attachmentPaths([...notes, ...history])) {
    const url = ATTACHMENT_URL_PREFIX + path
    const saved = await source.backup_files.get(path)
    const cached = owner ? await source.image_cache.get(`${owner}:${url}`) : null
    const blob = saved?.blob ?? (cached?.owner_uid === owner ? cached?.blob : undefined) ?? await fetchAttachment?.(url)
    const extension = IMAGE_EXTENSIONS[blob?.type]
    if (!blob?.size || !extension || blob.size >= 20 * 1024 ** 2) {
      throw new Error('有附件暂不可上传。请先打开原笔记核对图片，再重试复制。')
    }
    const sha256 = await blobDigest(blob)
    const newPath = `${sha256.slice(0, 2)}/${sha256}.${extension}`
    assets.set(path, { path: newPath, sha256, blob })
  }
  const paths = new Map([...assets].map(([path, file]) => [path, file.path]))
  const newIds = new Map(selected.map(id => [id, crypto.randomUUID()]))
  const timestamp = new Date().toISOString()
  await target.transaction('rw', target.notebooks, target.notes, target.note_versions, target.backup_files, target.sync_outbox, async () => {
    const notebook = await target.notebooks.get(notebookId)
    if (!notebook || notebook.deleted_at) throw new Error('目标笔记本已变化，请重新选择。')
    await target.backup_files.bulkPut([...assets.values()])
    for (const note of notes) {
      const id = newIds.get(note.id)
      const files = [...new Set(attachmentPaths([note]).map(path => paths.get(path)))]
      await target.notes.add({
        id, notebook_id: notebookId, title: note.title, body_text: note.body_text,
        ...remapAttachments(note, paths),
        tags: note.tags, is_pinned: note.is_pinned, is_deleted: 0, version: 1,
        created_at: note.created_at || timestamp, updated_at: timestamp,
        transfer_files: files,
      })
      await queueOutbox('note', id, 'upsert', target)
    }
    await target.note_versions.bulkAdd(history.map(version => ({
      ...version, ...remapAttachments(version, paths),
      note_id: newIds.get(version.note_id), id: crypto.randomUUID(),
    })))
  })
  return { count: notes.length, ids: [...newIds.values()] }
}
