package org.miga.android.update

import android.content.Context
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import java.net.URI
import java.time.Instant
import kotlinx.coroutines.flow.first

/** Where the update source came from: saved choice, installer seed or the build default. */
internal enum class UpdateSourcePriority { SELECTED, SEED, DEFAULT }

internal enum class UpdateSourceKind { OFFICIAL, SITE }

/**
 * Effective update source (D4). `origin` is always a canonical https origin without a path;
 * the manifest is fetched from [manifestUrl] and every artifact resolves on the same origin
 * through the signed origin-relative `path`.
 */
internal data class UpdateSource(
    val kind: UpdateSourceKind,
    val origin: String,
    val priority: UpdateSourcePriority,
    val channel: String = UpdateDefaults.CHANNEL,
) {
    val isOfficial: Boolean get() = kind == UpdateSourceKind.OFFICIAL
    val manifestUrl: String get() = UpdateOrigin.trim(origin) + UpdateDefaults.MANIFEST_PATH
    val host: String get() = runCatching { URI(origin).host }.getOrDefault(origin)
}

/** A saved source value; `origin` is null for the explicit "official" choice. */
internal data class UpdateSourceChoice(
    val kind: UpdateSourceKind,
    val origin: String?,
    val setAt: String,
)

/**
 * Canonical origin rules shared with the Windows client (DESIGNER §4.6, D1/D3): https only,
 * port 443 only, no path/query/fragment/userinfo, public DNS name or public IP, lower case,
 * no trailing dot, length limits.
 */
internal object UpdateOrigin {
    const val MAX_LENGTH = 320
    private const val MAX_HOST = 253

    fun trim(value: String): String = value.trimEnd('/')

    /** Returns the canonical origin or null; [error] receives the exact user-facing text. */
    fun normalizeOrNull(input: String): String? {
        val text = input.trim()
        if (text.isEmpty()) return null
        if (text.length > MAX_LENGTH) return null
        val uri = try {
            URI(text)
        } catch (_: Exception) {
            return null
        }
        if (!uri.scheme.equals("https", ignoreCase = true)) return null
        if (!uri.userInfo.isNullOrEmpty() || !uri.query.isNullOrEmpty() || !uri.fragment.isNullOrEmpty()) return null
        val path = uri.path.orEmpty()
        if (path.isNotEmpty() && path != "/") return null
        if (uri.port != -1 && uri.port != 443) return null
        val host = uri.host?.trimEnd('.')?.lowercase() ?: return null
        if (host.isEmpty() || host.length > MAX_HOST) return null
        if (!host.contains('.')) return null
        if (host == "localhost" || host.endsWith(".local") || host.endsWith(".localhost")) return null
        if (host.split('.').any { part -> part.isEmpty() || part.length > 63 || !part.all { it.isLetterOrDigit() || it == '-' } }) return null
        val numeric = host.split('.').all { part -> part.all(Char::isDigit) }
        if (numeric) {
            val octets = host.split('.').map { it.toIntOrNull() ?: return null }
            if (octets.size != 4 || octets.any { it > 255 }) return null
            val first = octets[0]
            val private = first == 10 || first == 127 || first == 0 ||
                (first == 192 && octets[1] == 168) ||
                (first == 172 && octets[1] in 16..31) ||
                (first == 169 && octets[1] == 254) || first >= 224
            if (private) return null
        }
        return "https://$host"
    }

    /** The exact local validation text from DESIGNER §4.6, or null when the input is valid. */
    fun validationError(input: String): String? {
        val text = input.trim()
        if (text.isEmpty()) return UpdateSourceTexts.ORIGIN_EMPTY
        if (text.length > MAX_LENGTH) return UpdateSourceTexts.ORIGIN_TOO_LONG
        if (text.lowercase().startsWith("http://")) return UpdateSourceTexts.ORIGIN_HTTP
        if (!text.lowercase().startsWith("https://")) return UpdateSourceTexts.ORIGIN_SCHEME
        if (text.contains('@')) return UpdateSourceTexts.ORIGIN_USERINFO
        val withoutScheme = text.substringAfter("://")
        val hostPart = withoutScheme.substringBefore('/')
        if (text.contains('?') || text.contains('#')) return UpdateSourceTexts.ORIGIN_PATH
        val path = withoutScheme.substringAfter('/', "")
        if (path.isNotEmpty() && path != "/") return UpdateSourceTexts.ORIGIN_PATH
        val portPart = hostPart.substringAfter(':', "")
        if (portPart.isNotEmpty() && portPart != "443") return UpdateSourceTexts.ORIGIN_PORT
        if (normalizeOrNull(text) == null) return UpdateSourceTexts.ORIGIN_LOCAL
        return null
    }

    fun sameOrigin(left: String, right: String): Boolean {
        val a = runCatching { URI(left) }.getOrNull() ?: return false
        val b = runCatching { URI(right) }.getOrNull() ?: return false
        return a.scheme.equals(b.scheme, ignoreCase = true) && a.host.equals(b.host, ignoreCase = true) && a.port == b.port
    }
}

/** All user-facing strings of the update source block (shared with the Windows texts). */
internal object UpdateSourceTexts {
    const val ORIGIN_EMPTY = "Введите адрес сайта."
    const val ORIGIN_SCHEME = "Адрес должен начинаться с https://."
    const val ORIGIN_HTTP = "Обновления принимаются только по HTTPS. Замените http:// на https://."
    const val ORIGIN_USERINFO = "В адресе не должно быть имени пользователя и пароля."
    const val ORIGIN_PATH = "Укажите только адрес сайта — без пути, параметров и #."
    const val ORIGIN_PORT = "Укажите стандартный порт 443 или не указывайте порт."
    const val ORIGIN_LOCAL = "Укажите адрес сайта в интернете, а не локальный или служебный адрес."
    const val ORIGIN_TOO_LONG = "Адрес слишком длинный."
    const val ALREADY_SELECTED = "Этот источник уже выбран."
    const val OFFICIAL_VIA_BUTTON = "Официальный источник выбирается кнопкой «Вернуть официальный»."
    const val SAVED = "Источник обновлений сохранён."
    const val CHECKED = "Источник проверен. Можно сохранить."
    const val NOT_RUN = "Проверка ещё не выполнялась."
    const val UNREACHABLE = "Сайт источника недоступен. Проверьте подключение к интернету или верните официальный источник."
    const val NO_MANIFEST = "На сайте нет данных об обновлениях MIGA. Проверьте адрес или верните официальный источник."
    const val TLS = "Не удалось установить защищённое соединение с сайтом источника. Повторите позже."
    const val SIGNATURE = "Подпись обновления не подтверждена. Установка не начнётся."
    const val STALE = "Данные на сайте устарели: на нём выпуск старше уже проверенного."
    const val CHANNEL = "Сайт отдаёт обновления другого канала."
    const val WINDOW = "Данные на сайте недействительны по сроку. Повторите позже."
    const val REVOKED = "Обновление отозвано издателем. Установка не начнётся."
    const val NOT_CHANGED = "Источник не изменён."
    const val FAILED = "Не удалось проверить обновления. Повторите попытку."
    const val CANCELLED = "Проверка отменена."
    const val INTRO = "Введите адрес сайта с обновлениями MIGA. MIGA проверит HTTPS, подпись и версию, прежде чем сохранить источник."
    const val HINT = "Только адрес сайта: без пути, параметров и пароля. Если порт не указан, используется 443."
    const val DAILY_HINT = "MIGA проверяет обновления при запуске и раз в сутки, пока приложение открыто. Скачивание — только после вашего согласия."
    const val KIND_SEED = "Источник задан установщиком. Его можно изменить."
    const val KIND_SELECTED = "Источник выбран вручную."
    const val KIND_SELECTED_OFFICIAL = "Выбран вручную. Источник из установщика больше не используется."
    const val KIND_DEFAULT = "Источник по умолчанию."
}

private val Context.updateSourceDataStore by preferencesDataStore(name = "miga_update_source")
private val Context.updateLastCheckDataStore by preferencesDataStore(name = "miga_update_last_check")

/**
 * Saved update source (D4). It lives in its own DataStore: it is a device setting, not a VPN
 * profile, and `.miga` invitations never touch it. Priority: saved choice > seed from the
 * package > official origin from the build.
 */
internal class UpdateSourceStore(private val context: Context) {
    private object Keys {
        val KIND = stringPreferencesKey("kind")
        val ORIGIN = stringPreferencesKey("origin")
        val SET_AT = stringPreferencesKey("set_at")
        val CHECK_AT = stringPreferencesKey("checked_at")
        val CHECK_OUTCOME = stringPreferencesKey("checked_outcome")
        val CHECK_CODE = stringPreferencesKey("checked_code")
        val CHECK_VERSION = stringPreferencesKey("checked_version")
    }

    suspend fun selection(): UpdateSourceChoice? {
        val preferences = context.updateSourceDataStore.data.first()
        val kind = when (preferences[Keys.KIND]) {
            "site" -> UpdateSourceKind.SITE
            "official" -> UpdateSourceKind.OFFICIAL
            else -> return null
        }
        val origin = preferences[Keys.ORIGIN]
        if (kind == UpdateSourceKind.SITE && (origin == null || UpdateOrigin.normalizeOrNull(origin) == null)) return null
        return UpdateSourceChoice(kind, origin, preferences[Keys.SET_AT].orEmpty())
    }

    /** The installer seed, accepted only when it is a valid public origin. */
    fun seedOrigin(): String? {
        val seed = UpdateDefaults.SOURCE_ORIGIN
        return UpdateOrigin.normalizeOrNull(seed)
    }

    suspend fun resolve(): UpdateSource {
        selection()?.let { choice ->
            return when (choice.kind) {
                UpdateSourceKind.OFFICIAL -> UpdateSource(UpdateSourceKind.OFFICIAL, UpdateDefaults.OFFICIAL_ORIGIN,
                    UpdateSourcePriority.SELECTED)
                UpdateSourceKind.SITE -> UpdateSource(UpdateSourceKind.SITE, choice.origin!!,
                    UpdateSourcePriority.SELECTED)
            }
        }
        seedOrigin()?.let { seed ->
            return UpdateSource(UpdateSourceKind.SITE, seed, UpdateSourcePriority.SEED)
        }
        return UpdateSource(UpdateSourceKind.OFFICIAL, UpdateDefaults.OFFICIAL_ORIGIN, UpdateSourcePriority.DEFAULT)
    }

    suspend fun saveSite(origin: String) {
        val normalized = UpdateOrigin.normalizeOrNull(origin)
            ?: throw UpdateException(UpdateCodes.URL, "invalid update source origin")
        context.updateSourceDataStore.edit { preferences ->
            preferences[Keys.KIND] = "site"
            preferences[Keys.ORIGIN] = normalized
            preferences[Keys.SET_AT] = Instant.now().toString()
        }
    }

    suspend fun saveOfficial() {
        context.updateSourceDataStore.edit { preferences ->
            preferences[Keys.KIND] = "official"
            preferences.remove(Keys.ORIGIN)
            preferences[Keys.SET_AT] = Instant.now().toString()
        }
    }

    /** Display-only result of the last completed check; never used for trust decisions. */
    suspend fun recordLastCheck(checkedAt: Instant, outcome: String, code: String?, version: String?) {
        context.updateLastCheckDataStore.edit { preferences ->
            preferences[Keys.CHECK_AT] = checkedAt.toString()
            preferences[Keys.CHECK_OUTCOME] = outcome
            if (code == null) preferences.remove(Keys.CHECK_CODE) else preferences[Keys.CHECK_CODE] = code
            if (version == null) preferences.remove(Keys.CHECK_VERSION) else preferences[Keys.CHECK_VERSION] = version
        }
    }

    suspend fun lastCheck(): UpdateLastCheckRecord? {
        val preferences = context.updateLastCheckDataStore.data.first()
        val checkedAt = preferences[Keys.CHECK_AT] ?: return null
        val instant = runCatching { Instant.parse(checkedAt) }.getOrNull() ?: return null
        return UpdateLastCheckRecord(instant, preferences[Keys.CHECK_OUTCOME].orEmpty(),
            preferences[Keys.CHECK_CODE], preferences[Keys.CHECK_VERSION])
    }
}

internal data class UpdateLastCheckRecord(
    val checkedAt: Instant,
    val outcome: String,
    val code: String?,
    val version: String?,
) {
    companion object {
        const val OUTCOME_UP_TO_DATE = "up_to_date"
        const val OUTCOME_AVAILABLE = "available"
        const val OUTCOME_FAILED = "failed"
        const val OUTCOME_CANCELLED = "cancelled"
    }
}

/**
 * 24 h automatic check schedule (D8): due at process start and every 24 h while the app is
 * open; a manual check resets the timer; failures do not shorten the interval.
 */
internal object UpdateCheckSchedule {
    val INTERVAL_SECONDS: Long = 24 * 60 * 60

    fun isDue(lastCheck: UpdateLastCheckRecord?, now: Instant): Boolean {
        val last = lastCheck?.checkedAt ?: return true
        return now.epochSecond - last.epochSecond >= INTERVAL_SECONDS
    }
}
