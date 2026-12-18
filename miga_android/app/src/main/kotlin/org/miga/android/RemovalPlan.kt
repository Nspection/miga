package org.miga.android

data class AndroidRemovalPlan(val isNeutral: Boolean, val dependencies: List<String>, val adminOnly: Boolean)

internal fun analyzeRemoveProfile(
    profileId: String,
    draft: SavedSettings,
    applied: SavedSettings?,
    liveUsesProfile: Boolean,
    administers: Boolean,
    saved: SavedSettings = draft,
): AndroidRemovalPlan {
    if (draft.profiles.none { it.id == profileId })
        return AndroidRemovalPlan(false, listOf("Профиль уже удалён или изменился."), false)
    val reasons = mutableListOf<String>()
    if (liveUsesProfile) reasons += "Профиль используется действующим VPN-подключением."
    reasons += dependencies(draft, profileId)
    if (saved != draft) reasons += dependencies(saved, profileId).map { "Сохранено: $it" }
    if (saved.profiles.none { it.id == profileId }) reasons += "Профиль ещё не сохранён."
    // Only a running tunnel has an applied snapshot. When it is null (VPN off) there is no
    // applied usage to account for; the live service check above still fails closed.
    if (applied != null) reasons += dependencies(applied, profileId).map { "Сейчас: $it" }
    return AndroidRemovalPlan(reasons.isEmpty(), reasons.distinct(), administers && reasons.isEmpty())
}

/** Text of the Android delete dialog: neutral removal never promises "при применении". */
internal fun localDeleteMessage(disconnect: Boolean, hide: Boolean, dependencies: List<String>): String =
    (if (disconnect && dependencies.isNotEmpty()) "Зависимости: " + dependencies.joinToString(" ") + " " else "") + when {
        disconnect && hide -> "Подключение используется VPN или правилами. Удаление станет отложенным: при применении оно исчезнет из списка маршрутов. Приглашение, SSH и правила сохранятся. Потребуется переподключение VPN."
        disconnect -> "Подключение используется VPN или правилами. Удаление и его зависимости станут отложенными и вступят в силу после «Применить изменения». Потребуется переподключение VPN."
        hide -> "Профиль не используется VPN и маршрутами. Он сразу исчезнет из списка VPN, но административная привязка и SSH сохранятся. Применять изменения не требуется."
        else -> "Профиль не используется VPN и маршрутами. Он удалится с устройства сразу; данные администрирования и приглашение на VPS не изменятся. Применять изменения не требуется."
    }

private fun dependencies(settings: SavedSettings, id: String): List<String> = buildList {
    if (settings.profiles.any { it.id == id && it.enabled })
        add("Профиль отмечен активным и участвует в следующем подключении.")
    if (settings.full.profileId == id) add("выбран основным для полного режима.")
    if (settings.activeProfileId == id) add("выбран активным профилем.")
    if (settings.primaryVpnProfile?.id == id) add("используется как основной сервер.")
    if (settings.dnsProfileId == id) add("используется как DNS-профиль.")
    settings.assignments.filterValues { it == id }.keys.forEach { add("правило приложения «$it».") }
    settings.ipv4Rules.filter { it.profileId == id }.forEach { add("IP-правило ${it.expression}.") }
    settings.domainRules.filter { it.profileId == id }.forEach { add("правило домена ${it.pattern}.") }
    settings.library.assignments[id]?.filterValues { it }?.keys?.forEach { listId ->
        val name = settings.library.lists.firstOrNull { it.id == listId }?.name ?: listId
        add("назначенный список «$name».")
    }
}
