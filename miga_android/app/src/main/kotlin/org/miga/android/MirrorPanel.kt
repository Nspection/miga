package org.miga.android

import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.*
import org.json.JSONObject
import org.miga.android.update.UpdateDefaults
import org.miga.android.update.UpdateOrigin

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
                if (operation == "sync" || operation == "recover") {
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
        }
        if (opened) Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Text(state.statusText)
            if (configured) {
                Text(origin)
                state.https?.let { Text(it.text) }
            }
            if (notice.isNotBlank()) Text(notice)
            if (busy) {
                LinearProgressIndicator(Modifier.fillMaxWidth())
                TextButton({ task?.cancel() }) { Text("Прекратить ожидание") }
            } else {
                VariantRow("Обновить состояние") { run("status") }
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
                "sync" -> "Обновить зеркало $origin с официального источника? Канал $channel."
                "ack" -> "Результат остался неизвестным. Снять блокировку повтора после проверки журнала?"
                "disable" -> "Отключить сайт $origin? VPN продолжит работать."
                else -> "Включить сайт $origin?"
            }) },
            confirmButton = { TextButton({ action = null; run(operation) }) { Text("Подтвердить") } },
            dismissButton = { TextButton({ action = null }) { Text("Отмена") } })
    }
}
