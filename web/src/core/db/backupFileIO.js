import { Capacitor, registerPlugin } from '@capacitor/core'

const backupFiles = registerPlugin('BackupFiles')
const CHUNK_BYTES = 192 * 1024

function asBase64(bytes) {
  let binary = ''
  for (let offset = 0; offset < bytes.length; offset += 8192) {
    binary += String.fromCharCode(...bytes.subarray(offset, offset + 8192))
  }
  return btoa(binary)
}

export async function saveAndroidBackup(blob, name, plugin = backupFiles) {
  const destination = await plugin.open({ name })
  if (destination.cancelled) return false
  if (!destination.id) throw new Error('无法打开备份文件。')
  const { id } = destination
  try {
    for (let offset = 0; offset < blob.size; offset += CHUNK_BYTES) {
      const bytes = new Uint8Array(await blob.slice(offset, offset + CHUNK_BYTES).arrayBuffer())
      await plugin.append({ id, data: asBase64(bytes) })
    }
    await plugin.finish({ id })
    return true
  } catch (error) {
    await plugin.abort({ id }).catch(() => {})
    throw error
  }
}

export function saveBackupFile(blob, name) {
  if (Capacitor.getPlatform() === 'android') return saveAndroidBackup(blob, name)
  const url = URL.createObjectURL(blob)
  const link = document.createElement('a')
  link.href = url
  link.download = name
  link.click()
  setTimeout(() => URL.revokeObjectURL(url), 1000)
  return true
}
