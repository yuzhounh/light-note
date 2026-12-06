import React, { useState, useEffect, useRef, useCallback, useSyncExternalStore } from 'react'
import { liveQuery } from 'dexie'
import { createNotesRepository } from './core/db/notesRepository'
import { createNoteListLoader, noteQuery } from './core/db/noteListLoader'
import { asNoteSummary } from './core/db/noteIndex'
import { db as localDatabase, databaseForAccount, seedInitialData } from './core/db/database'
import { exportBackup, getStoredAttachment, inspectBackupRestore, readBackup, restoreBackup } from './core/db/backup'
import { copyDeviceNotes } from './core/db/copyNotes'
import { syncService, subscribeSyncState } from './core/sync/syncService'
import { draftsFor } from './core/sync/noteDrafts'
import { visibleSyncState } from './core/sync/syncStatus'
import { downloadImageBlob } from './core/sync/imageDownload'
import { getLang, setLang, subscribeLang } from './i18n'
import { patchNote, withEditorContent } from './core/noteContent'
import { useResponsive } from './hooks/useResponsive'
import { useTheme } from './hooks/useTheme'
import { useBackButton } from './hooks/useBackButton'
import { Sidebar } from './components/layout/Sidebar'
import { NoteList } from './components/layout/NoteList'
import { NoteDetail } from './components/layout/NoteDetail'
import { PhoneNoteList } from './components/phone/PhoneNoteList'
import { PhoneMenu } from './components/phone/PhoneMenu'
import { HistoryModal } from './components/modals/HistoryModal'
import { SettingsModal } from './components/modals/SettingsModal'
import { CopyNotesDialog, UploadIssuesDialog } from './components/modals/NoteOperationDialogs'
import { loginWithGoogle, logoutFirebase, subscribeAuth } from './core/auth/firebaseAuth'
import { Capacitor } from '@capacitor/core'

const keepMobileListMounted = Capacitor.getPlatform() === 'android'

function readStoredJson(key, fallback) {
  try {
    const raw = localStorage.getItem(key)
    return raw ? JSON.parse(raw) : fallback
  } catch {
    return fallback
  }
}

function writeStoredJson(key, value) {
  try {
    localStorage.setItem(key, JSON.stringify(value))
  } catch {
    // 本地存储不可用时只在本次会话生效
  }
}

export function App() {
  const [currentUser, setCurrentUser] = useState(undefined)
  const [showLocal, setShowLocal] = useState(false)
  const authUser = useRef()
  const appearance = useTheme()

  useEffect(() => subscribeAuth(user => {
    if (authUser.current?.uid !== user?.uid) {
      syncService.setUser(null)
      setShowLocal(false)
    }
    authUser.current = user
    setCurrentUser(user)
  }), [])

  if (currentUser === undefined) return <div className="p-4 text-sm text-muted" role="status">正在加载笔记…</div>
  const accountDatabase = databaseForAccount(currentUser?.uid)
  const database = showLocal ? localDatabase : accountDatabase
  return (
    <NoteWorkspace key={JSON.stringify([currentUser?.uid, database.name])} currentUser={currentUser}
      database={database} accountDatabase={accountDatabase} appearance={appearance}
      onToggleWorkspace={() => setShowLocal(value => !value)} />
  )
}

function NoteWorkspace({ currentUser, database, accountDatabase, appearance, onToggleWorkspace }) {
  const { isMobile, isTablet, isDesktop } = useResponsive()
  const [NotesRepository] = useState(() => createNotesRepository(database))
  const noteDrafts = draftsFor(database)
  const localWorkspace = database === localDatabase
  const owner = currentUser?.uid
  const resolveStoredAttachment = useCallback(src => getStoredAttachment(database, src, owner), [database, owner])
  
  // App state
  const [notebooks, setNotebooks] = useState([])
  const [notebookCounts, setNotebookCounts] = useState(() => new Map())
  const [notes, setNotes] = useState([])
  const [activeNote, setActiveNote] = useState(null)
  const [currentNotebookId, setCurrentNotebookId] = useState(null)
  const [currentView, setCurrentView] = useState('all') // 'all' | 'trash'
  const [searchQuery, setSearchQuery] = useState('')
  const [historyNote, setHistoryNote] = useState(null)
  const [noteSort, setNoteSort] = useState(() => readStoredJson('lightnote.noteSort', { by: 'updated', descending: true }))
  const [noteDensity, setNoteDensity] = useState(() => {
    const stored = readStoredJson('lightnote.noteDensity', 'comfortable')
    return ['compact', 'comfortable', 'spacious'].includes(stored) ? stored : 'comfortable'
  })
  const [saveStatus, setSaveStatus] = useState('saved')
  const [isSettingsOpen, setIsSettingsOpen] = useState(false)
  const [copyIds, setCopyIds] = useState(null)
  const [uploadIssuesOpen, setUploadIssuesOpen] = useState(false)
  const [remoteSyncState, setRemoteSyncState] = useState(() => syncService.getSyncState())
  const [pendingCount, setPendingCount] = useState(0)
  const [ready, setReady] = useState(false)
  const [hasMoreNotes, setHasMoreNotes] = useState(false)
  const language = useSyncExternalStore(subscribeLang, getLang)
  const syncStatus = { ...visibleSyncState(remoteSyncState, saveStatus, pendingCount, !localWorkspace), language }
  const onCopyToAccount = localWorkspace && currentUser ? setCopyIds : undefined
  const [shouldFocusEditor, setShouldFocusEditor] = useState(false)
  
  const { theme, preference: themePreference, changeTheme, toggleTheme, systemTheme } = appearance

  // Mobile navigation state
  const [mobileView, setMobileView] = useState('list') // 'list' | 'detail'
  const [isSidebarOpen, setIsSidebarOpen] = useState(false)

  // Hardware/gesture back button handling
  useBackButton({
    isMobile,
    isSidebarOpen,
    onCloseSidebar: () => setIsSidebarOpen(false),
    mobileView,
    onBackToList: () => setMobileView('list'),
  })

  const prevIsMobileRef = useRef(isMobile)
  useEffect(() => {
    if (!prevIsMobileRef.current && isMobile && activeNote) {
      setMobileView('detail')
    }
    prevIsMobileRef.current = isMobile
  }, [isMobile, activeNote])

  const viewRef = useRef(null)
  const activeRef = useRef(null)
  const selection = useRef(0)
  activeRef.current = activeNote
  viewRef.current = { currentNotebookId, currentView, searchQuery, isMobile, noteSort }
  const noteListLoaderRef = useRef(null)
  if (!noteListLoaderRef.current) {
    noteListLoaderRef.current = createNoteListLoader({
      repository: NotesRepository, drafts: noteDrafts, getView: () => viewRef.current,
      getActiveNote: () => activeRef.current, setNotes, setActiveNote, setHasMore: setHasMoreNotes,
    })
  }

  useEffect(() => {
    let disposed = false
    async function init() {
      await noteDrafts.recover((draft, options) => NotesRepository.recoverDraft(draft, options))
      await seedInitialData(database)
      if (disposed) return
      await refreshData()
      if (disposed) return
      setReady(true)
      if (!localWorkspace) syncService.setUser(currentUser, () => {
        if (!disposed) refreshData().catch(error => console.warn('Refresh failed:', error))
      }, database)
    }
    init().catch(error => {
      if (!disposed) setSaveStatus('error')
      console.warn('Unable to open the notebook data:', error)
    })

    const notebookCountsSubscription = liveQuery(() => NotesRepository.getNotebookCounts())
      .subscribe({
        next: setNotebookCounts,
        error: err => console.warn('Notebook counts could not be loaded:', err),
      })

    const outbox = !localWorkspace ? liveQuery(() => database.sync_outbox.count()).subscribe({
      next: setPendingCount,
      error: error => console.warn('Outbox count could not be loaded:', error),
    }) : null
    const unsubscribeSync = subscribeSyncState(setRemoteSyncState)
    const unsubscribeDrafts = noteDrafts.subscribe(setSaveStatus)
    const flushDrafts = () => noteDrafts.flushAll().catch(error => console.warn('Draft flush failed:', error))
    const onVisibility = () => { if (document.visibilityState === 'hidden') flushDrafts() }
    const resumeOnlineSync = () => {
      if (!localWorkspace && syncService.currentDatabase === database) {
        syncService.syncNow().catch(error => console.warn('Online sync retry failed:', error))
      }
    }
    document.addEventListener('visibilitychange', onVisibility)
    window.addEventListener('pagehide', flushDrafts)
    window.addEventListener('online', resumeOnlineSync)

    return () => {
      disposed = true
      notebookCountsSubscription.unsubscribe()
      outbox?.unsubscribe()
      unsubscribeSync()
      unsubscribeDrafts()
      document.removeEventListener('visibilitychange', onVisibility)
      window.removeEventListener('pagehide', flushDrafts)
      window.removeEventListener('online', resumeOnlineSync)
      if (!localWorkspace && syncService.currentDatabase === database) syncService.setUser(null)
      flushDrafts()
    }
  }, [])

  // Direct Google Login (via native Credential Manager on Android, popup on Web)
  async function handleGoogleLogin() {
    try {
      await loginWithGoogle()
    } catch (err) {
      if (err.code !== 'auth/popup-closed-by-user' && err.code !== 'SIGN_IN_CANCELLED') {
        const friendlyMessages = {
          'auth/popup-blocked': '浏览器阻止了登录窗口，请允许本站弹出窗口后重试。',
          'auth/popup-closed-by-user': '登录窗口已关闭，请重新尝试。',
          'auth/unauthorized-domain': '当前网站域名尚未加入 Firebase 授权域名。',
          'auth/network-request-failed': '网络连接失败，请检查网络后重试。',
          'SIGN_IN_CANCELLED': '已取消 Google 登录。',
          'NATIVE_SIGN_IN_FAILED': '手机系统未能完成 Google 登录，请检查 Google Play 服务和网络后重试。'
        }
        alert(friendlyMessages[err.code] || err.message || ('Google 登录异常: ' + (err.code || err)))
      }
    }
  }

  // Logout
  async function handleLogout() {
    await noteDrafts.flushAll().catch(error => console.warn('Draft flush failed:', error))
    await logoutFirebase()
  }

  // Manual trigger sync
  async function handleManualSync() {
    try {
      await noteDrafts.flushAll()
      if (!currentUser) {
        await handleGoogleLogin()
        return
      }
      if (!localWorkspace && ready) await syncService.syncNow(currentUser, () => refreshData())
      await refreshData()
    } catch (err) {
      console.warn('Manual sync failed:', err)
    }
  }

  async function handleExportBackup() {
    await Promise.all([...noteDrafts.writing.values()])
    return exportBackup(database, { owner, fetchAttachment: fetchOwnedAttachment })
  }

  async function fetchOwnedAttachment(src) {
    const url = await syncService.resolveOwnedAttachmentUrl(src, owner, database)
    return url === src ? null : downloadImageBlob(url)
  }

  async function handleImportBackup(file) {
    const backup = await readBackup(file)
    const { complete } = backup
    const destination = complete ? localDatabase : database
    await draftsFor(destination).flushAll()
    const { conflicts, skipped } = await inspectBackupRestore(destination, backup)
    if (conflicts.length || (skipped && skipped < backup.tables.notes.length)) {
      const sample = conflicts.slice(0, 8).map(title => `• ${title.slice(0, 100)}`).join('\n')
      const remaining = conflicts.length > 8 ? `\n另有 ${conflicts.length - 8} 篇` : ''
      const skippedText = skipped ? `有 ${skipped} 篇已恢复的笔记将跳过。\n` : ''
      const detail = conflicts.length
        ? `以下 ${conflicts.length} 篇笔记与当前内容不同，将保留当前笔记并恢复副本。\n\n${sample}${remaining}`
        : '恢复这份备份中其余的笔记？'
      if (!window.confirm(skippedText + detail)) {
        return { cancelled: true }
      }
    }
    const result = await restoreBackup(backup, destination)
    let draftRecoveryPending = false
    if (complete && (result.notes || result.drafts)) {
      const repo = createNotesRepository(destination)
      try {
        await draftsFor(destination).recover((draft, options) => repo.recoverDraft(draft, options))
      } catch (error) {
        draftRecoveryPending = true
        console.warn('Restored drafts still await recovery:', error)
      }
    }
    if (destination === database) await refreshData()
    return { ...result, restoredToDevice: complete, draftRecoveryPending }
  }

  async function handleCopyToAccount(notebookId) {
    await noteDrafts.flushAll()
    return copyDeviceNotes({
      source: database, target: accountDatabase, ids: copyIds, notebookId, owner,
      fetchAttachment: fetchOwnedAttachment,
    })
  }

  function locateUpload(issue) {
    setUploadIssuesOpen(false)
    if (issue.entityType === 'note') handleSelectNote(issue.entityId)
    else {
      setMobileView('list')
      setCurrentNotebookId(issue.entityId)
      setCurrentView('all')
      setSearchQuery('')
    }
  }

  // Reload notes when view, notebook, or search query changes
  useEffect(() => {
    if (!ready) return
    const timer = setTimeout(() => {
      loadNotes().catch(error => console.warn('Notes could not be loaded:', error))
    }, searchQuery ? 140 : 0)
    return () => clearTimeout(timer)
  }, [ready, currentNotebookId, currentView, searchQuery, noteSort])

  async function refreshData() {
    const nbs = await NotesRepository.getAllNotebooks()
    setNotebooks(nbs)
    await loadNotes()
  }

  async function loadNotes() {
    await noteListLoaderRef.current()
  }

  // Handle Note Selection
  function loadMoreNotes() {
    noteListLoaderRef.current(true).catch(error => console.warn('More notes could not be loaded:', error))
  }

  async function handleSelectNote(id) {
    const request = ++selection.current
    const view = viewRef.current
    const stored = await NotesRepository.getNoteById(id)
    if (request !== selection.current || view.currentView !== viewRef.current.currentView ||
        view.currentNotebookId !== viewRef.current.currentNotebookId) return
    const found = noteDrafts.get(id) ?? stored
    if (found) {
      activeRef.current = found
      setActiveNote(found)
      setMobileView('detail')
    }
  }

  // Create New Note
  async function handleCreateNote() {
    const targetNotebookId = currentNotebookId || (notebooks[0] ? notebooks[0].id : null)
    const newNote = await NotesRepository.createNote({
      notebookId: targetNotebookId,
      title: '',
      bodyHtml: '<p></p>',
      bodyText: '',
    })

    if (!searchQuery && currentView !== 'trash') setNotes(prev => [asNoteSummary(newNote), ...prev])
    activeRef.current = newNote
    setActiveNote(newNote)
    setShouldFocusEditor(true)
    setMobileView('detail')
  }

  // Update Note Title
  function handleUpdateTitle(newTitle) {
    if (!activeNote) return
    const updated = patchNote(activeNote, { title: newTitle })
    setActiveNote(updated)
    setNotes(prev => prev.map(n => n.id === updated.id ? asNoteSummary(updated) : n))
    triggerAutoSave(updated, { group: 'title', base: activeNote })
  }

  // Update Note Body Content: the editor snapshot serializes only when a field is first read (autosave, preview)
  function handleUpdateContent(snapshot) {
    if (!activeNote) return
    const updated = withEditorContent(activeNote, snapshot)
    setActiveNote(updated)
    setNotes(prev => prev.map(n => n.id === updated.id ? asNoteSummary(updated) : n))
    triggerAutoSave(updated, { group: 'body', base: activeNote })
  }

  // 500ms Debounced Auto-Save
  function triggerAutoSave(noteToSave, change) {
    noteDrafts.schedule(noteToSave, async (note, edit) => {
      const saved = await NotesRepository.saveNote(note.id, {
        title: note.title, bodyHtml: note.body_html, bodyText: note.body_text, bodyJson: note.body_json,
      }, edit)
      if (saved && activeRef.current === note && noteDrafts.get(note.id) === note) {
        setActiveNote(current => current === note ? saved : current)
        setNotes(current => current.map(row => row.id === saved.id ? asNoteSummary(saved) : row))
      }
      return saved
    }, change)
  }

  // Soft Delete Note (Move to Trash)
  async function handleSoftDelete(id) {
    await noteDrafts.flush(id)
    await NotesRepository.softDeleteNote(id)
    await loadNotes()
    if (activeNote && activeNote.id === id) {
      setActiveNote(null)
      if (isMobile) setMobileView('list')
    }
  }

  // Restore Note
  async function handleRestoreNote(id) {
    await NotesRepository.restoreNote(id)
    await loadNotes()
  }

  // Permanent Delete Note
  async function handlePermanentDelete(id) {
    await NotesRepository.permanentDeleteNote(id)
    await loadNotes()
    if (activeNote && activeNote.id === id) {
      setActiveNote(null)
    }
  }

  // 历史版本：打开前先写入尚未保存的草稿，恢复后刷新列表与编辑器
  async function handleOpenHistory(note) {
    await noteDrafts.flush(note.id)
    setHistoryNote(note)
  }

  async function handleRestoreVersion(version) {
    if (!historyNote || !version) return
    if (!confirm('确定将该笔记恢复到所选版本？当前内容会先保存为一个历史版本。')) return
    await noteDrafts.flush(historyNote.id)
    const restored = await NotesRepository.restoreNoteVersion(historyNote.id, version.id)
    setHistoryNote(null)
    await loadNotes()
    if (restored) setActiveNote(restored)
  }

  // 手机选择模式的批量操作
  async function handleTrashNotes(ids) {
    for (const id of ids) {
      await noteDrafts.flush(id)
      await NotesRepository.softDeleteNote(id)
    }
    await loadNotes()
    if (activeNote && ids.includes(activeNote.id)) setActiveNote(null)
  }

  async function handleRestoreNotes(ids) {
    for (const id of ids) await NotesRepository.restoreNote(id)
    await loadNotes()
  }

  async function handlePurgeNotes(ids) {
    for (const id of ids) await NotesRepository.permanentDeleteNote(id)
    await loadNotes()
    if (activeNote && ids.includes(activeNote.id)) setActiveNote(null)
  }

  async function handleMoveNotes(ids, notebookId) {
    for (const id of ids) {
      await noteDrafts.flush(id)
      await NotesRepository.moveNote(id, notebookId)
    }
    await loadNotes()
  }

  async function handleEmptyTrash() {
    await NotesRepository.emptyTrash()
    await loadNotes()
  }

  async function handleRenameNotebook(id, name) {
    await NotesRepository.updateNotebook(id, { name })
    setNotebooks(await NotesRepository.getAllNotebooks())
  }

  // 上移 / 下移：与相邻笔记本交换顺序，并把 sort_order 规整为连续编号
  async function handleMoveNotebook(id, direction) {
    const list = [...notebooks]
    const from = list.findIndex(nb => nb.id === id)
    const to = from + direction
    if (from < 0 || to < 0 || to >= list.length) return
    ;[list[from], list[to]] = [list[to], list[from]]
    for (let i = 0; i < list.length; i++) {
      if (list[i].sort_order !== i + 1) await NotesRepository.updateNotebook(list[i].id, { sort_order: i + 1 })
    }
    setNotebooks(await NotesRepository.getAllNotebooks())
  }

  // Create Notebook
  async function handleCreateNotebook(name) {
    const nb = await NotesRepository.createNotebook(name)
    if (!nb) return
    setNotebooks(await NotesRepository.getAllNotebooks())
    setCurrentNotebookId(nb.id)
    setCurrentView('all')
  }

  // Delete Notebook
  async function handleDeleteNotebook(id) {
    await NotesRepository.deleteNotebook(id)
    const remaining = notebooks.filter(n => n.id !== id)
    setNotebooks(remaining)
    if (currentNotebookId === id) {
      setCurrentNotebookId(null)
    }
    await loadNotes()
  }

  // Global Keyboard Shortcuts
  useEffect(() => {
    function handleKeyDown(e) {
      if ((e.ctrlKey || e.metaKey) && e.key === 'n') {
        e.preventDefault()
        handleCreateNote()
      }
      if ((e.ctrlKey || e.metaKey) && e.key === 's') {
        e.preventDefault()
        noteDrafts.flushAll().catch(err => console.warn('Save failed:', err))
      }
      const target = e.target
      const isInput = target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.isContentEditable || target.closest?.('.ProseMirror'))
      if (!isInput && !e.ctrlKey && !e.altKey && !e.metaKey && (e.key === 'd' || e.key === 'D')) {
        e.preventDefault()
        toggleTheme()
      }
      if (!isInput && !e.ctrlKey && !e.altKey && !e.metaKey && (e.key === 'l' || e.key === 'L')) {
        e.preventDefault()
        const next = getLang() === 'zh' ? 'en' : 'zh'
        setLang(next)
      }
    }

    window.addEventListener('keydown', handleKeyDown)
    return () => window.removeEventListener('keydown', handleKeyDown)
  }, [activeNote, notebooks, currentNotebookId, theme, systemTheme])

  const currentNotebookName = notebooks.find(n => n.id === currentNotebookId)?.name
    ?? (localWorkspace && currentUser && currentView === 'all' ? '本机笔记' : undefined)

  return (
    <div className={`lightnote-app flex h-full w-full overflow-hidden font-sans ${isMobile ? 'phone-ui' : 'bg-white dark:bg-zinc-950 text-zinc-900 dark:text-zinc-100'}`}>
      {/* Main Multi-Column or Mobile Layout */}
      <div className="flex-1 min-w-0 min-h-0 flex overflow-hidden">
        {/* --- DESKTOP / TABLET (3-column / 2-column) --- */}
        {!isMobile && (
          <>
            {/* Column 1: Sidebar (240px) */}
            <div className={`${isDesktop ? 'block' : 'hidden'} w-60 shrink-0 h-full`}>
              <Sidebar
                notebooks={notebooks}
                notebookCounts={notebookCounts}
                currentNotebookId={currentNotebookId}
                currentView={currentView}
                onSelectNotebook={id => { setCurrentNotebookId(id); setCurrentView('all') }}
                onSelectView={view => { setCurrentView(view); setCurrentNotebookId(null) }}
                onCreateNotebook={handleCreateNotebook}
                onDeleteNotebook={handleDeleteNotebook}
                onCreateNote={handleCreateNote}
                onOpenSettings={() => setIsSettingsOpen(true)}
                currentUser={currentUser}
                localWorkspace={localWorkspace}
                onToggleWorkspace={onToggleWorkspace}
                onLoginGoogle={handleGoogleLogin}
                onLogout={handleLogout}
                theme={theme}
                onToggleTheme={toggleTheme}
                isMobile={false}
                syncStatus={syncStatus}
                onOpenSyncIssues={() => setUploadIssuesOpen(true)}
                onSync={handleManualSync}
              />
            </div>

            {/* Column 2: Note List (360px) */}
            <div className={`${isTablet ? 'w-80' : 'w-[360px]'} shrink-0 h-full`}>
              <NoteList
                notes={notes}
                hasMore={hasMoreNotes}
                onLoadMore={loadMoreNotes}
                syncStatus={syncStatus}
                onOpenSyncIssues={() => setUploadIssuesOpen(true)}
                onSync={handleManualSync}
                activeNoteId={activeNote?.id}
                onSelectNote={handleSelectNote}
                onCreateNote={handleCreateNote}
                searchQuery={searchQuery}
                onSearchChange={setSearchQuery}
                sort={noteSort}
                onSortChange={value => { setNoteSort(value); writeStoredJson('lightnote.noteSort', value) }}
                density={noteDensity}
                onDensityChange={value => { setNoteDensity(value); writeStoredJson('lightnote.noteDensity', value) }}
                currentNotebookName={currentNotebookName}
                notebooks={notebooks}
                currentNotebookId={currentNotebookId}
                currentView={currentView}
                onSoftDelete={handleSoftDelete}
                onOpenHistory={handleOpenHistory}
                onCopyToAccount={onCopyToAccount}
                onOpenSidebar={() => setIsSidebarOpen(true)}
                isMobile={isTablet}
                isTablet={isTablet}
              />
            </div>

            {/* Column 3: Note Detail & Editor (Flexible) */}
            <div className="flex-1 min-w-0 h-full overflow-hidden">
              <NoteDetail
                note={activeNote}
                syncStatus={syncStatus}
                resolveStoredAttachment={resolveStoredAttachment}
                onBackMobile={() => setMobileView('list')}
                onUpdateTitle={handleUpdateTitle}
                onUpdateContent={handleUpdateContent}
                onOpenHistory={handleOpenHistory}
                isMobile={false}
                autoFocus={shouldFocusEditor}
                onFocused={() => setShouldFocusEditor(false)}
              />
            </div>
          </>
        )}

        {/* Phone navigation stack; shared phone/tablet drawer */}
        {(isMobile || isTablet) && (
          <div className={isMobile ? 'relative w-full h-full flex flex-col overflow-hidden' : 'contents'}>
            {/* 手机：全屏菜单（视图 + 设置） */}
            {isMobile && isSidebarOpen && (
              <PhoneMenu
                notebooks={notebooks}
                notebookCounts={notebookCounts}
                currentNotebookId={currentNotebookId}
                currentView={currentView}
                onSelectNotebook={id => { setCurrentNotebookId(id); setCurrentView('all'); setSearchQuery('') }}
                onSelectView={view => { setCurrentView(view); setCurrentNotebookId(null); setSearchQuery('') }}
                onCreateNotebook={handleCreateNotebook}
                onRenameNotebook={handleRenameNotebook}
                onMoveNotebook={handleMoveNotebook}
                onDeleteNotebook={handleDeleteNotebook}
                sort={noteSort}
                onSortChange={value => { setNoteSort(value); writeStoredJson('lightnote.noteSort', value) }}
                density={noteDensity}
                onDensityChange={value => { setNoteDensity(value); writeStoredJson('lightnote.noteDensity', value) }}
                theme={theme}
                onToggleTheme={toggleTheme}
                currentUser={currentUser}
                localWorkspace={localWorkspace}
                onToggleWorkspace={onToggleWorkspace}
                onLoginGoogle={handleGoogleLogin}
                onLogout={handleLogout}
                onExportBackup={handleExportBackup}
                onImportBackup={handleImportBackup}
                database={database}
                cacheDatabase={accountDatabase}
                onClose={() => setIsSidebarOpen(false)}
              />
            )}

            {/* 平板抽屉 */}
            {!isMobile && isSidebarOpen && (
              <div className="fixed inset-0 z-50 flex justify-end animate-in fade-in duration-200">
                <div 
                  className="fixed inset-0 bg-black/45 backdrop-blur-xs"
                  onClick={() => setIsSidebarOpen(false)}
                />
                <div className="mobile-sidebar relative z-10 h-full w-[min(72vw,248px)] bg-white dark:bg-zinc-950 border-l border-zinc-200 dark:border-zinc-800 rounded-l-2xl shadow-2xl overflow-hidden flex flex-col animate-in slide-in-from-right duration-200" role="dialog" aria-modal="true" aria-label="快捷设置与导航">
                  <Sidebar
                    searchQuery={searchQuery}
                    onSearchChange={setSearchQuery}
                    notebooks={notebooks}
                    notebookCounts={notebookCounts}
                    currentNotebookId={currentNotebookId}
                    currentView={currentView}
                    onSelectNotebook={id => { setCurrentNotebookId(id); setCurrentView('all'); setIsSidebarOpen(false) }}
                    onSelectView={view => { setCurrentView(view); setCurrentNotebookId(null); setIsSidebarOpen(false) }}
                    onCreateNotebook={handleCreateNotebook}
                    onDeleteNotebook={handleDeleteNotebook}
                    onCreateNote={handleCreateNote}
                    onOpenSettings={() => setIsSettingsOpen(true)}
                    currentUser={currentUser}
                    localWorkspace={localWorkspace}
                    onToggleWorkspace={onToggleWorkspace}
                    onLoginGoogle={handleGoogleLogin}
                    onLogout={handleLogout}
                    theme={theme}
                    onToggleTheme={toggleTheme}
                    onCloseMobile={() => setIsSidebarOpen(false)}
                    isMobile={true}
                    syncStatus={syncStatus}
                    onOpenSyncIssues={() => setUploadIssuesOpen(true)}
                    onSync={handleManualSync}
                  />
                </div>
              </div>
            )}

            {/* Mobile Screen: List View */}
            {isMobile && (mobileView === 'list' || keepMobileListMounted) && (
              <div className={mobileView === 'list' ? 'relative w-full h-full flex flex-col' : 'absolute inset-0 invisible pointer-events-none flex flex-col'}>
                <PhoneNoteList
                  notes={notes}
                  hasMore={hasMoreNotes}
                  onLoadMore={loadMoreNotes}
                  getAllIds={() => NotesRepository.getAllNoteIds(noteQuery(viewRef.current))}
                  notebooks={notebooks}
                  currentNotebookId={currentNotebookId}
                  currentNotebookName={currentNotebookName}
                  currentView={currentView}
                  searchQuery={searchQuery}
                  onSearchChange={setSearchQuery}
                  onSelectNote={handleSelectNote}
                  onCreateNote={handleCreateNote}
                  onOpenMenu={() => setIsSidebarOpen(true)}
                  syncStatus={syncStatus}
                  onOpenSyncIssues={() => setUploadIssuesOpen(true)}
                  onCopyToAccount={onCopyToAccount}
                  onSync={handleManualSync}
                  sort={noteSort}
                  density={noteDensity}
                  isViewActive={mobileView === 'list'}
                  onOpenHistory={handleOpenHistory}
                  onMoveNotes={handleMoveNotes}
                  onTrashNotes={handleTrashNotes}
                  onRestoreNotes={handleRestoreNotes}
                  onPurgeNotes={handlePurgeNotes}
                  onEmptyTrash={handleEmptyTrash}
                />
              </div>
            )}

            {/* Mobile Screen: Detail View */}
            {isMobile && mobileView === 'detail' && (
              <div className="w-full h-full flex flex-col">
                <NoteDetail
                  note={activeNote}
                  syncStatus={syncStatus}
                  resolveStoredAttachment={resolveStoredAttachment}
                  onUpdateTitle={handleUpdateTitle}
                  onUpdateContent={handleUpdateContent}
                  onBackMobile={() => setMobileView('list')}
                  onSoftDelete={(id) => {
                    handleSoftDelete(id)
                    setMobileView('list')
                  }}
                  onOpenHistory={handleOpenHistory}
                  isMobile={true}
                  autoFocus={shouldFocusEditor}
                  onFocused={() => setShouldFocusEditor(false)}
                />
              </div>
            )}
          </div>
        )}
      </div>

      {/* 历史版本 */}
      {historyNote && (
        <HistoryModal
          note={historyNote}
          repository={NotesRepository}
          onClose={() => setHistoryNote(null)}
          onRestore={handleRestoreVersion}
        />
      )}

      {/* Settings Modal */}
      <SettingsModal
        isOpen={isSettingsOpen}
        onClose={() => setIsSettingsOpen(false)}
        theme={themePreference}
        systemTheme={systemTheme}
        onChangeTheme={changeTheme}
        database={database}
        repository={NotesRepository}
        onExportBackup={handleExportBackup}
        onImportBackup={handleImportBackup}
        onDataImported={refreshData}
      />
      {copyIds && <CopyNotesDialog database={accountDatabase} count={copyIds.length}
        account={currentUser?.email || currentUser?.displayName} onCopy={handleCopyToAccount}
        onOpenAccount={onToggleWorkspace} onClose={() => setCopyIds(null)} />}
      {uploadIssuesOpen && <UploadIssuesDialog database={database} summary={syncStatus.error}
        onRetry={id => syncService.retryQueuedUpload(id)} onLocate={locateUpload}
        onClose={() => setUploadIssuesOpen(false)} />}
    </div>
  )
}
