import 'fake-indexeddb/auto'
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { Capacitor } from '@capacitor/core'
import { zipSync } from 'fflate'
import { LightNoteDatabase, db as legacyDatabase } from '../src/core/db/database.js'
import { createCompleteBackup, getStoredAttachment, importBackup, inspectBackupConflicts, inspectBackupRestore, readBackup } from '../src/core/db/backup.js'
import { BACKUP_TABLES, blobDigest, readBackupArchive, writeBackupArchive } from '../src/core/db/backupArchive.js'
import { saveAndroidBackup } from '../src/core/db/backupFileIO.js'
import { createNotesRepository } from '../src/core/db/notesRepository.js'
import { downloadImageBlob } from '../src/core/sync/imageDownload.js'
import { syncService } from '../src/core/sync/syncService.js'

const link = 'https://lightnote.attachments/ab/synthetic.png'
const path = 'ab/synthetic.png'

test('restarting the same backup skips recovered copies and restores an individually missing note', async t => {
  const database = new LightNoteDatabase('repeated-archive')
  t.after(() => database.delete())
  const tables = Object.fromEntries(BACKUP_TABLES.map(table => [table, []]))
  tables.notes.push({ id: 'a', title: 'Archived A' }, { id: 'b', title: 'Archived B' })
  const archive = await writeBackupArchive(tables, new Map())
  await database.notes.add({ id: 'a', title: 'Current A' })
  assert.equal((await importBackup(archive, database)).copies, 1)
  assert.deepEqual(await inspectBackupRestore(database, await readBackup(archive)), { skipped: 2, conflicts: [] })
  assert.equal((await importBackup(archive, database)).notes, 0)
  assert.equal(await database.notes.count(), 3)
  await database.notes.update('b', { purged_at: '2026-12-06T08:00:00Z' })
  const resumed = await importBackup(archive, database)
  assert.equal(resumed.skipped, 1)
  assert.equal(resumed.notes, 1)
  assert.equal(await database.notes.where('title').equals('Archived A（恢复副本）').count(), 1)
  assert.equal(await database.notes.where('title').equals('Archived B（恢复副本）').count(), 1)
})

test('cold attachment fetches have bounded concurrency and identify the affected note on failure', async t => {
  const database = new LightNoteDatabase('cold-archive-attachments')
  t.after(() => database.delete())
  const images = Array.from({ length: 8 }, (_, index) => `https://lightnote.attachments/audit/${index}.png`)
  await database.notes.add({ id: 'note', title: 'Field notes', body_html: images.map(src => `<img src="${src}">`).join('') })
  let active = 0, peak = 0
  await assert.rejects(createCompleteBackup(database, {
    fetchAttachment: async src => {
      active++
      peak = Math.max(peak, active)
      await new Promise(resolve => setTimeout(resolve, 10))
      active--
      if (src === images[2]) throw Object.assign(new Error('not authorized'), { code: 'storage/unauthorized' })
      return new Blob(['fixture'])
    },
  }), /1 个引用附件暂不可用。.*Field notes.*2\.png.*没有附件访问权限/)
  assert.equal(peak, 3)
  assert.equal(active, 0)
})

test('a Windows ZIP reports the client it can be restored in', async () => {
  const file = new Blob([zipSync({ 'lightnote.db': new Uint8Array([1, 2, 3]) })])
  await assert.rejects(readBackup(file), /Windows 完整备份.*Windows 版恢复/)
})

test('complete backup restores history, pending draft and independent image bytes', async t => {
  const source = new LightNoteDatabase('backup-source')
  const destination = new LightNoteDatabase('backup-restore')
  t.after(async () => { await source.delete(); await destination.delete() })
  await source.notebooks.put({ id: 'book', name: 'Synthetic notebook' })
  await source.notes.put({ id: 'note', title: 'Saved note', notebook_id: 'book', body_html: `<img src="${link}">` })
  await source.note_versions.put({ id: 'conflict', note_id: 'note', title: 'Other edit', is_conflict: true })
  await source.editor_drafts.put({ id: 'note', token: 'draft', title: 'Recovered draft', captured_at: 500 })
  await source.attachments.put({ sha256: 'image', relative_path: path })
  await source.sync_outbox.add({ entity_type: 'note', entity_id: 'note' })
  const blob = new Blob([Uint8Array.of(29, 20, 255, 0)], { type: 'image/png' })

  const archive = await createCompleteBackup(source, {
    fetchAttachment: url => { assert.equal(url, link); return blob },
  })
  const result = await importBackup(archive, destination)
  assert.deepEqual(result, { notebooks: 1, notes: 1, versions: 1, drafts: 1, attachments: 1 })
  assert.equal((await destination.note_versions.get('conflict')).is_conflict, true)
  assert.equal((await destination.editor_drafts.get('note')).title, 'Recovered draft')
  assert.equal(await destination.sync_outbox.count(), 0)
  const recovered = await getStoredAttachment(destination, link)
  assert.equal(recovered.type, 'image/png')
  assert.deepEqual(new Uint8Array(await recovered.arrayBuffer()), new Uint8Array(await blob.arrayBuffer()))
})

test('missing referenced bytes and malformed archives cannot report a complete restore', async t => {
  const database = new LightNoteDatabase('backup-invalid')
  t.after(() => database.delete())
  await database.notes.put({ id: 'existing', title: 'Original', body_html: `<img src="${link}">` })
  await assert.rejects(createCompleteBackup(database), /1 个引用附件暂不可用/)
  const tables = Object.fromEntries(BACKUP_TABLES.map(name => [name, []]))
  tables.notebooks = [{ id: 'should-roll-back' }]
  tables.notes = [{ id: 'existing', title: 'Would replace' }, { title: 'Missing ID' }]
  const archive = await writeBackupArchive(tables, new Map())
  await assert.rejects(importBackup(archive.slice(0, -22), database), /备份包不完整/)
  await assert.rejects(importBackup(archive, database))
  assert.equal((await database.notes.get('existing')).title, 'Original')
  assert.equal(await database.notebooks.count(), 0)
})

test('restoring an older ZIP preserves the current record and reconnects all data to its restored copy', async t => {
  const source = new LightNoteDatabase('backup-conflict-source')
  const destination = new LightNoteDatabase('backup-conflict-destination')
  t.after(async () => { await source.delete(); await destination.delete() })
  const original = new Blob(['current image'], { type: 'image/png' })
  const archived = new Blob(['archive image'], { type: 'image/png' })
  const note = { id: 'shared-note', notebook_id: 'shared-book', title: 'Archived title',
    updated_at: '2025-02-03T04:00:00.000Z', body_html: `<img src="${link}">`, body_text: 'Archived text' }
  await source.notebooks.add({ id: 'shared-book', name: 'Old notebook name' })
  await source.notes.add(note)
  await source.tags.add({ id: 'tag', name: 'Archived label' })
  await source.note_tags.add({ note_id: note.id, tag_id: 'tag' })
  await source.note_versions.add({ id: 'version', note_id: note.id, title: 'Archived history', body_html: note.body_html })
  await source.editor_drafts.add({ id: note.id, token: 'old-draft', title: 'Archived draft',
    captured_at: Date.parse(note.updated_at), base_updated_at: note.updated_at, body_html: note.body_html })
  await source.backup_files.add({ path, blob: archived, sha256: await blobDigest(archived) })
  await destination.notebooks.add({ id: 'shared-book', name: 'Current notebook name' })
  await destination.notes.add({ ...note, title: 'Current title', body_text: 'Current text', updated_at: '2026-12-06T04:00:00.000Z' })
  await destination.note_versions.add({ id: 'version', note_id: note.id, title: 'Current history' })
  await destination.editor_drafts.add({ id: note.id, token: 'current-draft', title: 'Current draft' })
  await destination.backup_files.add({ path, blob: original, sha256: await blobDigest(original) })
  const archive = await createCompleteBackup(source)
  assert.deepEqual(await inspectBackupConflicts(destination, await readBackup(archive)), ['Archived title'])

  assert.equal((await importBackup(archive, destination)).copies, 1)
  const copy = await destination.notes.where('title').equals('Archived title（恢复副本）').first()
  assert.notEqual(copy.id, note.id)
  assert.notEqual(copy.notebook_id, note.notebook_id)
  assert.equal((await destination.notes.get(note.id)).body_text, 'Current text')
  assert.equal((await destination.note_versions.get('version')).title, 'Current history')
  assert.equal((await destination.editor_drafts.get(note.id)).token, 'current-draft')
  assert.equal((await destination.notebooks.get(copy.notebook_id)).name, 'Old notebook name（恢复副本）')
  assert.ok(await destination.note_tags.get([copy.id, 'tag']))
  assert.equal(await (await getStoredAttachment(destination, link)).text(), 'current image')
  const copiedSrc = /src="([^"]+)"/.exec(copy.body_html)[1]
  assert.notEqual(copiedSrc, link)
  assert.equal(await (await getStoredAttachment(destination, copiedSrc)).text(), 'archive image')
  assert.equal((await destination.note_versions.where('note_id').equals(copy.id).first()).body_html, copy.body_html)
  const copiedDraft = await destination.editor_drafts.get(copy.id)
  assert.equal(copiedDraft.body_html, copy.body_html)
  assert.equal(copiedDraft.title, 'Archived draft（恢复副本）')
})

test('purging a note removes exclusive attachments and exports surviving references only', async t => {
  const database = new LightNoteDatabase('backup-purge')
  t.after(() => database.delete())
  const files = ['exclusive.png', 'shared.png', 'history.png', 'draft.png', 'legacy-orphan.png']
  const src = name => `https://lightnote.attachments/${name}`
  const image = name => `<img src="${src(name)}">`
  for (const name of files) {
    await database.backup_files.add({ path: name, blob: new Blob([name], { type: 'image/png' }) })
    await database.attachments.add({ sha256: name, relative_path: name })
  }
  await database.notes.bulkAdd([
    { id: 'purge', title: 'Remove this title', body_html: image(files[0]) + image(files[1]), transfer_files: files.slice(0, 2) },
    { id: 'keep', title: 'Keep this note', body_html: image(files[1]), is_deleted: 1 },
  ])
  await database.note_versions.add({ id: 'history', note_id: 'keep', body_html: image(files[2]) })
  await database.editor_drafts.add({ id: 'keep', body_html: image(files[3]) })
  await createNotesRepository(database).permanentDeleteNote('purge')
  assert.equal(await database.backup_files.get(files[0]), undefined)
  assert.deepEqual((await database.notes.get('purge')).transfer_files, [])
  assert.ok(await database.backup_files.get(files[1]))
  assert.ok(await database.backup_files.get(files[4]))

  const backup = await readBackupArchive(await createCompleteBackup(database))
  assert.deepEqual(backup.attachments.map(file => file.path).sort(), files.slice(1, 4).sort())
  assert.deepEqual(backup.tables.attachments.map(file => file.relative_path).sort(), files.slice(1, 4).sort())
  assert.equal(backup.tables.notes.find(note => note.id === 'purge').title, '已永久删除的笔记')
})

test('Android local workspace reads old cache and backs up uncached images only for the signed-in owner', async t => {
  const database = new LightNoteDatabase('android-local-attachment-backup')
  const owner = 'synthetic-android-owner'
  const cacheKey = `${owner}:${link}`
  const cached = new Blob(['from old cache'], { type: 'image/png' })
  await legacyDatabase.image_cache.put({ key: cacheKey, owner_uid: owner, src: link, blob: cached })
  t.after(async () => { await legacyDatabase.delete(); await database.delete() })
  t.mock.method(Capacitor, 'getPlatform', () => 'android')
  t.mock.method(syncService, '_getAuth', () => ({ currentUser: { uid: owner } }))
  t.mock.method(syncService, '_getServices', () => ({ storage: {} }))
  t.mock.method(syncService, '_storageRef', (_storage, path) => path)
  const requests = []
  t.mock.method(syncService, '_getDownloadURL', async path => {
    requests.push(path)
    return 'https://example.test/synthetic-image'
  })
  assert.equal(syncService.currentUser, null)
  assert.equal(await (await getStoredAttachment(database, link, owner)).text(), 'from old cache')
  assert.equal(await getStoredAttachment(database, link, 'other-owner'), null)
  assert.equal(await getStoredAttachment(database, link), null)
  const freshSrc = 'https://lightnote.attachments/01/fresh.png'
  await database.notes.put({ id: 'old-note', body_html: `<img src="${link}"><img src="${freshSrc}">` })
  await database.attachments.put({ sha256: 'fresh', relative_path: '01/fresh.png',
    cloud_path: `users/${owner}/attachments/fresh/fresh.png` })
  async function fetchAttachment(src, uid = owner) {
    const url = await syncService.resolveOwnedAttachmentUrl(src, uid, database)
    return url === src ? null : downloadImageBlob(url, async options => {
      assert.equal(options.url, 'https://example.test/synthetic-image')
      return { status: 200, headers: { 'content-type': 'image/png' }, data: Buffer.from('from owner storage').toString('base64') }
    })
  }
  await assert.rejects(createCompleteBackup(database, { owner: 'other-owner',
    fetchAttachment: src => fetchAttachment(src, 'other-owner') }), /2 个引用附件暂不可用/)
  assert.deepEqual(requests, [])
  await database.attachments.update('fresh', { cloud_path: 'users/other-owner/attachments/fresh/fresh.png' })
  await assert.rejects(createCompleteBackup(database, { owner, fetchAttachment }), /1 个引用附件暂不可用/)
  assert.deepEqual(requests, [])
  await database.attachments.update('fresh', { cloud_path: `users/${owner}/attachments/fresh/fresh.png` })
  const backup = await readBackupArchive(await createCompleteBackup(database, { owner, fetchAttachment }))
  assert.deepEqual(requests, [`users/${owner}/attachments/fresh/fresh.png`])
  assert.deepEqual(new Map(await Promise.all(backup.attachments.map(async file => [file.path, await file.blob.text()]))),
    new Map([[path, 'from old cache'], ['01/fresh.png', 'from owner storage']]))
})

test('Android writes bounded chunks and discards an interrupted output', async () => {
  const blob = new Blob([new Uint8Array(500_000).map((_, i) => i % 251)])
  const chunks = []
  const calls = []
  const writer = {
    open: async () => ({ id: 'test' }),
    append: async ({ data }) => { chunks.push(Buffer.from(data, 'base64')) },
    finish: async () => { calls.push('finish') },
    abort: async () => { calls.push('abort') },
  }
  assert.equal(await saveAndroidBackup(blob, 'Backup.zip', writer), true)
  assert.equal(chunks.length, 3)
  assert.ok(chunks.every(chunk => chunk.length <= 192 * 1024))
  assert.deepEqual(Buffer.concat(chunks), Buffer.from(await blob.arrayBuffer()))
  await assert.rejects(saveAndroidBackup(blob, 'Backup.zip', {
    ...writer, append: async () => { throw new Error('Disk full') },
  }), /Disk full/)
  assert.deepEqual(calls, ['finish', 'abort'])
})
