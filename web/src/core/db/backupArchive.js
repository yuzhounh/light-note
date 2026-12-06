import { Unzip, Zip, ZipPassThrough, strFromU8, strToU8 } from 'fflate'
import { normalizeAttachmentPath } from '../sync/attachmentPaths.js'

export const BACKUP_FORMAT = 'lightnote-backup'
export const BACKUP_VERSION = 2
const manifestEntry = 'manifest.json'
const assetEntry = /^attachments\/[a-f0-9]{64}\.bin$/
const attachmentSource = /(?:\b(?:src|href)\s*=\s*["']|"(?:src|href)"\s*:\s*")(https:\/\/lightnote\.attachments\/[^"'\s<>\\]+)/gi
const attachmentHost = 'https://lightnote.attachments/'
export const BACKUP_TABLES = ['notebooks', 'notes', 'tags', 'note_tags', 'note_versions', 'editor_drafts', 'attachments']

export async function blobDigest(blob) {
  const digest = await crypto.subtle.digest('SHA-256', await blob.arrayBuffer())
  return Array.from(new Uint8Array(digest), value => value.toString(16).padStart(2, '0')).join('')
}

export function attachmentPaths(records) {
  const paths = new Set()
  for (const record of records) {
    for (const source of [record.body_html, record.body_json]) {
      if (typeof source !== 'string') continue
      for (const match of source.matchAll(attachmentSource)) {
        const path = normalizeAttachmentPath(match[1].slice(attachmentHost.length))
        if (path) paths.add(path)
      }
    }
  }
  return [...paths]
}

export function remapAttachments(record, paths) {
  const replace = source => typeof source === 'string' ? source.replace(attachmentSource, (match, url) => {
    const path = paths.get(normalizeAttachmentPath(url.slice(attachmentHost.length)))
    return path ? match.replace(url, attachmentHost + path) : match
  }) : source
  return { body_html: replace(record.body_html), body_json: replace(record.body_json) }
}

export async function writeBackupArchive(tables, attachments) {
  const parts = []
  let failure
  const zip = new Zip((error, data) => {
    if (error) failure = error
    else parts.push(data)
  })
  const files = []
  const added = new Set()
  try {
    for (const [path, blob] of attachments) {
      const digest = await blobDigest(blob)
      const entry = `attachments/${digest}.bin`
      files.push({ path, entry, length: blob.size, mimetype: blob.type || 'application/octet-stream', sha256: digest })
      if (added.has(entry)) continue
      added.add(entry)
      // Images are already compressed. Store them directly and stream the bytes into the archive.
      const stream = new ZipPassThrough(entry)
      zip.add(stream)
      for await (const chunk of blob.stream()) stream.push(chunk)
      stream.push(new Uint8Array(0), true)
      if (failure) throw failure
    }
    const manifest = new ZipPassThrough(manifestEntry)
    zip.add(manifest)
    const description = { format: BACKUP_FORMAT, version: BACKUP_VERSION, exported_at: new Date().toISOString(), tables, files }
    manifest.push(strToU8(JSON.stringify(description)), true)
    zip.end()
    if (failure) throw failure
    return new Blob(parts, { type: 'application/zip' })
  } finally {
    zip.terminate()
  }
}

export async function isBackupArchive(file) {
  if (typeof file?.slice !== 'function') return false
  const bytes = new Uint8Array(await file.slice(0, 4).arrayBuffer())
  return bytes[0] === 80 && bytes[1] === 75 && bytes[2] === 3 && bytes[3] === 4
}

export async function readBackupArchive(file) {
  const end = new Uint8Array(await file.slice(-22, -18).arrayBuffer())
  if (!(end[0] === 80 && end[1] === 75 && end[2] === 5 && end[3] === 6)) throw new Error('备份包不完整。')
  const files = new Map()
  const unzip = new Unzip(entry => {
    if (files.has(entry.name) || (entry.name !== manifestEntry && !assetEntry.test(entry.name)) || entry.compression !== 0) {
      throw new Error('备份包包含无法读取的文件。')
    }
    const parts = []
    files.set(entry.name, null)
    entry.ondata = (error, bytes, done) => {
      if (error) throw error
      if (bytes.length) parts.push(bytes)
      if (done) files.set(entry.name, new Blob(parts))
    }
    entry.start()
  })
  for await (const chunk of file.stream()) unzip.push(chunk)
  unzip.push(new Uint8Array(0), true)
  const manifest = files.get(manifestEntry)
  if (!manifest) throw new Error('备份包缺少清单。')
  const data = JSON.parse(strFromU8(new Uint8Array(await manifest.arrayBuffer())))
  if (data?.format !== BACKUP_FORMAT || data.version !== BACKUP_VERSION ||
      !BACKUP_TABLES.every(table => Array.isArray(data.tables?.[table])) || !Array.isArray(data.files)) {
    throw new Error('无法识别此 LightNote 完整备份。')
  }
  const paths = new Set()
  const verified = new Map()
  const attachments = []
  for (const item of data.files) {
    const path = normalizeAttachmentPath(item?.path)
    const blob = files.get(item?.entry)
    if (!path || path !== item.path || paths.has(path) || !assetEntry.test(item.entry) || !blob ||
      !Number.isSafeInteger(item.length) || item.length !== blob.size || !/^[a-f0-9]{64}$/.test(item.sha256) ||
      item.entry !== `attachments/${item.sha256}.bin`) {
      throw new Error('备份包附件清单与文件不匹配。')
    }
    if (!verified.has(item.entry)) verified.set(item.entry, await blobDigest(blob))
    if (verified.get(item.entry) !== item.sha256) throw new Error('备份包中的附件损坏。')
    paths.add(path)
    attachments.push({ path, blob: blob.slice(0, blob.size, item.mimetype), sha256: item.sha256 })
  }
  const referenced = attachmentPaths([
    ...data.tables.notes, ...data.tables.note_versions, ...data.tables.editor_drafts,
  ])
  if (referenced.some(path => !paths.has(path))) throw new Error('备份包缺少笔记引用的附件。')
  return { tables: data.tables, attachments }
}
