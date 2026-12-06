import { db as localDatabase } from './database.js'
import { invalidateDownloadState } from '../sync/syncCursor.js'
import { purgedNote } from '../sync/syncStore.js'
import { ATTACHMENT_URL_PREFIX, attachmentPaths, normalizeAttachmentPath } from '../sync/attachmentPaths.js'
import { getCachedImageBlob } from '../sync/imageCache.js'
import { draftNoteId } from '../sync/noteDrafts.js'
import { BACKUP_TABLES, isBackupArchive, readBackupArchive, writeBackupArchive } from './backupArchive.js'
import { saveBackupFile } from './backupFileIO.js'
import { backupConflicts, restoreBackupTables } from './backupRestore.js'

export { isBackupArchive }

export async function getStoredAttachment(db, src, owner) {
  if (!src?.startsWith(ATTACHMENT_URL_PREFIX)) return null
  const path = normalizeAttachmentPath(src.slice(ATTACHMENT_URL_PREFIX.length))
  if (!path) return null
  return (await db.backup_files.get(path))?.blob ?? await getCachedImageBlob(ATTACHMENT_URL_PREFIX + path, owner, db)
}

export async function createCompleteBackup(db = localDatabase, { owner, fetchAttachment } = {}) {
  const tables = {}
  const assets = new Map()
  const paths = await db.transaction('r', [...BACKUP_TABLES.map(name => db.table(name)), db.backup_files], async () => {
    for (const name of BACKUP_TABLES) tables[name] = await db.table(name).toArray()
    tables.notes = tables.notes.map(note => {
      const { list_state, list_notebook, list_created, list_updated, list_card, search_grams,
        sync_base_key, server_revision, transfer_files, ...data } = note
      return note.purged_at ? { ...purgedNote(note.id, note.purged_at, data), version: note.version } : data
    })
    const notes = tables.notes.filter(note => !note.purged_at)
    const noteIds = new Set(notes.map(note => note.id))
    tables.note_versions = tables.note_versions.filter(version => noteIds.has(version.note_id))
    tables.editor_drafts = tables.editor_drafts.filter(draft => noteIds.has(draftNoteId(draft)))
      .sort((a, b) => (a.captured_at ?? 0) - (b.captured_at ?? 0))
      .map(draft => ({ ...draft, id: draftNoteId(draft), draft_id: draft.id }))
    tables.note_tags = tables.note_tags.filter(link => noteIds.has(link.note_id))
    const referenced = new Set(attachmentPaths([...notes, ...tables.note_versions, ...tables.editor_drafts]))
    tables.attachments = tables.attachments.filter(file => referenced.has(normalizeAttachmentPath(file.relative_path)))
    for (const file of await db.backup_files.bulkGet([...referenced])) {
      if (file?.blob) assets.set(file.path, file.blob)
    }
    return referenced
  })
  const missing = []
  for (const path of paths) {
    if (assets.has(path)) continue
    const src = ATTACHMENT_URL_PREFIX + path
    const cached = await getCachedImageBlob(src, owner, db)
    if (cached) {
      assets.set(path, cached)
      continue
    }
    try {
      const blob = await fetchAttachment?.(src)
      if (blob?.size) assets.set(path, blob)
      else missing.push(path)
    } catch {
      missing.push(path)
    }
  }
  if (missing.length) throw new Error(`有 ${missing.length} 个引用附件暂不可用。请登录来源账号或联网后重试。`)
  return writeBackupArchive(tables, assets)
}

export async function exportBackup(db = localDatabase, options) {
  const blob = await createCompleteBackup(db, options)
  return saveBackupFile(blob, `LightNote_Backup_${new Date().toISOString().slice(0, 10)}.zip`)
}

export async function readBackup(file) {
  if (await isBackupArchive(file)) return { ...await readBackupArchive(file), complete: true }
  const data = JSON.parse(await file.text())
  if (!Array.isArray(data?.notebooks) || !Array.isArray(data.notes)) {
    throw new Error('无效的 LightNote 备份文件格式。')
  }
  return { tables: { notebooks: data.notebooks, notes: data.notes }, attachments: [], complete: false }
}

export function inspectBackupConflicts(db, backup) {
  return db.transaction('r', db.notes, db.notebooks, db.note_versions, db.editor_drafts, db.backup_files,
    () => backupConflicts(db, backup.tables, backup.attachments))
}

export async function restoreBackup(backup, db = localDatabase) {
  const { tables, attachments, complete } = backup
  const copies = await db.transaction('rw', [...BACKUP_TABLES.map(name => db.table(name)), db.backup_files, db.settings], async () => {
    const copies = await restoreBackupTables(db, tables, attachments)
    await invalidateDownloadState(db)
    return copies
  })
  return { notebooks: tables.notebooks.length, notes: tables.notes.length,
    ...(complete ? { versions: tables.note_versions.length, drafts: tables.editor_drafts.length, attachments: attachments.length } : {}),
    ...(copies ? { copies } : {}) }
}

export async function importBackup(file, db = localDatabase) {
  return restoreBackup(await readBackup(file), db)
}
