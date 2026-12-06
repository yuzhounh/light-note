export const ATTACHMENT_URL_PREFIX = 'https://lightnote.attachments/'
const attachmentSource = /(?:\b(?:src|href)\s*=\s*["']?|"(?:src|href)"\s*:\s*")(https:\/\/lightnote\.attachments\/[^"'\s<>\\]+)/gi

export function normalizeAttachmentPath(path = '') {
  return (typeof path === 'string' ? path : '').trim().replace(/\\/g, '/').replace(/^\/+/, '')
}

export function attachmentPaths(records) {
  const paths = new Set()
  for (const record of records) {
    for (const source of [record.body_html, record.body_json]) {
      if (typeof source !== 'string') continue
      for (const match of source.matchAll(attachmentSource)) {
        const path = normalizeAttachmentPath(match[1].slice(ATTACHMENT_URL_PREFIX.length))
        if (path) paths.add(path)
      }
    }
  }
  return [...paths]
}

export function remapAttachments(record, paths) {
  const replace = source => typeof source === 'string' ? source.replace(attachmentSource, (match, url) => {
    const path = paths.get(normalizeAttachmentPath(url.slice(ATTACHMENT_URL_PREFIX.length)))
    return path ? match.replace(url, ATTACHMENT_URL_PREFIX + path) : match
  }) : source
  return { body_html: replace(record.body_html), body_json: replace(record.body_json) }
}

export async function findAttachmentCloudPath(attachments, src, uid) {
  const relativePath = normalizeAttachmentPath(src.slice(ATTACHMENT_URL_PREFIX.length))
  const attachment = await attachments.where('relative_path').equals(relativePath).first()
  if (attachment?.cloud_path) return attachment.cloud_path
  const filename = relativePath.split('/').pop()
  const sha256 = filename.split('.')[0]
  return `users/${uid}/attachments/${sha256}/${filename}`
}
