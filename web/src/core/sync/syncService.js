import { 
  getFirestore, 
  initializeFirestore,
  collection, 
  doc, 
  getDocsFromServer as getDocs,
  runTransaction,
  writeBatch,
  Timestamp, serverTimestamp,
  onSnapshot,
  query, where, orderBy, startAfter, limit, documentId, getDocFromServer,
} from 'firebase/firestore'
import { getStorage, ref, getDownloadURL, uploadBytes } from 'firebase/storage'
import { getAuth } from 'firebase/auth'
import { initFirebase } from '../auth/firebaseAuth.js'
import { db as localDatabase, databaseForAccount } from '../db/database.js'
import { mergeRemoteNote, mergeRemoteNotebook, pushPendingChanges, toIsoString } from './syncStore.js'
import { buildSyncPayload } from './syncPayload.js'
import { draftsFor } from './noteDrafts.js'
import { findNoteConflict, planPermanentDelete } from './noteConflicts.js'
import { ATTACHMENT_URL_PREFIX, findAttachmentCloudPath, normalizeAttachmentPath } from './attachmentPaths.js'
import { Capacitor } from '@capacitor/core'
import { cachedImageUrl, releaseImageUrls } from './imageCache.js'
import { cursorKey, deferredKey, deferredPrefix, deltaQuery, documentCursor, newestCursor,
  prepareDownloadOwner, assertDownloadEpoch, pullCollection, serverRevision, compareServerRevisions } from './syncCursor.js'

const usesPersistentImageCache = Capacitor.getPlatform() === 'android'

let firestoreInstance = null
let storageInstance = null

function getServices() {
  if (!firestoreInstance) {
    const app = initFirebase()
    // Android WebView connections can be buffered by the phone's proxy.
    // Close each response after data arrives instead of holding a stream open.
    firestoreInstance = Capacitor.getPlatform() === 'android'
      ? initializeFirestore(app, { experimentalForceLongPolling: true })
      : getFirestore(app)
    storageInstance = getStorage(app)
  }
  return { firestore: firestoreInstance, storage: storageInstance }
}

const syncState = {
  status: 'idle', // 'idle' | 'syncing' | 'synced' | 'error'
  lastSyncedAt: null,
  error: null,
  attachmentStatus: 'idle',
  outboxCount: 0
}

const listeners = new Set()

function notifyListeners() {
  for (const listener of listeners) {
    try {
      listener({ ...syncState })
    } catch (e) {
      console.error('Sync listener error:', e)
    }
  }
}

export function subscribeSyncState(callback) {
  listeners.add(callback)
  callback({ ...syncState })
  return () => listeners.delete(callback)
}

export function getSyncState() {
  return { ...syncState }
}

// In-memory cache for storage download URLs: relativePath -> downloadUrl
const attachmentUrlCache = new Map()

const DEMO_TITLES = new Set([
  '具身智能',
  'AI 模型发布日报 | 9月24日',
  '开发计划',
  'V1.6: 交互细节统一',
  'TypeScript 5.8 新特性速览',
  '每周复盘模板'
])

class SyncCancelledError extends Error {
  constructor() { super('同步账户已经改变'); this.name = 'SyncCancelledError' }
}

class UnrecordedConflicts extends Error {
  constructor(versions) {
    super('云端笔记版本已改变')
    this.versions = versions
  }
}

export const syncService = {
  getSyncState,
  currentUser: null,
  currentDatabase: localDatabase,
  _unsubscribeSnapshots: null,
  _pushTimeout: null,
  _isSyncing: false,
  _generation: 0,
  _syncPromise: null,
  _syncSession: null,
  _pushPromise: null,
  _pushSession: null,
  _snapshotEpoch: 0,
  _pullRetryTimeout: null,
  _pullFailures: 0,
  _listenCursors: new Map(),
  _getServices: getServices,
  _getAuth: () => getAuth(initFirebase()),
  _getDownloadURL: getDownloadURL,
  _uploadBytes: uploadBytes,
  _storageRef: ref,
  _firebase: { collection, getDocs, onSnapshot, query, where, orderBy, startAfter, limit, documentId, doc, runTransaction, writeBatch, getDoc: getDocFromServer },

  onDataChange: null,

  setUser(user, onDataChange = null, database = databaseForAccount(user?.uid)) {
    const previous = this._session(this.currentUser)
    if (onDataChange || previous.uid !== user?.uid) this.onDataChange = onDataChange
    this.currentUser = user
    this.currentDatabase = database

    if (previous.uid !== user?.uid || previous.database !== database) {
      this._generation++
      this.stopRealtimeSync()
      this._listenCursors.clear()
      this._pullFailures = 0
      attachmentUrlCache.clear()
      releaseImageUrls()
      syncState.status = 'idle'
      syncState.error = null
      syncState.lastSyncedAt = null
      syncState.attachmentStatus = 'idle'
      syncState.outboxCount = 0
      notifyListeners()
      if (user?.uid) {
        this.syncNow(user, this.onDataChange).catch(err => {
          console.warn('Initial sync error:', err)
        })
      } else {
        syncState.status = 'idle'
        syncState.error = null
        notifyListeners()
      }
    }
  },

  _session(user) { return { uid: user?.uid, generation: this._generation, database: this.currentDatabase } },
  _isCurrent(session) {
    return !!session.uid && this.currentUser?.uid === session.uid && this._generation === session.generation && this.currentDatabase === session.database
  },
  _assertCurrent(session) {
    if (!this._isCurrent(session)) throw new SyncCancelledError()
  },
  _sameSession(left, right) {
    return left?.uid === right.uid && left?.generation === right.generation
  },
  async _applyRemote(session, apply, snapshotEpoch = null) {
    const db = session.database
    const assert = () => {
      this._assertCurrent(session)
      if (snapshotEpoch !== null && snapshotEpoch !== this._snapshotEpoch) throw new SyncCancelledError()
    }
    return db.transaction('rw', db.notes, db.notebooks, db.attachments, db.sync_outbox, db.settings,
      db.note_versions, db.editor_drafts, db.backup_files, async () => {
      assert()
      const result = await apply()
      // Roll back the whole local transaction if the account changed during a merge.
      assert()
      return result
    })
  },

  notifyOutboxChanged(delay = 1500, database = this.currentDatabase) {
    if (!this.currentUser || database !== this.currentDatabase) return
    if (syncState.status === 'synced') { syncState.status = 'pending'; notifyListeners() }
    if (this._pushTimeout) clearTimeout(this._pushTimeout)
    this._pushTimeout = setTimeout(() => {
      if (database !== this.currentDatabase) return
      if (this._isSyncing) { this.notifyOutboxChanged(delay, database); return }
      this.pushOutbox(this.currentUser).catch(err => {
        console.warn('Auto-push outbox failed:', err)
      })
    }, delay)
  },

  async _scheduleQueuedUpload(session) {
    const candidates = (await session.database.sync_outbox.toArray()).filter(item => !item.retry_blocked)
    if (!this._isCurrent(session)) return
    if (!candidates.length) {
      if (this._pushTimeout) clearTimeout(this._pushTimeout)
      this._pushTimeout = null
      return
    }
    const next = candidates.reduce((earliest, item) => Math.min(earliest, item.retry_at || 0), Infinity)
    this.notifyOutboxChanged(Math.max(1500, next - Date.now()), session.database)
  },

  async retryQueuedUpload(id) {
    const user = this.currentUser
    const session = this._session(user)
    if (!this._isCurrent(session)) return
    const db = session.database
    await db.transaction('rw', db.sync_outbox, async () => {
      this._assertCurrent(session)
      await db.sync_outbox.update(id, { retry_blocked: 0, retry_at: 0 })
      this._assertCurrent(session)
    })
    if (this._pushPromise) await this._pushPromise.catch(() => {})
    if (this._isCurrent(session)) await this.pushOutbox(user)
  },

  /**
   * Main sync method: Pushes local outbox and pulls latest from Firestore
   */
  async syncNow(user = this.currentUser, onDataChange = null) {
    if (!user || !user.uid) return
    const session = this._session(user)
    if (!this._isCurrent(session)) return
    if (this._syncPromise) {
      if (this._sameSession(this._syncSession, session)) return this._syncPromise
      await this._syncPromise.catch(() => {})
      if (!this._isCurrent(session)) return
      return this.syncNow(user, onDataChange)
    }
    clearTimeout(this._pullRetryTimeout)
    this._pullRetryTimeout = null
    const job = this._pullAndPush(user, session, onDataChange)
    this._syncPromise = job
    this._syncSession = session
    try { return await job }
    finally {
      if (this._syncPromise === job) {
        this._syncPromise = null
        this._syncSession = null
      }
    }
  },

  async _mergeEntity(session, kind, record, type = 'modified', clearDeferred = false) {
    const db = session.database
    let blocked = false, changed = false
    if (kind === 'notes') changed = await mergeRemoteNote(record, type, () => { blocked = true }, db)
    else if (kind === 'notebooks') changed = await mergeRemoteNotebook(record, type, () => { blocked = true }, db)
    else if (kind === 'attachments' && type !== 'removed') {
      const previous = await db.attachments.get(record.sha256 || '')
      const revision = serverRevision(record)
      if (previous?.server_revision && compareServerRevisions(revision, previous.server_revision) <= 0) return false
      const fields = {
        id: record.id, sha256: record.sha256 || '', filename: record.filename || '',
        cloud_path: record.cloudPath || '', relative_path: normalizeAttachmentPath(record.relativePath),
        byte_size: record.size || 0, mime_type: record.mimeType || 'image/png',
        created_at: toIsoString(record.createdAt, previous?.created_at || new Date().toISOString()),
        updated_at: toIsoString(record.updatedAt, previous?.updated_at || null),
        deleted_at: toIsoString(record.deletedAt, null), server_revision: revision
      }
      if (!previous || Object.keys(fields).some(key => previous[key] !== fields[key])) {
        await db.attachments.put({ ...previous, ...fields }); changed = true
      }
    }
    const key = deferredKey(session.uid, kind, record.id)
    if (blocked) await db.settings.put({ key, value: { kind, id: record.id } })
    else if (clearDeferred) await db.settings.delete(key)
    return changed
  },

  async _pullCollection(user, session, kind, epoch, callback) {
    const db = session.database
    const { firestore } = this._getServices()
    const reference = this._firebase.collection(firestore, 'users', user.uid, kind)
    return pullCollection({ api: this._firebase, reference, uid: user.uid, kind, epoch, db,
      assertCurrent: () => this._assertCurrent(session),
      commitPage: async (records, key, state, fullIds) => {
        const changed = await this._applyRemote(session, async () => {
          await assertDownloadEpoch(epoch, db)
          let changed = false
          for (const record of records) changed = await this._mergeEntity(session, kind, record) || changed
          if (kind === 'notes' && fullIds !== null && db === localDatabase) await this._cleanDemoNotes(fullIds, db)
          await db.settings.put({ key, value: state })
          return changed
        })
        if ((changed || fullIds !== null) && this._isCurrent(session)) callback?.()
      }
    })
  },

  async _retryDeferred(user, session, epoch) {
    const db = session.database
    const entries = await db.settings.where('key').startsWith(deferredPrefix(user.uid)).toArray()
    const { firestore } = this._getServices()
    for (const entry of entries) {
      this._assertCurrent(session)
      const { kind, id } = entry.value
      if (!['notes', 'notebooks', 'attachments'].includes(kind)) throw new Error('同步记录类型无效')
      if (kind === 'notes' && draftsFor(db).has(id)) continue
      const entityType = kind === 'notes' ? 'note' : 'notebook'
      if (await db.sync_outbox.where('entity_type').equals(entityType).and(item => item.entity_id === id).count()) continue
      // Re-fetch the current document after upload acknowledgement; an old deferred payload
      // must not replace a newer local upload or a later server revision.
      const snapshot = await this._firebase.getDoc(this._firebase.doc(firestore, 'users', user.uid, kind, id))
      this._assertCurrent(session)
      if (snapshot.metadata?.fromCache || snapshot.metadata?.hasPendingWrites) throw new Error('尚未从云端取得最新记录，请检查网络后下拉重试')
      await this._applyRemote(session, async () => {
        await assertDownloadEpoch(epoch, db)
        if (!snapshot.exists()) await db.settings.delete(entry.key) // physical removal remains non-destructive locally
        else await this._mergeEntity(session, kind, { ...snapshot.data(), id: snapshot.id }, 'modified', true)
      })
    }
  },

  _schedulePullRetry(session, error, callback) {
    const code = String(error?.code || '').split('/').at(-1)
    if (!this._isCurrent(session) || this._pullRetryTimeout ||
      ['permission-denied', 'unauthenticated', 'failed-precondition', 'invalid-argument'].includes(code) ||
      (typeof navigator !== 'undefined' && navigator.onLine === false)) return
    const delay = Math.min(60000, 5000 * 2 ** Math.min(this._pullFailures++, 4))
    this._pullRetryTimeout = setTimeout(() => {
      this._pullRetryTimeout = null
      if (this._isCurrent(session)) this.syncNow(this.currentUser, callback).catch(error => console.warn('Sync retry failed:', error))
    }, delay)
  },

  async _pullAndPush(user, session, onDataChange) {
    const db = session.database
    this._isSyncing = true
    this.stopRealtimeSync({ preservePush: true, preserveRetry: true })
    syncState.status = 'syncing'; syncState.error = null
    notifyListeners()
    let failure = null, attachmentFailure = null
    const callback = onDataChange || this.onDataChange
    try {
      if (this._pushPromise && this._sameSession(this._pushSession, session)) await this._pushPromise.catch(() => {})
      this._assertCurrent(session)
      const epoch = await prepareDownloadOwner(user.uid, () => this._assertCurrent(session), db)
      const notebooks = await this._pullCollection(user, session, 'notebooks', epoch, callback)
      const notes = await this._pullCollection(user, session, 'notes', epoch, callback)
      syncState.attachmentStatus = 'syncing'
      notifyListeners()
      try {
        await this._pullCollection(user, session, 'attachments', epoch, callback)
        this._assertCurrent(session)
        syncState.attachmentStatus = 'synced'
      } catch (error) {
        this._assertCurrent(session)
        attachmentFailure = error
        syncState.attachmentStatus = 'error'
        console.warn('Sync attachments skipped:', error)
      }
      this._assertCurrent(session)
      await assertDownloadEpoch(epoch, db)
      await this.pushOutbox(user)
      await this._retryDeferred(user, session, epoch)
      await assertDownloadEpoch(epoch, db)
      const queued = await db.sync_outbox.toArray()
      this._assertCurrent(session)
      const failed = queued.find(item => item.last_error)
      syncState.outboxCount = queued.length
      syncState.status = failed ? 'error' : queued.length ? 'pending' : 'synced'
      syncState.error = failed?.last_error ?? null
      if (!queued.length) syncState.lastSyncedAt = new Date().toISOString()
      if (!attachmentFailure) this._pullFailures = 0
      notifyListeners(); callback?.()
      return { remoteNotebooksCount: notebooks.documents, remoteNotesCount: notes.documents }
    } catch (error) {
      if (error instanceof SyncCancelledError || !this._isCurrent(session)) return
      failure = error
      syncState.status = 'error'; syncState.error = error.message || '同步失败'
      notifyListeners()
      throw error
    } finally {
      this._isSyncing = false
      if (this._isCurrent(session)) {
        try {
          const ready = await this.startRealtimeSync(user, callback)
          if (failure || attachmentFailure || !ready) {
            this._schedulePullRetry(session, failure || attachmentFailure, callback)
          }
        } catch (error) { this._schedulePullRetry(session, error, callback) }
      }
    }
  },

  /**
   * Push local outbox queue to Firestore
   */
  async pushOutbox(user = this.currentUser) {
    if (!user || !user.uid) return
    const session = this._session(user)
    const db = session.database
    if (!this._isCurrent(session)) return
    if (this._pushPromise) {
      if (this._sameSession(this._pushSession, session)) return this._pushPromise
      await this._pushPromise.catch(() => {})
      if (!this._isCurrent(session)) return
      return this.pushOutbox(user)
    }
    const job = (async () => {
      try {
        await pushPendingChanges((entityType, id, record) => this._uploadRecord(user, entityType, id, record, session),
          () => this._assertCurrent(session), entries => this._uploadBatch(user, entries, session), db, { honorRetrySchedule: true })
        this._assertCurrent(session)
        const queued = await db.sync_outbox.toArray()
        this._assertCurrent(session)
        if (!this._isSyncing) {
          const failed = queued.find(item => item.last_error)
          syncState.status = failed ? 'error' : queued.length ? 'pending' : 'synced'
          syncState.error = failed?.last_error ?? null
          if (!queued.length) syncState.lastSyncedAt = new Date().toISOString()
        }
      } catch (err) {
        if (err instanceof SyncCancelledError || !this._isCurrent(session)) return
        syncState.status = 'error'
        syncState.error = err.message || '上传失败'
        throw err
      } finally {
        const count = await db.sync_outbox.count()
        if (this._isCurrent(session)) {
          syncState.outboxCount = count
          notifyListeners()
        }
      }
    })()
    this._pushPromise = job
    this._pushSession = session
    try {
      await job
    } finally {
      if (this._pushPromise === job) {
        this._pushPromise = null
        this._pushSession = null
      }
      if (this._isCurrent(session)) await this._scheduleQueuedUpload(session)
    }
  },

  async _uploadRecord(user, entityType, id, record, session = this._session(user)) {
    return this._uploadBatch(user, [{ entityType, id, record }], session)
  },

  async _prepareCopiedImages(notes, session, firestore, storage) {
    const writes = []
    const db = session.database
    for (const { id, record } of notes) {
      if (record.is_deleted || record.purged_at) continue
      for (const path of record.transfer_files ?? []) {
        this._assertCurrent(session)
        const file = await db.backup_files.get(path)
        if (!file?.blob?.size || !/^[a-f0-9]{2}\/[a-f0-9]{64}\.(png|jpg|webp|gif)$/.test(path) ||
            !/^[a-f0-9]{64}$/.test(file.sha256) || !path.startsWith(file.sha256.slice(0, 2) + '/' + file.sha256 + '.')) {
          throw Object.assign(new Error('待上传的离线附件已不可用。'), { code: 'invalid-argument' })
        }
        const cloudPath = `users/${session.uid}/attachments/${file.sha256}/${path.split('/').at(-1)}`
        if (file.uploaded_to !== cloudPath) {
          this._assertCurrent(session)
          await this._uploadBytes(this._storageRef(storage, cloudPath), file.blob, { contentType: file.blob.type })
          this._assertCurrent(session)
          await db.backup_files.update(path, { uploaded_to: cloudPath })
        }
        writes.push({
          ref: this._firebase.doc(firestore, 'users', session.uid, 'attachments', `${id}-${file.sha256}`),
          payload: { noteId: id, relativePath: path, cloudPath, filename: path.split('/').at(-1),
            sha256: file.sha256, size: file.blob.size, mimeType: file.blob.type,
            createdAt: Timestamp.now(), updatedAt: Timestamp.now(), serverUpdatedAt: serverTimestamp() },
        })
      }
    }
    return writes
  },

  async _uploadBatch(user, entries, session = this._session(user)) {
    this._assertCurrent(session)
    const { firestore, storage } = this._getServices()
    const documents = entries.map(entry => ({
      ...entry,
      ref: this._firebase.doc(firestore, 'users', user.uid,
        entry.entityType === 'note' ? 'notes' : 'notebooks', entry.id),
    }))
    const notes = documents.filter(entry => entry.entityType === 'note')
    if (!notes.length) {
      const batch = this._firebase.writeBatch(firestore)
      for (const entry of documents) batch.set(entry.ref, buildSyncPayload(entry.entityType, entry.record), { merge: true })
      await batch.commit()
      return
    }
    const savedConflicts = new Set()
    const db = session.database
    const attachmentWrites = await this._prepareCopiedImages(notes, session, firestore, storage)
    for (let attempt = 0; attempt < 4; attempt++) {
      try {
        return await this._firebase.runTransaction(firestore, async transaction => {
          this._assertCurrent(session)
          const observed = await Promise.all(notes.map(async entry => {
            const snapshot = await transaction.get(entry.ref)
            const remote = snapshot.exists() ? snapshot.data() : null
            const deletion = await planPermanentDelete(entry.record, remote)
            const recovery = deletion?.recovery
            const copyRef = recovery && this._firebase.doc(firestore, 'users', user.uid, 'notes', recovery.id)
            const createCopy = copyRef && !(await transaction.get(copyRef)).exists()
            return {
              id: entry.id, revision: remote ? serverRevision(remote) : null,
              keptRemote: deletion?.keepRemote ? { ...remote, id: entry.id } : null,
              recovery: createCopy ? recovery : null, copyRef,
              conflict: remote && !deletion ? await findNoteConflict(entry.record, remote) : null,
            }
          }))
          this._assertCurrent(session)
          const unrecorded = observed.map(result => result.conflict)
            .filter(version => version && !savedConflicts.has(version.id))
          if (unrecorded.length) throw new UnrecordedConflicts(unrecorded)
          const plans = new Map(observed.map(result => [result.id, result]))
          for (const entry of documents) {
            if (entry.entityType === 'note' && plans.get(entry.id)?.keptRemote) continue
            transaction.set(entry.ref, buildSyncPayload(entry.entityType, entry.record), { merge: true })
          }
          for (const plan of observed) {
            if (plan.recovery) transaction.set(plan.copyRef, buildSyncPayload('note', plan.recovery))
          }
          for (const entry of attachmentWrites) transaction.set(entry.ref, entry.payload, { merge: true })
          return plans
        })
      } catch (error) {
        if (!(error instanceof UnrecordedConflicts)) throw error
        await db.transaction('rw', db.note_versions, async () => {
          this._assertCurrent(session)
          for (const version of error.versions) {
            if (!await db.note_versions.get(version.id)) await db.note_versions.add(version)
          }
          this._assertCurrent(session)
        })
        for (const version of error.versions) savedConflicts.add(version.id)
      }
    }
    throw new Error('云端笔记正在被其他设备修改，已保留本地更改并等待重试')
  },

  /**
   * Listen for real-time Firestore updates and keep local Dexie in sync
   */
  async startRealtimeSync(user = this.currentUser, onDataChange = null) {
    if (!user?.uid) return false
    this.stopRealtimeSync({ preservePush: true, preserveRetry: true })
    const session = this._session(user), epoch = this._snapshotEpoch
    const db = session.database
    if (!this._isCurrent(session)) return false
    const { firestore } = this._getServices()
    const unsubscribers = []
    this._unsubscribeSnapshots = () => { for (const unsubscribe of unsubscribers.splice(0)) unsubscribe() }
    let ready = true
    for (const kind of ['notebooks', 'notes', 'attachments']) {
      const state = (await db.settings.get(cursorKey(user.uid, kind)))?.value
      if (!this._isCurrent(session) || epoch !== this._snapshotEpoch) { for (const unsubscribe of unsubscribers.splice(0)) unsubscribe(); return false }
      if (state?.phase === 'incremental') this._listenCursors.set(kind, state.cursor)
      else ready = false
      const cursor = state?.phase === 'incremental' ? state.cursor : this._listenCursors.get(kind)
      if (!cursor) continue // first bootstrap owns the initial load, avoiding a second full listener read
      const reference = this._firebase.collection(firestore, 'users', user.uid, kind)
      unsubscribers.push(this._firebase.onSnapshot(deltaQuery(this._firebase, reference, cursor),
        { includeMetadataChanges: true },
        snapshot => this._processSnapshot(session, epoch, kind, snapshot, onDataChange),
        error => {
          if (!this._isCurrent(session) || epoch !== this._snapshotEpoch) return
          console.warn(`Realtime ${kind} listener warning:`, error)
          if (kind === 'attachments') {
            syncState.attachmentStatus = 'error'
            notifyListeners()
            this._schedulePullRetry(session, error, onDataChange)
          }
        }))
    }
    return ready
  },

  async _processSnapshot(session, epoch, kind, snapshot, onDataChange) {
    const db = session.database
    if (snapshot.metadata?.fromCache || snapshot.metadata?.hasPendingWrites) return
    if (!this._isCurrent(session) || epoch !== this._snapshotEpoch) return
    try {
      let committedCursor = null
      const changed = await this._applyRemote(session, async () => {
        let changed = false
        const changes = snapshot.docChanges()
        for (const change of changes) changed = await this._mergeEntity(session, kind,
          { ...change.doc.data(), id: change.doc.id }, change.type) || changed
        if (!snapshot.metadata?.fromCache && !snapshot.metadata?.hasPendingWrites) {
          const key = cursorKey(session.uid, kind), checkpoint = await db.settings.get(key)
          if (checkpoint?.value.phase === 'incremental') {
            let cursor = checkpoint.value.cursor
            const documents = snapshot.docs || changes.filter(change => change.type !== 'removed').map(change => change.doc)
            for (const document of documents) cursor = newestCursor(cursor, documentCursor({ ...document.data(), id: document.id }))
            if (cursor !== checkpoint.value.cursor || checkpoint.value.delta) {
              await db.settings.put({ key, value: { ...checkpoint.value, cursor, delta: null } })
            }
            committedCursor = cursor
          }
        }
        return changed
      }, epoch)
      if (committedCursor && this._isCurrent(session) && epoch === this._snapshotEpoch) this._listenCursors.set(kind, committedCursor)
      if (kind === 'attachments' && this._isCurrent(session) && epoch === this._snapshotEpoch &&
          syncState.attachmentStatus !== 'synced') {
        syncState.attachmentStatus = 'synced'
        notifyListeners()
      }
      const callback = onDataChange || this.onDataChange
      if (changed && this._isCurrent(session) && epoch === this._snapshotEpoch) callback?.()
    } catch (error) {
      if (!(error instanceof SyncCancelledError) && this._isCurrent(session) && epoch === this._snapshotEpoch) {
        if (kind === 'attachments') {
          syncState.attachmentStatus = 'error'
          this._schedulePullRetry(session, error, onDataChange)
        } else {
          syncState.status = 'error'; syncState.error = error.message || '同步失败'
        }
        notifyListeners()
      }
    }
  },

  stopRealtimeSync({ preservePush = false, preserveRetry = false } = {}) {
    this._snapshotEpoch++
    if (!preservePush) { clearTimeout(this._pushTimeout); this._pushTimeout = null }
    if (!preserveRetry) { clearTimeout(this._pullRetryTimeout); this._pullRetryTimeout = null }
    if (this._unsubscribeSnapshots) { this._unsubscribeSnapshots(); this._unsubscribeSnapshots = null }
  },

  /**
   * Resolve an image source URL.
   * If it's `https://lightnote.attachments/{relPath}`, fetches a signed download URL from Firebase Storage.
   */
  async resolveImageUrl(src, user = this.currentUser) {
    if (usesPersistentImageCache) {
      try { return await cachedImageUrl(src || '', user?.uid, () => this.resolveDownloadUrl(src, user), this.currentDatabase) }
      catch (error) { console.warn('图片缓存加载失败:', error); return src }
    }
    return this.resolveDownloadUrl(src, user)
  },

  async resolveOwnedAttachmentUrl(src, uid, source) {
    if (!uid || !src?.startsWith(ATTACHMENT_URL_PREFIX)) return src
    const auth = this._getAuth()
    if (auth.currentUser?.uid !== uid) return src
    const path = await findAttachmentCloudPath(source.attachments, src, uid)
    if (!path.startsWith(`users/${uid}/attachments/`) || auth.currentUser?.uid !== uid) return src
    const { storage } = this._getServices()
    const url = await this._getDownloadURL(this._storageRef(storage, path))
    return auth.currentUser?.uid === uid ? url : src
  },

  async resolveDownloadUrl(src, user = this.currentUser) {
    if (!src || !src.startsWith(ATTACHMENT_URL_PREFIX)) {
      return src
    }

    const uid = user?.uid

    if (!uid) return src
    const session = this._session(user)
    const cacheKey = `${uid}:${src}`
    if (!this._isCurrent(session)) return src
    if (attachmentUrlCache.has(cacheKey)) return attachmentUrlCache.get(cacheKey)

    try {
      const { storage } = getServices()
      const cloudPath = await findAttachmentCloudPath(session.database.attachments, src, uid)
      this._assertCurrent(session)
      const storageRef = ref(storage, cloudPath)
      const downloadUrl = await getDownloadURL(storageRef)
      this._assertCurrent(session)
      attachmentUrlCache.set(cacheKey, downloadUrl)
      return downloadUrl
    } catch (err) {
      if (err instanceof SyncCancelledError) return src
      console.warn(`Could not resolve attachment URL for ${src}:`, err)
      return src
    }
  },

  /**
   * Helper to clean initial unedited demo notes once remote notes are pulled
   */
  async _cleanDemoNotes(remoteNoteIds, db) {
    const remoteIdSet = new Set(remoteNoteIds)
    const localNotes = await db.notes.toArray()
    const outbox = await db.sync_outbox.toArray()
    const outboxNoteIds = new Set(outbox.filter(o => o.entity_type === 'note').map(o => o.entity_id))

    for (const note of localNotes) {
      // If it's a seeded demo note (marked or matches title) and has not been edited by user and is not on remote
      const isDemo = note.is_demo === 1 ||
        (DEMO_TITLES.has(note.title) && note.created_at?.includes('2026-09-25T10:02'))
      if (isDemo && !draftsFor(db).has(note.id) && !outboxNoteIds.has(note.id) && !remoteIdSet.has(note.id)) {
        await db.notes.delete(note.id)
      }
    }

    // Clean empty demo notebooks if they don't exist on remote
    const localNotebooks = await db.notebooks.toArray()
    for (const nb of localNotebooks) {
      if (nb.is_demo === 1) {
        const remaining = await db.notes.where('notebook_id').equals(nb.id).count()
        if (remaining === 0) {
          await db.notebooks.delete(nb.id)
        }
      }
    }
  }
}
