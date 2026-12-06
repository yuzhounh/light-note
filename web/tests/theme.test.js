import { test } from 'node:test'
import assert from 'node:assert/strict'
import { JSDOM } from 'jsdom'
import React, { act } from 'react'
import { useTheme } from '../src/hooks/useTheme.js'

test('system theme follows OS changes across manual choice and cross-tab changes', async () => {
  const { window } = new JSDOM('<meta name="theme-color"><meta name="color-scheme"><div id="app"></div>', {
    url: 'https://lightnote.test',
  })
  globalThis.window = window
  globalThis.document = window.document
  globalThis.IS_REACT_ACT_ENVIRONMENT = true
  const media = new window.EventTarget()
  media.matches = true
  window.matchMedia = () => media
  window.localStorage.setItem('lightnote_theme', 'system')
  const { createRoot } = await import('react-dom/client')
  const root = createRoot(document.getElementById('app'))
  let theme
  function Probe() {
    theme = useTheme()
    return null
  }
  async function changeSystem(matches) {
    media.matches = matches
    const event = Object.assign(new window.Event('change'), { matches })
    await act(async () => { media.dispatchEvent(event) })
  }
  try {
    await act(async () => { root.render(React.createElement(Probe)) })
    assert.equal(theme.preference, 'system')
    assert.equal(theme.theme, 'dark')
    await changeSystem(false)
    assert.equal(theme.theme, 'light')
    assert.equal(window.localStorage.getItem('lightnote_theme'), 'system')
    await act(async () => theme.changeTheme('dark'))
    assert.equal(theme.theme, 'dark')
    await changeSystem(true)
    await changeSystem(false)
    assert.equal(window.localStorage.getItem('lightnote_theme'), 'dark')
    assert.equal(theme.theme, 'dark')
    await act(async () => theme.toggleTheme())
    assert.equal(theme.preference, 'system')
    assert.equal(window.localStorage.getItem('lightnote_theme'), null)
    await act(async () => window.dispatchEvent(new window.StorageEvent('storage', {
      key: 'lightnote_theme', newValue: 'dark',
    })))
    assert.equal(theme.theme, 'dark')
    await act(async () => window.dispatchEvent(new window.StorageEvent('storage', {
      key: 'lightnote_theme', newValue: null,
    })))
    assert.equal(theme.theme, 'light')
    assert.equal(document.querySelector('meta[name="color-scheme"]').content, 'light dark')
  } finally {
    await act(async () => { root.unmount() })
    window.close()
    delete globalThis.window
    delete globalThis.document
    delete globalThis.IS_REACT_ACT_ENVIRONMENT
  }
})
