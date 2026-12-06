import 'fake-indexeddb/auto'
import { test } from 'node:test'
import assert from 'node:assert/strict'
import { LightNoteDatabase } from '../src/core/db/database.js'
import { copyDeviceNotes } from '../src/core/db/copyNotes.js'

test('copying device notes stages independent images and queues only new account records', async t => {
  const local = new LightNoteDatabase('copy-device')
  const account = new LightNoteDatabase('copy-account')
  t.after(async () => { await local.delete(); await account.delete() })
  const src = 'https://lightnote.attachments/original/sample.png'
  await account.notebooks.put({ id: 'target', name: 'Target' })
  await local.notes.put({ id: 'source', title: '设置', body_html: `<p>${src}</p><img src="${src}">`, body_text: src })
  await local.note_versions.put({ id: 'old', note_id: 'source', title: 'Earlier', body_json: JSON.stringify({ attrs: { src } }) })
  await local.backup_files.put({ path: 'original/sample.png', blob: new Blob(['image bytes'], { type: 'image/png' }) })
  const result = await copyDeviceNotes({ source: local, target: account, ids: ['source'], notebookId: 'target' })
  assert.equal(result.count, 1)
  const [id] = result.ids
  assert.notEqual(id, 'source')
  const note = await account.notes.get(id)
  assert.equal(note.title, '设置')
  assert.equal(note.notebook_id, 'target')
  assert.equal(note.body_text, src)
  assert.ok(note.body_html.includes(`<p>${src}</p>`))
  const [filePath] = note.transfer_files
  assert.match(filePath, /^[a-f0-9]{2}\/[a-f0-9]{64}\.png$/)
  assert.ok(note.body_html.includes(`src="https://lightnote.attachments/${filePath}"`))
  assert.equal(await (await account.backup_files.get(filePath)).blob.text(), 'image bytes')
  assert.equal((await account.note_versions.where('note_id').equals(id).first()).title, 'Earlier')
  assert.equal((await account.sync_outbox.toArray())[0].entity_id, id)
  assert.equal((await local.notes.get('source')).title, '设置')
  assert.equal(await local.sync_outbox.count(), 0)
})

test('a missing image leaves the selection and destination intact', async t => {
  const local = new LightNoteDatabase('copy-missing-device')
  const account = new LightNoteDatabase('copy-missing-account')
  t.after(async () => { await local.delete(); await account.delete() })
  await account.notebooks.put({ id: 'target', name: 'Target' })
  await local.notes.bulkPut([
    { id: 'text', title: 'Text' },
    { id: 'image', title: 'Image', body_html: '<img src="https://lightnote.attachments/missing.png">' },
  ])
  await assert.rejects(copyDeviceNotes({ source: local, target: account, ids: ['text', 'image'], notebookId: 'target' }), /附件暂不可上传/)
  assert.equal(await account.notes.count(), 0)
  assert.equal(await account.sync_outbox.count(), 0)
  assert.equal(await local.notes.count(), 2)
})
