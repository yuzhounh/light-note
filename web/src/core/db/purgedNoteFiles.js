import { attachmentPaths } from '../sync/attachmentPaths.js'

// Called in the same transaction that replaces the note with its purge marker.
export async function removePurgedNoteFiles(db, id, previous) {
  const history = db.note_versions.where('note_id').equals(id)
  const drafts = db.editor_drafts.where('note_id').equals(id)
  const candidates = attachmentPaths([...previous, ...await history.toArray(), ...await drafts.toArray()])
  await history.delete()
  await drafts.delete()
  if (!candidates.length) return

  const remaining = new Set(attachmentPaths([
    ...await db.notes.toArray(), ...await db.note_versions.toArray(), ...await db.editor_drafts.toArray(),
  ]))
  await db.backup_files.bulkDelete(candidates.filter(path => !remaining.has(path)))
}
