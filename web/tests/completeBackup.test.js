import 'fake-indexeddb/auto'
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { LightNoteDatabase } from '../src/core/db/database.js'
import { createCompleteBackup, getStoredAttachment, importBackup } from '../src/core/db/backup.js'
import { BACKUP_TABLES, writeBackupArchive } from '../src/core/db/backupArchive.js'
import { saveAndroidBackup } from '../src/core/db/backupFileIO.js'

const link = 'https://lightnote.attachments/ab/synthetic.png'
const path = 'ab/synthetic.png'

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
