import { test } from 'node:test'
import assert from 'node:assert/strict'
import { JSDOM } from 'jsdom'
import React, { act, useSyncExternalStore } from 'react'
import { syncStatusLabel } from '../src/core/sync/syncStatus.js'

test('language switches render the latest sync state and preserve note text', async () => {
  const { window } = new JSDOM('<div id="app"></div><h4 data-no-i18n="true">设置</h4><div contenteditable="true">保存</div>', {
    url: 'https://lightnote.test/',
  })
  for (const name of ['document', 'NodeFilter', 'MutationObserver', 'CustomEvent', 'localStorage']) globalThis[name] = window[name]
  globalThis.window = window
  globalThis.IS_REACT_ACT_ENVIRONMENT = true
  const { getLang, setLang, subscribeLang } = await import('../src/i18n.js')
  const { createRoot } = await import('react-dom/client')
  const root = createRoot(document.getElementById('app'))
  const statusText = () => document.querySelector('[role=status]').textContent
  function Status({ state }) {
    const language = useSyncExternalStore(subscribeLang, getLang)
    return React.createElement('span', { role: 'status', 'data-no-i18n': true }, syncStatusLabel({ ...state, language }))
  }
  async function render(state) {
    await act(async () => { root.render(React.createElement(Status, { state })) })
  }
  try {
    await render({ status: 'synced' })
    await act(async () => setLang('en'))
    assert.equal(statusText(), 'Synced')
    await render({ status: 'pending', outboxCount: 1 })
    assert.equal(statusText(), '1 pending upload')
    await act(async () => setLang('zh'))
    assert.equal(statusText(), '1 条待上传')
    await act(async () => setLang('en'))
    assert.equal(document.querySelector('h4').textContent, '设置')
    assert.equal(document.querySelector('[contenteditable]').textContent, '保存')
  } finally {
    await act(async () => root.unmount())
    window.close()
  }
})
