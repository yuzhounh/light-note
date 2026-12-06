import 'fake-indexeddb/auto'
import { after, afterEach, beforeEach, test } from 'node:test'
import assert from 'node:assert/strict'
import { db, databaseForAccount, deduplicateNotebooks, DEFAULT_NOTEBOOK_ID } from '../src/core/db/database.js'
import { NotesRepository } from '../src/core/db/notesRepository.js'
import { noteDrafts } from '../src/core/sync/noteDrafts.js'
import { mergeRemoteNote, mergeRemoteNotebook, pushPendingChanges, queuedUploadIssues } from '../src/core/sync/syncStore.js'
import { buildSyncPayload } from '../src/core/sync/syncPayload.js'
import { syncService } from '../src/core/sync/syncService.js'

const past = '2026-09-01T00:00:00.000Z'
const future = '2099-01-01T00:00:00.000Z'
const remoteNote = (changes = {}) => ({
  id: 'note-1', title: 'Desktop title', bodyHtml: '<p>desktop</p>', bodyText: 'desktop',
  bodyJson: '{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"desktop"}]}]}',
  createdAt: past, updatedAt: past, deletedAt: null, purgedAt: null,
  version: 3, tags: ['研究', 'desktop'], ...changes
})
const save = (id, title) => NotesRepository.saveNote(id, {
  title, bodyHtml: `<p>${title}</p>`, bodyText: title,
  bodyJson: JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [{ type: 'text', text: title }] }] })
})

beforeEach(async () => {
  for (const id of noteDrafts.entries.keys()) noteDrafts.discard(id)
  await db.transaction('rw', db.tables, async () => {
    for (const table of db.tables) await table.clear()
  })
})
after(async () => {
  for (const id of noteDrafts.entries.keys()) noteDrafts.discard(id)
  await db.delete()
})
afterEach(() => {
  syncService.setUser(null)
})

test('pending drafts survive full pulls, snapshots and remote deletion regardless of clock', async () => {
  await mergeRemoteNote(remoteNote())
  await save('note-1', 'Unuploaded browser draft')
  for (const updatedAt of [past, new Date().toISOString(), future]) {
    for (const type of ['added', 'modified', 'removed']) {
      assert.equal(await mergeRemoteNote(remoteNote({ updatedAt, deletedAt: updatedAt, purgedAt: updatedAt }), type), false)
      assert.equal((await db.notes.get('note-1')).title, 'Unuploaded browser draft')
      assert.equal(await db.sync_outbox.count(), 1)
    }
  }
})

test('editor debounce protects unsaved content and holds back its old upload', async () => {
  await mergeRemoteNote(remoteNote())
  await save('note-1', 'Previous saved draft')
  const draft = { id: 'note-1', title: 'Still typing' }
  noteDrafts.schedule(draft, note => save(note.id, note.title))
  assert.equal(await mergeRemoteNote(remoteNote({ updatedAt: future })), false)
  let uploads = 0
  await pushPendingChanges(async () => { uploads++ })
  assert.equal(uploads, 0)
  assert.equal(noteDrafts.get('note-1'), draft)
  await noteDrafts.flushAll()
  assert.equal((await db.notes.get('note-1')).title, 'Still typing')
  await pushPendingChanges(async (_, __, note) => { assert.equal(note.title, 'Still typing'); uploads++ })
  assert.equal(uploads, 1)
})

test('a clean note is also protected before its first debounced save', async () => {
  await mergeRemoteNote(remoteNote())
  noteDrafts.schedule({ id: 'note-1', title: 'New keystrokes' }, note => save(note.id, note.title))
  assert.equal(await db.sync_outbox.count(), 0)
  assert.equal(await mergeRemoteNote(remoteNote({ updatedAt: future })), false)
  await noteDrafts.flushAll()
  assert.equal((await db.notes.get('note-1')).title, 'New keystrokes')
})

test('switching notes does not cancel another note save', async () => {
  await mergeRemoteNote(remoteNote())
  await mergeRemoteNote(remoteNote({ id: 'note-2' }))
  for (const id of ['note-1', 'note-2']) {
    noteDrafts.schedule({ id, title: `Draft ${id}` }, note => save(note.id, note.title))
  }
  await noteDrafts.flushAll()
  assert.equal((await db.notes.get('note-1')).title, 'Draft note-1')
  assert.equal((await db.notes.get('note-2')).title, 'Draft note-2')
  assert.equal(await db.sync_outbox.count(), 2)
})

test('edits made while upload is in flight keep a fresh queue acknowledgement', async () => {
  await mergeRemoteNote(remoteNote())
  await save('note-1', 'First upload')
  const first = await db.sync_outbox.toCollection().first()
  let release
  let started
  const uploadStarted = new Promise(resolve => { started = resolve })
  const uploading = pushPendingChanges(async (_, __, note) => {
    assert.equal(note.title, 'First upload')
    started()
    await new Promise(resolve => { release = resolve })
  })
  await uploadStarted
  await save('note-1', 'Edited during upload')
  release()
  await uploading
  const pending = await db.sync_outbox.toArray()
  assert.equal(pending.length, 1)
  assert.ok(pending[0].id > first.id)
  assert.equal(await mergeRemoteNote(remoteNote({ updatedAt: future })), false)
  await pushPendingChanges(async (_, __, note) => assert.equal(note.title, 'Edited during upload'))
  assert.equal(await db.sync_outbox.count(), 0)
})

test('upload failure preserves the queue and retry sends the draft', async () => {
  await mergeRemoteNote(remoteNote())
  await save('note-1', 'Offline draft')
  await assert.rejects(pushPendingChanges(async () => { throw new Error('offline') }), /offline/)
  assert.equal(await db.sync_outbox.count(), 1)
  await pushPendingChanges(async (_, __, note) => assert.equal(note.title, 'Offline draft'))
  assert.equal(await db.sync_outbox.count(), 0)
})

test('desktop tags and the edited JSON body survive a browser round trip', async () => {
  await mergeRemoteNote(remoteNote())
  await save('note-1', 'Web content')
  await pushPendingChanges(async (type, _, note) => {
    const payload = buildSyncPayload(type, note)
    assert.deepEqual(payload.tags, ['研究', 'desktop'])
    assert.equal(payload.bodyHtml, '<p>Web content</p>')
    assert.equal(JSON.parse(payload.bodyJson).content[0].content[0].text, 'Web content')
    assert.ok(payload.serverUpdatedAt)
  })
})

test('unknown tags are omitted, while known tags survive a remote payload without tags', async () => {
  const withoutTags = remoteNote()
  delete withoutTags.tags
  await mergeRemoteNote(withoutTags)
  assert.equal(Object.hasOwn(buildSyncPayload('note', await db.notes.get('note-1')), 'tags'), false)
  await mergeRemoteNote(remoteNote({ updatedAt: '2026-09-02T00:00:00.000Z' }))
  await mergeRemoteNote({ ...withoutTags, updatedAt: future })
  assert.deepEqual(buildSyncPayload('note', await db.notes.get('note-1')).tags, ['研究', 'desktop'])
})

test('browser trash, restore and permanent deletion use desktop-compatible fields', async () => {
  await mergeRemoteNote(remoteNote())
  await NotesRepository.softDeleteNote('note-1')
  assert.equal((await NotesRepository.getNotes({ view: 'trash' })).length, 1)
  assert.ok(buildSyncPayload('note', await db.notes.get('note-1')).deletedAt)
  await NotesRepository.restoreNote('note-1')
  assert.equal(buildSyncPayload('note', await db.notes.get('note-1')).deletedAt, null)
  await NotesRepository.permanentDeleteNote('note-1')
  const tombstone = await db.notes.get('note-1')
  assert.ok(tombstone.purged_at)
  assert.equal(tombstone.body_text, '')
  assert.deepEqual(tombstone.tags, [])
  assert.equal(await NotesRepository.getNoteById('note-1'), undefined)
  assert.deepEqual(await NotesRepository.getNotes({ view: 'trash' }), [])
  await pushPendingChanges(async (type, _, note) => assert.ok(buildSyncPayload(type, note).purgedAt))
  await NotesRepository.restoreNote('note-1')
  await save('note-1', 'Late autosave')
  assert.equal((await db.notes.get('note-1')).body_text, '')
  assert.equal(await db.sync_outbox.count(), 0)
})

test('desktop soft delete, restore and purge are reflected in browser views', async () => {
  await mergeRemoteNote(remoteNote({ deletedAt: past }))
  assert.equal((await NotesRepository.getNotes({ view: 'trash' })).length, 1)
  await mergeRemoteNote(remoteNote({ updatedAt: '2026-09-02T00:00:00.000Z' }))
  assert.equal((await NotesRepository.getNotes()).length, 1)
  await mergeRemoteNote(remoteNote({ updatedAt: future, deletedAt: future, purgedAt: future }))
  assert.deepEqual(await NotesRepository.getNotes(), [])
  assert.deepEqual(await NotesRepository.getNotes({ view: 'trash' }), [])
})

test('empty trash queues durable tombstones for every deleted note', async () => {
  for (const id of ['note-1', 'note-2']) await mergeRemoteNote(remoteNote({ id, deletedAt: past }))
  await NotesRepository.emptyTrash()
  assert.equal(await db.sync_outbox.count(), 2)
  assert.ok((await db.notes.toArray()).every(note => note.purged_at))
})

test('notebook deletions and pending renames survive pulls and deduplication', async () => {
  await db.notebooks.put({ id: DEFAULT_NOTEBOOK_ID, name: 'Same', updated_at: past })
  const notebook = await NotesRepository.createNotebook('Local')
  await NotesRepository.updateNotebook(notebook.id, { name: 'Same' })
  assert.equal(await mergeRemoteNotebook({ id: notebook.id, name: 'Remote', updatedAt: future }), false)
  await deduplicateNotebooks()
  assert.equal((await db.notebooks.get(notebook.id)).name, 'Same')
  await NotesRepository.deleteNotebook(notebook.id)
  await deduplicateNotebooks()
  assert.ok((await db.notebooks.get(notebook.id)).deleted_at)
  await pushPendingChanges(async (type, _, record) => assert.ok(buildSyncPayload(type, record).deletedAt))
  assert.equal((await NotesRepository.getAllNotebooks()).length, 1)
})

test('legacy hard delete queues are upgraded and cannot replay an older upsert', async () => {
  await db.sync_outbox.add({ entity_type: 'note', entity_id: 'legacy', action: 'upsert', created_at: past })
  await db.sync_outbox.add({ entity_type: 'note', entity_id: 'legacy', action: 'delete', created_at: past })
  await db.sync_outbox.add({ entity_type: 'notebook', entity_id: 'legacy-nb', action: 'delete', created_at: past })
  let count = 0
  await pushPendingChanges(async (type, _, record) => {
    const payload = buildSyncPayload(type, record)
    assert.ok(payload.deletedAt)
    if (type === 'note') assert.ok(payload.purgedAt)
    count++
  })
  assert.equal(count, 2)
  assert.equal(await db.sync_outbox.count(), 0)
})

test('older realtime updates and physical removals cannot roll back clean content', async () => {
  await mergeRemoteNote(remoteNote({ updatedAt: future }))
  assert.equal(await mergeRemoteNote(remoteNote()), false)
  assert.equal(await mergeRemoteNote(remoteNote(), 'removed'), false)
  assert.equal((await db.notes.get('note-1')).updated_at, future)
})

test('a queue write failure rolls back the note save', async t => {
  await mergeRemoteNote(remoteNote())
  t.mock.method(db.sync_outbox, 'add', async () => { throw new Error('queue write failed') })
  await assert.rejects(save('note-1', 'Must roll back'), /queue write failed/)
  assert.equal((await db.notes.get('note-1')).title, 'Desktop title')
})

test('an edit during a local save stays protected until its own save completes', async () => {
  await mergeRemoteNote(remoteNote())
  let started
  let release
  const saveStarted = new Promise(resolve => { started = resolve })
  noteDrafts.schedule({ id: 'note-1', title: 'First' }, async note => {
    started()
    await new Promise(resolve => { release = resolve })
    await save(note.id, note.title)
  })
  const saving = noteDrafts.flush('note-1')
  await saveStarted
  noteDrafts.schedule({ id: 'note-1', title: 'Second' }, note => save(note.id, note.title))
  release()
  await saving
  assert.equal(noteDrafts.get('note-1').title, 'Second')
  assert.equal(await mergeRemoteNote(remoteNote({ updatedAt: future })), false)
  await noteDrafts.flushAll()
  assert.equal((await db.notes.get('note-1')).title, 'Second')
})

test('sync service serializes overlapping pushes and schedules changes left in flight', async t => {
  await mergeRemoteNote(remoteNote())
  await save('note-1', 'First')
  let started
  let release
  let uploads = 0
  const uploadStarted = new Promise(resolve => { started = resolve })
  t.mock.method(syncService, '_uploadRecord', async () => {
    uploads++
    started()
    await new Promise(resolve => { release = resolve })
  })
  const user = { uid: 'test-user' }
  syncService.currentUser = user
  const first = syncService.pushOutbox(user)
  await uploadStarted
  const second = syncService.pushOutbox(user)
  await save('note-1', 'Second')
  release()
  await Promise.all([first, second])
  assert.equal(uploads, 1)
  assert.equal(await db.sync_outbox.count(), 1)
  assert.ok(syncService._pushTimeout)
})

test('sync service reports upload failure and clears the error after successful retry', async t => {
  await mergeRemoteNote(remoteNote())
  await save('note-1', 'Retry draft')
  let fail = true
  t.mock.method(syncService, '_uploadRecord', async () => {
    if (fail) throw new Error('network failure')
  })
  const user = { uid: 'test-user' }
  syncService.currentUser = user
  await assert.rejects(syncService.pushOutbox(user), /network failure/)
  assert.equal(syncService.getSyncState().status, 'error')
  assert.equal(syncService.getSyncState().outboxCount, 1)
  fail = false
  const [item] = await db.sync_outbox.toArray()
  assert.ok(item.retry_at >= Date.now() + 14_000)
  await syncService.retryQueuedUpload(item.id)
  assert.equal(syncService.getSyncState().error, null)
  assert.equal(syncService.getSyncState().outboxCount, 0)
})

test('permanent rejection identifies the note and pauses automatic retries until manually retried', async t => {
  await createDraft('blocked', 'Rejected note')
  await createDraft('healthy', 'Healthy note')
  const sent = []
  let rejectsBlocked = true
  const schedules = []
  t.mock.method(syncService, 'notifyOutboxChanged', delay => schedules.push(delay))
  t.mock.method(syncService, '_uploadBatch', async () => { throw new Error('batch rejected') })
  t.mock.method(syncService, '_uploadRecord', async (_user, _kind, id) => {
    sent.push(id)
    if (id === 'blocked' && rejectsBlocked) {
      throw Object.assign(new Error('Document too large'), { code: 'invalid-argument' })
    }
  })
  syncService.currentUser = { uid: 'test-user' }
  await assert.rejects(syncService.pushOutbox(), /Document too large/)
  const [issue] = await queuedUploadIssues(db)
  assert.equal(issue.name, 'Rejected note')
  assert.equal(issue.blocked, true)
  assert.deepEqual(sent, ['blocked', 'healthy'])
  assert.deepEqual(schedules, [])
  await syncService.pushOutbox()
  assert.deepEqual(sent, ['blocked', 'healthy'])
  rejectsBlocked = false
  await syncService.retryQueuedUpload(issue.id)
  assert.deepEqual(sent, ['blocked', 'healthy', 'blocked'])
  assert.equal((await queuedUploadIssues(db)).length, 0)
  assert.equal(syncService.getSyncState().status, 'synced')
})

function fakeCloud(t, getDocs = async () => ({ forEach() {} })) {
  const callbacks = []
  t.mock.method(syncService, '_getServices', () => ({ firestore: {} }))
  t.mock.method(syncService._firebase, 'collection', (_db, _users, uid, kind) => ({ uid, kind }))
  t.mock.method(syncService._firebase, 'getDocs', getDocs)
  t.mock.method(syncService._firebase, 'query', (target, ...constraints) => ({ ...target, constraints }))
  t.mock.method(syncService._firebase, 'documentId', () => '__name__')
  for (const method of ['where', 'orderBy', 'startAfter', 'limit']) {
    t.mock.method(syncService._firebase, method, (...values) => ({ method, values }))
  }
  t.mock.method(syncService._firebase, 'doc', (_db, _users, uid, kind, id) => ({ uid, kind, id }))
  t.mock.method(syncService._firebase, 'getDoc', async target => ({ id: target.id, exists: () => false, metadata: { fromCache: false } }))
  t.mock.method(syncService._firebase, 'onSnapshot', (target, options, callback) => {
    callbacks.push({ target, callback })
    return () => {}
  })
  return callbacks
}
const cloudSnapshot = records => ({ forEach: fn => records.forEach(record => fn({ id: record.id, data: () => record })) })
const deferred = () => { let resolve; const promise = new Promise(done => { resolve = done }); return { promise, resolve } }
async function createDraft(id, title) {
  await mergeRemoteNote(remoteNote({ id }))
  await save(id, title)
}

test('cached reads cannot report a successful full sync or replace local notes', async t => {
  fakeCloud(t, async () => ({ ...cloudSnapshot([]), metadata: { fromCache: true } }))
  await db.notes.put({ id: 'kept', title: 'local content', updated_at: '2026-10-20T00:00:00Z' })
  syncService.currentUser = { uid: 'A' }
  await assert.rejects(syncService.syncNow(), /尚未从云端取得最新记录/)
  assert.equal(syncService.getSyncState().status, 'error')
  assert.equal((await db.notes.get('kept')).title, 'local content')
})

test('logout invalidates a delayed full pull and preserves local drafts', async t => {
  const read = deferred(), started = deferred()
  fakeCloud(t, () => { started.resolve(); return read.promise })
  await createDraft('local-draft', 'Keep this draft')
  syncService.currentUser = { uid: 'A' }
  const pulling = syncService.syncNow()
  await started.promise
  syncService.setUser(null)
  read.resolve(cloudSnapshot([{ id: 'old-account-notebook', name: 'A' }]))
  await pulling
  assert.equal(await db.notebooks.get('old-account-notebook'), undefined)
  assert.equal((await db.notes.get('local-draft')).title, 'Keep this draft')
  assert.equal(syncService.getSyncState().status, 'idle')
})

test('a new account gets its full pull after the old request settles; late snapshots are ignored', async t => {
  const read = deferred(), started = deferred()
  let blockOld = false
  const requests = []
  const callbacks = fakeCloud(t, target => {
    requests.push(target)
    if (target.uid === 'A' && blockOld) { started.resolve(); return read.promise }
    return Promise.resolve(cloudSnapshot(target.uid === 'B' && target.kind === 'notes' ? [remoteNote({ id: 'b-note' })] : []))
  })
  syncService.currentUser = { uid: 'A' }
  await syncService.syncNow()
  blockOld = true
  const old = syncService.syncNow()
  await started.promise
  await createDraft('old-local-draft', 'Keep this outside account B')
  const nextDatabase = databaseForAccount('B')
  t.after(async () => {
    syncService.setUser(null)
    await nextDatabase.delete()
  })
  syncService.setUser({ uid: 'B' })
  const next = syncService.syncNow()
  read.resolve(cloudSnapshot([]))
  await Promise.all([old, next])
  assert.deepEqual([...new Set(requests.filter(target => target.uid === 'B').map(target => target.kind))].sort(), ['attachments', 'notebooks', 'notes'])
  assert.ok(await nextDatabase.notes.get('b-note'))
  assert.equal(await db.notes.get('b-note'), undefined)
  assert.equal(await nextDatabase.notes.get('old-local-draft'), undefined)
  assert.equal(await nextDatabase.sync_outbox.count(), 0)
  assert.equal(await db.sync_outbox.count(), 1)
  const late = callbacks.find(item => item.target.uid === 'A' && item.target.kind === 'notes')
  await late.callback({ docChanges: () => [{ type: 'added', doc: { id: 'a-note', data: () => remoteNote({ id: 'a-note' }) } }] })
  assert.equal(await db.notes.get('a-note'), undefined)
})

test('a cloud edit arriving before upload is kept in history before the transaction writes', async t => {
  fakeCloud(t)
  await createDraft('note-1', 'Local edit')
  const changed = remoteNote({ title: 'Other device edit', updatedAt: future })
  const committed = []
  const histories = () => db.note_versions.where('note_id').equals('note-1').toArray()
  t.mock.method(syncService._firebase, 'runTransaction', async (_firestore, run) => {
    const historyBeforeWrite = await histories()
    const writes = []
    await run({
      get: async () => ({ exists: () => true, data: () => changed }),
      set: (_ref, payload) => writes.push(payload.title),
    })
    assert.ok(historyBeforeWrite.some(version => version.is_conflict && version.title === changed.title))
    committed.push(...writes)
  })
  syncService.currentUser = { uid: 'synthetic' }
  await syncService.pushOutbox()
  assert.deepEqual(committed, ['Local edit'])
  assert.equal((await histories()).filter(version => version.is_conflict).length, 1)
  assert.equal(await db.sync_outbox.count(), 0)
})

test('an active draft keeps the sync state pending even when there is no upload to send', async () => {
  await createDraft('note-1', 'Earlier pending edit')
  noteDrafts.schedule({ id: 'note-1', title: 'New edit still in progress' }, async () => {})
  syncService.currentUser = { uid: 'synthetic' }
  await syncService.pushOutbox()
  assert.equal(syncService.getSyncState().status, 'pending')
  assert.equal(syncService.getSyncState().outboxCount, 1)
})

for (const deletion of ['cloud', 'local']) {
  test(`an edit concurrent with permanent deletion on the ${deletion} side is kept in one recovery copy`, async t => {
    const initial = remoteNote({ serverUpdatedAt: { seconds: 100, nanoseconds: 0 } })
    await mergeRemoteNote(initial)
    if (deletion === 'local') await NotesRepository.permanentDeleteNote(initial.id)
    else await save(initial.id, 'Offline edited text')
    const pending = await db.notes.get(initial.id)

    const remote = remoteNote({
      updatedAt: future, serverUpdatedAt: { seconds: 200, nanoseconds: 0 },
      ...(deletion === 'cloud'
        ? { title: 'Purged', bodyText: '', bodyHtml: '<p></p>', bodyJson: '{}', deletedAt: future, purgedAt: future }
        : { title: 'Other device edit', bodyText: 'Other device edit', bodyHtml: '<p>Other device edit</p>' }),
    })
    const cloud = new Map([[initial.id, remote]])
    fakeCloud(t)
    t.mock.method(syncService._firebase, 'runTransaction', async (_firestore, run) => {
      const changes = new Map()
      const result = await run({
        get: async ({ id }) => ({ exists: () => cloud.has(id), data: () => cloud.get(id) }),
        set: ({ id }, payload) => changes.set(id, payload),
      })
      for (const [id, payload] of changes) cloud.set(id, { ...cloud.get(id), ...payload })
      return result
    })
    syncService.currentUser = { uid: 'synthetic' }
    await syncService.pushOutbox()
    const expected = deletion === 'cloud' ? 'Offline edited text' : 'Other device edit'
    assert.ok(cloud.get(initial.id).purgedAt)
    assert.ok((await db.notes.get(initial.id)).purged_at)
    const available = (await db.notes.toArray()).filter(note => !note.purged_at)
    assert.equal(available.length, 1)
    assert.equal(available[0].body_text, expected)
    assert.equal(cloud.get(available[0].id).bodyText, expected)
    assert.equal(await db.sync_outbox.count(), 0)

    await syncService._uploadBatch(syncService.currentUser, [{ entityType: 'note', id: initial.id, record: pending }])
    assert.equal(cloud.size, 2)
  })
}

test('a copied image is uploaded to the destination account before the note transaction', async t => {
  fakeCloud(t)
  t.mock.method(syncService, '_getServices', () => ({ firestore: {}, storage: {} }))
  const sha256 = 'a'.repeat(64)
  const path = `aa/${sha256}.png`
  const blob = new Blob(['synthetic image'], { type: 'image/png' })
  await db.backup_files.put({ path, sha256, blob })
  await createDraft('copied', 'Copied note')
  await db.notes.update('copied', { transfer_files: [path] })
  const written = []
  t.mock.method(syncService, '_storageRef', (_storage, name) => name)
  t.mock.method(syncService, '_uploadBytes', async (name, bytes) => {
    written.push({ kind: 'file', name, bytes: await bytes.text() })
  })
  t.mock.method(syncService._firebase, 'runTransaction', async (_firestore, run) => {
    assert.equal(written[0]?.kind, 'file')
    await run({ get: async () => ({ exists: () => false }),
      set: (target, payload) => written.push({ ...target, payload }) })
  })
  syncService.currentUser = { uid: 'destination' }
  await syncService.pushOutbox()
  assert.equal(written[0].name, `users/destination/attachments/${sha256}/${sha256}.png`)
  assert.equal(written[0].bytes, 'synthetic image')
  assert.ok(written.some(entry => entry.kind === 'attachments' && entry.uid === 'destination' && entry.payload.noteId === 'copied'))
  assert.deepEqual((await db.notes.get('copied')).transfer_files, [])
})

test('an account change during a local merge rolls back all old remote writes', async t => {
  fakeCloud(t)
  syncService.currentUser = { uid: 'A' }
  const session = syncService._session(syncService.currentUser)
  await assert.rejects(syncService._applyRemote(session, async () => {
    await mergeRemoteNote(remoteNote())
    syncService.setUser(null)
  }), /同步账户已经改变/)
  assert.equal(await db.notes.get('note-1'), undefined)
})

test('switching accounts during upload stops the old batch without acknowledging pending changes', async t => {
  fakeCloud(t)
  await createDraft('first', 'First draft')
  await createDraft('second', 'Second draft')
  const started = deferred(), release = deferred(), uploads = []
  t.mock.method(syncService, '_uploadRecord', async (user, _kind, id) => {
    uploads.push({ uid: user.uid, id })
    started.resolve()
    await release.promise
  })
  syncService.currentUser = { uid: 'A' }
  const pushing = syncService.pushOutbox()
  await started.promise
  syncService.setUser(null)
  await createDraft('new-draft', 'Created after logout')
  release.resolve()
  await pushing
  assert.equal(uploads.length, 1)
  assert.equal(await db.sync_outbox.count(), 3)
  assert.equal((await db.notes.get('new-draft')).title, 'Created after logout')
  assert.equal(syncService.getSyncState().status, 'idle')
})

test('queued notes upload in one batch; a failed batch retries one by one and keeps only the failing note queued', async () => {
  for (const id of ['note-1', 'note-2', 'note-3']) await mergeRemoteNote(remoteNote({ id }))
  for (const id of ['note-1', 'note-2', 'note-3']) await save(id, `Edited ${id}`)
  const batches = [], singles = []
  await pushPendingChanges(async (_type, id) => singles.push(id), () => {},
    async entries => { batches.push(entries.map(entry => [entry.entityType, entry.id, entry.record.title])) })
  assert.deepEqual(batches, [[['note', 'note-1', 'Edited note-1'], ['note', 'note-2', 'Edited note-2'], ['note', 'note-3', 'Edited note-3']]])
  assert.deepEqual(singles, [])
  assert.equal(await db.sync_outbox.count(), 0)

  for (const id of ['note-1', 'note-2', 'note-3']) await save(id, `Again ${id}`)
  await assert.rejects(pushPendingChanges(async (_type, id) => {
    if (id === 'note-2') throw new Error('document too large')
    singles.push(id)
  }, () => {}, async () => { throw new Error('batch rejected') }), /document too large/)
  assert.deepEqual(singles, ['note-1', 'note-3'])
  assert.deepEqual((await db.sync_outbox.toArray()).map(item => item.entity_id), ['note-2'])

  const retried = []
  await pushPendingChanges(async (_type, id) => { retried.push(id) })
  assert.deepEqual(retried, ['note-2'])
  assert.equal(await db.sync_outbox.count(), 0)
})

test('a failed individual upload and a missing record leave later changes uploadable', async () => {
  await mergeRemoteNote(remoteNote({ id: 'rejected' }))
  await save('rejected', 'Rejected update')
  await db.sync_outbox.add({ entity_type: 'note', entity_id: 'missing', action: 'upsert' })
  await mergeRemoteNote(remoteNote({ id: 'healthy' }))
  await save('healthy', 'Healthy update')

  const uploaded = []
  await assert.rejects(pushPendingChanges(async (_type, id) => {
    if (id === 'rejected') throw new Error('upload rejected')
    uploaded.push(id)
  }), /upload rejected/)
  assert.deepEqual(uploaded, ['healthy'])
  assert.deepEqual((await db.sync_outbox.toArray()).map(item => item.entity_id), ['rejected', 'missing'])
})
