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

/**
 * Persistent update state: DataStore Preferences plus two no-backup witness files per channel
 * (sequence and revocation) authenticated with an Android Keystore HMAC key.
 *
 * Two independent counters (ARCH-A-REVOCATION.md §3): the artifact `sequence` is written
 * only after the APK passed size/hash/identity (F-04), the revocation data is written
 * right after the manifest was authenticated and never decreases.
 */
internal class UpdateStateStore(private val context: Context) {
    private val storage = WitnessStorage(File(context.noBackupFilesDir, "update"), { secretKey() }) { Log.w(TAG, it) }
    private val sequenceWitness = SequenceWitness(storage)
    private val revocationWitness = RevocationWitness(storage)

    suspend fun readState(channel: String): StoredUpdateState {
        val preferences = context.updateDataStore.data.first()
        val storedSequence = preferences[longPreferencesKey("sequence_$channel")] ?: 0L
        val storedSha = preferences[stringPreferencesKey("manifest_sha256_$channel")]
        val storedKeyId = preferences[stringPreferencesKey("key_id_$channel")]
        val storedRevocation = preferences[longPreferencesKey("revocation_sequence_$channel")] ?: 0L
        val storedKeys = splitSet(preferences[stringPreferencesKey("revoked_keys_$channel")])
        val storedReleases = splitSet(preferences[stringPreferencesKey("revoked_releases_$channel")])
        val storedPause = preferences[longPreferencesKey("pause_sequence_$channel")] ?: 0L
        val sequenceRecord = runCatching { sequenceWitness.read(channel) }.getOrNull()
        val revocationRecord = runCatching { revocationWitness.read(channel) }.getOrNull()
        if (UpdateStateRules.diverges(storedSequence, sequenceRecord?.sequence)) {
            Log.w(TAG, "update state divergence for channel $channel; using the higher sequence")
        }
        val sequence = UpdateStateRules.effective(storedSequence, sequenceRecord?.sequence)
        val sha = when {
            sequenceRecord == null -> storedSha
            sequence > storedSequence -> sequenceRecord.manifestSha256
            sequenceRecord.sequence > storedSequence -> sequenceRecord.manifestSha256
            storedSha != null -> storedSha
            else -> sequenceRecord.manifestSha256
        }
        val keyId = if (sequence > storedSequence) sequenceRecord?.keyId else storedKeyId ?: sequenceRecord?.keyId
        val revocationSequence = maxOf(storedRevocation, revocationRecord?.revocationSequence ?: 0L)
        val pauseSequence = maxOf(storedPause, revocationRecord?.pauseSequence ?: 0L)
        return StoredUpdateState(
            sequence = sequence,
            manifestSha256 = sha,
            keyId = keyId,
            revocationSequence = revocationSequence,
            revokedKeys = storedKeys + (revocationRecord?.revokedKeys ?: emptySet()),
            revokedReleases = storedReleases + (revocationRecord?.revokedReleases ?: emptySet()),
            pauseSequence = pauseSequence,
        )
    }

    suspend fun read(channel: String): Long = readState(channel).sequence

    /**
     * R1: persists the authenticated revocation data immediately. Monotonic: the counter
     * never decreases and the sets only grow. Fails closed with `UPD_STATE`.
     */
    suspend fun recordRevocation(
        channel: String,
        revocationSequence: Long,
        revokedKeys: Set<String>,
        revokedReleases: Set<String>,
    ) {
        val stored = readState(channel)
        if (revocationSequence < stored.revocationSequence) {
            updateFailure(UpdateCodes.STATE, "refusing to lower the stored revocation sequence")
        }
        val merged = stored.copy(
            revocationSequence = maxOf(revocationSequence, stored.revocationSequence),
            revokedKeys = stored.revokedKeys + revokedKeys,
            revokedReleases = stored.revokedReleases + revokedReleases,
        )
        persistRevocation(channel, merged)
        Log.i(TAG, "revocation saved seq=${merged.revocationSequence} revoked_keys=${merged.revokedKeys.size} " +
            "revoked_releases=${merged.revokedReleases.size}")
    }

    /**
     * R4: persists the signed pause (`revoked:true`). It survives a restart and blocks every
     * install from a cached artifact; only a newer trusted `revoked:false` manifest lifts it.
     */
    suspend fun recordPause(channel: String, sequence: Long) {
        val stored = readState(channel)
        val paused = PauseRules.recordPause(stored, sequence)
        if (paused.pauseSequence == stored.pauseSequence) return
        persistRevocation(channel, paused)
        Log.i(TAG, "channel paused by signed manifest seq=${paused.pauseSequence}")
    }

    /** R4: a newer trusted manifest without `revoked:true` lifts the persisted pause. */
    suspend fun clearPause(channel: String) {
        val stored = readState(channel)
        if (!PauseRules.isPaused(stored)) return
        persistRevocation(channel, PauseRules.lift(stored))
        Log.i(TAG, "signed pause lifted")
    }

    /**
     * R2.4/F-04: records an accepted artifact. Equality is allowed only for the same
     * manifest SHA-256; a lower sequence is a replay and an equal sequence with another
     * SHA-256 is `UPD_SEQUENCE_CONFLICT`.
     */
    suspend fun write(
        channel: String,
        sequence: Long,
        keyId: String,
        manifestSha256: String,
        revocationSequence: Long = 0,
        revokedKeys: Set<String> = emptySet(),
        revokedReleases: Set<String> = emptySet(),
    ) {
        val stored = readState(channel)
        when (UpdateStateRules.sequenceDecision(stored, sequence, manifestSha256)) {
            SequenceDecision.REPLAY -> updateFailure(UpdateCodes.SEQUENCE, "refusing to lower the stored update sequence")
            SequenceDecision.CONFLICT -> updateFailure(
                UpdateCodes.SEQUENCE_CONFLICT,
                "manifest changed without sequence increase: saved=${stored.manifestSha256}, " +
                    "candidate=$manifestSha256, sequence=$sequence",
            )
            SequenceDecision.ACCEPT, SequenceDecision.RETRY -> Unit
        }
        if (revocationSequence < stored.revocationSequence) {
            updateFailure(UpdateCodes.STATE, "refusing to lower the stored revocation sequence")
        }
        val merged = stored.copy(
            sequence = sequence,
            keyId = keyId,
            manifestSha256 = manifestSha256,
            revocationSequence = maxOf(revocationSequence, stored.revocationSequence),
            revokedKeys = stored.revokedKeys + revokedKeys,
            revokedReleases = stored.revokedReleases + revokedReleases,
        )
        context.updateDataStore.edit { preferences ->
            preferences[longPreferencesKey("sequence_$channel")] = merged.sequence
            preferences[longPreferencesKey("revocation_sequence_$channel")] = merged.revocationSequence
            preferences[stringPreferencesKey("revoked_keys_$channel")] = merged.revokedKeys.sorted().joinToString("\n")
            preferences[stringPreferencesKey("revoked_releases_$channel")] = merged.revokedReleases.sorted().joinToString("\n")
            preferences[stringPreferencesKey("key_id_$channel")] = keyId
            preferences[stringPreferencesKey("manifest_sha256_$channel")] = manifestSha256
            preferences[longPreferencesKey("pause_sequence_$channel")] = merged.pauseSequence
        }
        runCatching { sequenceWitness.write(channel, merged.sequence, keyId, manifestSha256) }
            .onFailure { Log.w(TAG, "update witness could not be written", it) }
        runCatching { revocationWitness.write(channel, merged) }
            .onFailure { Log.w(TAG, "revocation witness could not be written", it) }
        verifyStored(channel, merged, "artifact")
    }

    private suspend fun persistRevocation(channel: String, state: StoredUpdateState) {
        context.updateDataStore.edit { preferences ->
            preferences[longPreferencesKey("revocation_sequence_$channel")] = state.revocationSequence
            preferences[stringPreferencesKey("revoked_keys_$channel")] = state.revokedKeys.sorted().joinToString("\n")
            preferences[stringPreferencesKey("revoked_releases_$channel")] = state.revokedReleases.sorted().joinToString("\n")
            preferences[longPreferencesKey("pause_sequence_$channel")] = state.pauseSequence
        }
        runCatching { revocationWitness.write(channel, state) }
            .onFailure { Log.w(TAG, "revocation witness could not be written", it) }
        verifyStored(channel, state, "revocation")
    }

    /** R1.5: read-back and compare the durable state before any download/install proceeds. */
    private suspend fun verifyStored(channel: String, expected: StoredUpdateState, what: String) {
        val actual = readState(channel)
        val matches = actual.sequence == expected.sequence &&
            actual.manifestSha256 == expected.manifestSha256 &&
            actual.revocationSequence == expected.revocationSequence &&
            actual.pauseSequence == expected.pauseSequence &&
            actual.revokedKeys.containsAll(expected.revokedKeys) &&
            actual.revokedReleases.containsAll(expected.revokedReleases)
        if (!matches) {
            updateFailure(UpdateCodes.STATE, "$what state did not persist: expected " +
                "seq=${expected.sequence}/${expected.revocationSequence}, " +
                "actual seq=${actual.sequence}/${actual.revocationSequence}")
        }
    }

    private fun splitSet(value: String?): Set<String> =
        value.orEmpty().split('\n').filter { it.isNotBlank() }.toSet()

    internal class WitnessStorage(
        val directory: File,
        val key: () -> SecretKey?,
        val warn: (String) -> Unit,
    )

    internal abstract class Witness(
        protected val storage: WitnessStorage,
        private val qaName: String,
        private val stableName: String,
    ) {
        // Only QA existed before channel separation. Keep its original files in place.
        private fun file(channel: String) = File(storage.directory, when (channel) {
            "qa" -> qaName
            "stable" -> stableName
            else -> updateFailure(UpdateCodes.STATE, "unknown update channel")
        })

        protected fun readTree(channel: String): JObject? {
            val file = file(channel)
            if (!file.isFile) return null
            val text = runCatching { file.readText(Charsets.UTF_8) }.getOrNull() ?: return null
            return runCatching { CanonicalJson.parse(text, UpdateCodes.STATE) as? JObject }.getOrNull()
        }

        protected fun writeTree(channel: String, values: Map<String, JsonValue>) {
            val file = file(channel)
            val ordered = linkedMapOf<String, JsonValue>()
            ordered.putAll(values.toSortedMap())
            val bytes = CanonicalJson.write(JObject(ordered))
            file.parentFile?.mkdirs()
            val temporary = File(file.parentFile, file.name + ".tmp")
            temporary.writeBytes(bytes)
            if (!temporary.renameTo(file)) {
                file.writeBytes(bytes)
                temporary.delete()
            }
        }

        protected fun hmac(value: String): String? {
            val key = storage.key() ?: return null
            val mac = Mac.getInstance("HmacSHA256").apply { init(key) }
            return mac.doFinal(value.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }
        }

        protected fun matches(stored: String?, computed: String?): Boolean {
            if (stored == null || computed == null) return false
            return MessageDigest.isEqual(stored.toByteArray(), computed.toByteArray())
        }
    }

    internal class SequenceWitness(storage: WitnessStorage) : Witness(storage, "state.bin", "state-stable.bin") {
        data class Record(val sequence: Long, val manifestSha256: String?, val keyId: String?)

        fun read(channel: String): Record? {
            val json = readTree(channel) ?: return null
            val storedChannel = (json.values["channel"] as? JString)?.value ?: return null
            if (storedChannel != channel) return null
            val sequence = (json.values["sequence"] as? JNumber)?.value ?: return null
            val keyId = (json.values["key_id"] as? JString)?.value ?: return null
            val manifestSha256 = (json.values["manifest_sha256"] as? JString)?.value ?: return null
            val expected = (json.values["hmac"] as? JString)?.value ?: return null
            if (!matches(expected, hmac("$channel\n$sequence\n$keyId\n$manifestSha256"))) {
                storage.warn("update witness HMAC mismatch")
                return null
            }
            return Record(sequence, manifestSha256, keyId)
        }

        fun write(channel: String, sequence: Long, keyId: String, manifestSha256: String) {
            val digest = hmac("$channel\n$sequence\n$keyId\n$manifestSha256") ?: return
            writeTree(channel, linkedMapOf(
                "channel" to JString(channel),
                "hmac" to JString(digest),
                "key_id" to JString(keyId),
                "manifest_sha256" to JString(manifestSha256),
                "sequence" to JNumber(sequence),
            ))
        }
    }

    internal class RevocationWitness(storage: WitnessStorage) :
        Witness(storage, "revocation.bin", "revocation-stable.bin") {
        data class Record(
            val revocationSequence: Long,
            val revokedKeys: Set<String>,
            val revokedReleases: Set<String>,
            val pauseSequence: Long,
        )

        fun read(channel: String): Record? {
            val json = readTree(channel) ?: return null
            val storedChannel = (json.values["channel"] as? JString)?.value ?: return null
            if (storedChannel != channel) return null
            val sequence = (json.values["revocation_sequence"] as? JNumber)?.value ?: return null
            val keys = (json.values["revoked_keys"] as? JArray)?.values?.mapNotNull { (it as? JString)?.value }?.toSet()
                ?: emptySet()
            val releases = (json.values["revoked_releases"] as? JArray)?.values?.mapNotNull { (it as? JString)?.value }?.toSet()
                ?: emptySet()
            val pause = (json.values["pause_sequence"] as? JNumber)?.value ?: 0L
            val expected = (json.values["hmac"] as? JString)?.value ?: return null
            if (!matches(expected, hmac(payload(channel, sequence, keys, releases, pause)))) {
                storage.warn("revocation witness HMAC mismatch")
                return null
            }
            return Record(sequence, keys, releases, pause)
        }

        fun write(channel: String, state: StoredUpdateState) {
            val digest = hmac(
                payload(channel, state.revocationSequence, state.revokedKeys, state.revokedReleases, state.pauseSequence),
            ) ?: return
            writeTree(channel, linkedMapOf(
                "channel" to JString(channel),
                "hmac" to JString(digest),
                "pause_sequence" to JNumber(state.pauseSequence),
                "revocation_sequence" to JNumber(state.revocationSequence),
                "revoked_keys" to JArray(state.revokedKeys.sorted().map { JString(it) }),
                "revoked_releases" to JArray(state.revokedReleases.sorted().map { JString(it) }),
            ))
        }

        private fun payload(
            channel: String,
            sequence: Long,
            keys: Set<String>,
            releases: Set<String>,
            pause: Long,
        ): String = "$channel\n$sequence\n${keys.sorted().joinToString(",")}\n" +
            "${releases.sorted().joinToString(",")}\n$pause"
    }

    private companion object {
        const val TAG = "MigaUpdateState"
        const val ALIAS = "miga_update_sequence_hmac"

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
}
