package org.miga.android

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

enum class ApplyActionKind { HIDDEN, APPLY_DRAFT, APPLY_SAVED, APPLYING, RETRY }

/**
 * Busy/error state owned by the long-lived ViewModel. Activity recreation only replaces
 * the collector, so "Применяем…" and the Apply error survive rotation; a fresh instance
 * (process death) starts clean and the state is re-derived from the persisted stores.
 */
internal class ApplySessionState {
    private val _applying = MutableStateFlow(false)
    val applying: StateFlow<Boolean> = _applying.asStateFlow()
    private val _error = MutableStateFlow("")
    val error: StateFlow<String> = _error.asStateFlow()
    val isApplying: Boolean get() = _applying.value

    fun tryBegin(): Boolean {
        if (_applying.value) return false
        _applying.value = true
        _error.value = ""
        return true
    }

    fun fail(message: String) { _error.value = message }
    /** A Discard (or a successful Apply) ends the error state: no stale «Повторить». */
    fun clearError() { _error.value = "" }
    fun finish() { _applying.value = false }
}

/**
 * Single presentation state for the Apply control. The visible label, content
 * description and status are derived from this object, so an error can never leave
 * TalkBack announcing "Применить изменения" while the button says "Повторить".
 */
data class ApplyActionState(
    val kind: ApplyActionKind,
    val label: String = "",
    val status: String = "",
    val enabled: Boolean = false,
) {
    val visible: Boolean get() = kind != ApplyActionKind.HIDDEN
}

internal fun applyActionState(
    hasNetworkDraft: Boolean,
    hasAppliedLag: Boolean,
    applying: Boolean,
    hasError: Boolean,
): ApplyActionState {
    if (applying) return ApplyActionState(
        ApplyActionKind.APPLYING, "Применяем…", "Идёт применение — настройки временно заблокированы.", false)
    if (!hasNetworkDraft && !hasAppliedLag) return ApplyActionState(ApplyActionKind.HIDDEN)
    if (hasError && hasNetworkDraft) return ApplyActionState(
        ApplyActionKind.RETRY, "Повторить",
        "Изменения не применены. Черновик сохранён. VPN продолжает работать с прежними параметрами.", true)
    if (hasError) return ApplyActionState(
        ApplyActionKind.APPLY_SAVED, "Применить сохранённое",
        "Сохранённые настройки ещё не применены к текущему подключению.", true)
    return if (hasNetworkDraft) ApplyActionState(
        ApplyActionKind.APPLY_DRAFT, "Применить изменения",
        "Есть изменения работы VPN, ожидающие применения.", true)
    else ApplyActionState(
        ApplyActionKind.APPLY_SAVED, "Применить сохранённое",
        "Сохранённые настройки ещё не применены к текущему подключению.", true)
}

/**
 * Network-relevant profiles: selections, rule users and enabled profiles (which can become
 * the primary fallback). A newly saved inactive profile or an unused hidden one is metadata
 * for the running transport and must not create an applied-lag state.
 */
internal fun SavedSettings.effectiveNetworkProfileIds(): Set<String> = buildSet {
    full.profileId?.let(::add)
    activeProfileId?.let(::add)
    dnsProfileId?.let(::add)
    addAll(assignments.values)
    ipv4Rules.forEach { add(it.profileId) }
    domainRules.forEach { add(it.profileId) }
    library.assignments.forEach { (server, links) -> if (links.values.any { it }) add(server) }
    enabledVpnProfiles.forEach { add(it.id) }
    profiles.filter { it.id in this }.mapNotNullTo(this) { it.vpnMirrorId }
}

/** Same network comparison as the service hand-off: display names are metadata. */
internal fun sameAppliedNetwork(applied: SavedSettings, saved: SavedSettings): Boolean {
    if (applied.full != saved.full || !applied.sameRoutes(saved) ||
        applied.activeProfileId != saved.activeProfileId || applied.dnsProfileId != saved.dnsProfileId ||
        applied.captureMode != saved.captureMode || applied.protocolLimit != saved.protocolLimit) return false
    fun effective(settings: SavedSettings): List<ServerProfile> {
        val ids = settings.effectiveNetworkProfileIds()
        return settings.profiles.filter { it.id in ids }.map { it.copy(name = "", adminMirrorId = null) }.sortedBy { it.id }
    }
    return effective(applied) == effective(saved)
}

/**
 * Whether handing `next` to the running tunnel can change anything. An Apply that only
 * commits the UDP warmup draft is not a network change, so no service restart is needed.
 */
internal fun requiresVpnUpdate(live: SavedSettings, next: SavedSettings): Boolean =
    !sameAppliedNetwork(live, next)
