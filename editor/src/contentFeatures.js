import { Node, Extension, mergeAttributes } from '@tiptap/core'

const blockStyles = ['text-align', 'line-height', 'text-indent', 'margin-top', 'margin-bottom', 'margin-left', 'margin-right',
  'padding-top', 'padding-bottom', 'padding-left', 'padding-right', 'background-color', 'color', 'font-family', 'font-size',
  'border', 'border-top', 'border-bottom', 'border-left', 'border-right', 'border-collapse', 'vertical-align', 'white-space']

function preservedStyle(element) {
  return blockStyles.map(key => {
    const value = element.style.getPropertyValue(key)
    return value && !/url\s*\(|expression\s*\(/i.test(value) ? `${key}: ${value}` : ''
  }).filter(Boolean).join('; ')
}

export const LayoutPreservation = Extension.create({
  name: 'layoutPreservation',
  addGlobalAttributes() {
    return [{
      types: ['paragraph', 'heading', 'blockquote', 'bulletList', 'orderedList', 'listItem', 'codeBlock', 'table', 'tableRow', 'tableCell', 'tableHeader'],
      attributes: {
        preservedStyle: { default: null, parseHTML: element => preservedStyle(element) || null,
          renderHTML: attrs => attrs.preservedStyle ? { style: attrs.preservedStyle } : {} },
      },
    }]
  },
})

export const FileAttachment = Node.create({
  name: 'fileAttachment', group: 'block', atom: true, selectable: true, draggable: true,
  addAttributes() {
    return Object.fromEntries(['id', 'src', 'name', 'mimeType', 'size'].map(key => [key, {
      default: key === 'size' ? 0 : '',
      parseHTML: element => key === 'size' ? Number(element.getAttribute('data-size') || 0) : element.getAttribute(`data-${key.toLowerCase()}`) || '',
      renderHTML: attrs => ({ [`data-${key.toLowerCase()}`]: attrs[key] }),
    }]))
  },
  parseHTML: () => [{ tag: 'a[data-type="file-attachment"]', priority: 1100 }],
  renderText: ({ node }) => node.attrs.name || '附件',
  renderHTML({ node, HTMLAttributes }) {
    const href = /^https:\/\/lightnote\.attachments\//i.test(node.attrs.src) ? node.attrs.src : ''
    return ['a', mergeAttributes(HTMLAttributes, { 'data-type': 'file-attachment', class: 'file-attachment',
      href, download: node.attrs.name, contenteditable: 'false', title: '打开附件副本；修改请另存为' }),
    ['span', { class: 'file-attachment-name' }, node.attrs.name || '附件'],
    ['span', { class: 'file-attachment-size' }, ` ${(Number(node.attrs.size || 0) / 1024).toFixed(1)} KB`]]
  },
})

export function preserveCellWidths(Cell) {
  return Cell.extend({
    addAttributes() {
      return { ...this.parent?.(), colwidth: {
        default: null,
        parseHTML: element => {
          // Older Windows notes store widths in the colwidth attribute.
          const saved = element.getAttribute('data-colwidth') || element.getAttribute('colwidth')
          if (saved) return saved.split(',').map(Number)
          const pixels = value => /^\d+(?:\.\d+)?(?:px)?$/.test(value || '') ? Number.parseFloat(value) : null
          const span = element.colSpan || 1
          const own = pixels(element.style.width || element.getAttribute('width'))
          if (own && span === 1) return [own]
          const columns = [...(element.closest('table')?.querySelectorAll(':scope > colgroup > col') || [])]
            .flatMap(col => Array(col.span || 1).fill(pixels(col.style.width || col.getAttribute('width'))))
          const start = [...element.parentElement.children].slice(0, element.cellIndex).reduce((total, cell) => total + (cell.colSpan || 1), 0)
          const widths = columns.slice(start, start + span)
          return widths.length === span && widths.every(Boolean) ? widths : null
        },
        renderHTML: attrs => attrs.colwidth ? { 'data-colwidth': attrs.colwidth.join(',') } : {},
      } }
    },
  })
}
