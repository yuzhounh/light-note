import { db as localDatabase } from './database.js'
import { invalidateDownloadState } from '../sync/syncCursor.js'
import { ATTACHMENT_URL_PREFIX, normalizeAttachmentPath } from '../sync/attachmentPaths.js'
import { BACKUP_TABLES, attachmentPaths, isBackupArchive, readBackupArchive, writeBackupArchive } from './backupArchive.js'
import { saveBackupFile } from './backupFileIO.js'

export { isBackupArchive }

export async function getStoredAttachment(db, src) {
  if (!src?.startsWith(ATTACHMENT_URL_PREFIX)) return null
  const path = normalizeAttachmentPath(src.slice(ATTACHMENT_URL_PREFIX.length))
  return (await db.backup_files.get(path))?.blob ?? null
}

export async function createCompleteBackup(db = localDatabase, { owner, fetchAttachment } = {}) {
  const tables = {}
  const assets = new Map()
  await db.transaction('r', [...BACKUP_TABLES.map(name => db.table(name)), db.backup_files, db.image_cache], async () => {
    for (const name of BACKUP_TABLES) tables[name] = await db.table(name).toArray()
    tables.notes = tables.notes.map(note => {
      const { list_state, list_notebook, list_created, list_updated, list_card, search_grams,
        sync_base_key, transfer_files, ...data } = note
      return data
    })
    for (const file of await db.backup_files.toArray()) assets.set(file.path, file.blob)
    if (owner) {
      const paths = attachmentPaths([...tables.notes, ...tables.note_versions, ...tables.editor_drafts])
      for (const path of paths) {
        if (assets.has(path)) continue
        const cached = await db.image_cache.get(`${owner}:${ATTACHMENT_URL_PREFIX}${path}`)
        if (cached?.owner_uid === owner && cached.blob) assets.set(path, cached.blob)
      }
    }
  })
  const paths = attachmentPaths([...tables.notes, ...tables.note_versions, ...tables.editor_drafts])
  const missing = []
  for (const path of paths) {
    if (assets.has(path)) continue
    const cached = owner && db !== localDatabase && await localDatabase.image_cache.get(`${owner}:${ATTACHMENT_URL_PREFIX}${path}`)
    if (cached && cached.owner_uid === owner && cached.blob) {
      assets.set(path, cached.blob)
      continue
    }
    try {
      const blob = await fetchAttachment?.(ATTACHMENT_URL_PREFIX + path)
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

export async function importBackup(file, db = localDatabase) {
  if (await isBackupArchive(file)) {
    const { tables, attachments } = await readBackupArchive(file)
    await db.transaction('rw', [...BACKUP_TABLES.map(name => db.table(name)), db.backup_files, db.settings], async () => {
      for (const name of BACKUP_TABLES) {
        if (name === 'editor_drafts') {
          for (const draft of tables.editor_drafts) {
            const current = await db.editor_drafts.get(draft.id)
            if (!current || current.captured_at <= draft.captured_at) await db.editor_drafts.put(draft)
          }
        } else {
          await db.table(name).bulkPut(tables[name])
        }
      }
      await db.backup_files.bulkPut(attachments)
      await invalidateDownloadState(db)
    })
    return { notebooks: tables.notebooks.length, notes: tables.notes.length,
      versions: tables.note_versions.length, drafts: tables.editor_drafts.length, attachments: attachments.length }
  }

  const data = JSON.parse(await file.text())
  if (!Array.isArray(data?.notebooks) || !Array.isArray(data.notes)) {
    throw new Error('无效的 LightNote 备份文件格式。')
  }
  await db.transaction('rw', db.notebooks, db.notes, db.settings, async () => {
    await db.notebooks.bulkPut(data.notebooks)
    await db.notes.bulkPut(data.notes)
    await invalidateDownloadState(db)
  })
  return { notebooks: data.notebooks.length, notes: data.notes.length }
}
