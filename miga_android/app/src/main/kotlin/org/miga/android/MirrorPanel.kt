package org.miga.android

import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.foundation.text.selection.SelectionContainer
import kotlinx.coroutines.*
import org.json.JSONObject
import org.miga.android.update.UpdateDefaults
import org.miga.android.update.UpdateOrigin

internal fun siteArguments(origin: String, mode: String?, lightCheck: Boolean = false): List<String> {
    val url = requireNotNull(UpdateOrigin.normalizeOrNull(origin))
    require(mode == null || mode == "light" || mode == "full")
    require(!lightCheck || mode == null)
    return if (mode == null) listOf("site-preflight", "--origin", url, "--json") +
        (if (lightCheck) listOf("--mode", "light") else emptyList())
        else listOf("site-mode", "--origin", url, "--mode", mode, "--json")
}

internal fun mirrorArguments(body: JSONObject): List<String> {
    val origin = requireNotNull(UpdateOrigin.normalizeOrNull(body.getString("origin")))
    val channel = body.getString("channel")
    require(channel == "qa" || channel == "stable")
    return listOf("sync", "--origin", origin, "--channel", channel, "--upstream", UpdateDefaults.OFFICIAL_ORIGIN)
}

@Composable
internal fun MirrorPanel(connection: VpsAccess.Connection, identity: VpnIdentity) {
    val context = LocalContext.current.applicationContext
    val scope = rememberCoroutineScope()
    val journal = remember { SiteSyncJournal(context, identity) }
    val sync = remember {
        MirrorSync(journal, { connection.site(identity, "status") },
            { connection.syncMirror(context, identity, it) },
            { connection.recoverMirror(context, identity, it) })
    }
    var opened by remember { mutableStateOf(false) }
    var state by remember { mutableStateOf(SitePanelState()) }
    var pending by remember { mutableStateOf<PendingSiteSync?>(null) }
    var action by remember { mutableStateOf<String?>(null) }
    var task by remember { mutableStateOf<Job?>(null) }
    var log by remember { mutableStateOf("") }
    var notice by remember { mutableStateOf("") }
    var ready by remember { mutableStateOf(false) }
    var domain by remember(identity) { mutableStateOf("") }
    var lightCheck by remember(identity) { mutableStateOf(false) }
    var report by remember(identity) { mutableStateOf<JSONObject?>(null) }
    var owner by remember(identity) { mutableStateOf("") }
    var password by remember(identity) { mutableStateOf("") }
    val busy = task != null
    val configured = state.reply?.opt("configured") == true
    val enabled = state.reply?.opt("enabled") == true
    val origin = state.reply?.optString("origin").orEmpty()
    val channel = state.reply?.optString("channel").orEmpty()

    suspend fun refresh() {
        ready = false
        val saved = withContext(Dispatchers.IO) { journal.read() }
        if (pending != saved) log = ""
        pending = saved
        state = state.refreshed(connection.site(identity, "status"))
        ready = true
    }
    fun run(operation: String) {
        if (task != null) return
        notice = ""
        task = scope.launch {
            try {
                when (operation) {
                    "preflight", "preflight-light", "full", "light" -> {
                        val site = requireNotNull(UpdateOrigin.normalizeOrNull(domain))
                        val mode = operation.takeUnless { it.startsWith("preflight") }
                        lightCheck = operation == "preflight-light"
                        val credentials = if (mode == "full" && report?.optBoolean("owner_required") == true)
                            JSONObject().put("login", owner.trim()).put("password", password) else null
                        password = ""
                        report = null
                        val response = connection.manageSite(identity, site, mode, credentials, lightCheck)
                        if (mode == null) report = response
                        else {
                            notice = "Сервер подтвердил изменение. Проверьте публикацию сайта."
                            refresh()
                        }
                    }
                    "journal" -> {
                        val lines = connection.site(identity, "journal").getJSONArray("lines")
                        log = (0 until lines.length()).joinToString("\n") { lines.getString(it) }.ifBlank { "Журнал пуст." }
                    }
                    "sync", "recover" -> {
                        log = ""
                        ready = false
                        val outcome = if (operation == "sync") {
                            check(pending == null)
                            sync.startConfirmed(origin, channel)
                        } else sync.checkResult(checkNotNull(pending))
                        notice = when (outcome) {
                            VpsLifecycleReceipt.SUCCEEDED -> "Синхронизация подтверждена."
                            VpsLifecycleReceipt.FAILED -> "Синхронизация не удалась. Проверьте журнал."
                            VpsLifecycleReceipt.NOT_STARTED -> "Синхронизация не запускалась. Новый запуск требует подтверждения."
                            VpsLifecycleReceipt.BUSY -> "Сервер занят. Проверьте результат позже."
                            VpsLifecycleReceipt.UNKNOWN -> "Результат неизвестен. Проверьте журнал сайта."
                        }
                        refresh()
                    }
                    "ack" -> {
                        val reviewed = checkNotNull(pending)
                        check(log.isNotEmpty())
                        withContext(Dispatchers.IO) { journal.acknowledgeUnknown(reviewed) }
                        notice = "Проверка завершена. Новая синхронизация не запускалась."
                        refresh()
                    }
                    "enable", "disable" -> {
                        ready = false
                        val status = connection.site(identity, "status")
                        check(status.opt("origin") == origin && status.opt("channel") == channel && status.opt("enabled") == enabled)
                        if (operation == "enable") check(SiteHttpsStatus.fromReply(
                            connection.site(identity, "check-https")).canEnable)
                        check(connection.site(identity, operation).opt("enabled") == (operation == "enable"))
                        refresh()
                    }
                    else -> refresh()
                }
            } catch (cancelled: CancellationException) {
                ready = false
                notice = "Ожидание прекращено. Проверьте результат на сервере."
                throw cancelled
            } catch (_: Exception) {
                ready = false
                if (operation in setOf("full", "light")) {
                    notice = "Результат неизвестен. Проверьте состояние сайта и журнал перед повтором."
                } else if (operation.startsWith("preflight")) {
                    notice = "Проверка недоступна. Проверьте адрес и версию службы сайта."
                } else if (operation == "sync" || operation == "recover") {
                    notice = "Результат не подтверждён. Обновите состояние и проверьте журнал."
                }
                state = state.refreshFailed("Обновите состояние, проверьте настройки сайта и права SSH.")
            } finally { task = null }
        }
    }

    VariantPanel {
        VariantRow("Сайт загрузки и зеркало", if (opened) "Свернуть" else "Управление через SSH") {
            opened = !opened
            if (opened) run("status")
            else { password = ""; report = null }
        }
        if (opened) Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Text(state.statusText)
            if (configured) {
                SelectionContainer { Text(origin) }
                state.https?.let { Text(it.text) }
            }
            if (notice.isNotBlank()) Text(notice)
            if (busy) {
                LinearProgressIndicator(Modifier.fillMaxWidth())
                TextButton({ task?.cancel() }) { Text("Прекратить ожидание") }
            } else {
                VariantRow("Обновить состояние") { run("status") }
                if (pending == null) {
                    Text("Лёгкий сайт предлагает загрузки и зеркало. Полный добавляет каталог правил и учётные записи.")
                    OutlinedTextField(domain, { domain = it; report = null; password = "" },
                        singleLine = true, label = { Text("Адрес сайта HTTPS") }, placeholder = { Text("https://example.org") })
                    if (origin.isNotEmpty() && domain != origin) TextButton({ domain = origin; report = null; password = "" }) {
                        Text("Использовать текущий адрес")
                    }
                    TextButton({ run("preflight") }, enabled = UpdateOrigin.normalizeOrNull(domain) != null) {
                        Text("Проверить полный сайт без изменений")
                    }
                    TextButton({ run("preflight-light") }, enabled = UpdateOrigin.normalizeOrNull(domain) != null) {
                        Text("Проверить лёгкий сайт без изменений")
                    }
                    report?.let { result ->
                        Text(if (result.optString("mode") == "full") "Сейчас выбран полный сайт" else "Сейчас выбран лёгкий сайт")
                        val checks = result.optJSONObject("checks")
                        listOf("os" to "ОС", "ports" to "Порты", "domain" to "Домен", "tls" to "HTTPS",
                            "php" to "PHP ≥ 8.2, PDO MySQL, сеансы", "database" to "MySQL 8 или MariaDB 11").filter { !lightCheck || it.first !in setOf("php", "database") }.forEach { (key, name) ->
                            Text(name + " · " + (checks?.optString(key)?.takeIf { it.isNotBlank() } ?: "нет данных"))
                        }
                        val packages = result.optJSONArray("packages")
                        if (packages != null && packages.length() > 0) Text("Пакеты для установки · " + packages.join(", "))
                        val available = result.optBoolean("ready")
                        val needsOwner = result.optBoolean("owner_required")
                        if (!available) Text((if (lightCheck) "Лёгкий сайт недоступен. " else "Попробуйте лёгкий сайт. ") +
                            "Проверьте условия · " + result.optJSONArray("errors")?.join(", "))
                        if (!lightCheck && available && needsOwner) {
                            OutlinedTextField(owner, { owner = it }, singleLine = true, label = { Text("Логин владельца") })
                            OutlinedTextField(password, { password = it }, singleLine = true,
                                visualTransformation = PasswordVisualTransformation(), label = { Text("Пароль владельца, 12–72 байта") })
                        }
                        if (lightCheck) TextButton({ action = "light" }, enabled = available) { Text("Настроить лёгкий сайт") }
                        else TextButton({ action = "full" }, enabled = available && (!needsOwner ||
                            (owner.trim().length in 3..64 && password.toByteArray().size in 12..72))) { Text("Настроить полный сайт") }
                    }
                }
                VariantRow("Журнал") { run("journal") }
                if (log.isNotEmpty()) Text(log)
                if (pending?.legacy == true) {
                    Text("Осталась незавершённая синхронизация прежней версии. Её результат недоступен через SSH. Проверьте журнал сайта.")
                } else if (pending != null) {
                    VariantRow("Проверить результат синхронизации") { run("recover") }
                }
                if (pending?.legacy == true || pending?.unknown == true) {
                    VariantRow("Завершить проверку после просмотра журнала", enabled = log.isNotEmpty()) { action = "ack" }
                } else if (pending == null && configured && ready) {
                    VariantRow("Синхронизировать", enabled = enabled) { action = "sync" }
                    VariantRow(if (enabled) "Отключить сайт" else "Включить сайт",
                        enabled = enabled || state.https?.canEnable == true) { action = if (enabled) "disable" else "enable" }
                }
            }
        }
    }
    action?.let { operation ->
        AlertDialog(onDismissRequest = { action = null }, title = { Text("Сайт загрузки") },
            text = { Text(when (operation) {
                "light" -> "Настроить лёгкий сайт $domain? Публичный доступ к порталу будет отключён. Сервер повторно проверит условия."
                "full" -> "Установить перечисленные пакеты и настроить портал, HTTPS и базу данных на $domain?"
                "sync" -> "Обновить зеркало $origin с официального источника? Канал $channel."
                "ack" -> "Результат остался неизвестным. Снять блокировку повтора после проверки журнала?"
                "disable" -> "Отключить сайт $origin? VPN продолжит работать."
                else -> "Включить сайт $origin?"
            }) },
            confirmButton = { TextButton({ action = null; run(operation) }) { Text("Подтвердить") } },
            dismissButton = { TextButton({ action = null }) { Text("Отмена") } })
    }
}
