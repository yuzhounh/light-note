import createDOMPurify from 'dompurify'

const previewOptions = {
  RETURN_DOM_FRAGMENT: true,
  ALLOWED_TAGS: [
    'a', 'b', 'blockquote', 'br', 'code', 'del', 'div', 'em',
    'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'hr', 'i', 'img',
    'li', 'mark', 'ol', 'p', 'pre', 's', 'span', 'strong', 'sub', 'sup',
    'table', 'tbody', 'td', 'th', 'thead', 'tr', 'u', 'ul',
  ],
  ALLOWED_ATTR: ['alt', 'colspan', 'height', 'href', 'rowspan', 'src', 'start', 'title', 'width'],
  ALLOW_DATA_ATTR: false,
  ALLOW_ARIA_ATTR: false,
}

export function renderHistoryPreview(element, html) {
  const purifier = createDOMPurify(element.ownerDocument.defaultView)
  const fragment = purifier.isSupported ? purifier.sanitize(html || '', previewOptions) : null
  element.replaceChildren(...(fragment ? [fragment] : []))
}
