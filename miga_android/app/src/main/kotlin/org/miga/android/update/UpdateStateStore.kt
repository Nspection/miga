package org.miga.android.update

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Log
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.longPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import kotlinx.coroutines.flow.first
import java.io.File
import java.security.KeyStore
import java.security.MessageDigest
import javax.crypto.KeyGenerator
import javax.crypto.Mac
import javax.crypto.SecretKey

private val Context.updateDataStore by preferencesDataStore(name = "miga_update")

internal data class StoredUpdateState(
    val sequence: Long,
    val revocationSequence: Long = 0,
    val revokedKeys: Set<String> = emptySet(),
)

/** Replay protection decision, kept pure so it is covered by JVM tests. */
internal object SequenceGuard {
    /** ARCH-A-SECURITY.md §9: on divergence the maximum of both stores wins. */
    fun effective(primary: Long?, witness: Long?): Long = maxOf(primary ?: 0L, witness ?: 0L)

    fun isNewer(stored: Long, candidate: Long): Boolean = candidate > stored

    fun diverges(primary: Long?, witness: Long?): Boolean =
        primary != null && witness != null && primary != witness && witness > primary
}

/**
 * Sequence storage: DataStore Preferences plus a no-backup witness file authenticated
 * with an Android Keystore HMAC key. A missing or unreadable witness is not fatal; the
 * manifest validity window and the downgrade check still bound an old manifest.
 */
internal class UpdateStateStore(private val context: Context) {
    private val witness = Witness(context)

    suspend fun readState(channel: String): StoredUpdateState {
        val preferences = context.updateDataStore.data.first()
        val primary = preferences[longPreferencesKey("sequence_$channel")]
        val revocation = preferences[longPreferencesKey("revocation_sequence_$channel")] ?: 0L
        val revoked = (preferences[stringPreferencesKey("revoked_keys_$channel")] ?: "")
            .split('\n').filter { it.isNotBlank() }.toSet()
        val secondary = runCatching { witness.read(channel) }.getOrNull()
        if (SequenceGuard.diverges(primary, secondary)) {
            Log.w(TAG, "update state divergence for channel $channel; using the higher sequence")
        }
        return StoredUpdateState(SequenceGuard.effective(primary, secondary), revocation, revoked)
    }

    suspend fun read(channel: String): Long = readState(channel).sequence

    suspend fun write(
        channel: String,
        sequence: Long,
        keyId: String,
        manifestSha256: String,
        revocationSequence: Long = 0,
        revokedKeys: Set<String> = emptySet(),
    ) {
        val stored = readState(channel)
        if (!SequenceGuard.isNewer(stored.sequence, sequence) && stored.sequence != sequence) {
            updateFailure(UpdateCodes.STATE, "refusing to lower the stored update sequence")
        }
        if (revocationSequence < stored.revocationSequence) {
            updateFailure(UpdateCodes.STATE, "refusing to lower the stored revocation sequence")
        }
        val merged = (stored.revokedKeys + revokedKeys).sorted().joinToString("\n")
        context.updateDataStore.edit { preferences ->
            preferences[longPreferencesKey("sequence_$channel")] = sequence
            preferences[longPreferencesKey("revocation_sequence_$channel")] = revocationSequence
            preferences[stringPreferencesKey("revoked_keys_$channel")] = merged
            preferences[stringPreferencesKey("key_id_$channel")] = keyId
            preferences[stringPreferencesKey("manifest_sha256_$channel")] = manifestSha256
        }
        runCatching { witness.write(channel, sequence, keyId, manifestSha256) }
            .onFailure { Log.w(TAG, "update witness could not be written", it) }
    }

    private class Witness(private val context: Context) {
        private val file = File(File(context.noBackupFilesDir, "update"), "state.bin")

        fun read(channel: String): Long? {
            if (!file.isFile) return null
            val text = runCatching { file.readText(Charsets.UTF_8) }.getOrNull() ?: return null
            val json = runCatching { CanonicalJson.parse(text, UpdateCodes.STATE) as? JObject }.getOrNull() ?: return null
            val storedChannel = (json.values["channel"] as? JString)?.value ?: return null
            if (storedChannel != channel) return null
            val sequence = (json.values["sequence"] as? JNumber)?.value ?: return null
            val keyId = (json.values["key_id"] as? JString)?.value ?: return null
            val manifestSha256 = (json.values["manifest_sha256"] as? JString)?.value ?: return null
            val expected = (json.values["hmac"] as? JString)?.value ?: return null
            val actual = hmac(channel, sequence, keyId, manifestSha256) ?: return null
            if (!MessageDigest.isEqual(expected.toByteArray(), actual.toByteArray())) {
                Log.w(TAG, "update witness HMAC mismatch")
                return null
            }
            return sequence
        }

        fun write(channel: String, sequence: Long, keyId: String, manifestSha256: String) {
            val digest = hmac(channel, sequence, keyId, manifestSha256) ?: return
            val values = linkedMapOf<String, JsonValue>(
                "channel" to JString(channel),
                "hmac" to JString(digest),
                "key_id" to JString(keyId),
                "manifest_sha256" to JString(manifestSha256),
                "sequence" to JNumber(sequence),
            )
            val bytes = CanonicalJson.write(JObject(values))
            file.parentFile?.mkdirs()
            val temporary = File(file.parentFile, "state.bin.tmp")
            temporary.writeBytes(bytes)
            if (!temporary.renameTo(file)) {
                file.writeBytes(bytes)
                temporary.delete()
            }
        }

        private fun hmac(channel: String, sequence: Long, keyId: String, manifestSha256: String): String? {
            val key = secretKey() ?: return null
            val mac = Mac.getInstance("HmacSHA256").apply { init(key) }
            val payload = "$channel\n$sequence\n$keyId\n$manifestSha256".toByteArray(Charsets.UTF_8)
            return mac.doFinal(payload).joinToString("") { "%02x".format(it) }
        }

        private fun secretKey(): SecretKey? = try {
            val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            (store.getKey(ALIAS, null) as? SecretKey) ?: run {
                val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_HMAC_SHA256, "AndroidKeyStore")
                generator.init(
                    KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY).build(),
                )
                generator.generateKey()
            }
        } catch (exception: Exception) {
            Log.w(TAG, "update witness key is unavailable", exception)
            null
        }
    }

    private companion object {
        const val TAG = "MigaUpdateState"
        const val ALIAS = "miga_update_sequence_hmac"
    }
}
