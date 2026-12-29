package org.miga.android.update

import android.content.Context
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.longPreferencesKey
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
    /** An explicit saved choice exists while the package seed points somewhere else. */
    val seedSuperseded: Boolean = false,
    val preferGitHub: Boolean = kind == UpdateSourceKind.OFFICIAL,
    val revision: Long = 0,
) {
    val isOfficial: Boolean get() = kind == UpdateSourceKind.OFFICIAL
    val manifestUrl: String get() = UpdateOrigin.trim(origin) + UpdateDefaults.MANIFEST_PATH
    val host: String get() = runCatching { URI(origin).host }.getOrDefault(origin)

    /** DESIGNER §6.3 text for the origin priority. */
    val kindText: String
        get() = when {
            // P3: an adopted seed over a *new* personalization keeps the saved site but says
            // that the new installer suggestion is not applied.
            priority == UpdateSourcePriority.SEED && seedSuperseded -> UpdateSourceTexts.KIND_SAVED_OVER_SEED
            priority == UpdateSourcePriority.SEED -> UpdateSourceTexts.KIND_SEED
            priority == UpdateSourcePriority.SELECTED && seedSuperseded -> UpdateSourceTexts.KIND_SAVED_OVER_SEED
            priority == UpdateSourcePriority.SELECTED && isOfficial -> UpdateSourceTexts.KIND_SELECTED_OFFICIAL
            priority == UpdateSourcePriority.SELECTED -> UpdateSourceTexts.KIND_SELECTED
            else -> UpdateSourceTexts.KIND_DEFAULT
        }
}
/**
 * Pure source priority (D4): saved choice > installer seed > official origin. A seed that
 * equals the official origin is NOT a site seed — the shared APK must show «Источник по
 * умолчанию» and no «Вернуть по умолчанию» button (review P2 #1).
 *
 * MIGA-2 п.18 (parity with Windows `UpdateCoordinator.AdoptSeed`): a personalized APK seeds
 * the owner site, but a later shared APK update no longer carries that seed. Adopting the
 * seed as an explicit saved choice on first use keeps the owner site after the update; the
 * `installer-adopted` marker keeps the «Источник задан установщиком» wording.
 */
internal object UpdateSourceResolver {
    fun resolve(
        selection: UpdateSourceChoice?,
        seedOrigin: String?,
        officialOrigin: String,
        channel: String,
    ): UpdateSource {
        val siteSeed = seedOrigin?.let { UpdateOrigin.normalizeOrNull(it) }
            ?.takeIf { !it.equals(UpdateOrigin.normalizeOrNull(officialOrigin), ignoreCase = true) }
        if (selection?.kind == UpdateSourceKind.SITE && selection.origin != null) {
            val adopted = selection.source == UpdateSourceChoice.SOURCE_INSTALLER_ADOPTED
            return UpdateSource(UpdateSourceKind.SITE, selection.origin,
                if (adopted) UpdateSourcePriority.SEED else UpdateSourcePriority.SELECTED, channel,
                seedSuperseded = siteSeed != null && !siteSeed.equals(selection.origin, ignoreCase = true))
        }
        if (selection?.kind == UpdateSourceKind.OFFICIAL) {
            return UpdateSource(UpdateSourceKind.OFFICIAL, officialOrigin, UpdateSourcePriority.SELECTED, channel,
                seedSuperseded = siteSeed != null)
        }
        if (siteSeed != null) {
            return UpdateSource(UpdateSourceKind.SITE, siteSeed, UpdateSourcePriority.SEED, channel)
        }
        return UpdateSource(UpdateSourceKind.OFFICIAL, officialOrigin, UpdateSourcePriority.DEFAULT, channel)
    }
}

/**
 * MIGA-2 п.18: decides whether the effective installer seed must be persisted as an explicit
 * saved choice. Pure, so the policy is unit-tested without an Android context.
 */
internal object UpdateSourceAdoption {
    /** The origin to persist, or null when there is nothing to adopt. */
    fun adopt(resolved: UpdateSource, selection: UpdateSourceChoice?): String? {
        if (selection != null) return null
        if (resolved.kind != UpdateSourceKind.SITE || resolved.priority != UpdateSourcePriority.SEED) return null
        return UpdateOrigin.normalizeOrNull(resolved.origin)
    }
}

/** A saved source value; `origin` is null for the explicit "official" choice. */
internal data class UpdateSourceChoice(
    val kind: UpdateSourceKind,
    val origin: String?,
    val setAt: String,
    /** Empty for a user choice, [SOURCE_INSTALLER_ADOPTED] for an adopted installer seed. */
    val source: String = "",
) {
    companion object {
        const val SOURCE_INSTALLER_ADOPTED = "installer-adopted"
    }
}

/**
 * Canonical origin rules shared with the Windows client (DESIGNER §6.3, D1/D3): https only,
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
        val rawHost = uri.host ?: return null
        if (rawHost.startsWith("[")) {
            // P3: public IPv6 literals are accepted by the Windows client, the signing CA and
            // the Python verifier; Android accepts the same set and the same canonical form.
            val inner = rawHost.removePrefix("[").removeSuffix("]")
            val address = runCatching { java.net.InetAddress.getByName(inner) }.getOrNull()
            if (address == null || address !is java.net.Inet6Address) return null
            if (address.isLoopbackAddress || address.isLinkLocalAddress || address.isSiteLocalAddress ||
                address.isMulticastAddress || address.isAnyLocalAddress) return null
            return "https://[" + canonicalIpv6(address.address) + "]"
        }
        val host = rawHost.trimEnd('.').lowercase()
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

    /** The exact local validation text from DESIGNER §6.3, or null when the input is valid. */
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
        if (hostPart.startsWith("[")) {
            // P3: IPv6 literal — the port (if any) follows the closing bracket.
            val rest = hostPart.substringAfter(']', "")
            if (rest.isNotEmpty() && rest != ":443") return UpdateSourceTexts.ORIGIN_PORT
            if (normalizeOrNull(text) == null) return UpdateSourceTexts.ORIGIN_LOCAL
            return null
        }
        if (portPart.isNotEmpty() && portPart != "443") return UpdateSourceTexts.ORIGIN_PORT
        if (normalizeOrNull(text) == null) return UpdateSourceTexts.ORIGIN_LOCAL
        return null
    }

    fun sameOrigin(left: String, right: String): Boolean {
        val a = runCatching { URI(left) }.getOrNull() ?: return false
        val b = runCatching { URI(right) }.getOrNull() ?: return false
        return a.scheme.equals(b.scheme, ignoreCase = true) && a.host.equals(b.host, ignoreCase = true) && a.port == b.port
    }

    /**
     * P3: canonical IPv6 text in the RFC 5952 compressed form (lower case, no leading zeros,
     * the longest zero run as `::`), i.e. the same text the Python verifier produces. The
     * .NET client keeps `Uri.Host` as the bracketed literal the user typed (it does not
     * compress), so origins are compared after this normalization, never byte-for-byte.
     */
    internal fun canonicalIpv6(bytes: ByteArray): String {
        val groups = IntArray(8) { ((bytes[it * 2].toInt() and 0xFF) shl 8) or (bytes[it * 2 + 1].toInt() and 0xFF) }
        var bestStart = -1
        var bestLength = 0
        var index = 0
        while (index < 8) {
            if (groups[index] != 0) {
                index++
                continue
            }
            var end = index
            while (end < 8 && groups[end] == 0) end++
            if (end - index > bestLength && end - index >= 2) {
                bestStart = index
                bestLength = end - index
            }
            index = end
        }
        val text = StringBuilder()
        index = 0
        while (index < 8) {
            if (index == bestStart) {
                text.append("::")
                index += bestLength
                continue
            }
            if (text.isNotEmpty() && text.last() != ':') text.append(':')
            text.append(Integer.toHexString(groups[index]))
            index++
        }
        return text.toString()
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
    const val OFFICIAL_VIA_BUTTON = "Источник по умолчанию выбирается кнопкой «Вернуть по умолчанию»."
    const val SAVED = "Источник обновлений сохранён."
    const val CHECKED = "Источник проверен. Можно сохранить."
    const val NOT_RUN = "Проверка ещё не выполнялась."
    const val UNREACHABLE = "Сайт источника недоступен. Проверьте подключение к интернету и повторите попытку позже."
    const val NO_MANIFEST = "На сайте нет данных об обновлениях MIGA. Повторите проверку позже."
    /** Step-level text for 404/410 at the fixed manifest path (04-UX §3.6, D13). */
    const val NO_MANIFEST_STEP = "По этому адресу нет данных об обновлениях MIGA."
    const val TLS = "Не удалось установить защищённое соединение с сайтом источника. Повторите позже."
    /** D14: the signature failure never sounds like an install failure in the source context. */
    const val SIGNATURE = "Подпись данных об обновлении не подтверждена. Источник не сохранён."
    const val CHECK_SIGNATURE = "Подпись данных об обновлении не подтверждена."
    const val SOURCE_BUSY = "Сайт обновлений временно перегружен. Повторите проверку позже."
    const val STALE = "Данные на сайте устарели: на нём выпуск старше уже проверенного."
    const val SEQUENCE_CONFLICT =
        "Манифест на сайте изменён без увеличения номера выпуска. Источник не сохранён."
    const val CHANNEL = "Сайт отдаёт обновления другого канала."
    const val WINDOW = "Данные на сайте недействительны по сроку. Повторите позже."
    const val REVOKED = "Обновление отозвано издателем. Установка не начнётся."
    const val NOT_CHANGED = "Источник не изменён."
    const val FAILED = "Не удалось проверить обновления. Повторите попытку."
    const val GITHUB_WINDOW_NO_UPDATE = "В проверенных выпусках GitHub обновлений нет."
    const val CANCELLED = "Проверка отменена."
    const val INTRO = "Введите адрес сайта с обновлениями MIGA. MIGA проверит HTTPS, подпись и версию, прежде чем сохранить источник."
    const val HINT = "Только адрес сайта: без пути, параметров и пароля. Если порт не указан, используется 443."
    const val DAILY_HINT = "MIGA проверяет обновления при запуске и раз в сутки, пока приложение открыто. Скачивание — только после вашего согласия."
    const val KIND_SEED = "Источник задан установщиком этого сайта. Его можно изменить."
    const val KIND_SELECTED = "Источник выбран вручную."
    const val KIND_SELECTED_OFFICIAL = "Выбран вручную. Источник из установщика больше не используется."
    const val KIND_DEFAULT = "Источник по умолчанию."
    const val KIND_SAVED_OVER_SEED = "Сохранён выбранный источник. Предложение установщика не применяется."
}

private val Context.updateSourceDataStore by preferencesDataStore(name = "miga_update_source")
private val Context.updateLastCheckDataStore by preferencesDataStore(name = "miga_update_last_check")

/**
 * Saved update source (D4). It lives in its own DataStore: it is a device setting, not a VPN
 * profile, and `.miga` invitations never touch it. Priority: saved choice > seed from the
 * package > official origin from the build.
 */
internal class UpdateSourceStore(
    private val sources: DataStore<Preferences>,
    private val checks: DataStore<Preferences>,
    private val packageOrigin: String,
) {
    constructor(context: Context) : this(context.updateSourceDataStore, context.updateLastCheckDataStore,
        UpdateDefaults.SOURCE_ORIGIN)

    private object Keys {
        val KIND = stringPreferencesKey("kind")
        val REVISION = longPreferencesKey("policy_revision")
        val ORIGIN = stringPreferencesKey("origin")
        val SET_AT = stringPreferencesKey("set_at")
        val SOURCE = stringPreferencesKey("source")
        val CHECK_AT = stringPreferencesKey("checked_at")
        val CHECK_OUTCOME = stringPreferencesKey("checked_outcome")
        val CHECK_CODE = stringPreferencesKey("checked_code")
        val CHECK_VERSION = stringPreferencesKey("checked_version")
        val CHECK_VERSION_CODE = longPreferencesKey("checked_version_code")
        val CHECK_ORIGIN = stringPreferencesKey("checked_origin")
        val CHECK_REVISION = longPreferencesKey("checked_policy_revision")
        val CHECK_BUSY_ORIGIN = stringPreferencesKey("checked_busy_origin")
        val CANCELLED_ORIGIN = stringPreferencesKey("cancelled_origin")
        val CANCELLED_REVISION = longPreferencesKey("cancelled_policy_revision")
    }

    suspend fun selection(): UpdateSourceChoice? = selection(sources.data.first())

    private fun selection(preferences: Preferences): UpdateSourceChoice? {
        val kind = when (preferences[Keys.KIND]) {
            "site" -> UpdateSourceKind.SITE
            "official" -> UpdateSourceKind.OFFICIAL
            else -> return null
        }
        val origin = preferences[Keys.ORIGIN]?.let(UpdateOrigin::normalizeOrNull)
        if (kind == UpdateSourceKind.SITE && origin == null) return null
        return UpdateSourceChoice(kind, origin, preferences[Keys.SET_AT].orEmpty(),
            preferences[Keys.SOURCE].orEmpty())
    }

    /**
     * The installer seed, accepted only when it is a valid public origin. The shared build
     * keeps the official origin, which is not a site seed: see UpdateSourceResolver.
     */
    fun seedOrigin(): String? = UpdateOrigin.normalizeOrNull(packageOrigin)

    suspend fun resolve(): UpdateSource = resolve(sources.data.first())

    private fun resolve(preferences: Preferences): UpdateSource {
        val source = UpdateSourceResolver.resolve(selection(preferences), seedOrigin(),
            UpdateDefaults.OFFICIAL_ORIGIN, UpdateDefaults.CHANNEL)
        return source.copy(
            preferGitHub = preferences[gitHubKey(source.origin)] ?: UpdateOrigin.sameOrigin(source.origin, UpdateDefaults.OFFICIAL_ORIGIN),
            revision = preferences[Keys.REVISION] ?: 0,
        )
    }

    private fun gitHubKey(origin: String) = booleanPreferencesKey("github_first_$origin")

    suspend fun saveGitHubPreference(expectedOrigin: String, enabled: Boolean) {
        sources.edit { preferences ->
            val source = resolve(preferences)
            if (!UpdateOrigin.sameOrigin(source.origin, expectedOrigin)) return@edit
            preferences[gitHubKey(source.origin)] = enabled
            if (source.preferGitHub != enabled) preferences[Keys.REVISION] = source.revision + 1
        }
    }

    suspend fun saveSite(origin: String) {
        val normalized = UpdateOrigin.normalizeOrNull(origin)
            ?: throw UpdateException(UpdateCodes.URL, "invalid update source origin")
        sources.edit { preferences ->
            val before = resolve(preferences)
            if (!UpdateOrigin.sameOrigin(before.origin, normalized)) preferences[Keys.REVISION] = before.revision + 1
            preferences[Keys.KIND] = "site"
            preferences[Keys.ORIGIN] = normalized
            preferences[Keys.SET_AT] = Instant.now().toString()
            preferences[Keys.SOURCE] = "user"
        }
    }

    /**
     * MIGA-2 п.18: persists the currently effective installer seed as an explicit choice so a
     * later shared APK update (which has no owner seed) cannot silently reset the owner site to
     * the official channel. Mirrors windows `RegistryUpdateSourceStore.SaveAdoptedSeed`.
     */
    suspend fun adoptPackageSource() {
        val origin = seedOrigin() ?: return
        if (!UpdateOrigin.sameOrigin(origin, UpdateDefaults.OFFICIAL_ORIGIN)) saveAdoptedSeed(origin)
    }

    suspend fun saveAdoptedSeed(origin: String) {
        val normalized = UpdateOrigin.normalizeOrNull(origin)
            ?: throw UpdateException(UpdateCodes.URL, "invalid update source origin")
        sources.edit { preferences ->
            // Application startup and an explicit selection can run concurrently.
            if (preferences[Keys.KIND] != null) return@edit
            preferences[Keys.KIND] = "site"
            preferences[Keys.ORIGIN] = normalized
            preferences[Keys.SET_AT] = Instant.now().toString()
            preferences[Keys.SOURCE] = UpdateSourceChoice.SOURCE_INSTALLER_ADOPTED
        }
    }

    suspend fun saveOfficial() {
        sources.edit { preferences ->
            val before = resolve(preferences)
            if (!UpdateOrigin.sameOrigin(before.origin, UpdateDefaults.OFFICIAL_ORIGIN)) {
                preferences[Keys.REVISION] = before.revision + 1
            }
            preferences[Keys.KIND] = "official"
            preferences.remove(Keys.ORIGIN)
            preferences[Keys.SET_AT] = Instant.now().toString()
            preferences[Keys.SOURCE] = "user"
        }
    }

    /** Display-only result of the last completed check; never used for trust decisions. */
    suspend fun recordLastCheck(
        checkedAt: Instant, outcome: String, code: String?, version: String?, origin: String?, sourceBusy: Boolean,
        revision: Long = 0, versionCode: Long? = null,
    ) {
        checks.edit { preferences ->
            preferences.remove(Keys.CANCELLED_ORIGIN)
            preferences.remove(Keys.CANCELLED_REVISION)
            preferences[Keys.CHECK_AT] = checkedAt.toString()
            preferences[Keys.CHECK_OUTCOME] = outcome
            preferences[Keys.CHECK_REVISION] = revision
            if (code == null) preferences.remove(Keys.CHECK_CODE) else preferences[Keys.CHECK_CODE] = code
            if (version == null) preferences.remove(Keys.CHECK_VERSION) else preferences[Keys.CHECK_VERSION] = version
            if (versionCode == null) preferences.remove(Keys.CHECK_VERSION_CODE)
            else preferences[Keys.CHECK_VERSION_CODE] = versionCode
            if (origin == null) preferences.remove(Keys.CHECK_ORIGIN)
            else preferences[Keys.CHECK_ORIGIN] = origin
            if (sourceBusy && origin != null) preferences[Keys.CHECK_BUSY_ORIGIN] = origin
            else preferences.remove(Keys.CHECK_BUSY_ORIGIN)
        }
    }

    suspend fun recordManualCancellation(source: UpdateSource) {
        checks.edit { preferences ->
            preferences[Keys.CANCELLED_ORIGIN] = source.origin
            preferences[Keys.CANCELLED_REVISION] = source.revision
        }
    }

    suspend fun checkHistory(source: UpdateSource): UpdateCheckHistory {
        val preferences = checks.data.first()
        val completed = completedCheck(preferences)?.takeIf { it.revision == source.revision }
            ?.forSource(source.origin, selection())
        val cancelled = preferences[Keys.CANCELLED_REVISION] == source.revision &&
            preferences[Keys.CANCELLED_ORIGIN]?.let { UpdateOrigin.sameOrigin(it, source.origin) } == true
        return UpdateCheckHistory(completed, cancelled)
    }

    private fun completedCheck(preferences: Preferences): UpdateLastCheckRecord? {
        val checkedAt = preferences[Keys.CHECK_AT] ?: return null
        val instant = runCatching { Instant.parse(checkedAt) }.getOrNull() ?: return null
        return UpdateLastCheckRecord(instant, preferences[Keys.CHECK_OUTCOME].orEmpty(),
            preferences[Keys.CHECK_CODE], preferences[Keys.CHECK_VERSION], preferences[Keys.CHECK_BUSY_ORIGIN],
            preferences[Keys.CHECK_ORIGIN], preferences[Keys.CHECK_REVISION] ?: 0, preferences[Keys.CHECK_VERSION_CODE])
    }
}

internal data class UpdateCheckHistory(
    val completed: UpdateLastCheckRecord? = null,
    val cancelled: Boolean = false,
)

internal data class UpdateLastCheckRecord(
    val checkedAt: Instant,
    val outcome: String,
    val code: String?,
    val version: String?,
    val busyOrigin: String? = null,
    val origin: String? = null,
    val revision: Long = 0,
    val versionCode: Long? = null,
) {
    fun isOfferAvailable(installedVersion: String, installedVersionCode: Long): Boolean =
        outcome == OUTCOME_AVAILABLE && installedVersion.isNotBlank() && !version.isNullOrBlank() &&
            if (versionCode != null && installedVersionCode > 0) versionCode > installedVersionCode
            else isOfferNewer(version, installedVersion)

    fun forSource(currentOrigin: String, selection: UpdateSourceChoice?): UpdateLastCheckRecord? {
        val recordedOrigin = origin ?: busyOrigin
        if (recordedOrigin != null) return takeIf { UpdateOrigin.sameOrigin(recordedOrigin, currentOrigin) }
        // Legacy entries had no origin except for HTTP 503. Preserve them until a newer user choice.
        val selectedAt = selection?.takeUnless { it.source == UpdateSourceChoice.SOURCE_INSTALLER_ADOPTED }
            ?.setAt?.let { runCatching { Instant.parse(it) }.getOrNull() }
        return takeUnless { selectedAt != null && checkedAt < selectedAt }
    }

    fun isSourceBusy(origin: String): Boolean =
        outcome == OUTCOME_FAILED && code == UpdateCodes.SOURCE_UNREACHABLE &&
            busyOrigin?.let { UpdateOrigin.sameOrigin(it, origin) } == true

    companion object {
        const val OUTCOME_UP_TO_DATE = "up_to_date"
        const val OUTCOME_AVAILABLE = "available"
        const val OUTCOME_GITHUB_WINDOW = "github_window"
        const val OUTCOME_PARTIAL = "partial"
        const val OUTCOME_PAUSED = "paused"
        const val OUTCOME_FAILED = "failed"
        const val OUTCOME_CANCELLED = "cancelled"
    }
}

/**
 * P3: semantic "is the offered version newer" comparison, mirroring Windows
 * `UpdateLog.IsOfferNewer`. Only the leading numeric components are compared, so a
 * `1.3.40-qa` versionName after install is not treated as a different build and the
 * available-update dot does not stay behind; an unparsable offer never yields the dot.
 */
internal fun isOfferNewer(offered: String?, installed: String?): Boolean {
    val offeredParts = versionComponents(offered) ?: return false
    val installedParts = versionComponents(installed) ?: return true
    val size = maxOf(offeredParts.size, installedParts.size)
    for (index in 0 until size) {
        val left = offeredParts.getOrElse(index) { 0 }
        val right = installedParts.getOrElse(index) { 0 }
        if (left != right) return left > right
    }
    return false
}

private fun versionComponents(value: String?): List<Int>? {
    val text = value?.trim().orEmpty()
    val match = Regex("^\\d+(?:\\.\\d+)*").find(text) ?: return null
    val parts = match.value.split('.').map { it.toIntOrNull() ?: return null }
    return parts.takeIf { it.isNotEmpty() }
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

/**
 * Step 4 of the source preflight (DESIGNER §7.3): the offered signed data must be newer than
 * the saved state, must not reuse a sequence with different bytes, must not be revoked and
 * must not roll the revocation counter back. Pure function so it is unit-tested.
 */
internal object UpdateSourcePreflightPolicy {
    fun evaluate(
        manifestSequence: Long,
        manifestSha256: String,
        revoked: Boolean,
        signatureKeyIds: Set<String>,
        revokedKeys: Set<String>,
        revocationSequence: Long,
        stored: StoredUpdateState?,
    ): String? {
        if (revoked) return UpdateSourceTexts.REVOKED
        if (signatureKeyIds.any { it in revokedKeys }) return UpdateSourceTexts.REVOKED
        if (stored == null) return null
        if (manifestSequence < stored.sequence) return UpdateSourceTexts.STALE
        if (manifestSequence == stored.sequence && manifestSha256 != stored.manifestSha256) {
            return UpdateSourceTexts.SEQUENCE_CONFLICT
        }
        if (revocationSequence > 0 && revocationSequence < stored.revocationSequence) {
            return UpdateSourceTexts.REVOKED
        }
        return null
    }
}
