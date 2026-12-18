package org.miga.android

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.net.Uri
import android.os.PersistableBundle
import android.provider.DocumentsContract as Documents
import org.json.JSONObject
import org.miga.android.update.UpdateOrigin
import java.security.SecureRandom
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.DateTimeParseException
import java.util.Base64
import java.util.UUID

internal fun publicSiteOrigin(host: String): String? {
    val raw = host.trim().lowercase()
    if (!Regex("[a-z0-9.-]+").matches(raw)) return null
    val origin = UpdateOrigin.normalizeOrNull("https://$raw") ?: return null
    if (raw.any { it.isLetter() }) {
        if (raw.substringAfterLast('.') in setOf("internal", "lan", "home", "test", "invalid", "example")) return null
        return origin.takeIf { raw.substringAfterLast('.').matches(Regex("[a-z]{2,63}")) }
    }
    val parts = raw.split('.').map { it.toIntOrNull() ?: return null }
    if (parts.joinToString(".") != raw) return null
    val (a, b, c) = parts
    if (a == 100 && b in 64..127 || a == 192 && (b == 0 && c in setOf(0, 2) || b == 88 && c == 99) ||
        a == 198 && (b in 18..19 || b == 51 && c == 100) || a == 203 && b == 0 && c == 113) return null
    return origin
}

internal fun JSONObject.siteOrigin() = (opt("origin") as? String)?.let(UpdateOrigin::normalizeOrNull)

internal class SiteAccess private constructor(val login: String, val password: String, val request: String) {
    fun stdin(): JSONObject = JSONObject().put("login", login).put("password", password)
        .put("owner_request_id", request)

    fun confirmedBy(status: JSONObject) = request == status.opt("owner_request_id")

    companion object {
        private const val LOGIN_ALPHABET = "abcdefghijklmnopqrstuvwxyz0123456789"

        fun generate(login: String? = null): SiteAccess {
            val random = SecureRandom()
            fun token(bytes: Int) = Base64.getUrlEncoder().withoutPadding()
                .encodeToString(ByteArray(bytes).also(random::nextBytes))
            val generatedLogin = login ?: buildString {
                append("owner-")
                repeat(10) { append(LOGIN_ALPHABET[random.nextInt(LOGIN_ALPHABET.length)]) }
            }
            return SiteAccess(generatedLogin, token(24), UUID.randomUUID().toString().replace("-", ""))
        }

        /** Keeps the user's edited login/password in memory for one first-owner request. */
        fun of(login: String, password: String, request: String): SiteAccess {
            require(SiteOwnerRules.validLogin(login)) { "invalid_owner_login" }
            require(SiteOwnerRules.validPassword(password)) { "invalid_owner_password" }
            require(request.matches(Regex("[0-9a-f]{32}"))) { "invalid_owner_request" }
            return SiteAccess(login, password, request)
        }
    }
}

internal fun copySiteValue(context: Context, value: String, secret: Boolean = false): Boolean = runCatching {
    val clip = ClipData.newPlainText("MIGA", value)
    if (secret) clip.description.extras = PersistableBundle().apply { putBoolean("android.content.extra.IS_SENSITIVE", true) }
    context.getSystemService(ClipboardManager::class.java).setPrimaryClip(clip)
}.isSuccess

internal class SiteDocument(val name: String, val uri: Uri)
internal class SiteFolder(val msi: SiteDocument, val apk: SiteDocument, val extra: List<SiteDocument> = emptyList())

internal fun installerNames(names: List<String>): Pair<String, String> {
    fun one(extension: String): String {
        val candidates = names.filter { it.endsWith(".$extension", ignoreCase = true) }
        if (candidates.isEmpty()) throw AdminCommandFailure("missing_$extension")
        return candidates.singleOrNull() ?: throw AdminCommandFailure("ambiguous_folder")
    }
    return one("msi") to one("apk")
}

internal fun readSiteFolder(context: Context, tree: Uri): SiteFolder {
    val children = Documents.buildChildDocumentsUriUsingTree(tree, Documents.getTreeDocumentId(tree))
    val columns = arrayOf(Documents.Document.COLUMN_DISPLAY_NAME, Documents.Document.COLUMN_DOCUMENT_ID,
        Documents.Document.COLUMN_MIME_TYPE)
    val files = mutableListOf<SiteDocument>()
    checkNotNull(context.contentResolver.query(children, columns, null, null, null)).use { rows ->
        while (rows.moveToNext()) {
            if (rows.getString(2) == Documents.Document.MIME_TYPE_DIR) continue
            val name = rows.getString(0) ?: continue
            if (name.endsWith(".apk", true) || name.endsWith(".msi", true) ||
                name in setOf("manifest.json", "manifest-qa.json", "manifest-stable.json") ||
                name.matches(Regex("[a-zA-Z0-9_.-]+[.]msp")))
                files += SiteDocument(name, Documents.buildDocumentUriUsingTree(tree, rows.getString(1)))
        }
    }
    val (msi, apk) = installerNames(files.map { it.name })
    return SiteFolder(files.single { it.name == msi }, files.single { it.name == apk },
        files.filter { it.name != msi && it.name != apk })
}

internal fun validSiteStage(folder: String) = folder.matches(Regex("/tmp/miga-site-[a-z0-9_]{8}"))

internal fun githubArguments(origin: String, channel: String, preview: Boolean, folder: String?): List<String> {
    require(channel == "stable" || channel == "qa")
    require(folder == null || !preview && validSiteStage(folder))
    return listOf("github", "--origin", requireNotNull(UpdateOrigin.normalizeOrNull(origin)), "--channel", channel, "--json") +
        when {
            preview -> listOf("--check-only")
            folder != null -> listOf("--folder", folder)
            else -> emptyList()
        }
}

internal fun siteFailure(code: String): String = when (code) {
    "nginx_conflict" -> "Настройки nginx пересекаются с другим сайтом. Проверьте адреса и порты."
    "nginx_tls_invalid" -> "Сертификат nginx не подходит для этого адреса. Проверьте настройки HTTPS."
    "nginx_reload_failed" -> "Не удалось применить настройки nginx. Проверьте журнал службы."
    "legacy_confirmation_required" -> "Обнаружен прежний сайт MIGA. Обновите состояние и выберите замену."
    "docker_runtime_invalid" -> "Проверьте конфигурацию компонентов сайта в Docker."
    "docker_database_unavailable" -> "База данных сайта в Docker недоступна."
    "package_changes_existing" -> "Установка затронет существующие пакеты. Проверьте зависимости сервера."
    "site_preflight_failed", "site_setup_failed" -> "Не удалось подготовить сайт. Проверьте адрес, порты и журнал сайта."
    "docker_failed" -> "Не удалось подготовить компоненты в Docker. Проверьте журнал службы."
    "port_443_busy" -> "Порт 443 занят другой службой. Выберите другой сервер или освободите порт."
    "port_80_busy" -> "Порт 80 занят другой службой. Для выпуска сертификата освободите порт."
    "os" -> "Нужен сервер Debian или Ubuntu с systemd."
    "domain", "invalid_site_domain" -> "Проверьте домен, его DNS-записи и адрес сайта на сервере."
    "ipv4_not_local", "invalid_site_ipv4" -> "Укажите публичный IPv4-адрес этого сервера."
    "foreign_site", "foreign_service" -> "Адрес занят другой службой. Проверьте конфигурацию сервера."
    "docker_unavailable" -> "Docker недоступен. Проверьте службу Docker на сервере."
    "certbot_ip_unsupported", "openssl_verify_ip_unsupported" -> "Сервер не поддерживает сертификат для IP-адреса. Укажите домен."
    "certbot_renewal_unavailable" -> "Недоступно автоматическое продление сертификата."
    "certbot", "certificate_issue_failed" -> "Не удалось получить сертификат. Проверьте Certbot и доступность порта 80."
    "tls", "tls_identity_invalid", "certificate_exists", "certificate_incomplete" -> "Проверьте сертификат HTTPS и его соответствие адресу сайта."
    "php", "php_version", "php_extensions" -> "Нужны PHP 8.2 или новее и расширения для портала."
    "database", "existing_database", "database_version" -> "Проверьте версию и доступность базы данных портала."
    "site_probe_failed", "portal_probe_failed" -> "Сайт не прошёл проверку. Проверьте HTTPS и журнал сайта."
    "portal_bundle", "invalid_portal_bundle", "incomplete_install" -> "Не хватает компонентов портала. Проверьте установку сайта."
    "owner_access_failed", "invalid_owner" -> "Не удалось подтвердить доступ владельца портала."
    "owner_invalid" -> "Проверьте логин и пароль владельца: логин 3–64 символа, пароль 12–72 байта."
    "owner_taken" -> "Этот логин владельца уже занят. Выберите другой."
    "site_changed" -> "Состояние сайта изменилось. Проверьте адрес и настройки перед применением."
    "components_outdated" -> "Компоненты сайта устарели. Обновите компоненты сайта перед публикацией."
    "portal_state_failed" -> "Изменение сайта отменено: не удалось сохранить состояние или страницу сайта. Проверьте свободное место на диске и журнал VPS."
    "missing_tool" -> "Модуль сайта недоступен. Проверьте установку и права SSH."
    "github_unavailable" -> "GitHub недоступен. Проверьте связь с GitHub на VPS."
    "github_release_missing" -> "Подписанный выпуск пока недоступен."
    "folder_signature_mismatch", "signature_invalid" -> "Подпись выпуска не подтверждена. Публикация отклонена."
    "github_channel_conflict" -> "Сервер не подтвердил смену канала. Проверьте выбранный выпуск."
    "site_origin_mismatch" -> "Адрес сайта изменился. Обновите состояние и проверьте адрес."
    "owner_mismatch" -> "Владелец изменился. Повторно запросите логин."
    "github_timer_failed" -> "Не удалось включить ежечасную проверку. Проверьте службу сайта."
    "missing_msi" -> "Не найден MSI для Windows."
    "missing_apk" -> "Не найден APK для Android."
    "ambiguous_folder" -> "Оставьте в папке один MSI и один APK."
    "ports", "port_busy" -> "Порт занят. Проверьте порты 80 и 443 в полной настройке."
    else -> "Операция не подтверждена. Проверьте состояние и журнал сайта."
}

internal fun publicationNotice(result: JSONObject, status: JSONObject, origin: String, channel: String,
                               folder: Boolean): String {
    val release = result.opt("release") as? String
    if (release.isNullOrBlank() || status.siteOrigin() != origin || status.opt("channel") != channel ||
        status.opt("release") != release || status.opt("source") != (if (folder) "folder" else "github"))
        return "Публикация не подтверждена. Проверьте состояние сайта и журнал."
    return when {
        status.opt("enabled") != true -> "Выпуск $release сохранён. Сайт остаётся отключённым."
        folder -> "Выпуск $release опубликован из папки. Автоматическая замена выключена."
        result.opt("up_to_date") == true -> "На сайте уже последняя версия · $release."
        else -> "Выпуск $release проверен и опубликован."
    }
}

internal fun localSiteCheckTime(utc: String, zone: ZoneId = ZoneId.systemDefault()): String = try {
    Instant.parse(utc).atZone(zone).format(DateTimeFormatter.ofPattern("dd.MM.yyyy, HH:mm"))
} catch (_: DateTimeParseException) {
    "время неизвестно"
}

internal fun siteChannel(status: JSONObject?, selected: String?, client: String): String {
    fun valid(value: Any?) = (value as? String)?.takeIf { it == "qa" || it == "stable" }
    return valid(selected) ?: valid(status?.opt("channel")) ?: when {
        status?.opt("configured") == true -> "stable"
        status?.opt("site_setup_v2") == true -> valid(status.opt("suggested_channel")) ?: "stable"
        else -> valid(client) ?: "stable"
    }
}

internal fun siteSetupLabel(status: JSONObject?) = when {
    status?.opt("legacy_site") == true || status?.siteOrigin() != null -> "Заменить сайт MIGA"
    status?.opt("site_setup_v2") != true -> "Настроить или заменить сайт MIGA"
    else -> "Создать сайт"
}

internal fun sitePreflightErrors(result: JSONObject): String {
    val errors = result.optJSONArray("errors") ?: return siteFailure("site_preflight_failed")
    val listeners = result.optJSONObject("checks")?.optJSONObject("listeners")
    return (0 until errors.length()).map { index ->
        val code = errors.optString(index)
        val port = when (code) {
            "port_80_busy" -> "80"
            "port_443_busy" -> "443"
            else -> null
        }
        val service = port?.let { listeners?.opt(it) as? String }
        if (service != null && service != "unknown" && service.matches(Regex("[a-zA-Z0-9_.-]{1,64}")))
            "Порт $port занят службой $service. Выберите другой сервер или освободите порт."
        else siteFailure(code)
    }.distinct().joinToString("\n").ifBlank { siteFailure("site_preflight_failed") }
}

internal fun confirmSiteTarget(previous: JSONObject?, current: JSONObject, address: String): Boolean {
    if (current.opt("site_setup_v2") != true) throw AdminCommandFailure("missing_tool")
    val replace = current.opt("legacy_site") == true
    if (current.opt("configured") != false || current.opt("origin") is String && current.siteOrigin() != address ||
        previous?.siteOrigin() != current.siteOrigin() ||
        previous?.opt("site_setup_v2") == true && (previous.opt("legacy_site") == true) != replace)
        throw AdminCommandFailure("site_changed")
    return replace
}
