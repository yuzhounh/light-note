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
  const needed = [...paths].filter(path => !assets.has(path))
  const missing = new Map()
  let next = 0
  await Promise.all(Array.from({ length: Math.min(3, needed.length) }, async () => {
    while (next < needed.length) {
      const path = needed[next++]
      const src = ATTACHMENT_URL_PREFIX + path
      try {
        const blob = await getCachedImageBlob(src, owner, db) ?? await fetchAttachment?.(src)
        if (blob?.size) assets.set(path, blob)
        else missing.set(path, '当前没有可用文件')
      } catch (error) {
        const code = String(error?.code || '')
        const reason = /unauthorized|permission-denied/.test(code) ? '没有附件访问权限' :
          /object-not-found|not-found/.test(code) ? '来源账号中找不到此文件' : '读取失败，请检查网络后重试'
        missing.set(path, reason)
      }
    }
  }))
  if (missing.size) {
    const titles = new Map(tables.notes.map(note => [note.id, note.title]))
    const samples = new Set(needed.filter(path => missing.has(path)).slice(0, 4))
    const references = new Map()
    for (const record of [...tables.notes, ...tables.note_versions, ...tables.editor_drafts]) {
      for (const path of attachmentPaths([record])) {
        if (samples.has(path) && !references.has(path)) references.set(path, titles.get(draftNoteId(record)))
      }
    }
    const details = [...samples].map(path => {
      const title = references.get(path) || '无标题笔记'
      return `「${title.slice(0, 60)}」/${path.split('/').at(-1)}：${missing.get(path)}`
    })
    throw new Error(`有 ${missing.size} 个引用附件暂不可用。${details.join('；')}。请登录来源账号或联网后重试。`)
  }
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

const receiptKey = archiveId => `backup-restore:${archiveId}`

async function previousRestore(db, backup) {
  const receipt = backup.archiveId ? (await db.settings.get(receiptKey(backup.archiveId)))?.value : null
  const available = async (table, rows = []) => {
    const records = await table.bulkGet(rows.map(([, id]) => id))
    return new Map(rows.filter((_, index) => records[index] && !records[index].purged_at &&
      !(table === db.notebooks && records[index].deleted_at)))
  }
  return {
    notes: await available(db.notes, receipt?.notes),
    notebooks: await available(db.notebooks, receipt?.notebooks),
  }
}

export async function inspectBackupRestore(db, backup) {
  return db.transaction('r', db.notes, db.notebooks, db.note_versions, db.editor_drafts, db.backup_files, db.settings, async () => {
    const prior = await previousRestore(db, backup)
    const pending = {
      ...backup.tables,
      notes: backup.tables.notes.filter(note => !prior.notes.has(note.id)),
      notebooks: backup.tables.notebooks.filter(book => !prior.notebooks.has(book.id)),
    }
    const conflicts = pending.notes.length ? await backupConflicts(db, pending, backup.attachments) : []
    return { conflicts, skipped: prior.notes.size }
  })
}

export async function inspectBackupConflicts(db, backup) {
  return (await inspectBackupRestore(db, backup)).conflicts
}

export async function restoreBackup(backup, db = localDatabase) {
  const { tables, attachments, complete } = backup
  return db.transaction('rw', [...BACKUP_TABLES.map(name => db.table(name)), db.backup_files, db.settings], async () => {
    const prior = await previousRestore(db, backup)
    const skipNotes = prior.notes.size
    const books = tables.notebooks.length - prior.notebooks.size
    const notes = tables.notes.length - skipNotes
    if (backup.archiveId && !notes && !books && skipNotes) {
      return { notebooks: 0, notes: 0, versions: 0, drafts: 0, attachments: 0, skipped: skipNotes }
    }
    const restored = await restoreBackupTables(db, tables, attachments, prior.notes, prior.notebooks)
    if (backup.archiveId) await db.settings.put({
      key: receiptKey(backup.archiveId),
      value: { notes: [...restored.notes], notebooks: [...restored.notebooks] },
    })
    await invalidateDownloadState(db)
    return {
      notebooks: books, notes,
      ...(complete ? {
        versions: tables.note_versions.filter(version => !prior.notes.has(version.note_id)).length,
        drafts: tables.editor_drafts.filter(draft => !prior.notes.has(draftNoteId(draft))).length,
        attachments: restored.attachments,
      } : {}),
      ...(restored.copies ? { copies: restored.copies } : {}),
      ...(skipNotes ? { skipped: skipNotes } : {}),
    }
  })
}

export async function importBackup(file, db = localDatabase) {
  return restoreBackup(await readBackup(file), db)
}
