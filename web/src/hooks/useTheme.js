import { useEffect, useState } from 'react'

const STORAGE_KEY = 'lightnote_theme'
const prefersDark = '(prefers-color-scheme: dark)'

function normalizePreference(value) {
  return value === 'dark' || value === 'light' ? value : 'system'
}

function readPreference() {
  try { return normalizePreference(window.localStorage.getItem(STORAGE_KEY)) }
  catch { return 'system' }
}

export function useTheme() {
  const [preference, setPreference] = useState(readPreference)
  const [media] = useState(() => window.matchMedia(prefersDark))
  const [systemTheme, setSystemTheme] = useState(() => media.matches ? 'dark' : 'light')
  const theme = preference === 'system' ? systemTheme : preference

  useEffect(() => {
    const onSystemChange = ({ matches }) => setSystemTheme(matches ? 'dark' : 'light')
    const onStorage = event => {
      if (event.key === STORAGE_KEY || event.key === null) setPreference(normalizePreference(event.newValue))
    }
    onSystemChange(media)
    if (media.addEventListener) media.addEventListener('change', onSystemChange)
    else media.addListener?.(onSystemChange)
    window.addEventListener('storage', onStorage)
    return () => {
      if (media.removeEventListener) media.removeEventListener('change', onSystemChange)
      else media.removeListener?.(onSystemChange)
      window.removeEventListener('storage', onStorage)
    }
  }, [media])

  useEffect(() => {
    const dark = theme === 'dark'
    const scheme = preference === 'system' ? 'light dark' : preference
    document.documentElement.classList.toggle('dark', dark)
    document.documentElement.style.colorScheme = scheme
    document.querySelector('meta[name="color-scheme"]')?.setAttribute('content', scheme)
    document.querySelector('meta[name="theme-color"]')?.setAttribute('content', dark ? '#101726' : '#F8FAFD')
    try { window.AndroidTheme?.setDark(dark) } catch { /* bridge may be unavailable */ }
  }, [preference, theme])

  function changeTheme(value) {
    const next = normalizePreference(value)
    setPreference(next)
    try {
      if (next === 'system') window.localStorage.removeItem(STORAGE_KEY)
      else window.localStorage.setItem(STORAGE_KEY, next)
    } catch { /* preference still applies to this view */ }
  }

  function toggleTheme() {
    const next = theme === 'dark' ? 'light' : 'dark'
    changeTheme(next === systemTheme ? 'system' : next)
  }

  return { theme, preference, changeTheme, toggleTheme, systemTheme }
}
