import React, { useState, useRef, useEffect } from 'react'
import { getLang, setLang } from '../../i18n'
import { useBackDismiss } from '../../hooks/useBackDismiss'
import { syncStatusLabel } from '../../core/sync/syncStatus'
import { 
  FileText, Folder, Book, Plus, Settings, ChevronDown, ChevronRight, X, Check, LogOut, Trash2, Sun, Moon, RefreshCw, Search, Languages
} from 'lucide-react'

export function Sidebar({
  searchQuery = '',
  onSearchChange,
  notebooks,
  notebookCounts = new Map(),
  currentNotebookId,
  currentView,
  onSelectNotebook,
  onSelectView,
  onCreateNotebook,
  onDeleteNotebook,
  onCreateNote,
  onOpenSettings,
  currentUser,
  localWorkspace,
  onToggleWorkspace,
  onLoginGoogle,
  onLogout,
  theme,
  onToggleTheme,
  onCloseMobile,
  isMobile,
  syncStatus,
  onOpenSyncIssues,
  onSync
}) {
  const [isGroupOpen, setIsGroupOpen] = useState(true)
  const [currentLang, setCurrentLang] = useState(getLang())

  useEffect(() => {
    const onLangChanged = (e) => setCurrentLang(e.detail || getLang())
    window.addEventListener('lightnote:lang-changed', onLangChanged)
    return () => window.removeEventListener('lightnote:lang-changed', onLangChanged)
  }, [])

  const [isAddingNotebook, setIsAddingNotebook] = useState(false)
  const [newNotebookName, setNewNotebookName] = useState('')
  const [isProfileModalOpen, setIsProfileModalOpen] = useState(false)

  // 笔记本长按操作（移动端/触摸屏）
  const [activeActionNotebook, setActiveActionNotebook] = useState(null)
  useBackDismiss(!!activeActionNotebook, () => setActiveActionNotebook(null), 50)
  useBackDismiss(isProfileModalOpen && !!currentUser && !isMobile, () => setIsProfileModalOpen(false), 50)
  const longPressTimerRef = useRef(null)
  const touchStartPosRef = useRef({ x: 0, y: 0 })
  const isLongPressActiveRef = useRef(false)

  const handleNotebookTouchStart = (e, nb) => {
    const touch = e.touches[0]
    touchStartPosRef.current = { x: touch.clientX, y: touch.clientY }
    isLongPressActiveRef.current = false

    longPressTimerRef.current = setTimeout(() => {
      isLongPressActiveRef.current = true
      if (typeof navigator !== 'undefined' && navigator.vibrate) {
        try {
          navigator.vibrate(40)
        } catch (_) {}
      }
      setActiveActionNotebook(nb)
    }, 450)
  }

  const handleNotebookTouchMove = (e) => {
    if (!longPressTimerRef.current) return
    const touch = e.touches[0]
    const dx = Math.abs(touch.clientX - touchStartPosRef.current.x)
    const dy = Math.abs(touch.clientY - touchStartPosRef.current.y)
    if (dx > 10 || dy > 10) {
      clearTimeout(longPressTimerRef.current)
      longPressTimerRef.current = null
    }
  }

  const handleNotebookTouchEnd = () => {
    if (longPressTimerRef.current) {
      clearTimeout(longPressTimerRef.current)
      longPressTimerRef.current = null
    }
  }

  const handleNotebookClick = (nb) => {
    if (isLongPressActiveRef.current) {
      isLongPressActiveRef.current = false
      return
    }
    onSelectNotebook(nb.id)
    if (isMobile) onCloseMobile()
  }

  function handleCreateNotebook(e) {
    e.preventDefault()
    if (newNotebookName.trim()) {
      onCreateNotebook(newNotebookName.trim())
      setNewNotebookName('')
      setIsAddingNotebook(false)
    }
  }

  return (
    <div className="note-sidebar flex flex-col h-full w-full bg-white dark:bg-zinc-950 border-r border-zinc-200 dark:border-zinc-800 select-none">
      {isMobile && (
        <div className="flex items-center justify-between px-4 min-h-[56px] border-b border-zinc-200 dark:border-zinc-800 shrink-0">
          <div className="flex items-center gap-2">
            <img src="/favicon.svg" alt="LightNote" className="w-6 h-6 rounded-md shadow-xs shrink-0" />
            <span className="font-semibold text-sm text-zinc-900 dark:text-zinc-100 tracking-tight">LightNote</span>
          </div>
          <button
            onClick={onCloseMobile}
            aria-label="关闭菜单"
            className="w-10 h-10 min-w-10 min-h-10 rounded-full border border-zinc-200 dark:border-zinc-700/80 bg-white dark:bg-zinc-900 flex items-center justify-center text-zinc-500 hover:text-emerald-600 hover:border-emerald-500 transition cursor-pointer shadow-xs"
            title="关闭"
          >
            <X size={20} />
          </button>
        </div>
      )}
      {/* Mobile Drawer Search Bar (Folded from top) */}
      {isMobile && onSearchChange && (
        <div className="px-3 pt-3 pb-1">
          <div className="relative flex items-center">
            <input
              type="text"
              placeholder="搜索标题和正文..."
              value={searchQuery}
              onChange={e => onSearchChange(e.target.value)}
              className="sidebar-search-input w-full pl-9 pr-8 py-2 rounded-xl bg-zinc-100 dark:bg-zinc-900 border border-transparent focus:border-emerald-500 dark:focus:border-emerald-500 text-xs text-zinc-800 dark:text-zinc-200 placeholder:text-zinc-400 outline-none transition"
            />
            <Search size={15} className="absolute left-3 text-zinc-400 pointer-events-none" />
            {searchQuery && (
              <button
                type="button"
                onClick={() => onSearchChange('')}
                className="absolute right-2 p-1 text-zinc-400 hover:text-zinc-600 dark:hover:text-zinc-200 cursor-pointer"
                title="清除搜索"
              >
                <X size={14} />
              </button>
            )}
          </div>
        </div>
      )}

      {isMobile && <div className="px-2 pt-1 pb-1">
        <button
          onClick={() => {
            onCreateNote()
            if (isMobile) onCloseMobile()
          }}
          className={`w-full flex items-center gap-2.5 px-3 py-1.5 rounded-lg text-xs font-normal text-zinc-800 dark:text-zinc-200 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] active:opacity-80 transition text-left cursor-pointer`}
        >
          <Plus size={15} strokeWidth={1.6} className="shrink-0" />
          <span>新建笔记</span>
        </button>
      </div>}

      {/* Main Navigation List */}
      <div className="sidebar-navigation flex-1 min-h-0 overflow-y-auto px-2 space-y-0.5">
        {/* 全部笔记 */}
        <button
          onClick={() => {
            onSelectView('all')
            if (isMobile) onCloseMobile()
          }}
          className={`w-full flex items-center gap-2.5 px-3 py-1.5 rounded-lg text-xs font-normal transition text-left cursor-pointer ${
            currentView === 'all' && !currentNotebookId
              ? 'bg-[#d3f0e3] dark:bg-[#234a3f] text-[#007f55] dark:text-emerald-400 font-medium'
              : 'text-zinc-700 dark:text-zinc-300 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43]'
          }`}
        >
          <FileText size={15} className={`shrink-0 ${currentView === 'all' && !currentNotebookId ? '' : 'text-zinc-500 dark:text-zinc-400'}`} />
          <span>全部笔记</span>
        </button>

        {/* 笔记本组 (可展开/折叠) */}
        <div>
          <div
            onClick={() => setIsGroupOpen(!isGroupOpen)}
            className="sidebar-group-header flex items-center justify-between px-3 py-1 text-xs font-medium text-zinc-600 dark:text-zinc-400 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] rounded-lg cursor-pointer transition select-none"
          >
            <div className="flex items-center gap-2">
              <Folder size={15} className="text-zinc-500 dark:text-zinc-400 shrink-0" />
              <span>笔记本组</span>
            </div>
            <button
              type="button"
              onClick={(e) => {
                e.stopPropagation()
                setIsAddingNotebook(true)
                setIsGroupOpen(true)
              }}
              className="btn-icon-compact w-6 h-6 min-w-6 min-h-6 flex items-center justify-center rounded hover:bg-black/5 dark:hover:bg-white/10 hover:text-zinc-900 dark:hover:text-white transition shrink-0"
              title="新建笔记本"
            >
              <Plus size={14} />
            </button>
          </div>

          {/* Sub Notebook Items */}
          {isGroupOpen && (
            <div className="pl-4 pr-1 space-y-0.5 mt-0.5">
              {notebooks.map(nb => {
                const isActive = currentNotebookId === nb.id && currentView === 'all'
                return (
                  <div
                    key={nb.id}
                    onClick={() => handleNotebookClick(nb)}
                    onTouchStart={(e) => handleNotebookTouchStart(e, nb)}
                    onTouchMove={handleNotebookTouchMove}
                    onTouchEnd={handleNotebookTouchEnd}
                    onTouchCancel={handleNotebookTouchEnd}
                    onContextMenu={(e) => {
                      e.preventDefault()
                      setActiveActionNotebook(nb)
                    }}
                    className={`notebook-row group flex items-center justify-between gap-2 px-2 py-1 rounded-md text-[13px] cursor-pointer transition select-none ${
                      isActive
                        ? 'bg-[#d3f0e3] dark:bg-[#234a3f] text-[#007f55] dark:text-emerald-400 font-medium'
                        : 'text-zinc-600 dark:text-zinc-400 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43]'
                    }`}
                  >
                    <div className="flex flex-1 min-w-0 items-center gap-2 truncate">
                      <Book size={14} className={isActive ? '' : 'text-zinc-400 shrink-0'} />
                      <span data-no-i18n="true" className="truncate">{nb.name}</span>
                    </div>

                    <span
                      className={`notebook-count inline-flex shrink-0 items-center justify-center min-w-6 h-[22px] px-1.5 rounded-full font-normal tabular-nums ${
                        isActive
                          ? 'bg-[#bfe5d4] dark:bg-[#2f5b4c] text-[#007f55] dark:text-emerald-400'
                          : 'bg-[#f1f3f5] dark:bg-[#272b31] text-zinc-500 dark:text-zinc-400'
                      }`}
                      title={`${notebookCounts.get(nb.id) || 0} 篇笔记`}
                    >
                      {notebookCounts.get(nb.id) || 0}
                    </span>

                  </div>
                )
              })}

              {/* Add notebook inline form */}
              {isAddingNotebook && (
                <form onSubmit={handleCreateNotebook} className="pt-1">
                  <div className="flex items-center gap-1 bg-white dark:bg-zinc-900 border border-zinc-300 dark:border-zinc-700 rounded p-1">
                    <input
                      type="text"
                      autoFocus
                      placeholder="笔记本名"
                      value={newNotebookName}
                      onChange={e => setNewNotebookName(e.target.value)}
                      className="w-full text-xs bg-transparent outline-none text-zinc-800 dark:text-zinc-200 px-1"
                    />
                    <button type="submit" aria-label="创建笔记本" className="p-0.5 text-emerald-600">
                      <Check size={13} />
                    </button>
                    <button
                      type="button"
                      onClick={() => setIsAddingNotebook(false)}
                      aria-label="取消新建笔记本"
                      className="p-0.5 text-zinc-400"
                    >
                      <X size={13} />
                    </button>
                  </div>
                </form>
              )}
            </div>
          )}
        </div>
      </div>

      {/* Bottom Footer: User Profile / Google Login and Settings gear icon */}
      {isMobile ? (
        <div className="p-3 border-t border-zinc-200 dark:border-zinc-800 flex flex-col gap-2 shrink-0 bg-white dark:bg-zinc-950">
          {/* Row 1: 外观主题 */}
          <div className="flex items-center justify-between min-h-[48px] px-1">
            <span className="text-xs font-semibold text-zinc-800 dark:text-zinc-200">外观主题</span>
            <button
              type="button"
              onClick={onToggleTheme}
              className="px-3 py-1.5 rounded-full border border-zinc-200 dark:border-zinc-700/80 bg-zinc-50 dark:bg-zinc-900 hover:border-emerald-500 text-zinc-700 dark:text-zinc-200 flex items-center gap-1.5 cursor-pointer transition shadow-xs text-xs font-medium"
              title={theme === 'dark' ? '切换为浅色主题' : '切换为深色主题'}
              aria-label="切换外观主题"
            >
              {theme === 'dark' ? <Moon size={16} /> : <Sun size={16} />}
              <span>{theme === 'dark' ? '深色' : '浅色'}</span>
            </button>
          </div>

          {/* Row 2: 界面语言 */}
          <div className="flex items-center justify-between min-h-[48px] px-1 border-t border-zinc-100 dark:border-zinc-800/80 pt-1">
            <span className="text-xs font-semibold text-zinc-800 dark:text-zinc-200">界面语言</span>
            <button
              type="button"
              onClick={() => {
                const next = currentLang === 'zh' ? 'en' : 'zh'
                setLang(next)
                setCurrentLang(next)
              }}
              className="px-3 py-1.5 rounded-full border border-zinc-200 dark:border-zinc-700/80 bg-zinc-50 dark:bg-zinc-900 hover:border-emerald-500 text-zinc-700 dark:text-zinc-200 flex items-center gap-1.5 cursor-pointer transition shadow-xs text-xs font-medium"
              title={currentLang === 'zh' ? 'Switch to English (L)' : '切换为简体中文 (L)'}
              aria-label="界面语言"
            >
              <Languages size={16} />
              <span data-no-i18n="true">{currentLang === 'zh' ? '简体中文' : 'English'}</span>
            </button>
          </div>

          {/* Row 2: 账号/设置 */}
          {currentUser ? (
            <div className="flex items-center justify-between gap-2 min-h-[48px] px-1 border-t border-zinc-100 dark:border-zinc-800/80 pt-1">
              <div className="flex items-center gap-2 min-w-0 flex-1">
                <div className="relative w-8 h-8 rounded-full overflow-hidden bg-[#00b87a] text-white font-bold flex items-center justify-center text-xs shrink-0" aria-hidden="true">
                  <span>{Array.from(currentUser.displayName || currentUser.email || 'U')[0].toUpperCase()}</span>
                  {currentUser.photoURL && <img key={currentUser.photoURL} src={currentUser.photoURL} alt="" referrerPolicy="no-referrer" className="absolute inset-0 w-full h-full object-cover" onError={event => { event.currentTarget.style.display = 'none' }} />}
                </div>
                <div className="min-w-0 flex-1">
                  <div className="text-xs font-semibold text-zinc-900 dark:text-zinc-100 truncate" title={currentUser.displayName || currentUser.email || '已登录'}>{currentUser.displayName || currentUser.email || '已登录'}</div>
                  <div className="text-[11px] text-zinc-400 truncate" title={currentUser.email || ''}>{currentUser.email || ''}</div>
                </div>
              </div>
              <button
                type="button"
                onClick={onLogout}
                className="w-10 h-10 min-w-10 min-h-10 rounded-full border border-zinc-200 dark:border-zinc-700 flex items-center justify-center text-rose-500 hover:bg-rose-50 dark:hover:bg-rose-950/40 cursor-pointer transition shrink-0"
                title="退出登录"
                aria-label="退出登录"
              >
                <LogOut size={20} aria-hidden="true" />
              </button>
            </div>
          ) : (
            <button
              onClick={onLoginGoogle}
              className="w-full min-h-[44px] flex items-center justify-center gap-2 rounded-full bg-zinc-100 hover:bg-[#e4e7eb] text-zinc-800 border border-zinc-200 dark:bg-zinc-800 dark:hover:bg-zinc-700 dark:text-zinc-100 dark:border-zinc-700/80 dark:hover:border-zinc-600 text-xs font-semibold transition cursor-pointer"
            >
              <span>登录 Google 账号</span>
            </button>
          )}
          {currentUser && onToggleWorkspace && (
            <button type="button" onClick={onToggleWorkspace}
              className="min-h-10 w-full rounded-lg text-xs text-zinc-600 dark:text-zinc-300 hover:bg-zinc-100 dark:hover:bg-zinc-800">
              {localWorkspace ? '查看账号笔记' : '查看本机笔记'}
            </button>
          )}
        </div>
      ) : (
      <div className="relative shrink-0 flex items-center justify-between px-3.5 py-2.5 border-t border-zinc-200 dark:border-zinc-800 text-[13.5px] text-zinc-600 dark:text-zinc-400">
        {currentUser ? (
          <button
            onClick={() => setIsProfileModalOpen(!isProfileModalOpen)}
            className="flex items-center gap-2 max-w-[155px] px-1.5 py-1 -ml-1.5 rounded-md hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] transition cursor-pointer text-left min-w-0"
            title="点击管理账号"
          >
            {currentUser.photoURL ? (
              <img
                src={currentUser.photoURL}
                alt=""
                className="w-6 h-6 rounded-full object-cover shrink-0 ring-1 ring-zinc-300 dark:ring-zinc-700"
                onError={e => {
                  e.currentTarget.style.display = 'none'
                  if (e.currentTarget.nextSibling) {
                    e.currentTarget.nextSibling.style.display = 'flex'
                  }
                }}
              />
            ) : null}
            <div 
              className={`w-6 h-6 rounded-full bg-emerald-100 dark:bg-emerald-950 text-emerald-600 dark:text-emerald-400 flex items-center justify-center font-medium text-[11px] shrink-0 ${currentUser.photoURL ? 'hidden' : 'flex'}`}
            >
              {currentUser.displayName ? currentUser.displayName.slice(0, 1).toUpperCase() : 'U'}
            </div>
            <span className="truncate text-[13.5px] font-normal text-zinc-800 dark:text-zinc-200">
              {currentUser.displayName || currentUser.email}
            </span>
          </button>
        ) : (
          <button
            onClick={onLoginGoogle}
            className="flex items-center min-h-[36px] px-2.5 py-1 rounded-md hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] hover:text-zinc-900 dark:hover:text-white transition cursor-pointer text-[13.5px]"
          >
            Google 登录
          </button>
        )}

        <div className="flex items-center gap-1 shrink-0">
          {currentUser && (
            <button
                onClick={syncStatus?.status === 'error' ? onOpenSyncIssues : onSync}
              className={`p-1.5 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] hover:text-zinc-900 dark:hover:text-white transition rounded-md cursor-pointer ${
                syncStatus?.status === 'syncing' 
                  ? 'text-amber-500' 
                  : syncStatus?.status === 'error' 
                  ? 'text-rose-500' 
                  : 'text-zinc-500 hover:text-zinc-700 dark:text-zinc-400 dark:hover:text-zinc-200'
              }`}
              title={
                syncStatus?.status === 'syncing'
                  ? '正在同步...'
                  : syncStatus?.status === 'error'
                  ? `同步异常: ${syncStatus.error || ''} (点击重试)`
                  : syncStatusLabel(syncStatus)
              }
            >
              <RefreshCw size={15} className={syncStatus?.status === 'syncing' ? 'animate-spin' : ''} />
            </button>
          )}
          <button
            onClick={onOpenSettings}
            className="p-1.5 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] hover:text-zinc-900 dark:hover:text-white transition rounded-md cursor-pointer"
            title="设置中心"
          >
            <Settings size={17} />
          </button>
        </div>

        {/* Compact Popover Card anchored right above the username in Column 1 */}
        {isProfileModalOpen && currentUser && (
          <>
            {/* Invisible backdrop to dismiss on click outside */}
            <div 
              className="fixed inset-0 z-40" 
              onClick={() => setIsProfileModalOpen(false)} 
            />

            <div 
              className="absolute bottom-full left-2.5 right-2.5 mb-2.5 bg-white dark:bg-zinc-900 border border-zinc-200 dark:border-zinc-700 rounded-xl shadow-xl p-3 z-50 flex flex-col gap-2.5 animate-in fade-in slide-in-from-bottom-2 duration-150 select-none"
              onClick={e => e.stopPropagation()}
            >
              <div className="flex items-center gap-2.5">
                {currentUser.photoURL ? (
                  <img
                    src={currentUser.photoURL}
                    alt=""
                    className="w-8 h-8 rounded-full object-cover shrink-0 ring-1 ring-zinc-300 dark:ring-zinc-700"
                  />
                ) : (
                  <div className="w-8 h-8 rounded-full bg-emerald-100 dark:bg-emerald-950 text-emerald-600 dark:text-emerald-400 flex items-center justify-center font-semibold text-xs shrink-0">
                    {currentUser.displayName ? currentUser.displayName.slice(0, 1).toUpperCase() : 'U'}
                  </div>
                )}
                <div className="flex-1 min-w-0">
                  <div className="font-semibold text-xs text-zinc-900 dark:text-zinc-100 truncate">
                    {currentUser.displayName || 'LightNote 用户'}
                  </div>
                  <div className="text-[10px] text-zinc-400 truncate" title={currentUser.email}>
                    {currentUser.email || ''}
                  </div>
                </div>
              </div>

              <div className="border-t border-zinc-100 dark:border-zinc-800" />

              <button
                type="button"
                onClick={() => {
                  const next = currentLang === 'zh' ? 'en' : 'zh'
                  setLang(next)
                  setCurrentLang(next)
                }}
                className="w-full flex items-center justify-between py-1.5 px-2 text-zinc-700 dark:text-zinc-300 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] rounded-lg text-xs transition cursor-pointer"
                title={currentLang === 'zh' ? 'Switch to English (L)' : '切换为简体中文 (L)'}
              >
                <div className="flex items-center gap-2">
                  <Languages size={14} className="text-zinc-500 dark:text-zinc-400" />
                  <span>界面语言</span>
                </div>
                <span data-no-i18n="true" className="text-xs text-zinc-500 dark:text-zinc-400">
                  {currentLang === 'zh' ? '简体中文' : 'English'}
                </span>
                <span className="text-[10px] text-zinc-400 px-1 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 font-mono">
                  L
                </span>
              </button>

              <button
                type="button"
                onClick={onToggleTheme}
                className="w-full flex items-center justify-between py-1.5 px-2 text-zinc-700 dark:text-zinc-300 hover:bg-[#e4e7eb] dark:hover:bg-[#363b43] rounded-lg text-xs transition cursor-pointer"
                title={theme === 'dark' ? '切换为浅色主题 (D)' : '切换为深色主题 (D)'}
              >
                <div className="flex items-center gap-2">
                  {theme === 'dark' ? (
                    <Moon size={14} className="text-zinc-500 dark:text-zinc-400" />
                  ) : (
                    <Sun size={14} className="text-zinc-500 dark:text-zinc-400" />
                  )}
                  <span>外观主题</span>
                </div>
                <span className="text-xs text-zinc-500 dark:text-zinc-400">
                  {theme === 'dark' ? (currentLang === 'zh' ? '深色' : 'Dark') : (currentLang === 'zh' ? '浅色' : 'Light')}
                </span>
                <span className="text-[10px] text-zinc-400 px-1 py-0.5 rounded bg-zinc-100 dark:bg-zinc-800 font-mono">
                  D
                </span>
              </button>


              {onToggleWorkspace && (
                <button type="button" onClick={onToggleWorkspace}
                  className="min-h-10 w-full flex items-center gap-2 px-2 text-zinc-700 dark:text-zinc-300 hover:bg-zinc-100 dark:hover:bg-zinc-800 rounded-lg text-xs">
                  <Folder size={14} />
                  {localWorkspace ? '查看账号笔记' : '查看本机笔记'}
                </button>
              )}
              <button
                onClick={() => {
                  setIsProfileModalOpen(false)
                  if (onLogout) onLogout()
                }}
                className="w-full flex items-center gap-2 py-1.5 px-2 text-zinc-700 dark:text-zinc-300 hover:bg-rose-50 dark:hover:bg-rose-950/40 hover:text-rose-600 dark:hover:text-rose-400 rounded-lg text-xs transition cursor-pointer"
              >
                <LogOut size={13} />
                <span>退出登录</span>
              </button>
            </div>
          </>
        )}
      </div>
      )}
      {/* 笔记本长按操作弹窗（移动端抽屉/触摸操作） */}
      {activeActionNotebook && (
        <div 
          className="fixed inset-0 z-50 flex items-end sm:items-center justify-center bg-black/40 backdrop-blur-xs animate-in fade-in duration-200 select-none"
          onClick={() => setActiveActionNotebook(null)}
        >
          <div 
            className="w-full max-w-xs mx-auto bg-white dark:bg-zinc-900 rounded-t-2xl sm:rounded-2xl p-4 shadow-2xl space-y-3 pb-[calc(1rem+var(--safe-bottom,0px))] sm:pb-4 animate-in slide-in-from-bottom duration-200"
            onClick={e => e.stopPropagation()}
          >
            <div className="flex items-center justify-between pb-2 border-b border-zinc-100 dark:border-zinc-800">
              <div className="flex items-center gap-2 min-w-0">
                <Book size={16} className="text-emerald-600 dark:text-emerald-400 shrink-0" />
                <h3 className="text-sm font-semibold text-zinc-900 dark:text-zinc-100 truncate">
                  {activeActionNotebook.name}
                </h3>
              </div>
              <button 
                type="button"
                onClick={() => setActiveActionNotebook(null)}
                className="w-7 h-7 flex items-center justify-center rounded-full text-zinc-400 hover:text-zinc-600 dark:hover:text-zinc-200 cursor-pointer"
                title="关闭"
              >
                <X size={15} />
              </button>
            </div>

            <div className="space-y-1">
              <button
                type="button"
                onClick={() => {
                  const target = activeActionNotebook
                  setActiveActionNotebook(null)
                  if (confirm(`确定删除笔记本“${target.name}”？笔记仍会保留。`)) {
                    onDeleteNotebook(target.id)
                  }
                }}
                className="w-full flex items-center gap-3 px-3 py-2.5 rounded-xl text-xs font-medium text-rose-600 dark:text-rose-400 hover:bg-rose-50 dark:hover:bg-rose-950/40 transition cursor-pointer"
              >
                <Trash2 size={16} />
                <span>删除笔记本</span>
              </button>
            </div>

            <button
              type="button"
              onClick={() => setActiveActionNotebook(null)}
              className="w-full py-2 rounded-xl text-xs font-medium text-zinc-600 dark:text-zinc-300 hover:bg-zinc-100 dark:hover:bg-zinc-800 transition cursor-pointer"
            >
              取消
            </button>
          </div>
        </div>
      )}
    </div>
  )
}
