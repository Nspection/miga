package org.miga.android

import android.content.Context
import org.miga.android.update.UpdateOrigin
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.URLEncoder

internal data class CatalogItem(val id: Long, val name: String, val author: String, val version: Long, val platform: String, val list: RuleList?, val importKey: String? = null) {
    val platformLabel get() = if (platform == "universal") "Универсальный" else "Android"
}

internal object RuleCatalog {
    private const val DEFAULT_SOURCE = "https://45.90.16.221"

    private var portalDefault: String? = null

    // Adopt once on application startup, before a later shared APK can remove the seed.
    fun initializePortal(context: Context) {
        val prefs = context.getSharedPreferences("rule_catalog", Context.MODE_PRIVATE)
        val saved = prefs.getString("portal_default", null)
        val portal = portalOrigin(saved, BuildConfig.FULL_PORTAL, BuildConfig.UPDATE_SOURCE_ORIGIN)
        portalDefault = portal
        if (portal != null && portal != saved) prefs.edit().putString("portal_default", portal).apply()
    }

    internal fun portalOrigin(saved: String?, fullPortal: Boolean, seed: String): String? =
        saved?.let(UpdateOrigin::normalizeOrNull) ?: if (fullPortal) UpdateOrigin.normalizeOrNull(seed) else null

    fun resolveSource(value: String?, portal: String? = portalDefault) =
        value.orEmpty().trim().ifEmpty { portal ?: DEFAULT_SOURCE }

    suspend fun load(browser: CatalogBrowser, source: String, search: String = "", page: Int = 1, id: Long = 0, importing: Boolean = false): List<CatalogItem> {
        require(RuleList.validSource(source)) { "Укажите источник правил в настройках" }
        val q = URLEncoder.encode(search, "UTF-8")
        val receipt = if (importing && id > 0) "&import_key=1" else ""
        val url = "$source/api.php?platform=android&include_universal=1&q=$q&page=$page&id=$id$receipt"
        val body = browser.load(url)
        return withContext(Dispatchers.Default) { parse(source, body, id) }
    }

    fun parse(source: String, body: String, id: Long): List<CatalogItem> {
        val rows = JSONObject(body).getJSONArray("lists")
        require(rows.length() <= 20)
        return List(rows.length()) {
            val row = rows.getJSONObject(it)
            val key = row.getLong("id")
            val version = row.getLong("version")
            val name = row.getString("name")
            val platform = row.getString("platform")
            require(key > 0 && version > 0 && name.isNotBlank() && name.length <= 100 &&
                (platform == "android" || platform == "universal") && (id == 0L || id == key))
            fun strings(field: String) = row.getJSONArray(field).let { items ->
                require(items.length() <= 1000)
                List(items.length()) { items.getString(it) }
            }
            if (row.has("apps")) require(strings("apps").none { it.contains("/children", ignoreCase = true) }) {
                "Правило /children для процессов Windows не поддерживается на Android. Список не изменён."
            }
            if (platform == "universal" && row.has("apps")) require(row.getJSONArray("apps").length() == 0) {
                "В универсальном списке не должно быть приложений"
            }
            CatalogItem(key, name, row.getString("author"), version, platform, if (id == 0L) null else
                RuleList(name = name, apps = strings("apps"), domains = strings("domains"), ips = strings("ips"),
                    source = source, remoteId = key, version = version).normalized(),
                row.optString("importKey").takeIf { id > 0 && CatalogImports.validKey(it) })
        }
    }
}
