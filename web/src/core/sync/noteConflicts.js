import Dexie from 'dexie'
import { compareServerRevisions, serverRevision } from './syncCursor.js'

const EMPTY_DOC = '{"type":"doc","content":[]}'

function content(note) {
  return {
    title: note.title || '',
    body_json: note.bodyJson || note.body_json || EMPTY_DOC,
    body_html: note.bodyHtml || note.body_html || '',
    body_text: note.bodyText || note.body_text || '',
  }
}

export async function noteFingerprint(note) {
  const bytes = new TextEncoder().encode(JSON.stringify(content(note)))
  const digest = await crypto.subtle.digest('SHA-256', bytes)
  return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('')
}

export async function findNoteConflict(local, remote) {
  if (local.is_deleted || local.purged_at || remote.deletedAt || remote.purgedAt || remote.isDeleted) return null
  const fields = content(remote)
  const remoteKey = await noteFingerprint(remote)
  if (remoteKey === local.sync_base_key || remoteKey === await noteFingerprint(local)) return null
  const updated = remote.updatedAt?.toDate?.() ?? new Date(remote.updatedAt || Date.now())
  return {
    ...fields, id: `sync:${local.id}:${remoteKey}`, note_id: local.id, version: Number(remote.version || 1),
    created_at: Number.isFinite(updated.getTime()) ? updated.toISOString() : new Date().toISOString(),
    is_conflict: true, source: 'cloud',
  }
}

export async function preserveNoteConflict(database, local, remote) {
  const conflict = await Dexie.waitFor(findNoteConflict(local, remote))
  if (conflict && !await database.note_versions.get(conflict.id)) await database.note_versions.add(conflict)
}

export async function planPermanentDelete(local, remote) {
  const keepRemote = Boolean(remote?.purgedAt)
  if (!keepRemote && (!remote || !local.purged_at)) return null
  const source = keepRemote ? (local.purged_at ? null : local) : remote
  if (!source) return { keepRemote }

  const fingerprint = await noteFingerprint(source)
  const remoteIsKnown = local.server_revision && serverRevision(remote) &&
    compareServerRevisions(serverRevision(remote), local.server_revision) <= 0
  if (fingerprint === local.sync_base_key || (!keepRemote && remoteIsKnown)) return { keepRemote }

  const fields = content(source)
  // A transaction retry or a lost upload acknowledgement must find the same recovery copy.
  const key = await noteFingerprint({ title: local.id, body_text: fingerprint })
  return {
    keepRemote,
    recovery: {
      ...fields, id: `sync-recovery-${key}`, title: `${fields.title || '无标题笔记'}（同步冲突副本）`,
      notebook_id: source.notebook_id ?? source.notebookId ?? null,
      tags: Array.isArray(source.tags) ? source.tags : [],
      is_deleted: 0, is_pinned: 0, version: 1,
      created_at: local.updated_at, updated_at: local.updated_at,
    },
  }
}
