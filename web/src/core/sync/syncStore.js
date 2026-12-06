import { db as localDatabase } from '../db/database.js'
import { draftsFor } from './noteDrafts.js'
import { noteFingerprint, preserveNoteConflict } from './noteConflicts.js'
import { compareServerRevisions, serverRevision } from './syncCursor.js'
import { removePurgedNoteFiles } from '../db/purgedNoteFiles.js'
import Dexie from 'dexie'

export function toIsoString(value, fallback = new Date().toISOString()) {
  if (!value) return fallback
  if (typeof value.toDate === 'function') return value.toDate().toISOString()
  if (value instanceof Date || typeof value === 'number') return new Date(value).toISOString()
  return typeof value === 'string' ? value : fallback
}

// Queue lookups start from the entity_id index instead of scanning every queued item of a type.
const queuedFor = (db, entityType, entityId) => db.sync_outbox.where('entity_id').equals(entityId)
  .and(item => item.entity_type === entityType)
const draftsForNote = (db, id) => db.editor_drafts.where('note_id').equals(id)

// A fresh queue ID is the acknowledgement token for this exact local change.
export async function queueOutbox(entityType, entityId, action = 'upsert', db = localDatabase) {
  await queuedFor(db, entityType, entityId).delete()
  return db.sync_outbox.add({
    entity_type: entityType, entity_id: entityId, action,
    created_at: new Date().toISOString(), retry_count: 0
  })
}

export function purgedNote(id, now, local = {}) {
  return {
    ...local, id, notebook_id: null, title: '已永久删除的笔记',
    body_json: '{"type":"doc","content":[{"type":"paragraph"}]}',
    body_html: '<p></p>', body_text: '', tags: [], is_pinned: 0, is_deleted: 1,
    created_at: local.created_at || now, updated_at: now,
    deleted_at: local.deleted_at || now, purged_at: now,
    version: (local.version || 1) + 1, transfer_files: [],
  }
}

export async function mergeRemoteNote(remote, type = 'modified', onBlocked = null, db = localDatabase) {
  // Physical removal has no durable deletion event for an offline desktop.
  // Both clients propagate deletion through deletedAt/purgedAt instead.
  if (type === 'removed') return false
  return db.transaction('rw', db.notes, db.sync_outbox, db.note_versions, db.editor_drafts, db.backup_files, async () => {
    const local = await db.notes.get(remote.id)
    const revision = serverRevision(remote)
    if (local?.server_revision && compareServerRevisions(revision, local.server_revision) <= 0) return false
    const pending = await queuedFor(db, 'note', remote.id).count()
    const draft = draftsFor(db).get(remote.id) ?? await draftsForNote(db, remote.id).first()
    if (pending || draft) {
      if (local) await preserveNoteConflict(db, draft ? { ...local, ...draft, sync_base_key: local.sync_base_key } : local, remote)
      onBlocked?.()
      return false
    }
    const updatedAt = toIsoString(remote.updatedAt)
    if (!revision && local && new Date(local.updated_at) >= new Date(updatedAt)) return false
    const deletedAt = toIsoString(remote.deletedAt, null)
    const purgedAt = toIsoString(remote.purgedAt, null)
    const fingerprint = await Dexie.waitFor(noteFingerprint(remote))
    if (revision && local && !local.server_revision && !deletedAt && !purgedAt && !remote.isDeleted && !local.is_deleted) {
      const previous = await Dexie.waitFor(noteFingerprint(local))
      if (previous !== fingerprint) {
        await db.note_versions.put({
          id: `reconcile:${local.id}:${previous}`, note_id: local.id, version: local.version,
          title: local.title, body_html: local.body_html, body_text: local.body_text, body_json: local.body_json,
          created_at: local.updated_at || updatedAt, is_conflict: true, source: 'reconcile',
        })
      }
    }
    const record = {
      ...local, id: remote.id, notebook_id: remote.notebookId || null,
      title: remote.title || '', body_html: remote.bodyHtml || '',
      body_text: remote.bodyText || '', body_json: remote.bodyJson || null,
      is_pinned: remote.isPinned ? 1 : 0,
      is_deleted: (deletedAt || purgedAt || remote.isDeleted) ? 1 : 0,
      sort_order: Number(remote.sortOrder ?? 1),
      created_at: toIsoString(remote.createdAt), updated_at: updatedAt,
      deleted_at: deletedAt, purged_at: purgedAt, version: Number(remote.version || 1),
      server_revision: revision,
      sync_base_key: fingerprint
    }
    // Missing tags means unknown, not an instruction to clear desktop labels.
    if (Array.isArray(remote.tags)) record.tags = remote.tags
    if (purgedAt) Object.assign(record, purgedNote(remote.id, purgedAt, record), {
      updated_at: updatedAt, version: Number(remote.version || 1)
    })
    await db.notes.put(record)
    if (purgedAt) await removePurgedNoteFiles(db, remote.id, local ? [local] : [])
    return true
  })
}

export async function mergeRemoteNotebook(remote, type = 'modified', onBlocked = null, db = localDatabase) {
  if (type === 'removed') return false
  return db.transaction('rw', db.notebooks, db.sync_outbox, async () => {
    const local = await db.notebooks.get(remote.id)
    const revision = serverRevision(remote)
    if (local?.server_revision && compareServerRevisions(revision, local.server_revision) <= 0) return false
    const pending = await queuedFor(db, 'notebook', remote.id).count()
    const updatedAt = toIsoString(remote.updatedAt)
    if (pending) { onBlocked?.(); return false }
    if (!revision && local && new Date(local.updated_at) >= new Date(updatedAt)) return false
    await db.notebooks.put({
      ...local, id: remote.id, name: remote.name || local?.name || '未命名笔记本',
      group_id: remote.groupId ?? local?.group_id ?? null,
      sort_order: Number(remote.sortOrder ?? local?.sort_order ?? 0),
      created_at: toIsoString(remote.createdAt), updated_at: updatedAt,
      deleted_at: toIsoString(remote.deletedAt, null), server_revision: revision,
    })
    return true
  })
}

export async function prepareUpload(item, assertCurrent = () => {}, db = localDatabase) {
  return db.transaction('rw', db.notes, db.notebooks, db.sync_outbox, db.editor_drafts, async () => {
    assertCurrent()
    if (!await db.sync_outbox.get(item.id)) return null
    if (item.entity_type === 'note' &&
      (draftsFor(db).has(item.entity_id) || await draftsForNote(db, item.entity_id).count())) return null
    const table = item.entity_type === 'note' ? db.notes
      : item.entity_type === 'notebook' ? db.notebooks : null
    if (!table) throw Object.assign(new Error(`不支持的同步类型：${item.entity_type}`), { code: 'invalid-argument' })
    let record = await table.get(item.entity_id)
    // Upgrade queued hard deletes from older web versions to durable tombstones.
    if (item.action === 'delete') {
      const now = item.created_at || new Date().toISOString()
      record = item.entity_type === 'note' ? purgedNote(item.entity_id, now, record)
        : { ...record, id: item.entity_id, name: record?.name || '已删除的笔记本',
            created_at: record?.created_at || now, updated_at: now, deleted_at: now }
      await table.put(record)
    }
    if (!record) throw Object.assign(new Error('待上传记录不存在，已保留同步队列'), { code: 'not-found' })
    assertCurrent()
    return record
  })
}

// One commit carries up to this many records and roughly this much text, well under Firestore's 500 writes / 10 MiB.
const BATCH_RECORDS = 100
const BATCH_CHARS = 4_000_000
const TERMINAL_UPLOAD_ERRORS = new Set([
  'invalid-argument', 'permission-denied', 'not-found', 'out-of-range',
  'unimplemented', 'storage/unauthorized', 'storage/invalid-format',
])

export async function queuedUploadIssues(db) {
  const items = await db.sync_outbox.filter(item => Boolean(item.last_error)).toArray()
  return Promise.all(items.map(async item => {
    const table = item.entity_type === 'note' ? db.notes : db.notebooks
    const record = await table.get(item.entity_id)
    return { id: item.id, entityType: item.entity_type, entityId: item.entity_id,
      name: record?.title || record?.name || '记录已不存在',
      error: item.last_error, blocked: Boolean(item.retry_blocked), retryAt: item.retry_at || 0 }
  }))
}

/**
 * Uploads queued records, several per commit when `uploadBatch` is given. A failed batch is retried one
 * record at a time. Keep failures queued and report the first one after attempting the other records.
 */
export async function pushPendingChanges(upload, assertCurrent = () => {}, uploadBatch = null, db = localDatabase,
  { honorRetrySchedule = false } = {}) {
  const items = await db.sync_outbox.toArray()
  assertCurrent()
  const latest = new Map()
  for (const item of items) latest.set(`${item.entity_type}:${item.entity_id}`, item)
  // New changes have a higher queue ID and survive this acknowledgement.
  const acknowledge = async ({ item, record }, plans) => {
    const syncBase = item.entity_type === 'note' ? await noteFingerprint(record) : null
    const plan = syncBase ? plans?.get?.(item.entity_id) : null
    await db.transaction('rw', db.sync_outbox, db.notes, db.note_versions, db.editor_drafts, db.backup_files, async () => {
      assertCurrent()
      if (plan?.recovery && !await db.notes.get(plan.recovery.id)) {
        await db.notes.add(plan.recovery)
      }
      if (syncBase && !plan?.keptRemote) {
        const updated = { sync_base_key: syncBase }
        const revision = plan?.revision
        if (revision) {
          const current = await db.notes.get(item.entity_id)
          if (compareServerRevisions(revision, current?.server_revision) > 0) updated.server_revision = revision
        }
        if (record.transfer_files?.length && await db.sync_outbox.get(item.id)) updated.transfer_files = []
        await db.notes.update(item.entity_id, updated)
      }
      await queuedFor(db, item.entity_type, item.entity_id).and(queued => queued.id <= item.id).delete()
      if (plan?.keptRemote) await mergeRemoteNote(plan.keptRemote, 'modified', null, db)
      assertCurrent()
    })
  }
  let firstFailure
  const rememberFailure = async (item, error) => {
    assertCurrent()
    firstFailure ??= error
    const code = String(error?.code || '').replace(/^firestore\//, '')
    const retryCount = (item.retry_count || 0) + 1
    const blocked = TERMINAL_UPLOAD_ERRORS.has(code)
    const delay = Math.min(30 * 60_000, 15_000 * 2 ** Math.min(retryCount - 1, 7))
    await db.transaction('rw', db.sync_outbox, async () => {
      assertCurrent()
      await db.sync_outbox.update(item.id, {
        retry_count: retryCount, last_error: String(error?.message || '上传失败').slice(0, 600),
        retry_blocked: blocked ? 1 : 0, retry_at: blocked ? 0 : Date.now() + delay,
      })
      assertCurrent()
    })
  }
  const uploadOne = async ({ item, record }) => {
    try {
      assertCurrent()
      const revisions = await upload(item.entity_type, item.entity_id, record)
      await acknowledge({ item, record }, revisions)
    } catch (error) {
      await rememberFailure(item, error)
    }
  }
  let batch = [], chars = 0
  const flush = async () => {
    const entries = batch
    batch = []; chars = 0
    if (!entries.length) return
    if (entries.length === 1) { await uploadOne(entries[0]); return }
    let revisions
    try {
      revisions = await uploadBatch(entries.map(({ item, record }) => ({ entityType: item.entity_type, id: item.entity_id, record })))
    } catch {
      assertCurrent()
      for (const entry of entries) await uploadOne(entry)
      return
    }
    assertCurrent()
    for (const entry of entries) await acknowledge(entry, revisions)
  }
  for (const item of latest.values()) {
    assertCurrent()
    if (honorRetrySchedule && (item.retry_blocked || item.retry_at > Date.now())) continue
    let record
    try {
      record = await prepareUpload(item, assertCurrent, db)
    } catch (error) {
      await rememberFailure(item, error)
      continue
    }
    assertCurrent()
    if (!record) continue
    if (!uploadBatch || record.transfer_files?.length) {
      await flush()
      await uploadOne({ item, record })
      continue
    }
    const size = JSON.stringify(record).length
    if (batch.length && (batch.length >= BATCH_RECORDS || chars + size > BATCH_CHARS)) await flush()
    batch.push({ item, record }); chars += size
  }
  await flush()
  if (firstFailure) throw firstFailure
}
