// Older backups used the note ID as the draft's primary key.
export const draftNoteId = draft => draft.note_id ?? draft.id
const EDIT_FIELDS = { title: ['title'], body: ['body_json', 'body_html', 'body_text'] }

function changedFields(edits) {
  if (!edits) return null
  const fields = [], base = {}
  for (const [group, edit] of Object.entries(edits)) {
    for (const field of EDIT_FIELDS[group]) {
      fields.push(field)
      base[field] = edit.base[field]
    }
  }
  return { fields, base }
}

// Protect editor changes before the debounced IndexedDB write finishes.
export class DraftAutosave {
  entries = new Map()
  saving = new Map()
  writing = new Map()
  listeners = new Set()
  generation = 0
  #editorId

  get(id) { return this.entries.get(id)?.note }
  has(id) { return this.entries.has(id) }

  subscribe(listener) {
    this.listeners.add(listener)
    this.notify()
    return () => this.listeners.delete(listener)
  }

  notify() {
    const status = [...this.entries.values()].some(entry => entry.error)
      ? 'error' : (this.entries.size || this.saving.size) ? 'saving' : 'saved'
    for (const listener of this.listeners) listener(status)
  }

  schedule(note, save, change = null) {
    this.generation++
    const previous = this.entries.get(note.id)
    clearTimeout(previous?.timer)
    this.#editorId ??= crypto.randomUUID()
    const entry = { note, save, token: crypto.randomUUID(), capturedAt: Date.now(), draftId: `${this.#editorId}:${note.id}` }
    if (change) {
      entry.edits = {
        ...previous?.edits,
        [change.group]: { token: entry.token, base: previous?.edits?.[change.group]?.base ?? change.base },
      }
    }
    this.entries.set(note.id, entry)
    this.persist(entry)
    entry.timer = setTimeout(() => {
      this.flush(note.id).catch(error => console.warn('Auto-save failed:', error))
    }, 500)
    this.notify()
  }

  persist(entry) {
    if (this.database) {
      const { note } = entry
      const previous = this.writing.get(note.id)
      const persisted = Promise.resolve(previous).catch(() => {}).then(async () => {
        if (this.entries.get(note.id) !== entry) return
        const edit = changedFields(entry.edits)
        await this.database.editor_drafts.put({
          id: entry.draftId, note_id: note.id, token: entry.token, captured_at: entry.capturedAt,
          base_updated_at: note.updated_at, title: note.title,
          body_html: note.body_html, body_text: note.body_text, body_json: note.body_json,
          ...(edit ? { edit_fields: edit.fields, base_fields: edit.base } : {}),
        })
      })
      entry.persisted = persisted
      this.writing.set(note.id, persisted)
      const done = () => {
        if (this.writing.get(note.id) === persisted) this.writing.delete(note.id)
      }
      persisted.then(done, error => {
        done()
        if (this.entries.get(note.id) === entry) {
          entry.error = error
          this.notify()
        }
      })
    }
  }

  async flush(id) {
    const entry = this.entries.get(id)
    if (!entry) return
    clearTimeout(entry.timer)
    const previous = this.saving.get(id)
    if (previous) {
      await previous.catch(() => {})
      return this.flush(id)
    }
    const job = Promise.resolve().then(async () => {
      await entry.persisted?.catch(() => {})
      const saved = await entry.save(entry.note, changedFields(entry.edits))
      const next = this.entries.get(id)
      if (saved && entry.edits && next !== entry && next?.edits) {
        // Do not send a field twice if a different field was edited while the first save ran.
        for (const [group, edit] of Object.entries(entry.edits)) {
          const newer = next.edits[group]
          if (newer?.token === edit.token) delete next.edits[group]
          else if (newer) newer.base = saved
        }
        this.persist(next)
      }
      await this.removePersisted(entry.draftId, entry.token)
    })
    this.saving.set(id, job)
    try {
      await job
      if (this.entries.get(id) === entry) {
        this.entries.delete(id)
        this.generation++
      }
    } catch (error) {
      entry.error = error
      throw error
    } finally {
      this.saving.delete(id)
      this.notify()
    }
  }

  async flushAll() {
    await Promise.all([...this.entries.keys()].map(id => this.flush(id)))
  }

  async discard(id) {
    const entry = this.entries.get(id)
    this.generation++
    clearTimeout(entry?.timer)
    this.entries.delete(id)
    if (entry?.persisted) {
      await entry.persisted.catch(() => {})
      await this.removePersisted(entry.draftId, entry.token)
    }
  }

  async removePersisted(id, token) {
    const database = this.database
    if (!database) return
    await database.transaction('rw', database.editor_drafts, async () => {
      if ((await database.editor_drafts.get(id))?.token === token) await database.editor_drafts.delete(id)
    })
  }

  async recover(save) {
    const database = this.database
    if (!database) return
    const drafts = await database.editor_drafts.toArray()
    drafts.sort((a, b) => (b.captured_at ?? 0) - (a.captured_at ?? 0) || a.id.localeCompare(b.id))
    const recovered = new Set()
    for (const draft of drafts) {
      const noteId = draftNoteId(draft)
      if (this.has(noteId)) continue
      const applied = await save(draft, { asConflict: recovered.has(noteId) })
      if (applied !== false) recovered.add(noteId)
      await this.removePersisted(draft.id, draft.token)
    }
  }
}

export const noteDrafts = new DraftAutosave()
const controllers = new WeakMap()

export function registerDrafts(database, controller = new DraftAutosave()) {
  controller.database = database
  controllers.set(database, controller)
  return controller
}

export function draftsFor(database) {
  return controllers.get(database) ?? registerDrafts(database)
}
