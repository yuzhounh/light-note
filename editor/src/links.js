import Link from '@tiptap/extension-link'
import { combineTransactionSteps, findChildrenInRange, getChangedRanges, markPasteRule } from '@tiptap/core'
import { Fragment, Slice } from '@tiptap/pm/model'
import { Plugin } from '@tiptap/pm/state'
import { closeHistory } from '@tiptap/pm/history'
import { find } from 'linkifyjs'

const EXCLUDE = 'lightnote.link.exclude'
// Chinese sentence punctuation separates prose from a URL. Keep offsets unchanged.
const proseText = text => text.replace(/[，。；！？、：‘’“”《》【】（）]/g, ' ')
const emailAddress = /^[^\s@:/?<>]+@[^\s@:/?<>]+\.[^\s@:/?<>]+$/
const autoCandidate = text => /^(?:https?:\/\/|www\.)/i.test(text) || emailAddress.test(text) || /^mailto:/i.test(text)

export function normalizeLink(value) {
  let href = String(value || '').trim()
  if (/^www\./i.test(href)) href = `https://${href}`
  else if (emailAddress.test(href)) href = `mailto:${href}`
  if (/[\s\u0000-\u001f\u007f]/.test(href)) return null
  try {
    const url = new URL(href)
    if (['http:', 'https:'].includes(url.protocol)) return url.hostname ? href : null
    if (url.protocol === 'mailto:' && emailAddress.test(decodeURIComponent(url.pathname))) return href
  } catch { /* Invalid or relative addresses are not links. */ }
  return null
}

export function findAutoLinks(text) {
  return find(proseText(text), { defaultProtocol: 'https' })
    .filter(link => autoCandidate(link.value) && normalizeLink(link.href))
}

export function excludeAutoLink(tr, from, to) {
  return tr.setMeta('preventAutolink', true).setMeta(EXCLUDE, [{ from, to }])
}

export function pastePlainText(view, value) {
  const { schema, selection } = view.state
  const paragraphs = value.replace(/\r\n?/g, '\n').split('\n').map(line =>
    schema.nodes.paragraph.create(null, line ? schema.text(line) : null))
  const tr = closeHistory(view.state.tr).replaceSelection(new Slice(Fragment.fromArray(paragraphs), 1, 1))
  // Bypass paste rules as well as autolinking, including text ending in a space/newline.
  excludeAutoLink(tr, selection.from, tr.selection.to)
  view.dispatch(tr.scrollIntoView())
  return true
}

export const NoteLink = Link.extend({
  inclusive: false,
  addPasteRules() {
    return [markPasteRule({
      type: this.type,
      find: text => findAutoLinks(text).map(link => ({ text: link.value, index: link.start, data: { href: link.href } })),
      getAttributes: match => ({ href: match.data.href }),
    })]
  },
  addProseMirrorPlugins() {
    return this.parent().map(plugin => {
      if (!plugin.key.startsWith('autolink$')) return plugin
      // Keep the upstream autolinker. Adapt punctuation and explicitly removed/plain-text ranges
      // without rescanning or rewriting saved notes, other paragraphs, code or formulas.
      const type = this.type
      let guarded
      guarded = new Plugin({
        ...plugin.spec,
        state: {
          init: () => [],
          apply(tr, previous) {
            const ranges = previous.map(range => ({
              ...range, from: tr.mapping.map(range.from, 1), to: tr.mapping.map(range.to, -1),
            })).filter(range => range.from < range.to && tr.doc.textBetween(range.from, range.to) === range.text)
            for (const range of tr.getMeta(EXCLUDE) || []) {
              if (range.from < range.to) ranges.push({ ...range, text: tr.doc.textBetween(range.from, range.to) })
            }
            return ranges
          },
        },
        appendTransaction(transactions, oldState, newState) {
          if (!transactions.some(tr => tr.docChanged) || transactions.some(tr => tr.getMeta('preventAutolink')) || oldState.doc.eq(newState.doc)) return
          const excluded = guarded.getState(newState)
          const tr = newState.tr
          const allowed = (from, to) => !excluded.some(range => from < range.to && to > range.from)
            && !newState.doc.rangeHasMark(from, to, newState.schema.marks.code)
            && !tr.doc.rangeHasMark(from, to, type)
            && newState.doc.resolve(from).parent.type.allowsMarkType(type)
          const add = (from, to, href) => {
            if (from < to && allowed(from, to)) tr.addMark(from, to, type.create({ href }))
          }
          const upstream = plugin.spec.appendTransaction.call(plugin, transactions, oldState, newState)
          for (const step of upstream?.steps || []) {
            const value = newState.doc.textBetween(step.from, step.to)
            for (const link of findAutoLinks(value)) add(step.from + link.start, step.from + link.end, link.href)
          }
          // Upstream deliberately rejects a token followed by punctuation. Recognize completed
          // tokens with the same Linkify parser, retaining balanced parentheses within URLs.
          const changes = getChangedRanges(combineTransactionSteps(oldState.doc, transactions))
          for (const { newRange } of changes) {
            for (const { node, pos } of findChildrenInRange(newState.doc, newRange, node => node.isTextblock)) {
              if (!node.type.allowsMarkType(type)) continue
              const end = Math.min(newRange.to, pos + node.nodeSize - 1)
              const text = newState.doc.textBetween(pos + 1, end, undefined, ' ')
              const endedBlock = newRange.to >= pos + node.nodeSize
              if (!endedBlock && !/\s$/.test(text)) continue
              for (const link of findAutoLinks(text)) {
                const from = pos + 1 + link.start, to = pos + 1 + link.end
                // Only the completed token next to the edit; never unrelated existing text.
                const suffix = text.slice(link.end)
                if (/^[\s.,;!?，。；！？、)\]）】]*$/.test(suffix)
                  && (to >= newRange.from || /^[\s.,;!?，。；！？、)\]）】]*$/.test(newState.doc.textBetween(to, newRange.from)))) add(from, to, link.href)
              }
            }
          }
          return tr.steps.length ? tr : undefined
        },
      })
      return guarded
    })
  },
}).configure({
  autolink: true,
  openOnClick: false,
  linkOnPaste: false,
  defaultProtocol: 'https',
  shouldAutoLink: autoCandidate,
  isAllowedUri: value => Boolean(normalizeLink(value)),
  HTMLAttributes: { target: '_blank', rel: 'noopener noreferrer', title: '按住 Ctrl 并单击打开链接' },
})
