import React, { useEffect, useRef, useState } from 'react'
import { Capacitor } from '@capacitor/core'
import {
  X, Layers, Trash2, NotebookText, Settings, Plus, Check, ArrowUpDown, Rows3, Sun, Moon, Type, Download, Upload,
  LogIn, LogOut, Pencil, ChevronUp, ChevronDown, BookOpen, UserRound, Languages, Images,
} from 'lucide-react'
import { getLang, setLang } from '../../i18n'
import { APP_NAME, APP_VERSION } from '../../core/version'
import { exportBackup, importBackup } from '../../core/db/backup'
import { clearImageCache, getImageCacheUsage } from '../../core/sync/imageCache'
import { useBackDismiss } from '../../hooks/useBackDismiss'
import { CompactMenu, PhoneDialog, PhoneIconButton, PhoneScreen, useToast, ICON_STROKE } from './phoneUi'

// 全屏菜单：汇总视图 + 笔记本分组（齿轮管理）+ 少量全局设置 + 页脚

const DENSITY_LABEL = { compact: '紧凑', comfortable: '舒适', spacious: '宽松' }

function formatCacheSize(bytes) {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 ** 2) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / 1024 ** 2).toFixed(1)} MB`
}

function readMarkdownAutoFormat() {
  try { return localStorage.getItem('lightnote.markdownAutoFormat') !== 'false' } catch { return true }
}

function Icon({ as: Component, className = '' }) {
  return <Component size={22} strokeWidth={ICON_STROKE} className={`shrink-0 ${className}`} />
}

// 行：最小高度 48dp，图标 22dp，选中行浅主色底
function Row({ icon, label, sub, value, count, selected, onClick, trailing, danger, userLabel, disabled }) {
  return (
    <div className={`flex items-center rounded-2xl ${selected ? 'bg-tint' : ''}`}>
      <button
        type="button"
        onClick={onClick}
        disabled={disabled}
        className={`phone-pressable flex-1 min-w-0 min-h-12 flex items-center gap-4 px-3 py-2 rounded-2xl text-left cursor-pointer ${
          selected ? 'text-brand' : danger ? 'text-rose-600 dark:text-rose-400' : 'text-ink'}`}
      >
        <Icon as={icon} className={selected ? 'text-brand' : danger ? '' : 'text-muted'} />
        <span className="flex-1 min-w-0">
          <span data-no-i18n={userLabel ? 'true' : undefined} className="block text-[15px] truncate">{label}</span>
          {sub && <span className="block text-[12px] text-muted truncate">{sub}</span>}
        </span>
        {value && <span data-no-i18n={label === '界面语言' ? 'true' : undefined} className="text-[12px] text-muted shrink-0 max-w-[40%] truncate">{value}</span>}
        {count > 0 && <span className="text-[12px] text-muted shrink-0">{count}</span>}
      </button>
      {trailing}
    </div>
  )
}

function Divider() {
  return <div className="h-px bg-line my-2" />
}

export function PhoneMenu({
  notebooks,
  notebookCounts,
  currentNotebookId,
  currentView,
  onSelectNotebook,
  onSelectView,
  onCreateNotebook,
  onRenameNotebook,
  onMoveNotebook,
  onDeleteNotebook,
  sort,
  onSortChange,
  density,
  onDensityChange,
  theme,
  onToggleTheme,
  currentUser,
  onLoginGoogle,
  onLogout,
  onClose,
  cacheDatabase,
  database,
  onExportBackup = () => exportBackup(database),
  onImportBackup = file => importBackup(file, database),
  onToggleWorkspace,
  localWorkspace,
}) {
  useBackDismiss(true, onClose, 50)
  const [toast, showToast] = useToast()
  const [adding, setAdding] = useState(false)
  const [newName, setNewName] = useState('')
  const [menu, setMenu] = useState(null) // { items, style }
  const [dialog, setDialog] = useState(null) // { type: 'rename' | 'delete', notebook }
  const [renameValue, setRenameValue] = useState('')
  const [markdownAuto, setMarkdownAuto] = useState(readMarkdownAutoFormat)
  const [lang, setLangState] = useState(getLang())
  const [cacheUsage, setCacheUsage] = useState(null)
  const [clearingCache, setClearingCache] = useState(false)
  const [backupAction, setBackupAction] = useState(null)
  const backupInProgress = useRef(false)
  const cacheOwner = Capacitor.getPlatform() === 'android' ? currentUser?.uid : null

  useEffect(() => {
    if (!cacheOwner) return
    let current = true
    getImageCacheUsage(cacheOwner, cacheDatabase).then(usage => {
      if (current) setCacheUsage(usage)
    }).catch(error => console.warn('读取图片缓存大小失败:', error))
    return () => { current = false }
  }, [cacheOwner, cacheDatabase])

  async function handleClearImageCache() {
    if (clearingCache) return
    setClearingCache(true)
    try {
      await clearImageCache(cacheOwner, cacheDatabase)
      setCacheUsage(await getImageCacheUsage(cacheOwner, cacheDatabase))
      setDialog(null)
      showToast('已清理图片缓存')
    } catch (error) {
      showToast('清理图片缓存失败')
      console.warn('清理图片缓存失败:', error)
    } finally {
      setClearingCache(false)
    }
  }

  function toggleLang() {
    const next = lang === 'zh' ? 'en' : 'zh'
    setLang(next)
    setLangState(next)
  }

  const total = [...notebookCounts.values()].reduce((sum, value) => sum + value, 0)

  function openMenuAt(event, items) {
    const rect = event.currentTarget.getBoundingClientRect()
    const below = rect.bottom + 8
    const top = below + 260 > window.innerHeight ? Math.max(12, rect.top - 8 - items.filter(i => !i.hidden).length * 48 - 16) : below
    setMenu({ items, style: { top, right: 12 } })
  }

  function submitNewNotebook(event) {
    event.preventDefault()
    const name = newName.trim()
    if (!name) return
    onCreateNotebook(name)
    setNewName('')
    setAdding(false)
  }

  function notebookMenu(event, notebook, index) {
    openMenuAt(event, [
      { label: '重命名', icon: <Pencil size={20} strokeWidth={ICON_STROKE} />,
        onClick: () => { setRenameValue(notebook.name); setDialog({ type: 'rename', notebook }) } },
      { label: '上移', icon: <ChevronUp size={20} strokeWidth={ICON_STROKE} />, hidden: index === 0,
        onClick: () => onMoveNotebook(notebook.id, -1) },
      { label: '下移', icon: <ChevronDown size={20} strokeWidth={ICON_STROKE} />, hidden: index === notebooks.length - 1,
        onClick: () => onMoveNotebook(notebook.id, 1) },
      { label: '删除笔记本', icon: <Trash2 size={20} strokeWidth={ICON_STROKE} />, danger: true,
        onClick: () => setDialog({ type: 'delete', notebook }) },
    ])
  }

  function sortMenu(event) {
    openMenuAt(event, [
      { label: '按创建时间', checked: sort.by === 'created', onClick: () => onSortChange({ ...sort, by: 'created' }) },
      { label: '按修改时间', checked: sort.by === 'updated', onClick: () => onSortChange({ ...sort, by: 'updated' }) },
      { label: '逆序（新的在前）', checked: sort.descending, onClick: () => onSortChange({ ...sort, descending: !sort.descending }) },
    ])
  }

  function densityMenu(event) {
    openMenuAt(event, Object.entries(DENSITY_LABEL).map(([key, label]) => ({
      label, checked: density === key, onClick: () => onDensityChange(key),
    })))
  }

  async function handleExport() {
    await runBackup('export', async () => {
      if (await onExportBackup()) showToast('完整备份已导出')
    })
  }

  async function runBackup(action, perform) {
    if (backupInProgress.current) return
    backupInProgress.current = true
    setBackupAction(action)
    try {
      await perform()
    } catch (err) {
      showToast((action === 'export' ? '导出失败：' : '导入失败：') + err.message)
    } finally {
      backupInProgress.current = false
      setBackupAction(null)
    }
  }

  async function handleImport(event) {
    const file = event.target.files?.[0]
    event.target.value = ''
    if (!file) return
    await runBackup('import', async () => {
      const result = await onImportBackup(file)
      if (result.cancelled) return
      const message = result.restoredToDevice ? `已恢复到本机笔记 · ${result.notes} 篇`
        : `已导入 ${result.notebooks} 个笔记本、${result.notes} 篇笔记`
      showToast(message + (result.skipped ? ` · 跳过 ${result.skipped} 篇已恢复笔记` : '')
        + (result.copies ? ` · ${result.copies} 篇恢复副本` : '')
        + (result.draftRecoveryPending ? ' · 草稿待恢复' : ''))
    })
  }

  function toggleMarkdownAuto() {
    const next = !markdownAuto
    setMarkdownAuto(next)
    try { localStorage.setItem('lightnote.markdownAutoFormat', String(next)) } catch { /* 忽略存储失败 */ }
  }

  const isDark = theme === 'dark'

  return (
    <div className="phone-menu fixed inset-0 z-50 phone-ui flex flex-col" role="dialog" aria-modal="true" aria-label="笔记本与设置"
      style={{ paddingTop: 'var(--safe-top)', paddingBottom: 'var(--safe-bottom)', paddingLeft: 'var(--safe-left)', paddingRight: 'var(--safe-right)' }}>
      <div className="shrink-0 h-[60px] flex items-center pl-4 pr-1">
        <h1 className="flex-1 text-[18px] font-bold text-ink truncate">笔记本与设置</h1>
        <PhoneIconButton label="关闭" onClick={onClose}><X size={24} strokeWidth={ICON_STROKE} /></PhoneIconButton>
      </div>

      <div className="sidebar-navigation flex-1 min-h-0 overflow-y-auto overscroll-contain px-4 pb-6">
        <Row icon={Layers} label="全部笔记" count={total}
          selected={currentView === 'all' && !currentNotebookId}
          onClick={() => { onSelectView('all'); onClose() }} />
        <Row icon={Trash2} label="回收站" selected={currentView === 'trash'}
          onClick={() => { onSelectView('trash'); onClose() }} />

        <Divider />

        <div className="notebook-group">
          <div className="min-h-12 flex items-center gap-4 px-3">
            <Icon as={NotebookText} className="text-muted" />
            <span className="flex-1 text-[15px] font-bold text-ink">笔记本</span>
            <span className="text-[12px] text-muted">{notebooks.length}</span>
          </div>
          {notebooks.map((notebook, index) => (
            <Row key={notebook.id} icon={NotebookText} label={notebook.name} userLabel
              count={notebookCounts.get(notebook.id) || 0}
              selected={currentView === 'all' && currentNotebookId === notebook.id}
              onClick={() => { onSelectNotebook(notebook.id); onClose() }}
              trailing={(
                <PhoneIconButton label={lang === 'en' ? `Manage notebook “${notebook.name}”` : `管理笔记本“${notebook.name}”`}
                  translateLabel={false} className="text-muted"
                  onClick={event => notebookMenu(event, notebook, index)}>
                  <Settings size={22} strokeWidth={ICON_STROKE} />
                </PhoneIconButton>
              )} />
          ))}
          {adding ? (
            <form onSubmit={submitNewNotebook} className="flex items-center gap-2 px-3 min-h-12">
              <input
                autoFocus
                value={newName}
                onChange={event => setNewName(event.target.value)}
                placeholder="笔记本名称"
                maxLength={60}
                className="flex-1 min-w-0 h-10 px-3 rounded-[10px] bg-field text-ink placeholder:text-muted outline-none border border-transparent focus:border-brand"
              />
              <PhoneIconButton label="创建笔记本" className="text-brand" onClick={submitNewNotebook}>
                <Check size={24} strokeWidth={ICON_STROKE} />
              </PhoneIconButton>
              <PhoneIconButton label="取消" onClick={() => { setAdding(false); setNewName('') }}>
                <X size={24} strokeWidth={ICON_STROKE} />
              </PhoneIconButton>
            </form>
          ) : (
            <Row icon={Plus} label="新建笔记本" onClick={() => setAdding(true)} />
          )}
        </div>

        <Divider />

        <Row icon={ArrowUpDown} label="排序方式"
          value={`${sort.by === 'updated' ? '修改时间' : '创建时间'} · ${sort.descending ? '逆序' : '顺序'}`}
          onClick={sortMenu} />
        <Row icon={Rows3} label="卡片密度" value={DENSITY_LABEL[density] || '舒适'} onClick={densityMenu} />
        <Row icon={isDark ? Moon : Sun} label="外观主题" value={isDark ? '深色' : '浅色'} onClick={onToggleTheme} />
        <Row icon={Languages} label="界面语言" value={lang === 'zh' ? '简体中文' : 'English'} onClick={toggleLang} />
        <Row icon={Type} label="Markdown 自动排版"
          value={markdownAuto ? '开' : '关'}
          onClick={toggleMarkdownAuto} />

        <Divider />

        <Row icon={Download} label={backupAction === 'export' ? '正在导出备份…' : '导出完整备份'}
          onClick={handleExport} disabled={Boolean(backupAction)} />
        <label className="phone-pressable min-h-12 flex items-center gap-4 px-3 py-2 rounded-2xl cursor-pointer text-ink">
          <Icon as={Upload} className="text-muted" />
          <span className="flex-1 min-w-0 text-[15px]">{backupAction === 'import' ? '正在恢复备份…' : '导入备份'}</span>
          <input type="file" accept=".json,.zip,application/zip" onChange={handleImport}
            disabled={Boolean(backupAction)} className="hidden" />
        </label>

        {cacheOwner && (
          <Row icon={Images} label="图片缓存" onClick={() => setDialog({ type: 'imageCache' })}
            value={cacheUsage ? formatCacheSize(cacheUsage.bytes) : undefined} />
        )}
        <Row icon={BookOpen} label="使用说明" onClick={() => setDialog({ type: 'doc' })} />

        <Divider />

        {currentUser ? (
          <>
            <Row icon={Layers} label={localWorkspace ? '查看账号笔记' : '查看本机笔记'}
              sub={localWorkspace ? '切换到当前 Google 账号' : '打开旧笔记与未登录时的笔记'} onClick={onToggleWorkspace} />
            <div className="min-h-12 flex items-center gap-3 pl-3 text-ink">
              <Icon as={UserRound} className="text-muted" />
              <span className="shrink-0 text-[15px] whitespace-nowrap">{currentUser.displayName || currentUser.email || '已登录'}</span>
              {currentUser.displayName && currentUser.email && (
                <span className="flex-1 min-w-0 text-[11px] text-muted truncate">{currentUser.email}</span>
              )}
              <div className="ml-auto shrink-0">
                <PhoneIconButton label="退出登录" onClick={onLogout}>
                  <LogOut size={20} strokeWidth={ICON_STROKE} />
                </PhoneIconButton>
              </div>
            </div>
          </>
        ) : (
          <Row icon={LogIn} label="登录 Google 账号" onClick={onLoginGoogle} />
        )}

        <div className="mt-4 pt-4 border-t border-line flex flex-col items-center">
          <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="w-10 h-10 rounded-xl" />
          <div className="mt-2 text-[12px] text-muted">{APP_NAME} {APP_VERSION}</div>
        </div>
      </div>

      {menu && <CompactMenu items={menu.items} style={menu.style} onClose={() => setMenu(null)} />}

      {dialog?.type === 'doc' && (
        <PhoneScreen title="使用说明" onClose={() => setDialog(null)}>
          <div className="space-y-4 leading-relaxed text-muted select-text">
            <section>
              <h2 className="text-ink font-semibold">新建与编辑</h2>
              <p>点列表右下角的“+”新建笔记，输入标题和正文；内容会自动保存在本机。点一篇笔记继续编辑，使用编辑工具栏设置格式、插入图片或数学公式，点左上角返回列表。</p>
            </section>
            <section>
              <h2 className="text-ink font-semibold">笔记本与列表</h2>
              <p>打开列表右上角菜单，选择“全部笔记”或某个笔记本。点“新建笔记本”创建分类，笔记本旁的齿轮可重命名、调整顺序或删除；删除笔记本后，其中的笔记保留在“全部笔记”中，显示为未归类。</p>
              <p className="mt-1">“排序方式”可按创建或修改时间排序，并切换新旧顺序；“卡片密度”调整列表的紧凑程度，“外观”切换浅色和深色。</p>
            </section>
            <section>
              <h2 className="text-ink font-semibold">搜索与批量操作</h2>
              <p>在列表顶部搜索框输入关键词，搜索标题和正文。长按笔记进入选择模式，可多选后移动到其他笔记本或移入回收站；只选一篇时，“更多”中可查看笔记信息和历史版本。</p>
            </section>
            <section>
              <h2 className="text-ink font-semibold">历史版本与回收站</h2>
              <p>在正文右上角打开“历史版本”，选中旧版本预览后恢复。连续编辑期间不会逐次生成版本，停顿一段时间再编辑时会保留编辑前的内容。</p>
              <p className="mt-1">删除的笔记先进入回收站。在菜单打开“回收站”，长按选择笔记后可恢复或彻底删除；清空回收站和彻底删除均无法撤销。</p>
            </section>
            <section>
              <h2 className="text-ink font-semibold">Markdown 自动排版</h2>
              <p>开启后，输入 #、-、&gt;、**粗体** 等 Markdown 写法时，可自动转换为标题、列表、引用和粗体。需要原样输入这些符号时，在设置关闭“Markdown 自动排版”；编辑工具栏仍可使用。</p>
            </section>
            <section>
              <h2 className="text-ink font-semibold">登录与同步</h2>
              <p>未登录时，笔记保存在本机。登录 Google 后，账号笔记与登录同一账号的其他设备同步。在菜单点“查看本机笔记”可继续编辑旧共享库和未登录时的笔记。</p>
              <p className="mt-1">账号笔记列表顶部显示保存与同步状态，下拉可手动同步。出现“同步异常”时可点状态查看原因。</p>
            </section>
            <section>
              <h2 className="text-ink font-semibold">导出与导入备份</h2>
              <p>点“导出完整备份”保存当前笔记库的 ZIP 文件，其中包含历史版本、草稿和笔记引用的离线附件。</p>
              <p className="mt-1">导入 ZIP 会恢复到“本机笔记”。旧 JSON 备份可以继续导入当前笔记库。</p>
            </section>
          </div>
        </PhoneScreen>
      )}

      {dialog?.type === 'imageCache' && (
        <PhoneDialog title="图片缓存" onClose={() => setDialog(null)}
          actions={[{ label: '取消', onClick: () => setDialog(null) },
            { label: clearingCache ? '正在清理…' : '清理缓存', onClick: handleClearImageCache, danger: true }]}>
          <p className="px-4 pb-2 text-muted">清理已下载的离线图片。下次打开时会联网重新下载。</p>
        </PhoneDialog>
      )}

      {dialog?.type === 'rename' && (
        <PhoneDialog title="重命名笔记本" onClose={() => setDialog(null)}
          actions={[{ label: '取消', onClick: () => setDialog(null) },
            { label: '保存', primary: true, onClick: () => {
              const name = renameValue.trim()
              if (name && name !== dialog.notebook.name) onRenameNotebook(dialog.notebook.id, name)
              setDialog(null)
            } }]}>
          <div className="px-4 pb-2">
            <input autoFocus value={renameValue} onChange={event => setRenameValue(event.target.value)} maxLength={60}
              className="w-full h-11 px-3 rounded-[10px] bg-field text-ink outline-none border border-transparent focus:border-brand" />
          </div>
        </PhoneDialog>
      )}

      {dialog?.type === 'delete' && (
        <PhoneDialog title={`删除笔记本“${dialog.notebook.name}”`} onClose={() => setDialog(null)}
          actions={[{ label: '取消', onClick: () => setDialog(null) },
            { label: '删除', danger: true, onClick: () => { onDeleteNotebook(dialog.notebook.id); setDialog(null) } }]}>
          <div className="px-4 pb-2 text-muted">
            其中的 {notebookCounts.get(dialog.notebook.id) || 0} 篇笔记仍会保留，在“全部笔记”中显示为未归类。
          </div>
        </PhoneDialog>
      )}

      {toast}
    </div>
  )
}
