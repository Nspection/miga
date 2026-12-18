package org.miga.android

import android.content.SharedPreferences
import org.json.JSONObject
import java.security.MessageDigest
import java.util.UUID

/**
 * MIGA-32 §3.4: a confirmed invitation/port change first stores the *access* (credential
 * reference + link) durably, and only then describes the real network delta as a draft.
 * The journal records operationId/credentialRef/state so an interrupted commit is visible
 * on the next start; it must never contain an invitation, secret or token.
 */
enum class AccessJournalState { PREPARED, SECRET_STORED, ACCESS_STORED, COMPLETED, FAILED }

data class AccessJournalEntry(
    val operationId: String,
    val fingerprint: String,
    val clientId: String,
    val targetProfileId: String,
    val credentialRef: String,
    val state: AccessJournalState,
    val error: String? = null,
) {
    fun encode(): String = JSONObject().apply {
        put("operationId", operationId)
        put("fingerprint", fingerprint)
        put("clientId", clientId)
        put("targetProfileId", targetProfileId)
        put("credentialRef", credentialRef)
        put("state", state.name)
        if (error != null) put("error", error)
    }.toString()

    companion object {
        fun decode(raw: String): AccessJournalEntry? = try {
            val json = JSONObject(raw)
            AccessJournalEntry(
                operationId = json.getString("operationId"),
                fingerprint = json.getString("fingerprint"),
                clientId = json.optString("clientId"),
                targetProfileId = json.optString("targetProfileId"),
                credentialRef = json.optString("credentialRef"),
                state = AccessJournalState.valueOf(json.getString("state")),
                error = json.optString("error").ifEmpty { null },
            )
        } catch (_: Exception) {
            null
        }
    }
}

interface AccessJournalStore {
    fun readAll(): List<AccessJournalEntry>
    fun save(entry: AccessJournalEntry)
    fun remove(operationId: String)
    fun findCompleted(fingerprint: String): AccessJournalEntry? =
        readAll().lastOrNull { it.fingerprint == fingerprint && it.state == AccessJournalState.COMPLETED }
}

internal data class AccessCommitResult(
    val settings: SavedSettings,
    val profileId: String,
    val created: Boolean,
    val repeated: Boolean,
)

internal data class PortAccessCommit(
    val settings: SavedSettings,
    val profile: ServerProfile,
    val session: ServerSession,
    val changed: Boolean,
)

internal data class PackageAccessCommit(
    val settings: SavedSettings,
    val imported: Set<String>,
    val changed: Boolean,
)

/** A hash is enough for idempotency and recovery; the invitation itself never enters the journal. */
internal fun accessFingerprint(value: String): String =
    MessageDigest.getInstance("SHA-256").digest(value.trim().encodeToByteArray())
        .joinToString("") { "%02x".format(it) }

internal class SharedPreferencesAccessJournal(private val prefs: SharedPreferences) : AccessJournalStore {
    override fun readAll(): List<AccessJournalEntry> = prefs.all.values
        .filterIsInstance<String>()
        .mapNotNull { raw -> if (raw.startsWith("{")) AccessJournalEntry.decode(raw) else null }

    override fun save(entry: AccessJournalEntry) {
        check(prefs.edit().putString("op:" + entry.operationId, entry.encode()).commit()) {
            "Не удалось сохранить журнал доступа"
        }
    }

    override fun remove(operationId: String) {
        check(prefs.edit().remove("op:" + operationId).commit()) { "Не удалось сохранить журнал доступа" }
    }
}

/**
 * Applies a confirmed invitation (or device invitation) to the durable store and synchronizes
 * both editor baselines. The durable write is network-neutral: activity, primary selection
 * and rules are only proposed in the draft, never silently activated by saving access.
 */
internal class AccessOperations(
    private val persistent: SettingsRepository,
    private val journal: AccessJournalStore,
) {
    suspend fun importInvitation(
        editor: SettingsEditor,
        id: String?,
        name: String,
        value: String,
        operationId: String = UUID.randomUUID().toString(),
        deviceRequest: String? = null,
    ): SavedSettings {
        val qr = parseServerQr(value.trim())
        require(!qr.needsClaim) { "Откройте приглашение в разделе администрирования" }
        val oldDraft = editor.read().decode()
        val hadDocument = editor.hasCommittedDocument
        val result = persistent.commitAccessInvitation(
            id, name, InvitationSecret(qr.invitation), journal, operationId, deviceRequest,
        )
        if (result.repeated) return oldDraft
        val candidate = oldDraft.mergeAccessCommit(
            result.settings, result.profileId, created = result.created, hadDocument = hadDocument,
        )
        editor.applyAccessCommit(result.settings, candidate)
        return candidate
    }

    suspend fun recover() {
        persistent.recoverAccessJournal(journal)
    }

    /**
     * MIGA-32 §3.4: a confirmed package import commits its access part (invitations and
     * replaced credentials) durably and neutrally; routing/rules/activity of the package stay
     * a network draft. A package without invitations keeps the old draft-only path.
     */
    suspend fun applyPackage(
        editor: SettingsEditor,
        preview: PackagePreview,
        theme: ThemeChoice? = null,
        persistTheme: suspend (ThemeChoice) -> Unit = {},
    ): SavedSettings {
        val stored = editor.read()
        check(stored.decode() == preview.before) { "Настройки изменились. Повторите предпросмотр." }
        val imported = preview.after.profiles.filter { it.secretRef in preview.secrets }.mapTo(mutableSetOf()) { it.id }
        val commit = persistent.commitPackageAccess(preview.after, preview.secrets, preview.replacedRefs, journal)
        var draft = preview.after
        for (id in imported) {
            val base = commit.settings.profiles.firstOrNull { it.id == id } ?: continue
            val profile = draft.profiles.firstOrNull { it.id == id } ?: continue
            if (profile.enabled == base.enabled) continue
            val neutral = draft.copy(profiles = draft.profiles.map {
                if (it.id == id) it.copy(enabled = base.enabled) else it
            })
            val required = neutral.full.profileId == id || neutral.activeProfileId == id || id in neutral.ruleUsers()
            if (!required) draft = neutral
        }
        stored.checkWrite(draft, stored.routing)
        editor.applyAccessCommit(commit.settings, draft)
        if (theme != null) editor.saveTheme(theme, persistTheme)
        return draft
    }
}

/**
 * Merge a durable access commit into the current draft. Existing unrelated draft edits are
 * preserved; only the imported profile receives the committed access fields. The legacy
 * "first invitation becomes active" behaviour survives only as a network draft, never as a
 * durable side effect, and is dropped again when the profile is not a real selection target.
 */
internal fun SavedSettings.mergeAccessCommit(
    committed: SavedSettings,
    profileId: String,
    created: Boolean,
    hadDocument: Boolean,
): SavedSettings {
    val base = committed.profiles.single { it.id == profileId }
    val existing = profiles.firstOrNull { it.id == profileId }
    val wasUsable = !created && existing != null && !existing.requiresInvitation
    if (wasUsable) {
        // Replacing a credential of an already usable profile: keep the draft's activity and
        // visibility decisions, but adopt the committed access identity/endpoint fields.
        val merged = base.copy(
            enabled = existing!!.enabled && !existing.hiddenFromRoutes,
            hiddenFromRoutes = existing.hiddenFromRoutes,
        )
        return copy(profiles = profiles.map { if (it.id == profileId) merged else it })
    }
    // A new profile, or a placeholder that has just received its first invitation.
    val mergedProfile = base.copy(
        enabled = !base.hiddenFromRoutes,
        hiddenFromRoutes = existing?.hiddenFromRoutes ?: base.hiddenFromRoutes,
    )
    val draftProfiles = if (existing == null) profiles + mergedProfile
        else profiles.map { if (it.id == profileId) mergedProfile else it }
    val candidate = copy(
        profiles = draftProfiles,
        activeProfileId = activeProfileId ?: profileId.takeUnless { mergedProfile.hiddenFromRoutes },
        full = when {
            mergedProfile.hiddenFromRoutes -> full
            existing == null && !hadDocument -> full.copy(enabled = true, profileId = profileId)
            existing == null && full.enabled && profiles.isEmpty() -> full.copy(profileId = profileId)
            else -> full
        },
    )
    if (mergedProfile.hiddenFromRoutes) return candidate
    val neutral = candidate.copy(profiles = candidate.profiles.map {
        if (it.id == profileId) it.copy(enabled = base.enabled) else it
    })
    // Keep the activation only when it is the real selection/rule dependency; otherwise the
    // new server stays inactive exactly like the design ("сохраняется сразу и не активен").
    val required = neutral.full.profileId == profileId || neutral.activeProfileId == profileId ||
        profileId in neutral.ruleUsers()
    return if (required) candidate else neutral
}
