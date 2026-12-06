import { asNoteSummary } from './noteIndex.js'
import { NOTE_PAGE_SIZE } from './notePages.js'

const sameScope = (a, b) => a?.currentNotebookId === b.currentNotebookId && a?.currentView === b.currentView
const sameQuery = (a, b) => sameScope(a, b) && a.searchQuery === b.searchQuery &&
  a.noteSort.by === b.noteSort.by && a.noteSort.descending === b.noteSort.descending

export function noteQuery(view) {
  return {
    notebookId: view.currentNotebookId, view: view.currentView, searchQuery: view.searchQuery,
    sortBy: view.noteSort.by, descending: view.noteSort.descending,
  }
}

export function createNoteListLoader({ repository, drafts, getView, getActiveNote, setNotes, setActiveNote, setHasMore }) {
  let request = 0
  let lastView
  let count = 0
  let nextCursor = null
  let loading = false

  const applyDraft = note => {
    const draft = drafts.get(note.id)
    return draft ? asNoteSummary(draft) : note
  }

  async function loadNotes(more = false) {
    const view = getView()
    if (more && (loading || !nextCursor || !sameQuery(lastView, view))) return
    const current = ++request
    const generation = drafts.generation
    loading = true
    const isCurrent = () => current === request && sameQuery(view, getView())
    try {
      const desired = !more && sameQuery(lastView, view) ? Math.max(count, NOTE_PAGE_SIZE) : NOTE_PAGE_SIZE
      const list = []
      let cursor = more ? nextCursor : null
      do {
        const page = await repository.getNotePage(noteQuery(view), cursor, Math.min(NOTE_PAGE_SIZE, desired - list.length))
        if (!isCurrent()) return
        list.push(...page.notes)
        cursor = page.nextCursor
      } while (cursor && list.length < desired)

      if (more) {
        count += list.length
        setNotes(previous => {
          const seen = new Set(previous.map(note => note.id))
          return [...previous, ...list.filter(note => !seen.has(note.id)).map(applyDraft)]
        })
      } else {
        const previous = getActiveNote()
        const kept = sameScope(lastView, view) ? list.find(note => note.id === previous?.id) : null
        const wanted = kept ?? (!getView().isMobile ? list[0] : null)
        const stored = wanted ? await repository.getNoteById(wanted.id) : null
        if (!isCurrent()) return
        if (drafts.generation !== generation) return loadNotes()
        count = list.length
        setNotes(() => list.map(applyDraft))
        setActiveNote(latest => {
          if (!isCurrent() || latest?.id !== previous?.id) return latest
          return wanted ? drafts.get(wanted.id) ?? stored ?? null : null
        })
      }
      lastView = view
      nextCursor = cursor
      setHasMore(Boolean(cursor))
    } finally {
      if (current === request) loading = false
    }
  }

  return loadNotes
}
