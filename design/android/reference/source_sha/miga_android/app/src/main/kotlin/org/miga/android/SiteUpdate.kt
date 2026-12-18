package org.miga.android

import org.json.JSONObject
import org.miga.android.update.UpdateOrigin

/** Addresses advertised by the server `status` operation (MIGA-11 point 1). */
internal data class SiteLinks(
    val origin: String,
    val full: Boolean,
    val siteUrl: String?,
    val loginUrl: String?,
    val downloadUrl: String?,
)

internal fun siteLinks(reply: JSONObject?): SiteLinks {
    val origin = reply?.siteOrigin() ?: ""
    val base = origin.ifBlank { null }
    val full = reply?.optString("site_mode") == "full"
    fun field(name: String) = (reply?.opt(name) as? String)?.takeIf { it.isNotBlank() }
    // Older full-portal modules advertise the light-site URL in `site_url` (origin + "/miga/").
    // For a full portal the public addresses are fixed by the site type until the new fields
    // are present; light sites keep using the normalized origin + "/miga/".
    val siteUrl = when {
        full && base != null -> "$base/"
        else -> field("site_url") ?: base?.let { "$it/miga/" }
    }
    val loginUrl = when {
        full && base != null -> "$base/?p=login"
        full -> field("login_url")
        else -> null
    }
    val downloadUrl = when {
        full && base != null -> "$base/?p=download"
        !full && base != null -> field("download_url") ?: "$base/miga/"
        else -> field("download_url")
    }
    return SiteLinks(origin, full, siteUrl, loginUrl, downloadUrl)
}

internal fun plannedSiteUrl(origin: String, light: Boolean): String? =
    UpdateOrigin.normalizeOrNull(origin)?.let { if (light) "$it/miga/" else "$it/" }

/** First-owner credentials validation shared with the server (`credentials` in miga_portal.py). */
internal object SiteOwnerRules {
    // Same contract as PHP checkAccount / miga_portal.credentials: Unicode letters and
    // digits plus underscore, dot and hyphen; no spaces or emoji.
    private val loginPattern = Regex("[\\p{L}\\p{N}_.-]{3,64}")

    fun validLogin(value: String): Boolean = loginPattern.matches(value)

    private fun bytes(value: String) = value.encodeToByteArray().size

    fun validPassword(value: String): Boolean =
        '\u0000' !in value && bytes(value) in 12..72

    fun loginError(value: String): String? = when {
        value.isEmpty() -> "Введите логин."
        !validLogin(value) -> "Логин: от 3 до 64 символов: буквы, цифры, точка, дефис, подчёркивание."
        else -> null
    }

    fun passwordError(value: String): String? = when {
        '\u0000' in value -> "Пароль содержит недопустимый символ."
        bytes(value) < 12 -> "Пароль: не короче 12 байт."
        bytes(value) > 72 -> "Пароль: не длиннее 72 байт."
        else -> null
    }
}

internal fun siteOwnerCheckArguments(origin: String, login: String): List<String> {
    val url = requireNotNull(UpdateOrigin.normalizeOrNull(origin))
    require(SiteOwnerRules.validLogin(login))
    return listOf("site-owner-check", "--origin", url, "--login", login, "--json")
}

internal fun ownerCheckState(reply: JSONObject): String {
    if (reply.opt("ok") != true) throw AdminCommandFailure(reply.optString("error").ifBlank { "owner_check_failed" })
    val state = reply.optString("state")
    if (state !in setOf("available", "invalid", "taken")) throw AdminCommandFailure("invalid_response")
    return state
}

internal data class SiteReleaseRef(
    val release: String,
    val channel: String? = null,
    val sequence: Long = 0,
    val manifestSha256: String = "",
    val supportsTargetHash: Boolean = false,
)

internal enum class SiteUpdateState {
    IDLE, CHECKING, UPDATE_AVAILABLE, UP_TO_DATE, NOT_PUBLISHED, NO_RELEASE, ERROR, COMPONENTS_OUTDATED
}

internal data class SiteUpdateCheck(
    val state: SiteUpdateState = SiteUpdateState.IDLE,
    val origin: String? = null,
    val channel: String? = null,
    val published: SiteReleaseRef? = null,
    val latest: SiteReleaseRef? = null,
    val errorCode: String? = null,
    val detail: String? = null,
    val moduleRevision: String? = null,
    val portalSchema: Int? = null,
    val portalSchemaRequired: Int? = null,
) {
    val isBusy: Boolean get() = state == SiteUpdateState.CHECKING
}

internal fun siteReleaseRef(reply: JSONObject?): SiteReleaseRef? {
    val release = (reply?.opt("release") as? String)?.takeIf { it.isNotBlank() } ?: return null
    return SiteReleaseRef(
        release = release,
        channel = reply.optString("channel").takeIf { it.isNotBlank() },
        sequence = reply.optLong("sequence", 0),
        manifestSha256 = reply.optString("manifest_sha256").takeIf { it.isNotBlank() }.orEmpty(),
        supportsTargetHash = reply.optBoolean("supports_target_hash", false),
    )
}

private fun parsedRelease(reply: JSONObject?): SiteReleaseRef? {
    if (reply == null) return null
    val release = (reply.opt("release") as? String)?.takeIf { it.isNotBlank() } ?: return null
    return SiteReleaseRef(
        release = release,
        channel = reply.optString("channel").takeIf { it.isNotBlank() },
        sequence = reply.optLong("sequence", 0),
        manifestSha256 = reply.optString("manifest_sha256").takeIf { it.isNotBlank() }.orEmpty(),
        supportsTargetHash = reply.optBoolean("supports_target_hash", false),
    )
}

internal fun siteComponentsOutdated(reply: JSONObject?): Boolean {
    if (reply == null) return false
    if (reply.opt("site_update_supported") != true) return true
    // Portal schema only exists once a portal is configured. A new/legacy site with a
    // supported module is not "outdated" just because it has nothing to migrate yet.
    if (reply.opt("configured") == true && reply.optString("site_mode") == "full") {
        val schema = (reply.opt("portal_schema") as? Number)?.toInt() ?: return true
        val required = (reply.opt("portal_schema_required") as? Number)?.toInt() ?: return false
        if (required > 0 && schema < required) return true
    }
    return false
}

/** A module is current only with the new capability marker and no pending portal migration. */
internal fun siteModuleModern(reply: JSONObject?): Boolean =
    reply != null && reply.opt("site_update_supported") == true && !siteComponentsOutdated(reply)

/** Whether a publication/check operation may use the site as-is or must migrate it first. */
internal enum class SitePublicationReadiness { NOT_CONFIGURED, NEEDS_COMPONENTS, READY }

internal fun sitePublicationReadiness(reply: JSONObject?): SitePublicationReadiness {
    if (reply == null || reply.opt("configured") != true) return SitePublicationReadiness.NOT_CONFIGURED
    return if (siteComponentsOutdated(reply)) SitePublicationReadiness.NEEDS_COMPONENTS
    else SitePublicationReadiness.READY
}

/** `status.runtime_error` from the site service refresh (e.g. restart_failed). */
internal fun siteRuntimeError(reply: JSONObject?): String? =
    (reply?.opt("runtime_error") as? String)?.takeIf { it.isNotBlank() }

/** User-facing explanation of a site runtime refresh failure, or null when healthy. */
internal fun siteRuntimeErrorText(code: String?): String? {
    if (code.isNullOrBlank()) return null
    val detail = when (code) {
        "restart_failed" -> "служба сайта не перезапущена"
        "site_permissions_invalid" -> "не удалось обновить файлы службы сайта"
        else -> "ошибка обновления компонентов сайта"
    }
    return "Компоненты сайта обновлены, но $detail ($code): возможна старая CSP/скрипт. " +
        "Обновите компоненты сайта ещё раз и проверьте журнал."
}

internal fun componentsOutdatedCheck(reply: JSONObject?, channel: String): SiteUpdateCheck {
    val schema = (reply?.opt("portal_schema") as? Number)?.toInt()
    val required = (reply?.opt("portal_schema_required") as? Number)?.toInt()
    return SiteUpdateCheck(
        state = SiteUpdateState.COMPONENTS_OUTDATED,
        origin = reply?.siteOrigin(),
        channel = channel,
        published = siteReleaseRef(reply),
        moduleRevision = reply?.optString("module_revision")?.takeIf { it.isNotBlank() },
        portalSchema = schema,
        portalSchemaRequired = required,
    )
}

private fun incomplete(origin: String, channel: String, published: SiteReleaseRef?) = SiteUpdateCheck(
    state = SiteUpdateState.ERROR,
    origin = origin,
    channel = channel,
    published = published,
    errorCode = "invalid_response",
    detail = "Сервер вернул неполный ответ.",
)

internal fun parseSiteUpdateCheck(
    reply: JSONObject,
    origin: String,
    channel: String,
    publishedFallback: SiteReleaseRef? = null,
): SiteUpdateCheck {
    val published = parsedRelease(reply.optJSONObject("published")) ?: publishedFallback
    val latest = parsedRelease(reply.optJSONObject("latest"))
    if (reply.opt("ok") != true) {
        val code = reply.optString("error").takeIf { it.isNotBlank() } ?: "check_failed"
        return SiteUpdateCheck(
            state = SiteUpdateState.ERROR,
            origin = origin,
            channel = channel,
            published = published,
            errorCode = code,
            detail = reply.optString("detail").takeIf { it.isNotBlank() },
        )
    }
    return when (reply.optString("state")) {
        "update_available" -> if (published != null && latest != null) {
            SiteUpdateCheck(SiteUpdateState.UPDATE_AVAILABLE, origin, channel, published, latest)
        } else incomplete(origin, channel, published)
        "up_to_date" -> if (latest != null) {
            SiteUpdateCheck(SiteUpdateState.UP_TO_DATE, origin, channel, published ?: latest, latest)
        } else incomplete(origin, channel, published)
        "not_published" -> if (latest != null) {
            SiteUpdateCheck(SiteUpdateState.NOT_PUBLISHED, origin, channel, published, latest)
        } else incomplete(origin, channel, published)
        "no_release" -> SiteUpdateCheck(SiteUpdateState.NO_RELEASE, origin, channel, published, null)
        else -> incomplete(origin, channel, published)
    }
}

internal fun siteUpdateCheckArguments(origin: String, channel: String): List<String> {
    val url = requireNotNull(UpdateOrigin.normalizeOrNull(origin))
    require(channel == "qa" || channel == "stable")
    return listOf("site-update-check", "--origin", url, "--channel", channel, "--json")
}

internal fun siteUpdateArguments(
    origin: String,
    channel: String,
    expectedRelease: String,
    expectedManifestSha256: String,
    targetHash: String? = null,
): List<String> {
    val url = requireNotNull(UpdateOrigin.normalizeOrNull(origin))
    require(channel == "qa" || channel == "stable")
    require(expectedRelease.isEmpty() || expectedRelease.length <= 64 && expectedRelease.none { it.isWhitespace() })
    require(expectedManifestSha256.isEmpty() || expectedManifestSha256.matches(Regex("[0-9a-fA-F]{64}")))
    require((expectedRelease.isEmpty() && expectedManifestSha256.isEmpty()) ||
        (expectedRelease.isNotEmpty() && expectedManifestSha256.isNotEmpty()))
    return buildList {
        add("site-update")
        add("--origin"); add(url)
        add("--channel"); add(channel)
        if (targetHash != null) {
            require(targetHash.matches(Regex("[0-9a-fA-F]{64}")))
            add("--target-manifest-sha256")
            add(targetHash)
        }
        if (expectedRelease.isNotEmpty()) { add("--expected-release"); add(expectedRelease) }
        if (expectedManifestSha256.isNotEmpty()) { add("--expected-manifest-sha256"); add(expectedManifestSha256) }
        add("--json")
    }
}

internal fun siteUpdateFailureReason(code: String, detail: String?): String {
    val base = when (code) {
        "manifest_missing", "folder_manifest_missing" -> "В папке нет подписанного манифеста выбранного канала"
        "site_source_changed", "site_source_mismatch" -> "Источник или канал изменился. Проверьте состояние"
        "github_unavailable" -> "GitHub недоступен"
        "github_release_missing" -> "Подписанный выпуск не найден"
        "signature_invalid", "folder_signature_mismatch" -> "Подпись выпуска не подтверждена"
        "not_configured" -> "Сайт не настроен"
        "mirror_busy" -> "Сервер занят другой операцией"
        "invalid_channel" -> "Неизвестный канал выпусков"
        "site_origin_mismatch", "site_changed" -> "Состояние сайта изменилось"
        "owner_invalid" -> "Некорректные данные владельца"
        "owner_taken" -> "Логин владельца уже занят"
        "owner_check_failed" -> "Не удалось проверить логин"
        "missing_tool" -> "Модуль сайта недоступен"
        "github_channel_conflict" -> "Сервер не подтвердил смену канала"
        "portal_links_failed", "portal_links_error" -> "Не удалось обновить автоматические ссылки портала"
        "portal_state_failed" -> "Изменение сайта отменено: не удалось сохранить состояние или страницу сайта. Проверьте свободное место на диске и журнал VPS"
        else -> siteFailure(code)
    }
    val clean = detail?.lineSequence()?.firstOrNull()?.trim()?.take(120)?.takeIf { value ->
        value.isNotEmpty() && value.none { it.isISOControl() }
    }
    return if (clean == null) base else "$base: $clean"
}

internal data class SiteBannerText(
    val title: String,
    val text: String,
    val action: String? = null,
    val actionDetail: String? = null,
    val retry: Boolean = false,
    val error: Boolean = false,
    val warning: Boolean = false,
    val success: Boolean = false,
)

internal fun componentsOutdatedText(check: SiteUpdateCheck): String {
    val parts = mutableListOf<String>()
    check.moduleRevision?.takeIf { it.isNotBlank() }?.let { parts += "Модуль сайта $it" }
    val schema = check.portalSchema
    val required = check.portalSchemaRequired
    when {
        schema != null && required != null -> parts += "схема портала $schema, нужна $required"
        required != null -> parts += "нужна схема портала $required"
        schema != null -> parts += "схема портала $schema"
    }
    val head = if (parts.isEmpty()) "Нужно обновление компонентов сайта." else parts.joinToString(" · ") + "."
    return "$head Обновление сохранит пользователей, 2FA, списки и настройки; VPN не перезапустится."
}

internal fun siteUpdateBanner(check: SiteUpdateCheck, enabled: Boolean, publishedFallback: String?): SiteBannerText? {
    val channel = check.channel ?: check.published?.channel ?: check.latest?.channel
    val published = check.published?.release ?: publishedFallback
    val latest = check.latest?.release
    return when (check.state) {
        SiteUpdateState.IDLE -> null
        SiteUpdateState.CHECKING -> {
            val status = if (!published.isNullOrBlank()) "Опубликована $published (канал $channel)."
            else "На сайте пока нет опубликованного выпуска."
            SiteBannerText("Проверяем доступный выпуск…", "$status Основные действия доступны.")
        }
        SiteUpdateState.UPDATE_AVAILABLE -> SiteBannerText(
            title = "В GitHub появился релиз $latest · ${channel?.uppercase()}",
            text = "Опубликован $published. Доступен $latest для Windows и Android." +
                if (!enabled) " Сайт отключён: обновление сохранит отключённое состояние." else "",
            action = "Опубликовать $latest",
            actionDetail = "$latest · канал $channel",
            warning = true,
        )
        SiteUpdateState.UP_TO_DATE -> SiteBannerText(
            title = "Обновлений нет",
            text = "Опубликован последний релиз $published · ${channel?.uppercase()}",
            success = true,
        )
        SiteUpdateState.NOT_PUBLISHED -> SiteBannerText(
            title = "В GitHub появился релиз $latest · ${channel?.uppercase()}",
            text = (if (published == null) "Первая публикация." else "Опубликован $published.") +
                " Доступен $latest для Windows и Android.",
            action = "Опубликовать $latest",
            actionDetail = "$latest · канал $channel",
            warning = true,
        )
        SiteUpdateState.NO_RELEASE -> SiteBannerText(
            title = "Подписанный выпуск пока недоступен.",
            text = "Текущая публикация не изменена.",
        )
        SiteUpdateState.ERROR -> {
            val reason = siteUpdateFailureReason(check.errorCode ?: "check_failed", check.detail)
            val publication = if (!published.isNullOrBlank()) " Текущая публикация $published не изменена."
            else " Текущая публикация не изменена."
            SiteBannerText(
                title = "Не удалось проверить релиз",
                text = reason + "." + publication,
                action = "Повторить проверку",
                retry = true,
                error = true,
            )
        }
        SiteUpdateState.COMPONENTS_OUTDATED -> SiteBannerText(
            title = "Компоненты сайта устарели",
            text = componentsOutdatedText(check),
            action = "Обновить компоненты сайта",
            warning = true,
        )
    }
}

internal fun JSONObject.searchChannel() = (opt("source_channel") as? String) ?: (opt("channel") as? String)

internal fun canSearchGithub(status: JSONObject?) = status != null && status.opt("configured") == true &&
    status.opt("legacy_site") != true && status.opt("source") == "github" &&
    status.searchChannel() in setOf("qa", "stable") && status.siteOrigin() != null

internal fun validRevision(value: String) = value.matches(Regex("[0-9]{1,9}([.][0-9]{1,9}){2,3}"))

internal fun compareSite(installed: String?, bundled: String): Int? {
    if (installed == null || !validRevision(installed) || !validRevision(bundled)) return null
    val a = installed.split('.')
    val b = bundled.split('.')
    for (i in 0..3) {
        val order = (a.getOrNull(i)?.toInt() ?: 0).compareTo(b.getOrNull(i)?.toInt() ?: 0)
        if (order != 0) return order
    }
    return 0
}

internal val SiteUpdateCheck.available get() =
    state in setOf(SiteUpdateState.UPDATE_AVAILABLE, SiteUpdateState.NOT_PUBLISHED) && latest != null

internal fun releaseArguments(check: SiteUpdateCheck): List<String> {
    require(check.available)
    return siteUpdateArguments(requireNotNull(check.origin), requireNotNull(check.channel),
        check.published?.release.orEmpty(), check.published?.manifestSha256.orEmpty(),
        requireNotNull(check.latest).manifestSha256) + "--release-only"
}
