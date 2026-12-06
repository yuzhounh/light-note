import React, { useEffect, useRef, useState } from 'react'
import { liveQuery } from 'dexie'
import { seedInitialData } from '../../core/db/database'
import { createNotesRepository } from '../../core/db/notesRepository'
import { queuedUploadIssues } from '../../core/sync/syncStore'

function WorkspaceDialog({ title, onClose, children }) {
  const ref = useRef(null)
  useEffect(() => {
    const dialog = ref.current
    dialog.showModal()
    return () => dialog.close()
  }, [])
  return (
    <dialog ref={ref} aria-label={title}
      onCancel={event => { event.preventDefault(); onClose() }}
      className="m-auto max-h-[82vh] w-[min(92vw,32rem)] rounded-2xl border border-zinc-200 bg-white p-5 text-zinc-900 shadow-xl backdrop:bg-black/40 dark:border-zinc-700 dark:bg-zinc-900 dark:text-zinc-100">
      <div className="flex items-center justify-between gap-3">
        <h2 className="text-base font-semibold">{title}</h2>
        <button type="button" onClick={onClose} className="min-h-10 rounded-lg px-3 text-sm hover:bg-zinc-100 dark:hover:bg-zinc-800">关闭</button>
      </div>
      {children}
    </dialog>
  )
}

export function CopyNotesDialog({ database, count, account, onCopy, onOpenAccount, onClose }) {
  const [notebooks, setNotebooks] = useState([])
  const [notebookId, setNotebookId] = useState('')
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [copied, setCopied] = useState(false)

  useEffect(() => {
    let active = true
    seedInitialData(database).then(() => createNotesRepository(database).getAllNotebooks()).then(items => {
      if (!active) return
      setNotebooks(items)
      setNotebookId(items[0]?.id ?? '')
    }).catch(error => { if (active) setMessage(error.message || '无法读取账号笔记本。') })
    return () => { active = false }
  }, [database])

  async function submit(event) {
    event.preventDefault()
    if (!notebookId || busy) return
    setBusy(true)
    setMessage('')
    try {
      const result = await onCopy(notebookId)
      setCopied(true)
      setMessage(`已复制 ${result.count} 篇笔记，打开账号笔记后可同步。`)
    } catch (error) {
      setMessage(error.message || '复制未完成。')
    } finally {
      setBusy(false)
    }
  }

  return (
    <WorkspaceDialog title="复制到账号笔记" onClose={() => { if (!busy) onClose() }}>
      <p className="mt-2 text-sm">所选 {count} 篇笔记将复制到 <span data-no-i18n="true">{account}</span>。</p>
      {!copied && <form onSubmit={submit} className="mt-4 space-y-3">
        <label className="block text-sm" htmlFor="copy-target-notebook">目标笔记本</label>
        <select id="copy-target-notebook" value={notebookId} required disabled={busy}
          onChange={event => setNotebookId(event.target.value)}
          className="min-h-10 w-full rounded-lg border border-zinc-300 bg-white px-3 dark:border-zinc-600 dark:bg-zinc-800">
          {notebooks.map(book => <option key={book.id} data-no-i18n="true" value={book.id}>{book.name}</option>)}
        </select>
        <button type="submit" disabled={!notebookId || busy}
          className="min-h-10 rounded-lg bg-[#087f5b] px-4 text-sm font-medium text-white disabled:opacity-50">
          {busy ? '正在复制…' : '复制笔记'}
        </button>
      </form>}
      <p role="status" className="mt-3 text-sm text-zinc-600 dark:text-zinc-300">{message}</p>
      {copied && <button type="button" onClick={onOpenAccount}
        className="mt-2 min-h-10 rounded-lg bg-[#087f5b] px-4 text-sm text-white">查看账号笔记</button>}
    </WorkspaceDialog>
  )
}

export function UploadIssuesDialog({ database, summary, onRetry, onLocate, onClose }) {
  const [issues, setIssues] = useState(null)
  const [retrying, setRetrying] = useState(null)
  const [message, setMessage] = useState('')
  useEffect(() => {
    const subscription = liveQuery(() => queuedUploadIssues(database)).subscribe({
      next: setIssues,
      error: error => setMessage(error.message || '无法读取上传队列。'),
    })
    return () => subscription.unsubscribe()
  }, [database])

  async function retry(issue) {
    setRetrying(issue.id)
    setMessage('')
    try {
      await onRetry(issue.id)
    } catch (error) {
      setMessage(error.message || '上传仍未完成。')
    } finally {
      setRetrying(null)
    }
  }

  return (
    <WorkspaceDialog title="同步问题" onClose={onClose}>
      {issues === null || issues.length === 0 ? (
        <p className="mt-3 text-sm">{issues === null ? '正在读取上传队列…' : (summary || '当前没有待处理的上传失败。')}</p>
      ) : <ul className="mt-3 space-y-3">{issues.map(issue => (
        <li key={issue.id} className="rounded-lg border border-zinc-200 p-3 dark:border-zinc-700">
          <p data-no-i18n="true" className="break-words text-sm font-medium">{issue.name}</p>
          <p data-no-i18n="true" className="mt-1 break-words text-sm text-zinc-600 dark:text-zinc-300">{issue.error}</p>
          <p className="mt-1 text-xs text-zinc-500 dark:text-zinc-400">
            {issue.blocked ? '已暂停自动重试' : issue.retryAt ? `下次重试 ${new Date(issue.retryAt).toLocaleTimeString()}` : '等待重试'}
          </p>
          <div className="mt-1 flex gap-2">
            <button type="button" onClick={() => onLocate(issue)} className="min-h-10 rounded-lg px-3 text-sm hover:bg-zinc-100 dark:hover:bg-zinc-800">定位记录</button>
            <button type="button" disabled={retrying !== null} onClick={() => retry(issue)}
              className="min-h-10 rounded-lg bg-[#087f5b] px-3 text-sm text-white disabled:opacity-50">
              {retrying === issue.id ? '正在重试…' : '重试上传'}
            </button>
          </div>
        </li>
      ))}</ul>}
      <p role="status" className="mt-2 break-words text-sm text-rose-600 dark:text-rose-400">{message}</p>
    </WorkspaceDialog>
  )
}
