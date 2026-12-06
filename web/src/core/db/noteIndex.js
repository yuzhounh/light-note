import { countWords } from '../noteInfo.js'

export const NOTE_INDEXES = {
  created: '[list_state+list_created+id+list_card]',
  updated: '[list_state+list_updated+id+list_card]',
  notebookCreated: '[list_state+list_notebook+list_created+id+list_card]',
  notebookUpdated: '[list_state+list_notebook+list_updated+id+list_card]',
}
export const OVERFLOW_GRAM = 'overflow'
const MAX_GRAMS = 20000

export function textGrams(text, query = false) {
  const letters = Array.from(text.toLowerCase())
  const grams = new Set()
  const max = Math.min(3, letters.length)
  for (let size = query ? max : 1; size <= max; size++) {
    if (!size) break
    for (let pos = 0; pos <= letters.length - size; pos++) {
      grams.add(`${size}:${letters.slice(pos, pos + size).join('')}`)
      if (!query && grams.size >= MAX_GRAMS) {
        grams.add(OVERFLOW_GRAM)
        return [...grams]
      }
    }
  }
  return [...grams]
}

export function noteIndexFields(note, indexText = true) {
  const title = note.title ?? ''
  const text = note.body_text ?? ''
  const notebook = note.notebook_id || ''
  const created = note.created_at || note.updated_at || ''
  const updated = note.updated_at || ''
  return {
    list_state: note.purged_at ? 2 : note.is_deleted ? 1 : 0,
    list_notebook: notebook,
    list_created: Date.parse(created) || 0,
    list_updated: Date.parse(updated) || 0,
    list_card: [title, text.slice(0, 700), created, updated, notebook, countWords(text)],
    ...(indexText ? { search_grams: note.purged_at ? [] : [...new Set([...textGrams(title), ...textGrams(text)])] } : {}),
  }
}

export function asNoteSummary(note) {
  const fields = noteIndexFields(note, false)
  return readNoteSummary(note.id, fields.list_state, fields.list_card)
}

export function readNoteSummary(id, state, [title, body_text, created_at, updated_at, notebook, word_count]) {
  return { id, title, body_text, created_at, updated_at, notebook_id: notebook || null, word_count, is_deleted: state }
}
