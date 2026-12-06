// Older backups used the note ID as the draft's primary key.
export const draftNoteId = draft => draft.note_id ?? draft.id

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

  schedule(note, save) {
    this.generation++
    clearTimeout(this.entries.get(note.id)?.timer)
    this.#editorId ??= crypto.randomUUID()
    const entry = { note, save, token: crypto.randomUUID(), capturedAt: Date.now(), draftId: `${this.#editorId}:${note.id}` }
    this.entries.set(note.id, entry)
    if (this.database) {
      const previous = this.writing.get(note.id)
      entry.persisted = Promise.resolve(previous).catch(() => {}).then(async () => {
        if (this.entries.get(note.id) !== entry) return
        await this.database.editor_drafts.put({
          id: entry.draftId, note_id: note.id, token: entry.token, captured_at: entry.capturedAt,
          base_updated_at: note.updated_at, title: note.title,
          body_html: note.body_html, body_text: note.body_text, body_json: note.body_json,
        })
      })
      this.writing.set(note.id, entry.persisted)
      const done = () => {
        if (this.writing.get(note.id) === entry.persisted) this.writing.delete(note.id)
      }
      entry.persisted.then(done, error => {
        done()
        if (this.entries.get(note.id) === entry) {
          entry.error = error
          this.notify()
        }
      })
    }
    entry.timer = setTimeout(() => {
      this.flush(note.id).catch(error => console.warn('Auto-save failed:', error))
    }, 500)
    this.notify()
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
      await entry.save(entry.note)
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
