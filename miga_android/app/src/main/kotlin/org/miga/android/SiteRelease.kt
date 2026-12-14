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
        fun generate(login: String? = null): SiteAccess {
            val random = SecureRandom()
            fun token(bytes: Int) = Base64.getUrlEncoder().withoutPadding()
                .encodeToString(ByteArray(bytes).also(random::nextBytes))
            return SiteAccess(login ?: "owner_" + token(9), token(24), UUID.randomUUID().toString().replace("-", ""))
        }
    }
}

internal fun copySiteValue(context: Context, value: String, secret: Boolean = false): Boolean = runCatching {
    val clip = ClipData.newPlainText("MIGA", value)
    if (secret) clip.description.extras = PersistableBundle().apply { putBoolean("android.content.extra.IS_SENSITIVE", true) }
    context.getSystemService(ClipboardManager::class.java).setPrimaryClip(clip)
}.isSuccess

internal class SiteDocument(val name: String, val uri: Uri)
internal class SiteFolder(val msi: SiteDocument, val apk: SiteDocument)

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
            if (name.endsWith(".apk", true) || name.endsWith(".msi", true))
                files += SiteDocument(name, Documents.buildDocumentUriUsingTree(tree, rows.getString(1)))
        }
    }
    val (msi, apk) = installerNames(files.map { it.name })
    return SiteFolder(files.single { it.name == msi }, files.single { it.name == apk })
}

internal fun githubArguments(origin: String, channel: String, preview: Boolean, folder: String?): List<String> {
    require(channel == "stable" || channel == "qa")
    require(folder == null || !preview && folder.matches(Regex("/tmp/miga-site-[a-z0-9_]{8}")))
    return listOf("github", "--origin", requireNotNull(UpdateOrigin.normalizeOrNull(origin)), "--channel", channel, "--json") +
        when {
            preview -> listOf("--check-only")
            folder != null -> listOf("--folder", folder)
            else -> emptyList()
        }
}

internal fun siteFailure(code: String): String = when (code) {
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
