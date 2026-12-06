import { db } from '../db/database.js'
import { downloadImageBlob } from './imageDownload.js'
import { ATTACHMENT_URL_PREFIX } from './attachmentPaths.js'

const scopes = new Map()
const scopeKey = (database, owner) => JSON.stringify([database.name, owner])

function releaseScope(key) {
  const scope = scopes.get(key)
  if (!scope) return
  scopes.delete(key)
  for (const url of scope.urls.values()) URL.revokeObjectURL(url)
}

export function releaseImageUrls() {
  for (const key of scopes.keys()) releaseScope(key)
}

function cacheTables(database) {
  return database === db ? [db.image_cache] : [database.image_cache, db.image_cache]
}

export async function getCachedImageBlob(src, owner, database = db) {
  if (!owner || !src?.startsWith(ATTACHMENT_URL_PREFIX)) return null
  for (const table of cacheTables(database)) {
    const cached = await table.get(`${owner}:${src}`)
    if (cached?.owner_uid === owner && cached.blob) return cached.blob
  }
  return null
}

export async function getImageCacheUsage(owner, database = db) {
  const usage = { count: 0, bytes: 0 }
  if (!owner) return usage
  for (const table of cacheTables(database)) {
    await table.where('owner_uid').equals(owner).each(record => {
      usage.count++
      usage.bytes += record.blob?.size || 0
    })
  }
  return usage
}

export async function clearImageCache(owner, database = db) {
  if (!owner) return
  releaseScope(scopeKey(database, owner))
  if (database !== db) releaseScope(scopeKey(db, owner))
  for (const table of cacheTables(database)) await table.where('owner_uid').equals(owner).delete()
}

export async function cachedImageUrl(src, owner, resolveDownloadUrl, database = db) {
  if (!owner || !src.startsWith(ATTACHMENT_URL_PREFIX)) return resolveDownloadUrl()
  const key = `${owner}:${src}`
  const scopeId = scopeKey(database, owner)
  if (!scopes.has(scopeId)) scopes.set(scopeId, { urls: new Map(), inFlight: new Map() })
  const scope = scopes.get(scopeId)
  const stillActive = () => scopes.get(scopeId) === scope
  if (scope.urls.has(key)) return scope.urls.get(key)
  if (scope.inFlight.has(key)) return scope.inFlight.get(key)

  const job = (async () => {
    let blob = await getCachedImageBlob(src, owner, database)
    let downloadUrl
    if (!blob) {
      downloadUrl = await resolveDownloadUrl()
      if (downloadUrl === src) return src
      blob = await downloadImageBlob(downloadUrl)
      // A full cache must not prevent an otherwise downloaded image from displaying.
      await database.transaction('rw', database.image_cache, async () => {
        if (stillActive()) await database.image_cache.put({ key, owner_uid: owner, src, blob, last_accessed: Date.now() })
      }).catch(error => console.warn('图片缓存未写入:', error.name))
    }
    // Clearing the cache or changing account also invalidates in-flight downloads.
    if (!stillActive()) return downloadUrl ?? resolveDownloadUrl()
    const url = URL.createObjectURL(blob)
    scope.urls.set(key, url)
    return url
  })()
  scope.inFlight.set(key, job)
  try { return await job } finally { scope.inFlight.delete(key) }
}
