package org.miga.android

enum class ApplyActionKind { HIDDEN, APPLY_DRAFT, APPLY_SAVED, APPLYING, RETRY }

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

/** Same network comparison as the service hand-off: display names are metadata. */
internal fun sameAppliedNetwork(applied: SavedSettings, saved: SavedSettings): Boolean =
    applied.full == saved.full && applied.sameRoutes(saved) &&
        applied.activeProfileId == saved.activeProfileId && applied.dnsProfileId == saved.dnsProfileId &&
        applied.captureMode == saved.captureMode &&
        applied.routeProfiles.map { it.copy(name = "") } == saved.routeProfiles.map { it.copy(name = "") } &&
        applied.protocolLimit == saved.protocolLimit
