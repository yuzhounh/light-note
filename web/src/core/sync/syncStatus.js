export function visibleSyncState(remote, draftStatus, pendingCount, canSync) {
  const pending = canSync ? Math.max(pendingCount, remote.outboxCount ?? 0) : 0
  let status = 'local'
  if (draftStatus === 'error') status = 'save-error'
  else if (draftStatus === 'saving') status = 'saving'
  else if (canSync && (remote.status === 'error' || remote.status === 'syncing')) status = remote.status
  else if (canSync && (pending || remote.status === 'pending')) status = 'pending'
  else if (canSync && remote.status === 'synced') status = 'synced'
  return { ...remote, status, outboxCount: pending, attachmentStatus: canSync ? remote.attachmentStatus : 'idle' }
}

function textStatusLabel(state) {
  if (state?.status === 'pending') {
    if (state.language === 'en') return state.outboxCount ? `${state.outboxCount} pending upload` : 'Pending upload'
    return state.outboxCount ? `${state.outboxCount} 条待上传` : '待上传'
  }
  if (state?.language === 'en') return {
    local: 'Saved on this device', saving: 'Saving on this device', 'save-error': 'Could not save on this device',
    syncing: 'Syncing', synced: 'Synced', error: 'Sync error',
  }[state.status] ?? ''
  return {
    local: '已保存到本机', saving: '正在保存到本机', 'save-error': '本机保存失败',
    syncing: '正在同步', synced: '已同步', error: '同步异常',
  }[state?.status] ?? ''
}

export function syncStatusLabel(state) {
  const text = textStatusLabel(state)
  if (state?.attachmentStatus !== 'error') return text
  if (state.language === 'en') {
    return `${state.status === 'synced' ? 'Notes synced' : text} · Attachments need retry`
  }
  return `${state.status === 'synced' ? '文字已同步' : text} · 附件待重试`
}
