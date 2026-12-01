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
 * The phone's local Lab notebook (slice 4a): one owner notebook kept encrypted in app-private storage under an Android
 * Keystore key that never leaves the device. Nothing here talks to Core; syncing is the next slice. Revocation, Core data
 * erasure and disconnect call [wipe], which deletes the files and the key, so remaining ciphertext can't be opened.
 */
internal object InkStore {
    private const val KEY_ALIAS = "jarvis-lab-ink-v1"
    private const val PREFS = "jarvis.lab"
    private const val NOTEBOOK = "localNotebook"

    private fun dir(context: Context) = File(context.filesDir, "lab-ink")

    private fun key(): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply {
            init(KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build())
        }.generateKey()
    }

    fun open(context: Context): InkLog {
        val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val id = prefs.getString(NOTEBOOK, null) ?: UUID.randomUUID().toString().also { prefs.edit().putString(NOTEBOOK, it).commit() }
        return InkLog(File(dir(context), "$id.ink"), id, key())
    }

    fun notebookId(context: Context): String? = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString(NOTEBOOK, null)

    // Sync state lives in the same private preferences as the notebook identity, so a wipe removes both.
    fun readSync(context: Context): InkSyncState = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).let { p ->
        InkSyncState(p.getString("syncIncarnation", null), p.getLong("syncRevision", 0), p.getInt("syncedOps", 0),
            p.getString("pendingOperation", null), p.getInt("pendingOps", -1), p.getBoolean("deletedOnCore", false))
    }

    fun writeSync(context: Context, state: InkSyncState): Boolean = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
        .putString("syncIncarnation", state.incarnation).putLong("syncRevision", state.revision).putInt("syncedOps", state.syncedOps)
        .putString("pendingOperation", state.pendingOperation).putInt("pendingOps", state.pendingOps)
        .putBoolean("deletedOnCore", state.deletedOnCore).commit()

    /** Deletes every local notebook file, the notebook identity and the key. Returns false if anything couldn't be removed. */
    fun wipe(context: Context): Boolean {
        val files = dir(context).let { !it.exists() || it.deleteRecursively() }
        val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().clear().commit()
        val keyGone = runCatching { KeyStore.getInstance("AndroidKeyStore").apply { load(null) }.deleteEntry(KEY_ALIAS) }.isSuccess
        return files && prefs && keyGone
    }
}
