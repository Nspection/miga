package org.miga.android

internal data class RoutingView(
    val draft: StoredSettings,
    val committedMode: RoutesMode?,
    val pending: Boolean,
) {
    val sourceLabel: String get() {
        val current = if (committedMode == RoutesMode.LISTS) "Правила из списков" else "Обычные правила"
        if (!pending) return current
        val next = if (draft.compiled) "Правила из списков" else "Обычные правила"
        return "Сейчас — $current\nЧерновик — $next\nНажмите «Применить изменения», чтобы сохранить черновик."
    }
}

// Names are metadata. They must not survive as a network draft after an immediate write.
internal fun SavedSettings.networkProjection(): SavedSettings =
    copy(profiles = profiles.map { it.copy(name = "") })

internal class SettingsEditor(private val savedSecrets: SecretStore) : SettingsStore, SecretStore {
    private var saved = StoredSettings(null)
    private var edited = saved
    private val pendingSecrets = mutableMapOf<String, InvitationSecret>()
    private val removed = mutableSetOf<String>()

    fun routingView() = RoutingView(edited, saved.library?.mode,
        routingChanged || (edited.library != null && !edited.decode().sameRoutes(original)))

    val originalRouting get() = saved.routing
    val routingChanged get() = edited.routing != saved.routing
    /** Synchronous read of the current draft for UI state recomputation (e.g. UDP warmup staged). */
    val draftSettings: SavedSettings get() = edited.decode()

    fun switchRouting(): SavedSettings {
        val previous = edited.library ?: throw ListsUnavailableException()
        val current = edited.decode()
        val next = if (edited.compiled) previous.copy(mode = RoutesMode.ORDINARY)
            else previous.copy(mode = RoutesMode.LISTS, ordinary = current.ordinaryRoutes())
        val result = if (edited.compiled) current.withOrdinaryRoutes(previous.ordinary)
            else current.withCompiledRoutes(RoutingListsCompiler.compile(current, next))
        val routing = RoutingListsCodec.encode(next)
        edited.checkWrite(result, routing)
        edited = edited.copy(document = SettingsCodec.encode(result), routing = routing)
        return result
    }

    val original get() = saved.decode()
    val originalTheme get() = saved.theme
    val theme get() = edited.theme
    /**
     * Only VPN/next-start edits are a draft. Renaming a profile, changing a rule-list
     * name and theme selection are persisted by their own immediate paths.
     */
    val networkChanged get() = routingChanged || edited.decode().networkProjection() != original.networkProjection()

    /** Legacy full diff for editor-only callers/tests. The UI gate uses networkChanged. */
    val hasChanges get() = routingChanged || edited.decode() != original || edited.theme != saved.theme

    fun load(settings: StoredSettings) {
        saved = settings
        discard()
    }

    fun discard() {
        edited = saved
        pendingSecrets.clear()
        removed.clear()
    }

    fun stageVpnReplacement(target: ServerProfile, qr: ServerQr, mirrorId: String? = target.vpnMirrorId): SavedSettings {
        val draft = edited.decode()
        val existing = draft.profiles.singleOrNull { it.id == target.id }
        check(existing != null && original.profiles.any { it == target } && !existing.hiddenFromRoutes) {
            "Профиль изменился. Откройте приглашение заново."
        }
        draft.requireMirrorAssignment(mirrorId, target.id, qr.address, false)
        val access = InvitationSecret(qr.invitation)
        if (pendingSecrets[existing.secretRef] == access && existing.vpnMirrorId == mirrorId) return draft
        check(existing.secretRef == target.secretRef) { "Сначала примените или отмените подготовленную замену доступа." }
        val ref = java.util.UUID.randomUUID().toString()
        val next = draft.copy(profiles = draft.profiles.map {
            if (it.id != target.id) it else it.copy(address = qr.address, firstPort = qr.firstPort,
                lastPort = qr.lastPort, secretRef = ref, requiresInvitation = false, vpnMirrorId = mirrorId,
                pinned = qr.pinned, awg = qr.awg, adminMirrorId = if (qr.fixedRoute) null else it.adminMirrorId)
        })
        edited.checkWrite(next, edited.routing)
        val document = SettingsCodec.encode(next)
        pendingSecrets[ref] = access
        edited = edited.copy(document = document)
        return next
    }

    fun commitProtocol(limit: ProtocolLimit) {
        saved = saved.copy(document = SettingsCodec.encode(original.copy(protocolLimit = limit)))
        edited = edited.copy(document = SettingsCodec.encode(edited.decode().copy(protocolLimit = limit)))
    }

    fun selectTheme(theme: ThemeChoice) {
        edited = edited.copy(theme = theme)
    }

    /** Sync the saved metadata baseline after a successful DataStore write. */
    fun renameSavedProfile(id: String, name: String) {
        fun SavedSettings.renamed() = copy(profiles = profiles.map { profile ->
            if (profile.id == id) profile.copy(name = name) else profile
        })
        val committed = saved.decode().renamed()
        saved = saved.copy(document = SettingsCodec.encode(committed))
        edited = edited.copy(document = SettingsCodec.encode(edited.decode().renamed()))
    }

    /** F6: sync both editor baselines after an immediate durable rule-list rename. */
    suspend fun submitRuleList(expected: SavedSettings, result: SavedSettings,
                               persistent: SettingsRepository, repository: SettingsRepository): SavedSettings {
        val current = read().decode()
        require(current == expected || routingDefaults(current) == expected) { "Настройки изменились. Повторите просмотр." }
        val oldNames = current.library.lists.associate { it.id to it.name }
        for (list in result.library.lists) {
            val oldName = oldNames[list.id] ?: continue
            if (oldName != list.name && original.library.lists.any { it.id == list.id }) {
                val committed = persistent.renameRuleList(list.id, list.name)
                renameSavedRuleList(list.id, committed.library.lists.first { it.id == list.id }.name)
            }
        }
        return repository.commitRoutes(routingDefaults(read().decode()), result)
    }

    fun renameSavedRuleList(id: String, name: String) {
        fun StoredSettings.renamed(): StoredSettings {
            val settings = decode()
            val library = settings.library.copy(lists = settings.library.lists.map {
                if (it.id == id) it.copy(name = name) else it
            })
            val routing = routing?.let { raw ->
                val decoded = RoutingListsCodec.decode(raw)
                RoutingListsCodec.encode(decoded.copy(lists = decoded.lists.map {
                    if (it.id == id) it.copy(name = name) else it
                }))
            }
            return copy(document = SettingsCodec.encode(settings.copy(library = library)), routing = routing)
        }
        saved = saved.renamed()
        edited = edited.renamed()
    }

    /** Synchronize one immediately persisted profile projection (e.g. admin-only hide). */
    fun syncCommittedProfile(committed: SavedSettings, profileId: String) {
        val updated = committed.profiles.single { it.id == profileId }
        val draft = edited.decode()
        val next = draft.copy(profiles = draft.profiles.map {
            if (it.id == profileId) it.copy(hiddenFromRoutes = updated.hiddenFromRoutes) else it
        })
        saved = saved.copy(document = SettingsCodec.encode(committed), full = committed.full)
        edited = edited.copy(document = SettingsCodec.encode(next))
    }

    /** True when the store has never held a settings document (fresh install). */
    val hasCommittedDocument get() = saved.document != null

    /**
     * MIGA-32: after an invitation/port access commit the durable baseline is the committed
     * store snapshot and the draft keeps only the separate network delta.
     */
    fun applyAccessCommit(committed: SavedSettings, draft: SavedSettings) {
        saved = saved.copy(document = SettingsCodec.encode(committed), full = committed.full)
        edited = edited.copy(document = SettingsCodec.encode(draft), full = draft.full)
    }

    suspend fun saveTheme(theme: ThemeChoice, persist: suspend (ThemeChoice) -> Unit) {
        if (theme != saved.theme) persist(theme)
        saved = saved.copy(theme = theme)
        edited = edited.copy(theme = theme)
    }

    fun changes(): PackagePreview {
        val before = original
        val after = edited.decode()
        val refs = after.vpnProfiles.mapTo(HashSet()) { it.secretRef }
        return PackagePreview(before, after, emptyList(), pendingSecrets.filterKeys { it in refs },
            before.vpnProfiles.mapTo(HashSet()) { it.secretRef } - refs)
    }

    fun addCommittedProfile(committed: SavedSettings, profileId: String): SavedSettings {
        val draft = edited.decode()
        val next = draft.copy(profiles = draft.profiles + committed.profiles.filter { profile ->
            profile.id == profileId && draft.profiles.none { it.id == profile.id }
        })
        saved = saved.copy(document = SettingsCodec.encode(committed), full = committed.full)
        edited = edited.copy(document = SettingsCodec.encode(next), full = next.full)
        return next
    }

    suspend fun removeCommittedProfiles(committed: SavedSettings, profileIds: Set<String>, cascade: Boolean = false): SavedSettings {
        val draft = edited.decode()
        val deleted = draft.profiles.filter { it.id in profileIds }
        val next = if (cascade) deleted.fold(draft) { state, profile -> state.withoutProfile(profile.id) }
            else draft.copy(profiles = draft.profiles - deleted.toSet(),
                library = deleted.fold(draft.library) { library, profile -> library.without(profile.id) })
        deleted.forEach { delete(it.secretRef) }
        saved = saved.copy(document = SettingsCodec.encode(committed), full = committed.full)
        edited = edited.copy(document = SettingsCodec.encode(next), full = next.full)
        return next
    }

    fun updateControlPorts(profileId: String, committed: SavedSettings): SavedSettings {
        val before = original.vpnProfiles.single { it.id == profileId }
        val update = committed.vpnProfiles.single { it.id == profileId }
        val draft = edited.decode()
        val next = draft.copy(profiles = draft.profiles.map { profile ->
            if (profile.id == profileId && profile.secretRef == before.secretRef)
                profile.copy(firstPort = update.firstPort, lastPort = update.lastPort, secretRef = update.secretRef)
            else profile
        })
        saved = saved.copy(document = SettingsCodec.encode(committed), full = committed.full)
        edited = edited.copy(document = SettingsCodec.encode(next), full = next.full)
        return next
    }

    override suspend fun read() = edited

    override suspend fun write(document: String, full: FullPreferences) {
        edited.checkWrite(SettingsCodec.decode(document))
        edited = edited.copy(document = document, full = full)
    }

    override suspend fun put(ref: String, keys: InvitationSecret) {
        check(ref !in pendingSecrets)
        pendingSecrets[ref] = keys
        removed.remove(ref)
    }

    override suspend fun get(ref: String): InvitationSecret =
        pendingSecrets[ref] ?: if (ref in removed) throw SecretUnavailable() else savedSecrets.get(ref)

    override suspend fun delete(ref: String) {
        pendingSecrets.remove(ref)
        removed.add(ref)
    }
}
