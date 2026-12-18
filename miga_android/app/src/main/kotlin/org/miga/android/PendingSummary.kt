package org.miga.android

/** Human-readable MIGA-32 pending projection; names and theme are metadata. */
internal fun pendingSummary(original: SavedSettings, edited: SavedSettings, warmupDraft: Boolean): List<String> = buildList {
    if (original.protocolLimit != edited.protocolLimit) add("Протокол VPN: ${original.protocolLimit.value} → ${edited.protocolLimit.value}")
    if (original.full != edited.full) add("Основной сервер или режим туннеля изменён")
    if (original.assignments != edited.assignments || original.ipv4Rules != edited.ipv4Rules ||
        original.domainRules != edited.domainRules || original.library != edited.library) add("Правила и списки маршрутизации изменены")
    if (original.activeProfileId != edited.activeProfileId) add("Активный профиль изменён")
    if (original.dnsProfileId != edited.dnsProfileId) add("DNS-профиль изменён")
    if (original.captureMode != edited.captureMode) add("Режим перехвата изменён")
    val before = original.profiles.associateBy { it.id }
    val after = edited.profiles.associateBy { it.id }
    for ((id, profile) in after) {
        val old = before[id]
        if (old == null) {
            if (!profile.requiresInvitation && !profile.hiddenFromRoutes && profile.enabled || profile.requiresInvitation)
                add(if (profile.requiresInvitation) "Добавить VPN-профиль «${profile.name}»" else "Обработать новый профиль «${profile.name}»")
        } else if (old.copy(name = "") != profile.copy(name = "")) add("Профиль «${profile.name}» изменён")
    }
    for ((id, old) in before) if (id !in after) add("Удалить VPN-профиль «${old.name}» с этого устройства")
    if (warmupDraft) add("Подготовка UDP-пути (LTE): изменение вступит в силу при следующем подключении")
}.distinct()
