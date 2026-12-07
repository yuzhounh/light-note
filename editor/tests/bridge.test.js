import { test } from 'node:test'
import assert from 'node:assert/strict'
import { JSDOM, VirtualConsole } from 'jsdom'
import { build } from 'vite'

// Exercise the real React editor and WebView bridge, including its initially disabled state.
const bundle = await build({
  logLevel: 'silent',
  define: { 'process.env.NODE_ENV': '"production"' },
  build: {
    write: false,
    lib: { entry: 'src/main.jsx', name: 'LightNoteTest', formats: ['iife'] },
  },
})
const code = (Array.isArray(bundle) ? bundle : [bundle]).flatMap(result => result.output).find(item => item.type === 'chunk').code
const delay = ms => new Promise(resolve => setTimeout(resolve, ms))

async function openEditor(t) {
  const errors = []
  const virtualConsole = new VirtualConsole()
  virtualConsole.on('jsdomError', error => errors.push(error.message))
  virtualConsole.on('error', error => errors.push(String(error)))
  const dom = new JSDOM('<!doctype html><html><body><div id="root"></div></body></html>', {
    pretendToBeVisual: true, runScripts: 'outside-only', url: 'https://lightnote.editor/', virtualConsole,
  })
  t.after(() => { dom.window.close(); assert.deepEqual(errors, []) })
  const { window } = dom
  window.matchMedia = () => ({ matches: false, addEventListener() {} })
  const emptyRect = () => ({ top: 0, left: 0, right: 0, bottom: 0, width: 0, height: 0, x: 0, y: 0 })
  window.Range.prototype.getBoundingClientRect = emptyRect
  window.Range.prototype.getClientRects = () => []
  window.Element.prototype.getClientRects = () => []
  window.document.elementFromPoint = () => null
  const events = new window.EventTarget()
  const messages = []
  window.chrome = { webview: {
    postMessage: message => messages.push(message),
    addEventListener: (...args) => events.addEventListener(...args),
    removeEventListener: (...args) => events.removeEventListener(...args),
  } }
  window.eval(code)
  for (let attempt = 0; attempt < 100 && !messages.some(m => m.type === 'editor.ready'); attempt++) await delay(10)
  assert.ok(messages.some(m => m.type === 'editor.ready'))
  const send = (type, payload) => events.dispatchEvent(new window.MessageEvent('message', { data: { type, payload } }))
  const load = async (html, id = 'note-1', readOnly = false) => {
    send('note.load', { id, title: '测试笔记', html, readOnly })
    await delay(30)
    return window.document.querySelector('.tiptap').editor
  }
  return { window, messages, send, load }
}

function requestContext(app, editor, selector, position) {
  editor.view.posAtCoords = () => ({ pos: position, inside: -1 })
  const target = editor.view.dom.querySelector(selector) || editor.view.dom
  target.dispatchEvent(new app.window.MouseEvent('mousedown', { button: 2, bubbles: true, clientX: 10, clientY: 10 }))
  target.dispatchEvent(new app.window.MouseEvent('contextmenu', { button: 2, bubbles: true, clientX: 10, clientY: 10 }))
  return app.window.lightNoteEditor.contextMenu.read()
}

test('the WebView reports pending body revisions before serializing their snapshot', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>Before</p>')
  assert.equal(app.messages.find(message => message.type === 'editor.ready').payload.pendingEdits, true)
  assert.equal(app.window.lightNoteEditor.getSnapshot(), null)
  assert.equal(app.messages.filter(message => message.type === 'note.editPending').length, 0)
  editor.commands.insertContent('A')
  editor.commands.insertContent('B')
  const pending = app.messages.filter(message => message.type === 'note.editPending')
  assert.equal(pending.length, 1)
  assert.deepEqual(Object.keys(pending[0].payload), ['revision'])
  const snapshot = app.window.lightNoteEditor.getSnapshot()
  assert.ok(snapshot.revision > pending[0].payload.revision)
  assert.match(snapshot.text, /AB/)
  assert.equal(app.window.lightNoteEditor.getSnapshot(), null)
  editor.commands.insertContent('C')
  assert.ok(app.messages.findLast(message => message.type === 'note.editPending').payload.revision > snapshot.revision)
})

test('file cards persist metadata, open through the host, provide file actions and undo removal', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>before</p>')
  assert.equal(editor.schema.nodes.doc.contentMatch.defaultType.name, 'paragraph')
  editor.commands.setTextSelection(7)
  const file = { id: 'synthetic-file', src: 'https://lightnote.attachments/ab/file.csv', name: '原始报告.csv', mimeType: 'text/csv', size: 123 }
  app.send('file.created', { noteId: 'note-1', file })
  await delay(20)
  const saved = app.window.lightNoteEditor.getSnapshot()
  assert.equal(editor.view.dom.querySelector('.file-attachment').textContent.includes(file.name), true)
  assert.equal(editor.getText().includes(file.name), true)
  const open = new app.window.MouseEvent('click', { button: 0, cancelable: true })
  Object.defineProperty(open, 'target', { value: editor.view.dom.querySelector('.file-attachment') })
  editor.options.editorProps.handleClick(editor.view, 0, open)
  assert.equal(app.messages.findLast(message => message.type === 'file.open').payload.id, file.id)
  let position
  editor.state.doc.descendants((node, pos) => { if (node.type.name === 'fileAttachment') position = pos })
  const context = requestContext(app, editor, '.file-attachment', position)
  assert.equal(context.fileId, file.id)
  assert.ok(context.items.find(item => item.id === 'file.save'))
  assert.ok(app.window.lightNoteEditor.contextMenu.run(context.id, 'object.delete'))
  assert.equal(Boolean(editor.view.dom.querySelector('.file-attachment')), false)
  editor.commands.undo()
  assert.equal(editor.view.dom.querySelector('.file-attachment')?.getAttribute('data-id'), file.id)
  await app.load('<p>other</p>', 'other')
  app.send('file.created', { noteId: 'note-1', file })
  assert.equal(Boolean(editor.view.dom.querySelector('.file-attachment')), false)
  await app.load(saved.html, 'reopened')
  assert.equal(editor.getJSON().content.find(node => node.type === 'fileAttachment').attrs.name, file.name)
})

test('working copies retain colors, paragraph layout, spaces and explicit table column widths', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p style="text-align:right;line-height:1.7;margin-top:12px"><span style="color:#123456;font-size:18px">保留  空格</span></p>' +
    '<table style="width:300px;border:2px solid red"><colgroup><col width="120"><col width="180"></colgroup><tbody><tr><td style="background-color:#ffff00"><p>A</p></td><td><p>B</p></td></tr></tbody></table>')
  await delay(30)
  const first = editor.view.dom.querySelector('p')
  assert.equal(first.style.textAlign, 'right')
  assert.equal(first.style.lineHeight, '1.7')
  assert.equal(first.querySelector('span').style.color, 'rgb(18, 52, 86)')
  assert.equal(first.textContent, '保留  空格')
  const table = editor.getJSON().content.find(node => node.type === 'table')
  assert.deepEqual(Array.from(table.content[0].content[0].attrs.colwidth), [120])
  assert.deepEqual(Array.from(table.content[0].content[1].attrs.colwidth), [180])
  assert.equal(editor.view.dom.querySelector('table').style.borderTopWidth, '2px')
  const saved = editor.getHTML()
  await app.load('<p>other</p>', 'other')
  await app.load(saved, 'reopened')
  assert.equal(editor.view.dom.querySelector('p').style.textAlign, 'right')
  assert.equal(editor.view.dom.querySelector('p').textContent, '保留  空格')
  assert.equal(editor.getHTML(), saved)
})

test('opening and initializing table layout alone never reports an edit or changes source text', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<table><tbody><tr><td><p>https://example.com </p></td><td><p>原始内容</p></td></tr></tbody></table>')
  await delay(250)
  assert.equal(app.messages.some(message => message.type === 'note.changed'), false)
  assert.equal(app.window.lightNoteEditor.getSnapshot(), null)
  assert.equal(Boolean(editor.view.dom.querySelector('a')), false)
  assert.ok(editor.getJSON().content[0].content[0].content[0].attrs.colwidth)
  editor.commands.insertContent('实际编辑')
  assert.ok(app.window.lightNoteEditor.getSnapshot())
})

function typeText(editor, value) {
  for (const text of value) {
    const { from, to } = editor.state.selection
    if (!editor.view.someProp('handleTextInput', handler => handler(editor.view, from, to, text)))
      editor.view.dispatch(editor.state.tr.insertText(text, from, to))
  }
}

function pasteText(app, editor, text, plain = false) {
  if (plain) editor.view.dom.dispatchEvent(new app.window.KeyboardEvent('keydown', {
    key: 'v', code: 'KeyV', ctrlKey: true, shiftKey: true, bubbles: true,
  }))
  const event = new app.window.Event('paste', { bubbles: true, cancelable: true })
  event.clipboardData = { items: [], getData: type => type === 'text/plain' ? text : '' }
  editor.view.dom.dispatchEvent(event)
}

test('typing URLs and emails links only the completed token and leaves subsequent prose plain', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p></p>')
  for (const [i, address, href] of [
    [0, 'https://myaccount.google.com/security-checkup/1', 'https://myaccount.google.com/security-checkup/1'],
    [1, 'www.example.com', 'https://www.example.com'],
    [2, 'jxbaby2026@gmail.com', 'mailto:jxbaby2026@gmail.com'],
  ]) {
    await app.load('<p></p>', `typing-${i}`)
    typeText(editor, '参考 ' + address)
    assert.equal(editor.view.dom.querySelector('a'), null)
    typeText(editor, ' 后续')
    const link = editor.view.dom.querySelector('a')
    assert.equal(link?.getAttribute('href'), href)
    assert.equal(link.textContent, address)
    assert.equal(editor.getText(), '参考 ' + address + ' 后续')
  }
})

test('Enter, Chinese punctuation and balanced URL parentheses produce exact link boundaries', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p></p>')
  for (const [i, value, label] of [
    [0, 'https://example.com， ', 'https://example.com'],
    [1, 'https://example.com。 ', 'https://example.com'],
    [2, 'https://example.com/test_(123) ', 'https://example.com/test_(123)'],
    [3, '(https://example.com) ', 'https://example.com'],
    [4, 'https://example.com, ', 'https://example.com'],
  ]) {
    await app.load('<p></p>', `punctuation-${i}`)
    typeText(editor, value)
    assert.equal(editor.view.dom.querySelector('a')?.textContent, label, value)
    assert.equal(editor.view.dom.querySelector('a')?.getAttribute('href'), label)
  }
  await app.load('<p></p>', 'enter-link')
  typeText(editor, 'https://example.org')
  editor.view.dom.dispatchEvent(new app.window.KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true, cancelable: true }))
  assert.equal(editor.view.dom.querySelector('a')?.textContent, 'https://example.org')
  typeText(editor, 'new paragraph')
  assert.equal(editor.state.doc.child(1).textContent, 'new paragraph')
  assert.equal(editor.view.dom.querySelectorAll('a').length, 1)
})

test('ordinary paste links multiple URLs and emails, retains punctuation and undoes in one step', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>开始 </p>')
  editor.commands.setTextSelection(4)
  const original = editor.getHTML()
  pasteText(app, editor, 'https://example.com，说明\nwww.example.org\njxbaby2026@gmail.com')
  assert.deepEqual([...editor.view.dom.querySelectorAll('a')].map(a => a.getAttribute('href')),
    ['https://example.com', 'https://www.example.org', 'mailto:jxbaby2026@gmail.com'])
  assert.match(editor.getText(), /，说明/)
  const pasted = editor.getHTML()
  assert.ok(editor.commands.undo())
  assert.equal(editor.getHTML(), original)
  assert.ok(editor.commands.redo())
  assert.equal(editor.getHTML(), pasted)
})

test('plain paste via shortcut or menu never links and removing a link survives more spaces', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p></p>')
  pasteText(app, editor, 'https://example.com \njxbaby2026@gmail.com ', true)
  assert.equal(editor.view.dom.querySelector('a'), null)
  typeText(editor, ' ')
  assert.equal(editor.view.dom.querySelector('a'), null)
  await app.load('<p></p>', 'menu-plain')
  let context = requestContext(app, editor, 'p', 1)
  app.window.lightNoteEditor.contextMenu.run(context.id, 'paste.plain', 'https://example.com ')
  typeText(editor, ' ')
  assert.equal(editor.view.dom.querySelector('a'), null)
  await app.load('<p><a href="https://example.com">https://example.com</a></p>', 'remove-link')
  context = requestContext(app, editor, 'a', 5)
  assert.ok(app.window.lightNoteEditor.contextMenu.run(context.id, 'link.remove'))
  editor.commands.setTextSelection(editor.state.doc.content.size - 1)
  typeText(editor, '  ')
  assert.equal(editor.view.dom.querySelector('a'), null)
})

test('links can be added to formatted selections or inserted at the caret and survive reopening', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p><strong>安全检查</strong> 后续</p>')
  editor.commands.setTextSelection({ from: 1, to: 5 })
  let context = requestContext(app, editor, 'strong', 2)
  const bridge = app.window.lightNoteEditor.contextMenu
  assert.equal(context.selectedText, '安全检查')
  assert.equal(context.items.find(item => item.id === 'link.add').shortcut, 'Ctrl+K')
  assert.ok(bridge.run(context.id, 'link.add', { href: 'https://example.com' }))
  assert.equal(editor.view.dom.querySelector('a').textContent, '安全检查')
  assert.equal(editor.view.dom.querySelector('strong').textContent, '安全检查')
  assert.ok(editor.commands.undo())
  assert.equal(editor.view.dom.querySelector('a'), null)
  await app.load('<p></p>', 'insert-link')
  context = requestContext(app, editor, 'p', 1)
  assert.ok(bridge.run(context.id, 'link.add', { href: 'mailto:jxbaby2026@gmail.com', text: '联系我' }))
  typeText(editor, ' 后续')
  const saved = app.window.lightNoteEditor.getSnapshot()
  assert.equal(editor.view.dom.querySelector('a').textContent, '联系我')
  assert.match(JSON.stringify(saved.json), /mailto:jxbaby2026@gmail.com/)
  await app.load('<p>other</p>', 'other')
  await app.load(saved.html, 'insert-link')
  assert.equal(editor.view.dom.querySelector('a')?.getAttribute('href'), 'mailto:jxbaby2026@gmail.com')
  assert.equal(editor.getText(), '联系我 后续')
  context = requestContext(app, editor, 'p', editor.state.doc.content.size - 1)
  assert.ok(bridge.run(context.id, 'link.add', { href: 'www.example.org' }))
  assert.equal(editor.view.dom.querySelectorAll('a')[1]?.textContent, 'https://www.example.org')
  await app.load('<p></p>', 'default-email-label')
  context = requestContext(app, editor, 'p', 1)
  assert.ok(bridge.run(context.id, 'link.add', { href: 'mailto:jxbaby2026@gmail.com' }))
  assert.equal(editor.view.dom.querySelector('a').textContent, 'jxbaby2026@gmail.com')
})

test('Ctrl+K requests add or edit with a stable selection; stale and read-only commands are rejected', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>plain <a href="https://example.com">label</a></p>')
  const shortcut = () => editor.view.dom.dispatchEvent(new app.window.KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true }))
  editor.commands.setTextSelection({ from: 1, to: 6 })
  shortcut()
  let context = app.messages.findLast(message => message.type === 'editor.linkDialog').payload
  assert.equal(context.selectedText, 'plain')
  assert.equal(context.link, undefined)
  editor.commands.setTextSelection(8)
  shortcut()
  context = app.messages.findLast(message => message.type === 'editor.linkDialog').payload
  assert.equal(context.link, 'https://example.com')
  assert.equal(app.window.lightNoteEditor.contextMenu.run(context.id, 'link.edit', 'javascript:alert(1)'), false)
  await app.load('<p>other</p>', 'other')
  assert.equal(app.window.lightNoteEditor.contextMenu.run(context.id, 'link.edit', 'https://example.org'), false)
  await app.load('<p>readonly</p>', 'readonly', true)
  context = requestContext(app, editor, 'p', 2)
  assert.equal(context.items.find(item => item.id === 'link.add').enabled, false)
  assert.equal(app.window.lightNoteEditor.contextMenu.run(context.id, 'link.add', { href: 'https://example.org' }), false)
})

test('filenames, code and math remain literal; disabled Markdown auto format still allows URL linking', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p></p>')
  typeText(editor, 'report.pdf test.py example.com ')
  assert.equal(editor.view.dom.querySelector('a'), null)
  await app.load('<pre><code></code></pre>', 'code')
  typeText(editor, 'https://example.com ')
  assert.equal(editor.view.dom.querySelector('a'), null)
  await app.load('<p><code>https://example.com</code></p>', 'inline-code')
  editor.commands.setTextSelection(8)
  typeText(editor, ' ')
  assert.equal(editor.view.dom.querySelector('a'), null)
  await app.load('<p><span data-type="inline-math" data-latex="https://example.com"></span></p>', 'math')
  assert.equal(editor.view.dom.querySelector('a'), null)
  await app.load('<p></p>', 'markdown-off')
  app.send('editor.settings', { markdownAutoFormat: false })
  typeText(editor, 'https://example.com ')
  assert.equal(editor.view.dom.querySelector('a')?.getAttribute('href'), 'https://example.com')
})

test('native context preserves a selected phrase and moves the caret for a click outside it', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>abcdef</p><p>second</p>')
  editor.commands.setTextSelection({ from: 2, to: 5 })
  let context = requestContext(app, editor, 'p', 3)
  assert.deepEqual({ from: editor.state.selection.from, to: editor.state.selection.to }, { from: 2, to: 5 })
  assert.equal(context.items.find(item => item.id === 'copy').enabled, true)
  context = requestContext(app, editor, 'p', 6)
  assert.equal(editor.state.selection.empty, true)
  assert.equal(editor.state.selection.from, 6)
  assert.equal(context.items.find(item => item.id === 'copy').enabled, false)
})

test('link menu changes only the clicked link, keeps its label, and supports undo', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>before <a href="https://example.com">label</a> after</p>')
  const context = requestContext(app, editor, 'a', 9)
  const bridge = app.window.lightNoteEditor.contextMenu
  assert.equal(context.link, 'https://example.com')
  assert.equal(bridge.run(context.id, 'link.edit', 'https://example.org/new'), true)
  assert.equal(editor.getText(), 'before label after')
  assert.match(editor.getHTML(), /href="https:\/\/example.org\/new"/)
  editor.commands.undo()
  assert.match(editor.getHTML(), /href="https:\/\/example.com"/)
  const next = requestContext(app, editor, 'a', 9)
  assert.equal(bridge.run(next.id, 'link.remove'), true)
  assert.equal(editor.view.dom.querySelector('a'), null)
  assert.equal(editor.getText(), 'before label after')
})

test('context plain paste stays literal, is undoable, and rejects a stale note or read-only edits', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>hello</p>')
  const context = requestContext(app, editor, 'p', 6)
  const bridge = app.window.lightNoteEditor.contextMenu
  assert.equal(bridge.run(context.id, 'paste.plain', '**literal** $x^2$'), true)
  assert.equal(editor.getText(), 'hello**literal** $x^2$')
  assert.equal(editor.getHTML().includes('<strong>'), false)
  editor.commands.undo()
  assert.equal(editor.getText(), 'hello')
  await app.load('<p>other note</p>', 'other')
  assert.equal(bridge.run(context.id, 'paste.plain', 'wrong note'), false)
  await app.load('<p>read only</p>', 'readonly', true)
  const readOnly = requestContext(app, editor, 'p', 2)
  assert.equal(readOnly.items.find(item => item.id === 'paste').enabled, false)
  assert.equal(bridge.run(readOnly.id, 'paste.plain', 'forbidden'), false)
  assert.equal(editor.getText(), 'read only')
})

test('image, formula and table context commands target their objects and remain undoable', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<img src="https://lightnote.attachments/test.png" data-image-base-width="800"><p>after</p>')
  let context = requestContext(app, editor, '.resizable-image-wrapper', 0)
  const bridge = app.window.lightNoteEditor.contextMenu
  assert.equal(context.imageSrc, 'https://lightnote.attachments/test.png')
  assert.equal(bridge.run(context.id, 'image.size.50%'), true)
  assert.equal(editor.getJSON().content[0].attrs.width, '540px')
  editor.commands.undo()
  context = requestContext(app, editor, '.resizable-image-wrapper', 0)
  assert.equal(bridge.run(context.id, 'object.delete'), true)
  assert.equal(editor.getText(), 'after')
  editor.commands.undo()
  await app.load('<p><span data-type="inline-math" data-latex="x^2"></span></p>', 'math-context')
  context = requestContext(app, editor, '[data-type="inline-math"]', 1)
  assert.equal(context.latex, 'x^2')
  assert.equal(context.items.some(item => item.id === 'math.edit'), true)
  await app.load('<table><tr><td><p>A</p></td><td><p>B</p></td></tr></table>', 'table-context')
  context = requestContext(app, editor, 'td p', 4)
  assert.equal(context.items.some(item => item.label === '表格操作'), true)
  assert.equal(bridge.run(context.id, 'addRowAfter'), true)
  assert.equal(editor.getJSON().content[0].content.length, 2)
  editor.commands.undo()
  assert.equal(editor.getJSON().content[0].content.length, 1)
})

test('Ctrl plus left click opens externally while ordinary clicks edit and key release clears the cursor', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p><a href="https://example.com">link</a></p>')
  const opened = []
  app.window.open = url => opened.push(url)
  const anchor = editor.view.dom.querySelector('a')
  const click = (button, ctrlKey) => {
    const event = new app.window.MouseEvent('click', { button, ctrlKey, cancelable: true })
    Object.defineProperty(event, 'target', { value: anchor })
    return editor.options.editorProps.handleClick(editor.view, 1, event)
  }
  assert.equal(click(0, false), false)
  assert.equal(click(0, true), true)
  assert.equal(click(2, true), false)
  assert.deepEqual(opened, ['https://example.com/'])
  app.window.dispatchEvent(new app.window.KeyboardEvent('keydown', { key: 'Control', ctrlKey: true }))
  assert.equal(editor.view.dom.classList.contains('ctrl-link-open'), true)
  app.window.dispatchEvent(new app.window.KeyboardEvent('keyup', { key: 'Control', ctrlKey: false }))
  assert.equal(editor.view.dom.classList.contains('ctrl-link-open'), false)
  app.window.dispatchEvent(new app.window.KeyboardEvent('keydown', { key: 'Control', ctrlKey: true }))
  app.window.dispatchEvent(new app.window.Event('blur'))
  assert.equal(editor.view.dom.classList.contains('ctrl-link-open'), false)
})

test('a note containing images permits Enter, text editing, undo and redo after reload', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>2026-10-11 22:40:12</p><img src="https://lightnote.attachments/test.png">')
  assert.equal(editor.isEditable, true)
  editor.commands.setTextSelection(editor.state.doc.child(0).nodeSize - 1)
  const blocks = editor.state.doc.childCount
  const event = new app.window.KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true, cancelable: true })
  editor.view.dom.dispatchEvent(event)
  assert.equal(editor.state.doc.childCount, blocks + 1)
  editor.commands.insertContent('新增文字')
  await delay(250)
  const saved = app.messages.findLast(m => m.type === 'note.changed')?.payload
  assert.match(saved?.html || '', /<p>新增文字<\/p>/)
  await app.load(saved.html)
  assert.equal(editor.isEditable, true)
  assert.ok(editor.commands.undo())
  assert.ok(editor.commands.redo())
  assert.match(editor.getHTML(), /新增文字/)
})

test('image preset and manual widths survive snapshots and reopening', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>图片</p><img src="https://lightnote.attachments/test.png" data-attachment-id="test" width="100%">')
  editor.commands.setNodeSelection(editor.state.doc.child(0).nodeSize)
  await delay(30)
  app.window.document.querySelector('[title="75% 默认宽度"]').click()
  await delay(250)
  assert.equal(editor.getJSON().content.find(n => n.type === 'image').attrs.width, '810px')
  const saved = app.messages.findLast(m => m.type === 'note.changed')?.payload
  assert.match(saved?.html || '', /width="810px"/)
  assert.match(saved.html, /data-image-base-width="1080"/)
  await app.load('<p>其他</p>', 'note-2')
  await app.load(saved.html)
  assert.equal(editor.getJSON().content.find(n => n.type === 'image').attrs.width, '810px')
  editor.commands.setNodeSelection(editor.state.doc.child(0).nodeSize)
  await delay(30)
  app.window.document.querySelector('[title="50% 默认宽度"]').click()
  assert.equal(editor.getJSON().content.find(n => n.type === 'image').attrs.width, '540px')
  const wrapper = app.window.document.querySelector('.resizable-image-wrapper')
  Object.defineProperty(wrapper, 'offsetWidth', { value: 300 })
  Object.defineProperty(wrapper.parentElement, 'offsetWidth', { value: 900 })
  const mouse = (target, type, clientX) => target.dispatchEvent(new app.window.MouseEvent(type, { clientX, bubbles: true, cancelable: true }))
  mouse(app.window.document.querySelector('.resizable-image-handle'), 'mousedown', 100)
  mouse(app.window, 'mousemove', 127)
  mouse(app.window, 'mouseup', 127)
  const manual = app.window.lightNoteEditor.getSnapshot()
  assert.match(manual?.html || '', /width="327px"/)
  await app.load('<p>其他</p>', 'note-2')
  await app.load(manual.html)
  assert.equal(editor.getJSON().content.find(n => n.type === 'image').attrs.width, '327px')
})

test('reopened old defaults use 1080 or 360 while manually chosen widths remain unchanged', async t => {
  const app = await openEditor(t)
  await app.load('<p>已有图片</p>' + [
    '<img src="https://lightnote.attachments/wide.png" width="720px" data-image-base-width="720" data-image-width-preset="100%" data-image-pixel-width="2160" data-image-pixel-height="1080">',
    '<img src="https://lightnote.attachments/phone.png" width="360px" data-image-base-width="360" data-image-width-preset="100%" data-image-pixel-width="1080" data-image-pixel-height="2400">',
    '<img src="https://lightnote.attachments/adjusted.png" width="540px" data-image-base-width="720" data-image-width-preset="75%">',
    '<img src="https://lightnote.attachments/dragged.png" width="327px">',
    '<img src="https://lightnote.attachments/manual.png" width="720px" data-image-base-width="720" data-image-width-preset="100%" data-image-width-mode="manual">',
  ].join(''))
  const widths = [...app.window.document.querySelectorAll('.resizable-image-wrapper')].map(element => element.style.width)
  assert.deepEqual(widths, ['1080px', '360px', '540px', '327px', '720px'])
})

test('table controls work with and without images in the note', async t => {
  const app = await openEditor(t)
  const table = '<table><tbody><tr><th><p>列名</p></th></tr><tr><td><p>内容</p></td></tr></tbody></table>'
  for (const [index, image] of ['', '<img src="https://lightnote.attachments/test.png">'].entries()) {
    const editor = await app.load(table + image, `table-${index}`)
    editor.commands.setTextSelection(4)
    await delay(30)
    const buttons = [...app.window.document.querySelectorAll('.table-bar button')]
    assert.ok(buttons.length)
    buttons.find(button => button.textContent === '下方加行').click()
    assert.equal(editor.getJSON().content[0].content.length, 3)
    await delay(220)
    assert.match(app.messages.findLast(m => m.type === 'note.changed').payload.html, /<table/)
  }
})

test('source recording works once per paste, including notes with multiple images', async t => {
  const app = await openEditor(t)
  const images = '<img src="https://lightnote.attachments/test.png">'.repeat(2)
  for (const [index, image] of ['', images].entries()) {
    const editor = await app.load('<p>正文</p>' + image, `paste-${index}`)
    app.send('editor.settings', { recordPasteSource: true })
    editor.commands.setTextSelection(3)
    const event = new app.window.Event('paste', { bubbles: true, cancelable: true })
    event.clipboardData = { items: [], getData: type => type === 'text/plain' ? '外部内容' : '' }
    const before = app.messages.filter(m => m.type === 'clipboard.source.request').length
    editor.view.dom.dispatchEvent(event)
    await delay(20)
    const requests = app.messages.filter(m => m.type === 'clipboard.source.request')
    assert.equal(requests.length, before + 1)
    app.send('clipboard.source', { requestId: requests.at(-1).payload.requestId, label: '测试来源' })
    assert.match(editor.getText(), /外部内容/)
    assert.match(editor.getText(), /测试来源/)
  }
})

test('normal notes stay editable when reopening after trash or clearing the editor', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>已删除</p>', 'trash', true)
  assert.equal(editor.isEditable, false)
  await app.load('<p>正常笔记</p>')
  assert.equal(editor.isEditable, true)
  app.send('editor.clear')
  await delay(30)
  assert.equal(editor.isEditable, false)
  await app.load('<p>正常笔记</p>')
  assert.equal(editor.isEditable, true)
  editor.commands.insertContent('可修改')
  assert.match(app.window.lightNoteEditor.getSnapshot().text, /可修改/)
})

test('formula dialogs and deleting images leave ordinary text editable', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>正文 <span data-type="inline-math" data-latex="E=mc^2"></span> 文字</p><img src="https://lightnote.attachments/test.png">')
  app.window.document.querySelector('[data-type="inline-math"]').click()
  await delay(30)
  assert.equal(app.window.document.querySelector('textarea').value, 'E=mc^2')
  app.window.document.querySelector('.math-modal-btn-primary').click()
  await delay(30)
  editor.commands.insertContent('公式后可输入')
  assert.match(editor.getHTML(), /data-latex="E=mc\^2"/)
  assert.match(editor.getText(), /公式后可输入/)
  let imagePos
  editor.state.doc.descendants((node, pos) => { if (node.type.name === 'image') imagePos = pos })
  editor.commands.setNodeSelection(imagePos)
  await delay(30)
  app.window.document.querySelector('[title="删除图片"]').click()
  await delay(30)
  editor.commands.focus('end')
  editor.commands.insertContent('删除图片后可输入')
  assert.equal(editor.getJSON().content.some(n => n.type === 'image'), false)
  assert.match(app.window.lightNoteEditor.getSnapshot().text, /删除图片后可输入/)
})

test('late clipboard-source replies cannot modify the next note', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>第一篇</p>')
  app.send('editor.settings', { recordPasteSource: true })
  const event = new app.window.Event('paste', { bubbles: true, cancelable: true })
  event.clipboardData = { items: [], getData: type => type === 'text/plain' ? '粘贴文字' : '' }
  editor.view.dom.dispatchEvent(event)
  const request = app.messages.findLast(m => m.type === 'clipboard.source.request')
  await app.load('<p>第二篇</p>', 'note-2')
  app.send('clipboard.source', { requestId: request.payload.requestId, label: '迟到的来源' })
  assert.equal(editor.getHTML(), '<p>第二篇</p>')
})

test('Enter and Backspace work in plain notes before and after image insertion', async t => {
  const app = await openEditor(t)
  const editor = await app.load('<p>第一行</p><p>第二行</p>')
  editor.commands.setTextSelection(editor.state.doc.child(0).nodeSize + 1)
  editor.view.dom.dispatchEvent(new app.window.KeyboardEvent('keydown', { key: 'Backspace', code: 'Backspace', keyCode: 8, bubbles: true, cancelable: true }))
  assert.equal(editor.getText(), '第一行第二行')
  editor.commands.setTextSelection(4)
  editor.view.dom.dispatchEvent(new app.window.KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, bubbles: true, cancelable: true }))
  assert.equal(editor.getHTML(), '<p>第一行</p><p>第二行</p>')
  editor.commands.setImage({ src: 'https://lightnote.attachments/test.png' })
  await delay(30)
  editor.commands.focus('end')
  editor.commands.insertContent('图片后正文')
  assert.match(app.window.lightNoteEditor.getSnapshot().text, /图片后正文/)
})
