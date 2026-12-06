import Dexie from 'dexie'
import { db as localDatabase, DEFAULT_NOTEBOOK_ID } from './database.js'
import { syncService } from '../sync/syncService.js'
import { queueOutbox, purgedNote } from '../sync/syncStore.js'
import { draftNoteId, draftsFor } from '../sync/noteDrafts.js'
import { getAllNoteIds, getNotePage } from './notePages.js'
import { removePurgedNoteFiles } from './purgedNoteFiles.js'

export function getFormattedLocalTimestamp() {
  const now = new Date()
  const pad = n => String(n).padStart(2, '0')
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())} ${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}`
}


// --- 历史版本策略（与桌面端一致）---
// 每个编辑时段（两次快照至少相隔 10 分钟）只保存时段开始前的内容；
// 48 小时以内的版本全部保留，更早的每天只保留最后一个，总数最多 50 个。
const VERSIONED_FIELDS = ['title', 'body_html', 'body_text', 'body_json']
const SNAPSHOT_INTERVAL_MS = 10 * 60 * 1000
const THINNING_AGE_MS = 48 * 60 * 60 * 1000
const MAX_VERSIONS = 50
const lastSnapshotAt = new Map()

async function snapshotBeforeChange(db, note, nextUpdatedAt, force, asConflict) {
  const key = JSON.stringify([db.name, note.id])
  const last = lastSnapshotAt.get(key)
  if (!force && last !== undefined && Date.parse(nextUpdatedAt) - last < SNAPSHOT_INTERVAL_MS) return
  await db.note_versions.add({
    id: crypto.randomUUID(),
    note_id: note.id,
    version: note.version || 1,
    title: note.title,
    body_html: note.body_html,
    body_text: note.body_text,
    body_json: note.body_json,
    ...(asConflict ? { is_conflict: true, source: 'draft' } : {}),
    created_at: note.updated_at || nextUpdatedAt,
  })
  lastSnapshotAt.set(key, Date.parse(nextUpdatedAt))
  await trimVersions(db, note.id)
}

async function trimVersions(db, noteId) {
  const all = (await db.note_versions.where('note_id').equals(noteId).toArray())
    .sort((a, b) => b.created_at.localeCompare(a.created_at))
  const cutoff = new Date(Date.now() - THINNING_AGE_MS).toISOString()
  const seenDays = new Set()
  const keep = []
  for (const version of all) {
    if (version.is_conflict || version.created_at >= cutoff) {
      keep.push(version)
      continue
    }
    const day = version.created_at.slice(0, 10)
    if (seenDays.has(day)) continue
    seenDays.add(day)
    keep.push(version)
  }
  const conflicts = keep.filter(version => version.is_conflict)
  const ordinary = keep.filter(version => !version.is_conflict).slice(0, Math.max(0, MAX_VERSIONS - conflicts.length))
  const keepIds = new Set([...conflicts, ...ordinary].map(version => version.id))
  const removeIds = all.filter(version => !keepIds.has(version.id)).map(version => version.id)
  if (removeIds.length) await db.note_versions.bulkDelete(removeIds)
}

export function createNotesRepository(db = localDatabase) {
  return {
    // --- Notebooks ---
    async getNotebookCounts() {
      const counts = new Map()
      // Index keys only: autosave re-runs this live query, and it must not read every note body.
      const keys = await db.notes.where('[is_deleted+notebook_id]')
        .between([0, Dexie.minKey], [0, Dexie.maxKey]).keys()
      for (const [, notebookId] of keys) {
        if (notebookId) counts.set(notebookId, (counts.get(notebookId) || 0) + 1)
      }
      return counts
    },

    async getAllNotebooks() {
      return await db.notebooks
        .filter(nb => !nb.deleted_at)
        .sortBy('sort_order')
    },

    async createNotebook(name) {
      const trimmed = name.trim()
      if (!trimmed) return null

      // Check if notebook with same name already exists
      const existing = await db.notebooks
        .filter(nb => !nb.deleted_at && (nb.name || '').trim().toLowerCase() === trimmed.toLowerCase())
        .first()
      if (existing) {
        return existing
      }

      const now = new Date().toISOString()
      const id = crypto.randomUUID()
      const count = await db.notebooks.count()
      const notebook = {
        id,
        name: trimmed,
        group_id: null,
        sort_order: count + 1,
        created_at: now,
        updated_at: now,
        deleted_at: null,
      }
      await db.transaction('rw', db.notebooks, db.sync_outbox, async () => {
        await db.notebooks.add(notebook)
        await queueOutbox('notebook', id, 'upsert', db)
      })
      syncService.notifyOutboxChanged(undefined, db)
      return notebook
    },

    async updateNotebook(id, changes) {
      const now = new Date().toISOString()
      await db.transaction('rw', db.notebooks, db.sync_outbox, async () => {
        if (await db.notebooks.update(id, { ...changes, updated_at: now })) {
          await queueOutbox('notebook', id, 'upsert', db)
        }
      })
      syncService.notifyOutboxChanged(undefined, db)
    },

    async deleteNotebook(id) {
      await this.updateNotebook(id, { deleted_at: new Date().toISOString() })
    },

    // --- Notes ---
    getNotePage(options, cursor, limit) { return getNotePage(db, options, cursor, limit) },
    getAllNoteIds(options) { return getAllNoteIds(db, options) },

    async getNotes({ notebookId = null, view = 'all', searchQuery = '', sortBy = 'created', descending = true } = {}) {
      let query = db.notes

      if (view === 'trash') {
        let notes = await query.filter(n => !!n.is_deleted && !n.purged_at).toArray()
        return notes.sort((a, b) => new Date(b.updated_at) - new Date(a.updated_at))
      }

      // A notebook view reads only that notebook's notes through its index.
      if (notebookId) query = query.where('notebook_id').equals(notebookId)
      let notes = await query.filter(n => !n.is_deleted && !n.purged_at).toArray()

      if (searchQuery.trim()) {
        const q = searchQuery.toLowerCase().trim()
        notes = notes.filter(n =>
          (n.title && n.title.toLowerCase().includes(q)) ||
          (n.body_text && n.body_text.toLowerCase().includes(q))
        )
      }

      // Sort: by created_at or updated_at, descending (newest first) by default
      const field = sortBy === 'updated' ? 'updated_at' : 'created_at'
      const direction = descending ? -1 : 1
      return notes.sort((a, b) => {
        const diff = new Date(a[field] || a.updated_at) - new Date(b[field] || b.updated_at)
        return diff !== 0 ? diff * direction : String(a.id).localeCompare(String(b.id)) * direction
      })
    },

    async getNoteById(id) {
      const note = await db.notes.get(id)
      return note?.purged_at ? undefined : note
    },

    async createNote({ notebookId, title = '', bodyHtml = '<p></p>', bodyText = '',
      bodyJson = '{"type":"doc","content":[{"type":"paragraph"}]}' }) {
      const cleanTitle = title.trim() || '无标题笔记'
      const now = new Date().toISOString()
      const id = crypto.randomUUID()

      let targetNotebookId = notebookId
      if (!targetNotebookId) {
        const firstNb = await db.notebooks.filter(nb => !nb.deleted_at).first()
        targetNotebookId = firstNb ? firstNb.id : DEFAULT_NOTEBOOK_ID
      }

      const note = {
        id,
        notebook_id: targetNotebookId,
        title: cleanTitle,
        body_html: bodyHtml,
        body_text: bodyText,
        body_json: bodyJson,
        tags: [],
        version: 1,
        purged_at: null,
        is_pinned: 0,
        is_deleted: 0,
        sort_order: 1,
        created_at: now,
        updated_at: now,
        deleted_at: null,
      }
      await db.transaction('rw', db.notes, db.sync_outbox, async () => {
        await db.notes.add(note)
        await queueOutbox('note', id, 'upsert', db)
      })
      syncService.notifyOutboxChanged(undefined, db)
      return note
    },

    async saveNote(id, { title, bodyHtml, bodyText, bodyJson }, edit = null) {
      const cleanTitle = title.trim() || '无标题笔记'
      const changes = {
        title: cleanTitle,
        body_html: bodyHtml,
        body_text: bodyText,
        ...(bodyJson !== undefined ? { body_json: bodyJson } : {}),
      }
      if (!edit) return this._updateNote(id, changes)
      const patch = Object.fromEntries(Object.entries(changes).filter(([key]) => edit.fields.includes(key)))
      return db.transaction('rw', db.notes, db.note_versions, db.sync_outbox, async () => {
        const note = await db.notes.get(id)
        if (!note || note.purged_at) throw new Error('笔记已被永久删除，编辑保留在本机草稿。')
        const conflict = Object.entries(patch).some(([key, value]) => note[key] !== value &&
          (note[key] ?? null) !== (edit.base[key] ?? null))
        await this._updateNote(id, patch, { forceSnapshot: conflict, asConflict: conflict })
        return db.notes.get(id)
      })
    },

    async recoverDraft(draft, { asConflict = false } = {}) {
      const scoped = Array.isArray(draft.edit_fields) && draft.base_fields
      const fields = Object.fromEntries(VERSIONED_FIELDS.filter(key => draft[key] !== undefined &&
        (!scoped || draft.edit_fields.includes(key))).map(key => [key, draft[key]]))
      return db.transaction('rw', db.notes, db.note_versions, db.sync_outbox, db.editor_drafts, async () => {
        const source = await db.editor_drafts.get(draft.id)
        if (!source || source.token !== draft.token) return false
        const noteId = draftNoteId(source)
        const note = await db.notes.get(noteId)
        if (scoped && note?.purged_at) {
          const id = crypto.randomUUID()
          const timestamp = new Date(draft.captured_at ?? Date.now()).toISOString()
          await db.notes.add({
            id, title: `${draft.title || '无标题笔记'}（恢复的草稿）`, body_html: draft.body_html,
            body_text: draft.body_text, body_json: draft.body_json, version: 1,
            created_at: timestamp, updated_at: timestamp, is_deleted: 0,
          })
          await queueOutbox('note', id, 'upsert', db)
        } else if (note && !note.purged_at && Object.entries(fields).some(([key, value]) => note[key] !== value)) {
          const overlap = scoped
            ? Object.entries(fields).some(([key, value]) => note[key] !== value && (note[key] ?? null) !== (draft.base_fields[key] ?? null))
            : (note.updated_at !== draft.base_updated_at && Date.parse(note.updated_at) > draft.captured_at)
          if (asConflict || note.is_deleted || overlap) {
            await db.note_versions.put({
              ...Object.fromEntries(VERSIONED_FIELDS.map(key => [key, note[key]])), ...fields,
              id: `draft:${draft.token}`, note_id: noteId, version: note.version,
              created_at: new Date(draft.captured_at ?? Date.now()).toISOString(), is_conflict: true, source: 'draft',
            })
          } else {
            await this._updateNote(noteId, fields)
          }
        }
        await db.editor_drafts.delete(draft.id)
        return Boolean(note && !note.purged_at)
      })
    },

    async _updateNote(id, changes, { forceSnapshot = false, asConflict = false } = {}) {
      await db.transaction('rw', db.notes, db.sync_outbox, db.note_versions, async () => {
        const note = await db.notes.get(id)
        if (!note || note.purged_at) return
        const applied = typeof changes === 'function' ? changes(note) : changes
        if (!forceSnapshot && Object.entries(applied).every(([key, value]) => note[key] === value)) return
        const updatedAt = new Date().toISOString()
        if (VERSIONED_FIELDS.some(field => field in applied && applied[field] !== note[field])) {
          await snapshotBeforeChange(db, note, updatedAt, forceSnapshot, asConflict)
        }
        await db.notes.update(id, {
          ...applied,
          updated_at: updatedAt, version: (note.version || 1) + 1,
        })
        await queueOutbox('note', id, 'upsert', db)
      })
      syncService.notifyOutboxChanged(undefined, db)
    },

    // --- 历史版本 ---
    async getNoteVersions(noteId) {
      const versions = await db.note_versions.where('note_id').equals(noteId).toArray()
      return versions.sort((a, b) => b.created_at.localeCompare(a.created_at))
    },

    async restoreNoteVersion(noteId, versionId) {
      const version = await db.note_versions.get(versionId)
      if (!version || version.note_id !== noteId) return undefined
      // 恢复前一定保存当前内容，避免丢失尚未形成版本的最新修改
      await this._updateNote(noteId, {
        title: version.title,
        body_html: version.body_html,
        body_text: version.body_text,
        body_json: version.body_json,
      }, { forceSnapshot: true })
      return db.notes.get(noteId)
    },

    async softDeleteNote(id) {
      const now = new Date().toISOString()
      await this._updateNote(id, { is_deleted: 1, deleted_at: now })
    },

    async moveNote(id, notebookId) {
      await this._updateNote(id, { notebook_id: notebookId || null })
    },

    async restoreNote(id) {
      await this._updateNote(id, { is_deleted: 0, deleted_at: null })
    },

    async permanentDeleteNote(id) {
      const drafts = draftsFor(db)
      const draft = drafts.get(id)
      await drafts.discard(id)
      await db.transaction('rw', db.notes, db.note_tags, db.sync_outbox, db.note_versions, db.editor_drafts, db.backup_files, async () => {
        const note = await db.notes.get(id)
        if (!note || note.purged_at) return
        await db.notes.put(purgedNote(id, new Date().toISOString(), note))
        await db.note_tags.where('note_id').equals(id).delete()
        await removePurgedNoteFiles(db, id, draft ? [note, draft] : [note])
        await queueOutbox('note', id, 'upsert', db)
      })
      drafts.notify()
      syncService.notifyOutboxChanged(undefined, db)
    },

    async emptyTrash() {
      const ids = await this.getAllNoteIds({ view: 'trash' })
      for (const id of ids) await this.permanentDeleteNote(id)
    },

    // --- Outbox Sync Queue ---
    async queueOutbox(entityType, entityId, action) {
      await db.transaction('rw', db.sync_outbox, () => queueOutbox(entityType, entityId, action, db))
      syncService.notifyOutboxChanged(undefined, db)
    }
  }
}

export const NotesRepository = createNotesRepository()
