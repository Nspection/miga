package org.miga.android

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.core.stringSetPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import kotlinx.coroutines.flow.first
import java.io.File
import java.security.KeyStore
import java.security.SecureRandom
import java.util.Base64
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

private val Context.settingsDataStore by preferencesDataStore(name = "miga_settings")

enum class ThemeChoice {
    SYSTEM, LIGHT, DARK;
    companion object {
        fun fromStored(value: String?): ThemeChoice = entries.firstOrNull { it.name == value } ?: SYSTEM
    }
}

class DataStoreSettings internal constructor(private val dataStore: DataStore<Preferences>,
                                             private val roles: LegacyAdministrationProfiles) : SettingsStore {
    constructor(context: Context) : this(context.settingsDataStore,
        LegacyAdministrationProfiles(VpsDirectoryStore(context)))

    private val routingKey = stringPreferencesKey("routing_lists")
    private fun backup(data: androidx.datastore.preferences.core.MutablePreferences) {
        val done = booleanPreferencesKey("before_1_4_saved")
        if (data[done] == true) return
        // DataStore commits the old snapshot and replacement in one private transaction.
        data[document]?.let { data[stringPreferencesKey("before_1_4_document")] = it }
        data[routingKey]?.let { data[stringPreferencesKey("before_1_4_routing_lists")] = it }
        data[fullProfile]?.let { data[stringPreferencesKey("before_1_4_full_profile")] = it }
        data[fullEnabled]?.let { data[booleanPreferencesKey("before_1_4_full_enabled")] = it }
        data[fullStrict]?.let { data[booleanPreferencesKey("before_1_4_full_strict")] = it }
        data[themeKey]?.let { data[stringPreferencesKey("before_1_4_theme")] = it }
        data[done] = true
    }
    private val document = stringPreferencesKey("document")
    private val fullEnabled = booleanPreferencesKey("full_enabled")
    private val fullProfile = stringPreferencesKey("full_profile")
    private val fullStrict = booleanPreferencesKey("full_strict")
    private val themeKey = stringPreferencesKey("theme")
    private val migrated = stringPreferencesKey("nspection_v9_sha256")
    private val legacyProfiles = stringSetPreferencesKey(legacyAdminProfilesKey)
    private fun stored(preferences: androidx.datastore.preferences.core.Preferences) =
        StoredSettings(preferences[document], FullPreferences(preferences[fullEnabled] ?: false,
            preferences[fullProfile], preferences[fullStrict] ?: false), ThemeChoice.fromStored(preferences[themeKey]),
            preferences[routingKey], when (val value = preferences.asMap()[legacyProfiles]) {
                null -> null
                is Set<*> -> checkedLegacyProfiles(value)
                else -> emptySet()
            })

    private fun migrate(data: androidx.datastore.preferences.core.MutablePreferences) {
        if (data[migrated] != null) {
            check(data[routingKey] == null) { "Найдена вторая библиотека. Данные сохранены." }
            return
        }
        val original = stored(data)
        val updated = if (original.document == null && original.routing == null) original else original.upgrade()
        // Keep this snapshot separate from older 1.4 backups. The DataStore edit is atomic.
        fun snapshot(key: String, value: String?) {
            if (value != null) data[stringPreferencesKey("before_v9_" + key)] = value
        }
        snapshot("document", original.document)
        snapshot("routing_lists", original.routing)
        snapshot("theme", original.theme.name)
        snapshot("full_profile", original.full.profileId)
        snapshot("full_enabled", original.full.enabled.toString())
        snapshot("full_strict", original.full.strict.toString())
        snapshot("sha256", original.snapshotHash())
        backup(data)
        updated.document?.let { data[document] = it }
        data.remove(routingKey)
        data[migrated] = updated.snapshotHash()
    }
    override suspend fun read(): StoredSettings {
        val data = dataStore.data.first()
        return stored(if (data[migrated] != null && data[routingKey] == null) data
            else dataStore.edit { migrate(it) })
    }
    internal suspend fun writeTheme(theme: ThemeChoice) {
        dataStore.edit { migrate(it); backup(it); it[themeKey] = theme.name }
    }

    override suspend fun write(document: String, full: FullPreferences) = write(document, full, null)
    override suspend fun write(document: String, full: FullPreferences, theme: ThemeChoice?) =
        persist(document, full, theme, null, null, null)
    override suspend fun writeRouting(document: String, full: FullPreferences, theme: ThemeChoice?, expected: String?, routing: String) =
        persist(document, full, theme, expected, routing, null)
    override suspend fun writeExpected(expected: StoredSettings, document: String, full: FullPreferences, theme: ThemeChoice?) =
        persist(document, full, theme, null, null, expected)
    override suspend fun writeRoutingExpected(expected: StoredSettings, document: String, full: FullPreferences, theme: ThemeChoice?, routing: String) =
        persist(document, full, theme, expected.routing, routing, expected)

    private suspend fun persist(document: String, full: FullPreferences, theme: ThemeChoice?, expected: String?, routing: String?,
                               expectedState: StoredSettings?) {
        dataStore.edit {
            migrate(it)
            val previous = it[routingKey]
            if (routing != null) check(previous == expected) { "Списки изменились. Повторите действие." }
            if (expectedState != null) {
                // Expected-document CAS inside the same DataStore transaction: a concurrent
                // rename/log/access/Apply write makes this writer retry instead of overwriting it.
                val currentDocument = it[this.document]
                val currentFull = FullPreferences(it[fullEnabled] ?: false, it[fullProfile], it[fullStrict] ?: false)
                if (currentDocument != expectedState.document || currentFull != expectedState.full || previous != expectedState.routing)
                    throw SettingsConflictException()
            }
            val current = stored(it)
            val next = SettingsCodec.decode(document)
            if (next.profiles.any { row -> row.vpnMirrorId != null || row.adminMirrorId != null })
                next.checkMirrorChangesFrom(current.decode(), roles::sshMirrorUsers)
            StoredSettings(it[this.document], routing = previous).checkWrite(next, routing ?: previous)
            if (current.legacyAdministrationProfiles.isNullOrEmpty()) {
                it[legacyProfiles] = roles.freezeForSave(current)
            }
            backup(it)
            if (routing != null) it[routingKey] = routing
            it[this.document] = document
            it[fullEnabled] = full.enabled
            if (full.profileId == null) it.remove(fullProfile) else it[fullProfile] = full.profileId
            it[fullStrict] = full.strict
            if (theme != null) it[themeKey] = theme.name
        }
    }
}

class KeystoreSecretStore(context: Context) : SecretStore by DispatchingSecretStore(KeystoreFiles(context))

internal object DeviceSeatKey {
    private const val reference = "ec1202c9-5144-4527-ae6d-db99c46db83c"

    @Synchronized fun read(context: Context): ByteArray? = try {
        val files = ProtectedFiles(context, "device-seat", "miga_device_seat_v1")
        if (!files.exists(reference)) {
            val seed = ByteArray(32).also(SecureRandom()::nextBytes)
            try { files.put(reference, reference, Base64.getEncoder().encodeToString(seed), replace = false) }
            finally { seed.fill(0) }
        }
        Base64.getDecoder().decode(files.read(reference, reference)).also { check(it.size == 32) }
    } catch (_: Exception) {
        null
    }
}

private class KeystoreFiles(context: Context) : BlockingSecretStore {
    private val files = ProtectedFiles(context, "secrets", "miga_profile_invitations_v2")
    override fun put(ref: String, keys: InvitationSecret) {
        parseServerQr(keys.invitation)
        files.put(ref, ref, keys.invitation, replace = false)
    }
    override fun get(ref: String): InvitationSecret {
        val value = files.read(ref, ref)
        parseServerQr(value)
        return InvitationSecret(value)
    }
    override fun delete(ref: String) = files.delete(ref)
}

internal class ProtectedFiles(private val context: Context, private val folder: String, private val alias: String) : SshCredentialFiles {
    private fun directory(): File = File(context.noBackupFilesDir, folder)
        .also { check(it.isDirectory || it.mkdirs()) }

    private fun file(ref: String): File {
        require(UUID.fromString(ref).toString() == ref) { "Invalid secret reference" }
        return File(directory(), ref)
    }

    private fun key(create: Boolean): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").also { it.load(null) }
        val existing = store.getKey(alias, null) as? SecretKey
        if (existing != null) return existing
        if (!create) throw SecretUnavailable()
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        generator.init(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setKeySize(256)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setRandomizedEncryptionRequired(true)
            .build())
        return generator.generateKey()
    }

    override fun put(ref: String, contextKey: String, value: String, replace: Boolean) {
        val target = file(ref)
        check(replace || !target.exists()) { "Secret reference already exists" }
        require(value.toByteArray(Charsets.UTF_8).size in 1..4096)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key(true)) // Provider creates a fresh random IV.
        cipher.updateAAD(contextKey.toByteArray(Charsets.UTF_8))
        val ciphertext = cipher.doFinal(value.toByteArray(Charsets.UTF_8))
        val iv = cipher.iv
        check(iv.size == 12) { "Unsupported nonce length" }
        val temporary = File.createTempFile("key-", ".tmp", directory())
        try {
            java.io.FileOutputStream(temporary).use { output ->
                output.write(byteArrayOf(2) + iv + ciphertext)
                output.fd.sync()
            }
            check(temporary.renameTo(target)) { "Could not save keys" }
        } finally { temporary.delete() }
    }

    override fun read(ref: String, contextKey: String): String {
        try {
            val data = file(ref).readBytes()
            if (data.size !in 30..4125 || data[0] != 2.toByte()) throw SecretUnavailable()
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, key(false), GCMParameterSpec(128, data.copyOfRange(1, 13)))
            cipher.updateAAD(contextKey.toByteArray(Charsets.UTF_8))
            val plain = cipher.doFinal(data.copyOfRange(13, data.size))
            return try { plain.toString(Charsets.UTF_8) } finally { plain.fill(0) }
        } catch (_: Exception) { throw SecretUnavailable() }
    }

    override fun exists(ref: String): Boolean = file(ref).exists()

    override fun delete(ref: String) {
        val target = file(ref)
        check(!target.exists() || target.delete()) { "Could not delete old keys" }
    }
}
