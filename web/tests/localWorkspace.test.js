import 'fake-indexeddb/auto'
import { test } from 'node:test'
import assert from 'node:assert/strict'
import Dexie from 'dexie'
import { LightNoteDatabase } from '../src/core/db/database.js'
import { createNotesRepository } from '../src/core/db/notesRepository.js'
import { draftsFor } from '../src/core/sync/noteDrafts.js'
import { createCompleteBackup, importBackup } from '../src/core/db/backup.js'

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
  assert.equal((await database.editor_drafts.where('note_id').equals(note.id).first()).title, 'After closing')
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

test('two editor tabs keep independent drafts in the shared database and in a complete backup', async t => {
  const first = new LightNoteDatabase('draft-two-editors')
  const second = new LightNoteDatabase(first.name)
  const restored = new LightNoteDatabase('draft-two-editors-restored')
  t.after(async () => { first.close(); second.close(); await first.delete(); await restored.delete() })
  const note = await createNotesRepository(first).createNote({ title: 'Shared note' })
  const writeDraft = async (database, text) => {
    const controller = draftsFor(database)
    controller.schedule({ ...note, title: text, body_text: text }, () => {
      throw new Error('test must exercise recovery before autosave')
    })
    clearTimeout(controller.entries.get(note.id).timer)
    await controller.writing.get(note.id)
  }
  await writeDraft(first, 'Unsaved edit in the first tab')
  await writeDraft(second, 'Unsaved edit in the second tab')
  const rows = await first.editor_drafts.where('note_id').equals(note.id).toArray()
  assert.equal(rows.length, 2)
  const { drafts } = await importBackup(await createCompleteBackup(first), restored)
  assert.equal(drafts, 2)
  assert.equal(await restored.editor_drafts.where('note_id').equals(note.id).count(), 2)
  const repository = createNotesRepository(restored)
  await draftsFor(restored).recover((draft, options) => repository.recoverDraft(draft, options))
  const current = (await restored.notes.get(note.id)).body_text
  const recovered = (await repository.getNoteVersions(note.id)).filter(entry => entry.is_conflict)
  assert.deepEqual(new Set([current, ...recovered.map(entry => entry.body_text)]),
    new Set(['Unsaved edit in the first tab', 'Unsaved edit in the second tab']))
  assert.equal(recovered.length, 1)
  assert.equal(await restored.editor_drafts.count(), 0)

  await draftsFor(first).discard(note.id)
  assert.equal((await first.editor_drafts.where('note_id').equals(note.id).first()).title, 'Unsaved edit in the second tab')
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

test('independent editor saves merge a title and body and retain overlapping body edits in history', async t => {
  const database = new LightNoteDatabase('saved-two-editor-fields')
  const second = new LightNoteDatabase(database.name)
  t.after(async () => { second.close(); await database.delete() })
  const note = await createNotesRepository(database).createNote({ title: 'Original', bodyText: 'Original body' })
  const save = async (connection, base, changed, group) => {
    const repo = createNotesRepository(connection)
    const drafts = draftsFor(connection)
    drafts.schedule({ ...base, ...changed }, (draft, edit) => repo.saveNote(note.id, {
      title: draft.title, bodyHtml: draft.body_html, bodyText: draft.body_text, bodyJson: draft.body_json,
    }, edit), { group, base })
    await drafts.flush(note.id)
  }
  await save(database, note, { body_text: 'Body from first tab' }, 'body')
  await save(second, note, { title: 'Title from second tab' }, 'title')
  assert.equal((await database.notes.get(note.id)).body_text, 'Body from first tab')
  await save(second, note, { body_text: 'Different body with stale baseline' }, 'body')
  assert.equal((await database.notes.get(note.id)).title, 'Title from second tab')
  const history = await createNotesRepository(database).getNoteVersions(note.id)
  assert.ok(history.some(version => version.is_conflict && version.body_text === 'Body from first tab'))
  assert.equal(await database.editor_drafts.count(), 0)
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
