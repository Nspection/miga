package org.miga.android

import java.security.MessageDigest

internal fun StoredSettings.snapshotHash(): String {
    val digest = MessageDigest.getInstance("SHA-256")
    listOf(document, routing, theme.name, full.enabled.toString(), full.profileId, full.strict.toString()).forEach {
        digest.update((it?.length ?: -1).toString().toByteArray())
        digest.update(0.toByte())
        if (it != null) digest.update(it.toByteArray())
    }
    return digest.digest().joinToString("") { "%02x".format(it) }
}

internal fun StoredSettings.upgrade(): StoredSettings {
    val base = SettingsCodec.decode(document)
    val upgraded = if (routing == null) base else {
        require(document != null && base.library == RuleLibrary()) { "Невозможно однозначно объединить две библиотеки. Данные сохранены." }
        val old = RoutingListsCodec.decode(routing)
        val profiles = base.profiles.map { it.id }.toSet()
        // While ordinary mode is active, N writes edits into the profile document.
        // The inactive backup can be stale until switching back to lists.
        val manual = if (old.mode == RoutesMode.LISTS) old.ordinary else base.ordinaryRoutes()
        require(profiles.containsAll(manual.assignments.values + manual.domains.map { it.profileId } +
            manual.ipv4.map { it.profileId })) { "В обычных правилах отсутствует сервер. Данные сохранены." }
        val names = mutableSetOf<String>()
        val lists = old.lists.map {
            require(names.add(it.name.trim().lowercase())) { "Повторяется название «"+it.name+"». Данные сохранены." }
            require(it.serverId == null || it.serverId in profiles) { "Не найден сервер списка «"+it.name+"»" }
            require(it.id !in profiles) { "ID списка совпадает с ID сервера «"+it.name+"»" }
            with(it.entries) {
                require(apps.size + domains.size + ipv4.size + ipv6.size <= 1000) { "В списке «"+it.name+"» больше 1000 правил" }
                RuleList(it.id, it.name, apps, domains, ipv4).normalized()
            }
        }
        // Android N never activated these IPv6 entries. Retain them without widening routes.
        var next = RuleLibrary(lists, mode = old.mode, seeded = old.seeded,
            dormantIpv6 = old.lists.filter { it.entries.ipv6.isNotEmpty() }.associate { it.id to it.entries.ipv6 },
            unboundEnabled = old.lists.filter { it.enabled && it.serverId == null }.map { it.id }.toSet())
        old.lists.forEach { list -> list.serverId?.let { next = next.assign(it, list.id, list.enabled) } }
        val result = base.copy(assignments = manual.assignments, ipv4Rules = manual.ipv4,
            domainRules = manual.domains, library = next)
        SettingsCodec.validate(result)
        val before = RoutePlan(if (old.mode == RoutesMode.LISTS)
            base.withCompiledRoutes(RoutingListsCompiler.compile(base, old)) else base)
        val after = RoutePlan(result)
        fun RoutePlan.domainsByServer() = domains.map { it.profileId to it.pattern }.toSet()
        fun RoutePlan.rangesByServer() = ips.map { it.profileId to it.expression }.toSet()
        require(after.conflicts.isEmpty() && before.apps == after.apps &&
            before.domainsByServer() == after.domainsByServer() && before.rangesByServer() == after.rangesByServer()) {
            "Маршруты после переноса отличаются. Сохранены исходные настройки. " + after.conflicts.take(3).joinToString()
        }
        result
    }
    val encoded = SettingsCodec.encode(upgraded)
    check(SettingsCodec.decode(encoded) == upgraded) { "Не удалось проверить перенос. Сохранены исходные настройки." }
    return copy(document = encoded, routing = null)
}
