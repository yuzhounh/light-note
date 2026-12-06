import Dexie from 'dexie'
import { NOTE_INDEXES, OVERFLOW_GRAM, readNoteSummary, textGrams } from './noteIndex.js'

export const NOTE_PAGE_SIZE = 25
const SEARCH_BATCH_SIZE = 96

function noteRange(database, options, cursor) {
  const { notebookId, view, sortBy } = options
  const trash = view === 'trash'
  const updated = trash || sortBy === 'updated'
  const descending = trash || options.descending !== false
  const scoped = !trash && notebookId != null
  const prefix = scoped ? [0, notebookId] : [trash ? 1 : 0]
  const index = scoped
    ? (updated ? NOTE_INDEXES.notebookUpdated : NOTE_INDEXES.notebookCreated)
    : (updated ? NOTE_INDEXES.updated : NOTE_INDEXES.created)
  let lower = [...prefix, Dexie.minKey]
  let upper = [...prefix, Dexie.maxKey]
  if (cursor) {
    if (descending) upper = [...prefix, ...cursor, Dexie.minKey]
    else lower = [...prefix, ...cursor, Dexie.maxKey]
  }
  const range = database.notes.where(index).between(lower, upper, !cursor || descending, !cursor || !descending)
  return descending ? range.reverse() : range
}

const keyCursor = key => key.slice(-3, -1)
const keyNoteId = key => key.at(-2)

async function searchCandidates(database, query) {
  const grams = textGrams(query, true)
  const anchors = new Set([grams[0], grams[Math.floor(grams.length / 2)], grams.at(-1)])
  const matches = await Promise.all([...anchors].map(async gram =>
    new Set(await database.notes.where('search_grams').anyOf(gram, OVERFLOW_GRAM).primaryKeys())))
  matches.sort((a, b) => a.size - b.size)
  return new Set([...matches[0]].filter(id => matches.slice(1).every(set => set.has(id))))
}

export async function getNotePage(database, options = {}, cursor = null, limit = NOTE_PAGE_SIZE) {
  const query = options.view === 'trash' ? '' : (options.searchQuery ?? '').trim().toLowerCase()
  const keys = []
  if (!query) {
    keys.push(...await noteRange(database, options, cursor).limit(limit + 1).keys())
  } else {
    const candidates = await searchCandidates(database, query)
    let after = cursor
    while (keys.length <= limit && candidates.size) {
      const batch = await noteRange(database, options, after).limit(SEARCH_BATCH_SIZE).keys()
      if (!batch.length) break
      const matchingKeys = batch.filter(key => candidates.has(keyNoteId(key)))
      const records = await database.notes.bulkGet(matchingKeys.map(keyNoteId))
      for (let i = 0; i < records.length && keys.length <= limit; i++) {
        const note = records[i]
        if (note && !note.is_deleted && !note.purged_at &&
          ((note.title || '').toLowerCase().includes(query) || (note.body_text || '').toLowerCase().includes(query))) {
          keys.push(matchingKeys[i])
        }
      }
      if (batch.length < SEARCH_BATCH_SIZE) break
      after = keyCursor(batch.at(-1))
    }
  }

  const page = keys.slice(0, limit)
  return {
    notes: page.map(key => readNoteSummary(keyNoteId(key), key[0], key.at(-1))),
    nextCursor: keys.length > limit ? keyCursor(page.at(-1)) : null,
  }
}

export async function getAllNoteIds(database, options) {
  if (!options.searchQuery?.trim() || options.view === 'trash') {
    return (await noteRange(database, options).keys()).map(keyNoteId)
  }
  const candidates = await searchCandidates(database, options.searchQuery.trim().toLowerCase())
  const query = options.searchQuery.trim().toLowerCase()
  const ids = (await noteRange(database, options).keys()).map(keyNoteId).filter(id => candidates.has(id))
  const matching = []
  for (let start = 0; start < ids.length; start += SEARCH_BATCH_SIZE) {
    for (const note of await database.notes.bulkGet(ids.slice(start, start + SEARCH_BATCH_SIZE))) {
      if (note && !note.is_deleted && !note.purged_at &&
          ((note.title || '').toLowerCase().includes(query) || (note.body_text || '').toLowerCase().includes(query))) {
        matching.push(note.id)
      }
    }
  }
  return matching
}
