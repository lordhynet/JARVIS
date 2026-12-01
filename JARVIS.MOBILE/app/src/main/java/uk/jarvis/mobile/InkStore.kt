package uk.jarvis.mobile

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.io.File
import java.security.KeyStore
import java.util.UUID
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey

/**
 * The phone's local Lab notebook: one owner notebook kept encrypted in app-private storage under an Android Keystore key that
 * never leaves the device.
 *
 * INK2: the notebook belongs to one verified Core scope (its address and privacy epoch, as a hash). Opening under any other
 * scope, or with an unknown one, wipes what is there first, so one Core's ink is never shown under another.
 * INK1: a wipe that doesn't finish leaves a guard behind; nothing opens again until the wipe is retried and succeeds.
 */
internal object InkStore {
    private const val KEY_ALIAS = "jarvis-lab-ink-v1"
    private const val PREFS = "jarvis.lab"
    private const val GUARD = "jarvis.lab.guard"
    private const val NOTEBOOK = "localNotebook"
    private const val SCOPE = "scope"

    private fun dir(context: Context) = File(context.filesDir, "lab-ink")

    private fun key(): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply {
            init(KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
        }.generateKey()
    }

    /** Opens the notebook for [scope], wiping first if it belongs to another or unknown scope or an earlier wipe is unfinished. */
    fun open(context: Context, scope: String): InkLog {
        check(!cleanup(context).mustCleanFirst() || wipe(context)) { "The Lab notebook cleanup hasn't finished." }
        val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val hasData = dir(context).listFiles()?.isNotEmpty() == true || prefs.getString(NOTEBOOK, null) != null
        if (InkScopePolicy.mustWipe(prefs.getString(SCOPE, null), scope, hasData)) check(wipe(context)) { "The Lab notebook cleanup hasn't finished." }
        val id = prefs.getString(NOTEBOOK, null) ?: UUID.randomUUID().toString().also {
            check(prefs.edit().putString(NOTEBOOK, it).putString(SCOPE, scope).commit())
        }
        return InkLog(File(dir(context), "$id.ink"), id, key(), scope)
    }

    /**
     * SYNC1-R2: conflict recoveries are two-phase. A complete replacement is first written to a staged log (sealed for its final
     * notebook ID and scope, see [InkSync.stage]); only then does a commit switch files and sync state, undoing its own earlier
     * steps if a later one fails. On any failure the current notebook, its file and its sync state stay exactly as they were.
     * The previous local file is kept aside (still encrypted, still wiped with Lab data).
     */
    fun stagedLog(context: Context, scope: String, id: String): InkLog =
        InkLog(File(dir(context), "$id.staged-${System.currentTimeMillis()}.ink"), id, key(), scope)

    fun newNotebookId(): String = UUID.randomUUID().toString()

    /** "Save mine as a copy": the staged log becomes a new notebook (new ID, no sync history), so the next sync creates it on Core. */
    fun commitCopy(context: Context, scope: String, current: InkLog, staged: InkLog, newId: String): InkLog? {
        val target = File(dir(context), "$newId.ink")
        if (!staged.file.renameTo(target)) { staged.delete(); return null }
        val switched = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().clear()
            .putString(NOTEBOOK, newId).putString(SCOPE, scope).commit()
        if (!switched) { target.delete(); return null }
        current.setAside(".previous-" + System.currentTimeMillis())   // no longer the notebook; kept aside, best effort
        return InkLog(target, newId, key(), scope)
    }

    /** "Reload Core's version": the staged log replaces this notebook's file and Core's state is recorded, in that order. */
    fun commitReload(context: Context, scope: String, current: InkLog, staged: InkLog, id: String, state: InkSyncState): InkLog? {
        val target = current.file
        val aside = File(dir(context), "$id.local-${System.currentTimeMillis()}.ink")
        if (target.exists() && !target.renameTo(aside)) { staged.delete(); return null }
        if (!staged.file.renameTo(target)) { aside.renameTo(target); staged.delete(); return null }
        val recorded = putSync(context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
            .putString(NOTEBOOK, id).putString(SCOPE, scope), state).commit()
        if (!recorded) { target.delete(); aside.renameTo(target); return null }
        return InkLog(target, id, key(), scope)
    }

    fun notebookId(context: Context): String? = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString(NOTEBOOK, null)

    /** INK3 recovery: keeps the damaged file aside (still encrypted, still wiped with Lab data) and starts a new notebook. */
    fun startFresh(context: Context, scope: String, damaged: InkLog): InkLog {
        check(damaged.setAside(".damaged-" + System.currentTimeMillis())) { "The damaged notebook couldn't be set aside." }
        val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val id = UUID.randomUUID().toString()
        // A new notebook: new identity, no sync history.
        check(prefs.edit().clear().putString(NOTEBOOK, id).putString(SCOPE, scope).commit())
        return InkLog(File(dir(context), "$id.ink"), id, key(), scope)
    }


    // Sync state lives in the same private preferences as the notebook identity, so a wipe removes both.
    fun readSync(context: Context): InkSyncState = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).let { p ->
        InkSyncState(p.getString("syncIncarnation", null), p.getLong("syncRevision", 0), p.getInt("syncedOps", 0),
            p.getString("pendingOperation", null), p.getInt("pendingOps", -1), p.getBoolean("deletedOnCore", false))
    }

    fun writeSync(context: Context, state: InkSyncState): Boolean =
        putSync(context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit(), state).commit()

    private fun putSync(editor: android.content.SharedPreferences.Editor, state: InkSyncState) = editor
        .putString("syncIncarnation", state.incarnation).putLong("syncRevision", state.revision).putInt("syncedOps", state.syncedOps)
        .putString("pendingOperation", state.pendingOperation).putInt("pendingOps", state.pendingOps)
        .putBoolean("deletedOnCore", state.deletedOnCore)

    /** Deletes every local notebook file, the notebook identity and the key. Returns false if anything couldn't be removed. */
    fun wipe(context: Context): Boolean = cleanup(context).wipe {
        val files = dir(context).let { !it.exists() || it.deleteRecursively() }
        val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().clear().commit()
        val keyGone = runCatching { KeyStore.getInstance("AndroidKeyStore").apply { load(null) }.deleteEntry(KEY_ALIAS) }.isSuccess
        files && prefs && keyGone
    }

    // INK1-R3: one cleanup guard per process, shared by every caller (open's own wipes included). It remembers an unfinished
    // cleanup in memory as well as in the durable marker, because a failed marker clear can drop the in-memory preference value
    // while the file on disk still says "pending".
    @Volatile private var guard: InkCleanupGuard? = null
    private fun cleanup(context: Context): InkCleanupGuard = guard ?: synchronized(this) {
        guard ?: context.getSharedPreferences(GUARD, Context.MODE_PRIVATE).let { prefs ->
            InkCleanupGuard(
                readDurable = { prefs.getBoolean("cleanupPending", false) },
                setDurable = { prefs.edit().putBoolean("cleanupPending", true).commit() },
                clearDurable = { prefs.edit().clear().commit() })
        }.also { guard = it }
    }
}

internal object InkScopePolicy {
    /** Existing local ink is kept only for the exact scope it was created under; an unknown stored scope is not current. */
    fun mustWipe(storedScope: String?, currentScope: String, hasData: Boolean): Boolean =
        storedScope != currentScope && (storedScope != null || hasData)
}

internal object InkCleanup {
    /**
     * INK1: cleanup always tries to remove the data, but reports success only if the durable marker was set before, the
     * removal succeeded and the marker was durably cleared after. A marker that might still be set, or data that might
     * remain, keeps new content out until a retry succeeds.
     */
    fun complete(guardSet: Boolean, removed: () -> Boolean, guardCleared: () -> Boolean): Boolean {
        val done = removed()
        return guardSet && done && guardCleared()
    }
}

/**
 * INK1-R3: the cleanup state machine. A cleanup is pending from the moment it starts until it fully completes (marker durably set,
 * everything removed, marker durably cleared). While pending, in memory or on disk, nothing may open without retrying it first.
 */
internal class InkCleanupGuard(
    private val readDurable: () -> Boolean, private val setDurable: () -> Boolean, private val clearDurable: () -> Boolean) {
    @Volatile private var pending = false

    fun mustCleanFirst(): Boolean = pending || readDurable()

    fun wipe(removed: () -> Boolean): Boolean {
        pending = true
        val done = InkCleanup.complete(guardSet = setDurable(), removed = removed, guardCleared = clearDurable)
        if (done) pending = false
        return done
    }
}
