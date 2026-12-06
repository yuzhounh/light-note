import 'fake-indexeddb/auto'
import { test } from 'node:test'
import assert from 'node:assert/strict'
import Dexie from 'dexie'
import { LightNoteDatabase } from '../src/core/db/database.js'
import { createNotesRepository } from '../src/core/db/notesRepository.js'
import { draftsFor } from '../src/core/sync/noteDrafts.js'

test('a draft committed before autosave is recovered after reopening the same local database', async t => {
  const database = new LightNoteDatabase('draft-recovery')
  const original = createNotesRepository(database)
  const note = await original.createNote({ title: 'Before', bodyText: 'before' })
  const autosave = draftsFor(database)
  autosave.schedule({ ...note, title: 'After closing', body_text: 'recovered' }, () => {
    throw new Error('the debounce timer should not have fired')
  })
  clearTimeout(autosave.entries.get(note.id).timer)
  await autosave.writing.get(note.id)
  assert.equal((await database.notes.get(note.id)).title, 'Before')
  assert.equal((await database.editor_drafts.get(note.id)).title, 'After closing')
  database.close()

  const reopened = new LightNoteDatabase('draft-recovery')
  t.after(() => reopened.delete())
  const repository = createNotesRepository(reopened)
  await draftsFor(reopened).recover(draft => repository.recoverDraft(draft))
  assert.equal((await reopened.notes.get(note.id)).title, 'After closing')
  assert.equal((await reopened.notes.get(note.id)).body_text, 'recovered')
  assert.equal(await reopened.editor_drafts.count(), 0)
  assert.equal(await reopened.sync_outbox.count(), 1)
})

test('a prior IndexedDB schema upgrades in place and adds exact substring search', async t => {
  const name = 'legacy-note-pages'
  const legacy = new Dexie(name)
  legacy.version(5).stores({
    notes: 'id, notebook_id, title, is_pinned, is_deleted, sort_order, updated_at, deleted_at, [is_deleted+notebook_id]',
  })
  const original = { id: 'existing', notebook_id: 'book', title: 'Title', body_text: '旧数据保留SubstringTest', is_deleted: 0,
    body_json: '{"type":"doc"}', body_html: '<p>旧数据保留SubstringTest</p>', created_at: '2026-01-02T03:04:05Z' }
  await legacy.notes.add(original)
  legacy.close()
  const database = new LightNoteDatabase(name)
  t.after(() => database.delete())
  const repository = createNotesRepository(database)
  const result = await repository.getNotePage({ notebookId: 'book', searchQuery: '保留subSTRING' })
  assert.deepEqual(result.notes.map(item => item.id), ['existing'])
  assert.equal(result.notes[0].body_json, undefined)
  const loaded = await repository.getNoteById('existing')
  assert.equal(loaded.body_html, original.body_html)
  assert.equal(loaded.created_at, original.created_at)
})

test('draft recovery can only apply the revision still stored by the browser', async t => {
  const database = new LightNoteDatabase('competing-draft')
  t.after(() => database.delete())
  const repository = createNotesRepository(database)
  const note = await repository.createNote({ title: 'Persisted' })
  const stale = { id: note.id, token: 'old', title: 'Old draft', base_updated_at: note.updated_at, captured_at: Date.now() }
  const latest = { ...stale, token: 'latest', title: 'Latest draft' }
  await database.editor_drafts.put(latest)
  await repository.recoverDraft(stale)
  assert.equal((await repository.getNoteById(note.id)).title, 'Persisted')
  await draftsFor(database).recover(draft => repository.recoverDraft(draft))
  assert.equal((await repository.getNoteById(note.id)).title, 'Latest draft')
})

test('notes are paged by stable keys; search and trash remain complete', async t => {
  const database = new LightNoteDatabase('large-note-pages')
  t.after(() => database.delete())
  const time = '2026-12-06T04:00:00.000Z'
  const notes = Array.from({ length: 150 }, (_, i) => ({
    id: String(i).padStart(4, '0'),
    title: '笔记 ' + i, notebook_id: i % 2 === 0 ? 'even' : 'odd',
    body_text: i === 110 || i === 129 ? '预览'.repeat(400) + '全文索引Needle' : '普通正文',
    body_html: '<p>Full body</p>', body_json: '{"type":"doc"}',
    created_at: time, updated_at: time,
  }))
  await database.notes.bulkAdd(notes)
  const repository = createNotesRepository(database)
  let bodyReads = 0
  database.notes.hook('reading', note => { bodyReads++; return note })
  const query = { sortBy: 'updated', descending: true }
  const first = await repository.getNotePage(query)
  const next = await repository.getNotePage(query, first.nextCursor)
  assert.equal(first.notes.length, 25)
  assert.equal(next.notes.length, 25)
  assert.equal(first.notes[0].id, '0149')
  assert.equal(next.notes[0].id, '0124')
  assert.equal(bodyReads, 0, 'browse pages read covering keys rather than full note records')
  assert.equal(first.notes[0].body_html, undefined)
  assert.deepEqual(await repository.getAllNoteIds({ ...query, notebookId: 'even', searchQuery: '索引needle' }), ['0110'])
  assert.deepEqual((await repository.getNotePage({ ...query, searchQuery: '全文索引' })).notes.map(note => note.id), ['0129', '0110'])
  await repository.softDeleteNote('0110')
  assert.deepEqual(await repository.getAllNoteIds({ ...query, searchQuery: '全文索引' }), ['0129'])
  assert.deepEqual(await repository.getAllNoteIds({ view: 'trash' }), ['0110'])
})
