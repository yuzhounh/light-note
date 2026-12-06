import { test } from 'node:test'
import assert from 'node:assert/strict'
import { JSDOM } from 'jsdom'
import { renderHistoryPreview } from '../src/core/historyPreview.js'

test('history preview renders note formatting using only the preview allowlist', () => {
  const { window } = new JSDOM('<div id="preview"></div>')
  const preview = window.document.getElementById('preview')
  renderHistoryPreview(preview,
    '<h2>Imported version</h2><p style="color: red" onmouseover=""><strong>Saved text</strong></p>' +
    '<ol start="3"><li>List item</li></ol><input value="Unneeded control"><img alt="Saved image" src="https://example.test/image.png">')
  assert.equal(preview.querySelector('h2').textContent, 'Imported version')
  assert.equal(preview.querySelector('p > strong').textContent, 'Saved text')
  assert.equal(preview.querySelector('ol').getAttribute('start'), '3')
  assert.equal(preview.querySelector('img').getAttribute('alt'), 'Saved image')
  assert.equal(preview.querySelector('p').attributes.length, 0)
  assert.equal(preview.querySelector('input'), null)
  renderHistoryPreview(preview, '<p>Next version</p>')
  assert.equal(preview.textContent, 'Next version')
  window.close()
})
