import { attachmentPaths, remapAttachments } from '../sync/attachmentPaths.js'
import { draftNoteId } from '../sync/noteDrafts.js'

const contentFields = ['title', 'body_html', 'body_text', 'body_json']
const noteFields = [...contentFields, 'notebook_id', 'is_deleted', 'deleted_at', 'purged_at', 'is_pinned', 'tags']
const equivalent = (left, right, fields) => fields.every(key =>
  JSON.stringify(left[key] ?? null) === JSON.stringify(right[key] ?? null))
const draftsByNote = tables => {
  const drafts = new Map()
  for (const draft of tables.editor_drafts ?? []) {
    const noteId = draftNoteId(draft)
    if (!drafts.has(noteId)) drafts.set(noteId, [])
    drafts.get(noteId).push(draft)
  }
  return drafts
}
const restoredTitle = title => `${title || '无标题笔记'}（恢复副本）`

function needsCopy(existing, note, drafts = []) {
  return existing && (!equivalent(existing, note, noteFields) ||
    drafts.some(draft => !equivalent(existing, { ...note, ...draft }, contentFields)))
}

export async function backupConflicts(db, tables, attachments) {
  const paths = await planAssetPaths(db, attachments)
  const books = await db.notebooks.bulkGet(tables.notebooks.map(book => book.id))
  const differentBooks = new Set(tables.notebooks.filter((book, i) => copyNotebook(books[i], book)).map(book => book.id))
  const existing = await db.notes.bulkGet(tables.notes.map(note => note.id))
  const drafts = draftsByNote(tables)
  return tables.notes.filter((note, i) => !note.purged_at && existing[i] && (
    differentBooks.has(note.notebook_id) ||
    needsCopy(existing[i], { ...note, ...remapAttachments(note, paths) }, drafts.get(note.id))))
    .map(note => note.title || '无标题笔记')
}

const copyNotebook = (existing, book) => existing && !book.deleted_at && !equivalent(existing, book, ['name', 'deleted_at'])

async function planAssetPaths(db, incoming) {
  if (!incoming.length) return new Map()
  const referenced = new Set(attachmentPaths([
    ...await db.notes.toArray(), ...await db.note_versions.toArray(), ...await db.editor_drafts.toArray(),
  ]))
  const reserved = new Set(incoming.map(file => file.path))
  const remapped = new Map()
  for (const file of incoming) {
    const existing = await db.backup_files.get(file.path)
    let path = file.path
    if ((existing && existing.sha256 !== file.sha256) || (!existing && referenced.has(path))) {
      const filename = path.split('/').pop()
      do {
        path = `restored/${crypto.randomUUID()}/${filename}`
      } while (reserved.has(path) || referenced.has(path) || await db.backup_files.get(path))
      reserved.add(path)
    }
    remapped.set(file.path, path)
  }
  return remapped
}

export async function restoreBackupTables(db, tables, attachments, priorNotes = new Map(), priorBooks = new Map()) {
  const remaining = tables.notes.filter(note => !priorNotes.has(note.id))
  const active = remaining.filter(note => !note.purged_at)
  const activeIds = new Set(active.map(note => note.id))
  const referenced = new Set(attachmentPaths([
    ...active, ...(tables.note_versions ?? []).filter(version => activeIds.has(version.note_id)),
    ...(tables.editor_drafts ?? []).filter(draft => activeIds.has(draftNoteId(draft))),
  ]))
  const neededAssets = attachments.filter(file => referenced.has(file.path))
  const paths = await planAssetPaths(db, neededAssets)
  for (const file of neededAssets) {
    const path = paths.get(file.path)
    if (path !== file.path || !await db.backup_files.get(path)) await db.backup_files.add({ ...file, path })
  }
  const notebooks = new Map(priorBooks)
  for (const book of tables.notebooks) {
    if (priorBooks.has(book.id)) continue
    const existing = await db.notebooks.get(book.id)
    if (!existing) {
      const { server_revision, ...record } = book
      await db.notebooks.add(record)
    }
    if (copyNotebook(existing, book)) {
      const { server_revision, ...record } = book
      const id = crypto.randomUUID()
      await db.notebooks.add({ ...record, id, name: `${book.name || '未命名笔记本'}（恢复副本）` })
      notebooks.set(book.id, id)
    } else {
      notebooks.set(book.id, book.id)
    }
  }

  const notes = new Map()
  const drafts = draftsByNote(tables)
  let copies = 0
  for (const archived of remaining) {
    const existing = await db.notes.get(archived.id)
    const { list_state, list_notebook, list_created, list_updated, list_card, search_grams,
      sync_base_key, server_revision, transfer_files, ...record } = archived
    const note = {
      ...record, ...remapAttachments(archived, paths),
      notebook_id: notebooks.get(archived.notebook_id) ?? archived.notebook_id,
    }
    if (archived.purged_at) {
      if (!existing) await db.notes.add(note)
      continue
    }
    const draft = drafts.get(archived.id)
    if (needsCopy(existing, note, draft)) {
      const id = crypto.randomUUID()
      await db.notes.add({ ...note, id, title: restoredTitle(note.title) })
      notes.set(archived.id, id)
      copies++
    } else {
      if (!existing) await db.notes.add(note)
      notes.set(archived.id, archived.id)
    }
  }

  const tags = new Map()
  const linkedTags = new Set((tables.note_tags ?? []).filter(link => notes.has(link.note_id)).map(link => link.tag_id))
  for (const tag of tables.tags ?? []) {
    if (priorNotes.size && !linkedTags.has(tag.id)) continue
    const existing = await db.tags.get(tag.id)
    const id = existing && existing.name !== tag.name ? crypto.randomUUID() : tag.id
    if (!existing || id !== tag.id) await db.tags.add({ ...tag, id })
    tags.set(tag.id, id)
  }
  for (const link of tables.note_tags ?? []) {
    if (notes.has(link.note_id)) await db.note_tags.put({
      ...link, note_id: notes.get(link.note_id), tag_id: tags.get(link.tag_id) ?? link.tag_id,
    })
  }

  for (const version of tables.note_versions ?? []) {
    const noteId = notes.get(version.note_id)
    if (!noteId) continue
    const restored = { ...version, ...remapAttachments(version, paths), note_id: noteId }
    const existing = await db.note_versions.get(version.id)
    if (existing && equivalent(existing, restored, [...contentFields, 'note_id', 'is_conflict'])) continue
    await db.note_versions.add(existing ? { ...restored, id: crypto.randomUUID() } : restored)
  }
  for (const draft of tables.editor_drafts ?? []) {
    const archivedNoteId = draftNoteId(draft)
    const noteId = notes.get(archivedNoteId)
    if (!noteId) continue
    const { draft_id: originalId = draft.id, ...data } = draft
    const copy = noteId !== archivedNoteId
    const proposedId = originalId === archivedNoteId ? noteId : originalId
    const existing = await db.editor_drafts.get(proposedId)
    if (existing?.note_id === noteId && existing.token === draft.token) continue
    const id = existing || (copy && proposedId !== noteId) ? crypto.randomUUID() : proposedId
    // A restored draft can be recovered later, including after a restart.
    await db.editor_drafts.add({
      ...data, ...remapAttachments(draft, paths), id, note_id: noteId,
      ...(copy || id !== proposedId ? { token: crypto.randomUUID() } : {}),
      ...(copy ? { title: restoredTitle(draft.title) } : {}),
    })
  }
  for (const file of tables.attachments ?? []) {
    if (!referenced.has(file.relative_path)) continue
    if (await db.attachments.get(file.sha256)) continue
    const { server_revision, ...metadata } = file
    await db.attachments.add({ ...metadata, relative_path: paths.get(file.relative_path) ?? file.relative_path })
  }
  return { copies, notes: new Map([...priorNotes, ...notes]), notebooks, attachments: neededAssets.length }
}
