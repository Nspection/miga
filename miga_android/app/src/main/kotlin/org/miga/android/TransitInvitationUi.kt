package org.miga.android

import android.os.SystemClock
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import kotlinx.coroutines.delay
import org.json.JSONObject
import org.miga.core.ConnectionState
import java.text.DateFormat
import java.text.NumberFormat
import java.util.Date

@Composable
internal fun TransitModePicker(mode: TransitMode?, mirror: String, target: String,
                               enabled: Boolean, editing: Boolean, checking: Boolean = false,
                               change: (TransitMode) -> Unit) {
    var choosing by remember { mutableStateOf(false) }
    VpsTitle("Протокол между серверами")
    VpsHint("Зеркало $mirror → Сервер $target")
    Box {
        VpsButton({ choosing = true }, enabled = enabled && mode != null, modifier = Modifier.fillMaxWidth()) {
            Text(mode?.let { it.title + " ▾" } ?: if (checking) "Проверяем…" else "Режим не подтверждён")
        }
        DropdownMenu(choosing, { choosing = false }) {
            TransitMode.entries.forEach { candidate ->
                DropdownMenuItem(text = { Text(candidate.title) }, onClick = {
                    choosing = false
                    change(candidate)
                })
            }
        }
    }
    if (mode != null) VpsHint(when (mode) {
        TransitMode.AUTO -> "Сначала MIGA 3.0, затем HTTPS (MASQUE), затем TLS 1.3."
        TransitMode.HTTPS -> "Сначала H3. Если он недоступен, используется H2."
        else -> "При обрыве повторяем подключение в выбранном режиме."
    })
    if (editing) VpsHint("Адрес входа, протокол устройства, QR-код и профиль Keenetic сохранятся.")
}

internal fun freshTransitPath(detail: JSONObject?, elapsedSinceRequest: Long): String? =
    (detail?.opt("path") as? String).takeIf { elapsedSinceRequest <= 5000L }

internal data class TransitSample(val count: Int, val windowSeconds: Int, val ageMillis: Long,
                                  val medianMillis: Double?, val loss: Double?)

internal fun transitSample(detail: JSONObject?, elapsedSinceRead: Long): TransitSample? {
    val path = detail?.opt("path") as? String ?: return null
    val measured = detail.optJSONObject("measurements")?.optJSONObject(path) ?: return null
    val serverAge = (measured.opt("age_ms") as? Number)?.toLong()?.takeIf { it in 0..3000 } ?: return null
    val age = serverAge + elapsedSinceRead.coerceAtLeast(0)
    val count = measured.optInt("samples").takeIf { it > 0 } ?: return null
    val window = measured.optInt("window_seconds").takeIf { it > 0 } ?: return null
    return TransitSample(count, window, age,
        (measured.opt("p50_ms") as? Number)?.toDouble()?.takeIf { age <= 3000 && it.isFinite() && it >= 0 },
        (measured.opt("loss") as? Number)?.toDouble()?.takeIf { age <= 3000 && it in 0.0..1.0 })
}

internal fun transitPathTitle(path: String?) = when (path) {
    "miga" -> "MIGA 3.0"
    "https_h3" -> "HTTPS (MASQUE) · H3"
    "https_h2" -> "HTTPS (MASQUE) · H2"
    "tls" -> "TLS 1.3"
    else -> "—"
}

internal fun transitReason(reason: String?) = when (reason) {
    "legacy_tls" -> "Один или оба сервера используют совместимый TLS 1.3."
    "policy_denied", "policy_mismatch" -> "Доступ к маршруту не подтверждён. Передача остановлена."
    "clock_changed" -> "Сервер проверяет связь после изменения времени."
    "control_lost", "connection_lost", "unreachable" -> "Управляющий канал между серверами недоступен."
    "no_data" -> "Сервер ещё не передал подтверждённые измерения."
    "probe_timeout" -> "Серверы не получили ответы на пробы."
    "working_size_failed" -> "Не прошла проверка пакетов рабочего размера."
    "transport_profile_unavailable" -> "Профиль межсерверного транспорта недоступен."
    "trust_failed" -> "Не удалось подтвердить подлинность узла."
    "transport_peer_not_prepared", "transport_peer_ack_pending" -> "Второй сервер ещё не подтвердил изменение."
    "transport_compatibility_unknown" -> "Не удалось подтвердить возможности связи между серверами."
    "transport_unavailable" -> "Выбранный протокол недоступен на этой паре серверов."
    "transport_control_unavailable", "management_unavailable" ->
        "Управление через новый протокол недоступно. Прежняя настройка сохранена."
    else -> null
}

@Composable
internal fun TransitDiagnostics(row: JSONObject, mirror: String, target: String, mirrorIp: String,
                               detail: JSONObject?, readAt: Long, networkError: String?, paused: Boolean) {
    val vpn by VpnState.status.collectAsState()
    val entryPort = row.optInt("entry_port").takeIf { it in 1..65535 }
    val service = MigaVpnService.current
    val profile = remember(service, row, vpn.servers.keys) {
        service?.transitProfile(row.getString("id"), row.opt("client_id") as? String, mirrorIp, entryPort)
    }
    val device = profile?.let(vpn.servers::get)
    var now by remember { mutableLongStateOf(SystemClock.elapsedRealtime()) }
    LaunchedEffect(Unit) { while (true) { delay(1000); now = SystemClock.elapsedRealtime() } }
    val deviceAge = device?.stats?.lastReplyMillis?.takeIf { it > 0 }?.let { (now - it).coerceAtLeast(0) }
    val denied = row.flag("revoked") || !paused && detail?.optString("reason") == "policy_denied"
    VpsPanel {
        VpsTitle("Устройство → Зеркало")
        VpsHint(mirror)
        Text(when {
            row.flag("revoked") -> "Доступ закрыт"
            paused -> "VPN на паузе"
            device?.noResponse == true -> "Нет связи"
            device?.state == ConnectionState.CONNECTING -> "Подключение"
            device?.state == ConnectionState.RETRYING -> "Восстановление"
            deviceAge != null && deviceAge <= 5000L -> "Подключено"
            else -> "Нет данных"
        })
        VpsHint("Протокол устройства · " + protocolTitle(row.optString("protocol", "miga")))
        VpsHint("Адрес входа · " + mirrorIp + (entryPort?.let { ":$it" } ?: ""))
        VpsHint("Задержка · —")
        VpsHint("Пробы без ответа в срок · —")
        VpsHint(if (deviceAge == null) "Нет свежих данных" else "Последний ответ VPN · ${deviceAge / 1000} с назад")
    }
    VpsPanel {
        VpsTitle("Зеркало → Сервер")
        VpsHint("$mirror → $target")
        val reason = detail?.opt("reason") as? String
        val elapsed = (maxOf(now, SystemClock.elapsedRealtime()) - readAt).coerceAtLeast(0)
        val stale = detail != null && elapsed > 5000L
        val confirmedPath = freshTransitPath(detail, elapsed).takeUnless { denied || paused || networkError != null }
        Text(when {
            denied -> "Доступ закрыт"
            paused -> "VPN на паузе"
            networkError != null || stale || detail == null -> "Нет данных"
            detail.optString("state") == "fallback" -> "Работа на резерве"
            confirmedPath != null -> "Подключено"
            detail.optString("state") == "recovering" || detail.flag("pending") && !detail.isNull("transition_time") -> "Восстановление"
            detail.optString("state") == "connecting" || detail.flag("pending") -> "Подключение"
            reason != null && reason != "no_data" || detail.optJSONObject("failures")?.length()?.let { it > 0 } == true -> "Нет связи"
            else -> "Нет данных"
        })
        VpsHint("Выбранный режим · " + (detail?.optString("mode")?.let(TransitMode::read)?.title ?: "—"))
        VpsHint("Фактический протокол · " + transitPathTitle(confirmedPath))
        val sample = transitSample(detail.takeIf { networkError == null && !denied && !paused }, elapsed)
        val format = NumberFormat.getNumberInstance().apply { maximumFractionDigits = 1 }
        VpsHint("Задержка (медиана) · " + (sample?.medianMillis?.let { format.format(it) + " мс" } ?: "—"))
        VpsHint("Пробы без ответа в срок · " + (sample?.loss?.let { format.format(it * 100) + " %" } ?: "—"))
        VpsHint(when {
            sample != null && sample.ageMillis <= 3000 -> "${sample.ageMillis / 1000} с назад · ${sample.count} проб за ${sample.windowSeconds} с"
            sample != null || stale -> "Измерения устарели"
            else -> "Нет свежих данных"
        })
        val transition = (detail?.opt("transition_time") as? Number)?.toDouble()?.takeIf { it.isFinite() && it > 0 }
        VpsHint("Последний переход · " + (transition?.let { DateFormat.getDateTimeInstance().format(Date((it * 1000).toLong())) } ?: "—"))
        val fallback = if (confirmedPath == "https_h2") "H3 недоступен. HTTPS работает через H2." else null
        if (detail?.optString("https_reason") == "https_not_configured") VpsHint("HTTPS для этого маршрута пока не настроен.")
        if (paused) VpsHint("Передача VPN приостановлена. Разрешённые команды управления доступны.")
        if (detail?.optJSONObject("failures")?.optString("https") == "https_unavailable")
            VpsHint("Сервер не смог запустить HTTPS для маршрута.")
        val failure = detail?.optJSONObject("failures")?.opt("control") as? String
        (networkError ?: transitReason(failure ?: reason).takeUnless { paused } ?: fallback)?.let { VpsHint(it) }
    }
}
