package org.miga.android

import android.content.Context
import android.os.SystemClock
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.ui.Alignment
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import androidx.activity.compose.BackHandler
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.time.Instant
import java.security.MessageDigest
import java.util.Base64
import java.util.UUID

internal fun serverProbeCounts(counters: JSONObject): Pair<Int, Int> {
    val received = counters.getInt("received")
    val sent = counters.getInt("sent")
    require(received in 0..1 && sent in 0..received)
    return received to sent
}

internal fun applyInvitationRole(row: JSONObject?, admin: Boolean, canClaim: Boolean, fields: JSONObject) {
    if (row == null) {
        if (admin && !canClaim) throw AdministrationError("admin_claim_required")
        fields.put("role", if (admin) "admin" else "user")
        if (admin) fields.put("one_time", true)
    } else if (admin != (row.optString("role") == "admin")) {
        if (row.optBoolean("one_time")) throw AdministrationError("pending_claim_revoke_required")
        if (admin) throw AdministrationError("admin_requires_new_invitation")
        fields.put("role", "user")
    }
}

internal class AdminOperationIds(
    private val namespace: String = "",
    private val read: (suspend (String) -> String?)? = null,
    private val write: (suspend (String, String?) -> Unit)? = null,
) {
    private val firstAttemptRejections = setOf(
        "invalid_port", "port_in_use", "port_change_failed", "port_rollback_failed", "mirror_limit",
        "active_limit_conflict", "mirror_update_required", "awg_network_conflict", "awg_slot_limit",
        "invitation_limit", "server_limit", "already_issued_reissue_required", "device_revoked",
        "invalid_request", "invalid_request_id", "invalid_role", "invalid_expiry", "invalid_limit", "invalid_id",
        "unknown_operation", "unknown_scope", "permission_denied", "server_not_running",
        "client_not_found", "client_revoked", "client_add_failed", "client_update_failed", "client_revoke_failed",
        "session_not_found", "admin_busy", "operation_history_full", "request_conflict",
        "revision_required", "revision_conflict", "invalid_dns_server", "invalid_log_level",
        "settings_update_busy", "dns_reconcile_pending", "control_port_recovery_required",
        "config_read_failed", "config_write_failed", "dns_apply_failed", "probe_busy", "probe_unavailable", "probe_port_unavailable",
        "control_ports_too_narrow", "control_ports_unchanged", "control_ports_busy", "control_ports_check_failed",
        "control_port_occupied", "control_ports_session_reserve", "control_port_unavailable", "control_ports_entry_unavailable",
    )
    private val pending = mutableMapOf<String, String>()
    private val lock = Mutex()

    private fun digest(value: String) =
        Base64.getUrlEncoder().withoutPadding().encodeToString(MessageDigest.getInstance("SHA-256").digest(value.encodeToByteArray()))

    suspend fun <T> send(key: String, errorCode: (T) -> String, execute: suspend (UUID) -> T): T =
        send(key, errorCode, "", key, execute = execute)

    suspend fun <T> send(key: String, errorCode: (T) -> String, initiator: String, command: String,
                         targetKey: String? = null, legacyInitiator: String = initiator,
                         legacyNamespaces: Set<String> = setOf(namespace), execute: suspend (UUID) -> T): T = lock.withLock {
        val journalKey = digest("${targetKey?.let { "vps:$it" } ?: namespace}\n$key")
        val signature = digest("$initiator\n$command")
        val stored = pending[journalKey] ?: read?.invoke(journalKey)
        val legacy = if (targetKey == null) emptyList() else legacyNamespaces.mapNotNull { oldNamespace ->
            val oldKey = digest("$oldNamespace\n$key")
            (pending[oldKey] ?: read?.invoke(oldKey))?.let { oldKey to it }
        }
        val previous = stored ?: legacy.firstOrNull()?.second
        if (stored != null && stored.substringBefore(':') != signature ||
            legacy.any { (_, value) -> value.substringBefore(':') != digest("$legacyInitiator\n$command") || value.substringAfter(':') != previous?.substringAfter(':') })
            throw AdministrationError("admin_retry_mismatch")
        val id = previous?.substringAfter(':')?.let(UUID::fromString) ?: UUID.randomUUID()
        if (stored == null) {
            val encoded = "$signature:$id"
            write?.invoke(journalKey, encoded)
            pending[journalKey] = encoded
        }
        suspend fun clear() {
            write?.invoke(journalKey, null)
            pending.remove(journalKey)
            for ((oldKey, _) in legacy) {
                write?.invoke(oldKey, null)
                pending.remove(oldKey)
            }
        }
        val response = try { execute(id) }
        catch (failure: AdministrationPreflightError) {
            if (previous == null) clear()
            throw failure
        }
        val error = errorCode(response)
        if (error.isEmpty() || error == "mirror_cleanup_pending" || error == "probe_expired" || (previous == null && error in firstAttemptRejections))
            clear()
        response
    }
}

internal class ProfileAdministration(private val pending: AdminOperationIds, private val access: () -> AdministrationAccess,
                                    private val card: () -> AdministrationCard? = { null },
                                    private val isCurrent: (AdministrationRoute) -> Boolean) {
    private fun activeRoute(): AdministrationRoute {
        val route = access().route ?: throw AdministrationPreflightError("admin_route_unavailable")
        requireAdministrationRoute { isCurrent(route) }
        return route
    }

    fun currentRemovalRoute() = activeRoute()

    fun removalRoute(initiator: String): AdministrationRoute = activeRoute().also {
        if (it.initiator != initiator) throw AdministrationError("admin_route_changed")
    }

    suspend fun request(scope: String, operation: String, fields: JSONObject = JSONObject(), mutation: Boolean = false,
                        route: AdministrationRoute = activeRoute(), operationId: UUID? = null): JSONObject {
        val command = JSONObject(fields.toString()).put("operation", operation)
        if (scope != "client") command.put("scope", scope)
        val canonical = JSONObject()
        command.keys().asSequence().sorted().forEach { key -> canonical.put(key, command.get(key)) }
        val validate = { isCurrent(route) && (!mutation || access().route == route) }
        requireAdministrationRoute(validate)
        val resource = if (scope == "access") command.optJSONObject("params")?.optString("id").orEmpty() else ""
        val operationKey = "$scope/$operation" + if (resource.isEmpty()) "" else "/$resource"
        val response = if (operationId != null) route.request(operationId, command, validate)
        else if (mutation) {
            val target = route.operationTarget
            val bindingCard = card()
            val aliases = buildSet {
                add(target.cardId)
                bindingCard?.let { selected ->
                    add(selected.id)
                    selected.grants.forEach { add(target.copy(host = it.address).cardId) }
                }
            }
            val profileId = when (route) {
                is AdministrationRoute.Vpn -> route.target.profileId
                is AdministrationRoute.Direct -> route.target.profileId
                is AdministrationRoute.Ssh -> null
            }
            val profile = bindingCard?.grants?.singleOrNull { it.id == profileId }
            val subject = org.json.JSONArray(listOf(route.commandBinding, profile?.adminMirrorId, profile?.pinned)).toString()
            pending.send(operationKey, { it.adminError() }, subject, canonical.toString(), target.publicKey,
                route.initiator, aliases) { id ->
            try { route.request(id, command, validate) }
            catch (failure: AdministrationTransportLost) { failure.revokeReceipt(command) }
            }
        }
        else route.request(UUID.randomUUID(), command, validate)
        // An update job can finish with a diagnostic error and a terminal failed state.
        if (scope == "vpn" && response.optString("state") == "failed") return response
        val code = if (mutation) response.adminError() else response.optString("error")
        if (code.isNotEmpty()) throw AdministrationError(code)
        return response
    }

    private fun JSONObject.adminError(): String = optString("error").ifEmpty {
        if (has("awg2") && has("awg31") || has("route_id") || has("config") || optBoolean("ok") || optBoolean("accepted") || opt("vpn_paused") is Boolean || has("versioned_invitation") || has("revision") ||
            (has("id") && (has("port") || has("state")))) "" else "unrecognized_result"
    }

    suspend fun rows(scope: String, property: String): List<JSONObject> {
        val route = activeRoute()
        val result = mutableListOf<JSONObject>()
        val cursors = mutableSetOf<String>()
        var after: String? = null
        do {
            val fields = JSONObject()
            after?.let { fields.put("after", it) }
            val page = request(scope, "list", fields, route = route)
            val rows = page.getJSONArray(property)
            repeat(rows.length()) { result.add(rows.getJSONObject(it)) }
            after = if (page.isNull("next")) null else page.getString("next")
            check(after == null || (cursors.size < 512 && cursors.add(after)))
        } while (after != null)
        return result
    }

    suspend fun verifyUdp(context: Context, ports: IntRange?, server: Boolean): String {
        val route = activeRoute()
        if (route is AdministrationRoute.Ssh && route.endpoint.adminMirrorId != null)
            throw AdministrationPreflightError("mirror_udp_probe_unavailable")
        val sshProbe = server && route is AdministrationRoute.Ssh
        val measurement = if (server) UdpMeasurement(serverPorts = checkNotNull(ports)) else UdpMeasurement(localPorts = ports)
        val job = kotlinx.coroutines.currentCoroutineContext()[kotlinx.coroutines.Job]
        val current = { job?.isActive == true && isCurrent(route) }
        if (sshProbe) {
            return route.connection.probeServer(route.identity, checkNotNull(ports), measurement, current) { ticket ->
                route.checkUdp(context, ticket, measurement = measurement, isCurrent = current)
            }
        }
        val report = route !is AdministrationRoute.Ssh && (if (server) access().udpPort else ports == null && access().udpReport)
        if (server && !report) throw AdministrationError("admin_route_changed")
        var remote = 0
        var received = 0
        var sent = 0
        for (attempt in 1..3) {
            requireAdministrationRoute(current)
            val fields = measurement.prepare(report)
            if (server && remote != 0) fields.put("server_low", remote).put("server_high", remote)
            val ticket = request("udp_probe", "prepare", fields, mutation = true, route = route)
            val port = ticket.getInt("port")
            if (!measurement.permits(port, null) || remote != 0 && remote != port) throw AdministrationError("admin_route_changed")
            remote = port
            route.checkUdp(context, ticket, measurement = measurement, isCurrent = current)
            if (report) {
                val counters = request("udp_probe", "status", JSONObject().put("id", ticket.getString("id")), route = route)
                val (arrived, returned) = serverProbeCounts(counters)
                received += arrived
                sent += returned
                // A lost request leaves the temporary port reserved until the ticket expires.
                if (server && arrived == 0) break
            }
        }
        return if (report) measurement.report(remote, received, sent) else measurement.report(remote)
    }

    suspend fun beginControlPorts(context: Context, fields: JSONObject, started: (String) -> Unit): String {
        val route = activeRoute()
        val result = request("control_ports", "begin", fields, mutation = true, route = route)
        val id = result.getString("id")
        started(id)
        result.optJSONObject("ticket")?.let {
            if (!route.checkUdp(context, it, confirmEntry = true) { isCurrent(route) })
                throw AdministrationError("control_ports_check_failed")
        }
        return id
    }
}

internal fun adminMessage(error: Throwable): String = when ((error as? AdministrationError)?.code) {
    "permission_denied" -> "Для управления нужна действующая роль администратора сервера."
    "client_not_found", "client_revoked" -> "Приглашение больше недоступно. Обновите список приглашений."
    "revision_conflict" -> "Данные на сервере изменились. Обновите их перед повторным редактированием."
    "session_not_ready", "session_changed", "profile_not_configured" -> "Дождитесь активного VPN-сеанса для выбранного сервера."
    "session_admin_unsupported", "invalid_request" -> "Для этой команды нужна поддержка администрирования в текущем сеансе."
    "admin_retry_mismatch" -> "Исход предыдущей команды неизвестен. Для повтора восстановите её исходный канал, учётную запись и параметры."
    "admin_route_unavailable", "admin_route_changed" -> "Дождитесь подтверждения доступа через текущий канал."
    "identity_unavailable" -> "Не удалось подтвердить ключ сервера. Проверьте VPS."
    "identity_changed" -> "Ключ сервера изменился. Проверьте VPS."
    "server_not_running" -> "Служба MIGA остановлена."
    "admin_response_unavailable", "admin_connection_unavailable", "admin_send_failed" -> "Служба недоступна по текущему каналу."
    "admin_path_mtu_too_small", "admin_payload_too_large" -> "Текущий MTU слишком мал для запроса управления."
    "physical_network_unavailable" -> "Нет доступной физической сети для проверки UDP."
    "admin_timeout", "operation_outcome_unknown" -> "Сервер не подтвердил результат команды."
    "invalid_dns_server" -> "Введите IPv4-адрес сервера DNS."
    "pending_claim_revoke_required" -> "Удалите приглашение до активации и выдайте новое для VPN."
    "admin_requires_new_invitation" -> "Выдайте отдельное одноразовое приглашение администратора."
    "admin_claim_required" -> "Для одноразового приглашения администратора обновите сервер MIGA."
    "vpn_paused" -> "Служба VPN остановлена. Запустите её и повторите."
    "recovery_required" -> "Обновите MIGA на цели и зеркале. Резервирование не начато."
    "certificate_invalid", "certificate_expired" -> "Проверка сертификата не пройдена. Проверьте службу MIGA."
    "clock_skew" -> "Время серверов расходится. Проверьте синхронизацию времени."
    "invalid_router_name" -> "Укажите имя устройства до 256 байт UTF-8 без управляющих символов."
    "router_state_conflict" -> "Состояния устройств не согласованы. Не выдавайте новый ключ. Повторите сверку."
    "device_revoked" -> "Устройство отозвано или заменено. Обновите список."
    "address_unavailable" -> "Нет свободных IP-адресов AmneziaWG. Отзовите ненужное устройство и повторите выдачу."
    "expired" -> "Срок истёк. Создайте новое приглашение."
    "snapshot_expired" -> "Статистика изменилась. Обновите список."
    "router_required" -> "Для перевыпуска выберите роутер."
    "access_incomplete" -> "Выдача не завершена. Повторите с теми же параметрами или отмените настройку в списке."
    "access_already_issued" -> "Приглашение уже выдано. Нажмите «Повторить», чтобы получить его. Доступ сохранён."
    "setup_cleanup_pending" -> "На цели настройка отменена. Ждём подтверждения очистки зеркала."
    "setup_cancelled" -> "Настройка отменена. Введённые данные сохранены."
    "mirror_update_required" -> "Обновите MIGA на зеркале. Лимит не изменён."
    "transport_legacy_only" -> "На этих версиях серверов доступен только TLS 1.3. Для продолжения выберите его."
    "transport_legacy_manual" -> "Один из серверов поддерживает только TLS 1.3. Обновите его или выберите другой режим."
    "https_not_configured" -> "На сервере не настроен HTTPS для этого маршрута."
    "transport_revision_conflict", "transport_mode_conflict" ->
        "Настройка изменилась на другом устройстве. Сверьте данные серверов перед повтором."
    "transport_result_unknown" -> "Ответ сервера потерян. Проверьте результат этого изменения перед повтором."
    "transport_partial" -> "Пока подтвердил только один сервер. Проверьте результат, когда оба будут доступны."
    "transport_change_pending" -> "Серверы ещё проверяют связь. Проверьте результат изменения."
    "transport_already_committed" -> "Сервер уже применил настройку. Проверьте результат изменения."
    "transport_compatibility_unknown" -> "Не удалось подтвердить возможности обоих серверов. Проверьте связь и повторите."
    "transport_profile_unavailable", "transport_unavailable" ->
        "Выбранный протокол недоступен для маршрута. Проверьте настройки обоих серверов."
    "transport_upgrade_unavailable" -> "Один из серверов пока поддерживает только TLS 1.3 для этого маршрута."
    "transport_unsupported" -> "Эти версии серверов поддерживают только TLS 1.3 и не передают сведения о связи."

    "mirror_limit" -> "На зеркале недостаточно мест. Уменьшите количество или увеличьте лимит зеркала."
    "active_limit_conflict" -> "Сейчас подключено больше устройств. Отключите лишние устройства или увеличьте лимит."
    "route_limit" -> "На сервере нет свободных адресов для маршрута. Освободите место и повторите."
    "invalid_invitation_name" -> "Введите имя приглашения длиной до 256 байт."
    "invalid_expiry" -> "Проверьте срок приглашения. Укажите целое положительное число дней."
    "invalid_limit" -> "Проверьте лимит подключений."
    "probe_busy" -> "Сервер выполняет другие проверки. Повторите позже."
    "probe_port_unavailable", "probe_no_port" -> "Нет доступного порта. Выберите другой порт или диапазон."
    "mirror_udp_probe_unavailable" -> "Проверка UDP-порта телефона через зеркало недоступна."
    "invalid_probe_range" -> "Укажите один порт или диапазон от 1024 до 65535."
    "probe_expired" -> "Время проверки UDP истекло. Запустите её снова."
    "dns_apply_failed", "dns_reconcile_pending" -> "Сервер не подтвердил применение DNS. Обновите состояние службы."
    "invalid_control_range" -> "Введите диапазон портов от 1024 до 65535."
    "control_ports_too_narrow" -> "Новый диапазон должен содержать минимум три порта UDP."
    "control_ports_unchanged" -> "Этот диапазон уже действует."
    "control_ports_busy", "settings_update_busy" -> "На сервере уже выполняется изменение конфигурации."
    "control_port_occupied", "control_port_unavailable" -> "Один из портов занят или недоступен."
    "control_ports_session_reserve" -> "Недостаточно свободных портов для рабочих сеансов."
    "control_ports_entry_unavailable", "control_ports_check_failed" -> "Сервер не смог подготовить проверку нового входа."
    "control_ports_operation_not_found", "control_ports_update_unavailable" -> "Обновите состояние. Пакет операции пока недоступен."
    "response_too_large" -> "Текущий маршрут не позволяет получить ответ управления. Выберите сеть с большим MTU."
    "port_in_use" -> "Порт уже занят. Выберите другой."
    "invalid_port" -> "Укажите разные порты от 1 до 65535."
    "port_change_failed" -> "Не удалось изменить порты. Проверьте состояние сервера."
    "port_rollback_failed" -> "Не удалось восстановить прежние порты. Проверьте оба подключения."
    "entry_incompatible" -> "Проверьте права администратора и обновите MIGA на зеркале."
    "access_update_pending" -> "Зеркало ещё не подтвердило изменение. Повторите с теми же параметрами для сверки."
    "mirror_unavailable" -> "Зеркало недоступно. Проверьте связь и повторите."
    "awg_network_conflict" -> "Подсеть AmneziaWG занята. Проверьте настройки сети на сервере."
    "awg_slot_limit" -> "Нет свободных мест AmneziaWG. Проверьте лимиты на сервере."
    "access_unavailable" -> "Не удалось проверить доступ. Восстановите связь и повторите с теми же параметрами."
    "awg_unavailable" -> "AmneziaWG недоступен. Обновите MIGA на сервере."
    "already_issued_reissue_required" -> "Ключ уже выдан. Обновите список устройств и выберите перевыпуск."
    "invitation_limit" -> "Нет свободных мест по приглашению. Отключите ненужное подключение и повторите."
    "server_limit" -> "Достигнут общий лимит VPS. Освободите сеанс на основном сервере и повторите."
    "mirror_cleanup_pending" -> "Изменение ещё не подтверждено на зеркале. Повторите проверку."
    else -> "Команда управления не выполнена."
}

private fun clientName(row: JSONObject): String = when {
    row.has("name") -> row.getString("name")
    row.has("name_b64") -> Base64.getUrlDecoder().decode(row.getString("name_b64")).toString(Charsets.UTF_8)
    else -> "Имя недоступно"
}

@Composable
private fun InvitationRow(row: JSONObject, green: Boolean, enabled: Boolean, classified: Boolean, open: () -> Unit) {
    val colors = MaterialTheme.colorScheme
    val label = clientName(row)
    row.transitInvitation(Instant.now().epochSecond)?.let { transit ->
        val symbol = if (label.isEmpty()) "" else String(Character.toChars(label.codePointAt(0)))
        VpsItem(transit.title, transit.description, symbol, enabled = enabled, green = true, onClick = open)
        return
    }
    val role = when (row.optString("role")) {
        "admin" -> "Администратор"
        "user" -> "VPN"
        else -> "Роль недоступна"
    }
    val limit = row.metric("limit").let { if (it == "0") "общий" else it }
    Row(Modifier.fillMaxWidth().clickable(enabled, role = Role.Button, onClick = open)
        .padding(horizontal = 2.dp, vertical = 15.dp),
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(7.dp)) {
        Box(Modifier.size(38.dp).background(if (green) Color(0xFFDCF7ED) else colors.secondaryContainer,
            RoundedCornerShape(12.dp)), contentAlignment = Alignment.Center) {
            val initial = if (label.isEmpty()) "" else String(Character.toChars(label.codePointAt(0)))
            Text(initial, fontWeight = FontWeight.Bold,
                fontSize = 18.sp, color = if (green) Color(0xFF11694A) else colors.onSecondaryContainer)
        }
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            if (!classified) VpsWarning("Тип доступа не подтверждён. Обновите приглашения.")
            if (row.has("protocol") && !row.flag("issued") && !row.flag("revoked")) VpsWarning("Выдача не завершена")
            if (row.flag("pending")) VpsWarning(if (row.flag("revoked")) "Доступ отозван. Ждём подтверждения второго сервера." else "Ожидаем подтверждения зеркала")
            if (row.has("protocol")) VpsHint(protocolTitle(row.getString("protocol")) +
                (if (!row.isNull("mirror_ip")) " · Через зеркало · " + row.getString("mirror_ip") else " · Напрямую") +
                (if (row.optInt("disabled") == 1) " · Отключено" else ""))
            Text(label, fontWeight = FontWeight.Medium, fontSize = 15.sp, lineHeight = 22.sp)
            Row(verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.background(colors.surfaceContainer, RoundedCornerShape(6.dp))
                    .padding(horizontal = 6.dp, vertical = 4.dp)) { VpsHint(role) }
                VpsHint(" · " + row.optString("id"))
            }
            if (row.optBoolean("one_time")) VpsHint("Ожидает активации")
            row.optLong("expires_at").takeIf { it > 0 }?.let { VpsHint("До " + Instant.ofEpochSecond(it)) }
        }
        Box(Modifier.widthIn(max = 114.dp)) { VpsHint(if (row.optString("protocol") in setOf("awg2","awg31")) row.awgCount() else "Сеансов ${row.metric("sessions")} / $limit") }
        if (enabled) Text("›", fontSize = 21.sp, color = colors.onSurfaceVariant)
    }
    HorizontalDivider(color = colors.outlineVariant)
}

internal class AdministrationScreenState(val target: VpnIdentity? = null, val owner: String? = null) {
    val invitationEditor = mutableStateOf(false)
    val resultPanel = mutableIntStateOf(0)
    val busy = mutableStateOf(false)
    val error = mutableStateOf("")
    val details = mutableStateOf("")
    val tab = mutableIntStateOf(0)
    val clients = mutableStateOf<List<JSONObject>?>(null)
    var invitationsPartial by mutableStateOf(false)
    val confirmedRemovals = mutableStateOf(emptySet<String>())
    val sessions = mutableStateOf(emptyList<JSONObject>())
    val selected = mutableStateOf<JSONObject?>(null)
    val name = mutableStateOf("")
    var draft by mutableStateOf(AccessDraft())
    val routerConfig = mutableStateOf<RouterExport?>(null)
    var notice by mutableStateOf("")
    var savedAttempt by mutableStateOf<JSONObject?>(null)
    val clientLimit = mutableStateOf("1")
    val days = mutableStateOf("7")
    val admin = mutableStateOf(false)
    val settings = mutableStateOf<JSONObject?>(null)
    val dns = mutableStateOf("")
    val log = mutableStateOf("")
    val maxSessions = mutableStateOf("")
    val issued = mutableStateOf<String?>(null)
    val issuedForAdmin = mutableStateOf(false)
}

internal class AdministrationPortsState {
    val controlPorts = mutableStateOf<JSONObject?>(null)
    var awgPorts by mutableStateOf<AwgPorts?>(null)
    var portsPartial by mutableStateOf(false)
    var portsStale by mutableStateOf(true)
    val canChange get() = !portsPartial && !portsStale
    val firstPort = mutableStateOf("")
    val lastPort = mutableStateOf("")
    val pendingPorts = mutableStateOf<String?>(null)
    val packageId = mutableStateOf<String?>(null)
    val exportPackage = mutableStateOf<String?>(null)

    fun clear() {
        controlPorts.value = null
        awgPorts = null
        firstPort.value = ""
        lastPort.value = ""
        pendingPorts.value = null
        packageId.value = null
        exportPackage.value = null
        portsStale = true
    }

    suspend fun refreshAwg(supported: Boolean, current: () -> Boolean, fetch: suspend () -> AwgPorts) {
        if (!current()) return
        portsPartial = supported
        if (!supported) {
            awgPorts = null
            return
        }
        try {
            val confirmed = fetch()
            if (!current()) return
            awgPorts = confirmed
            portsPartial = false
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (failure: Exception) {
            if (!current()) return
            if (failure.portAuthorizationLost()) {
                clear()
                throw failure
            }
        }
    }
}

private fun Throwable.portAuthorizationLost() = accessBindingFailed() ||
    (this as? AdministrationError)?.code == "permission_denied"

@Composable
internal fun ServerAdministrationScreen(card: AdministrationCard, access: AdministrationAccess,
                                        model: MigaViewModel, saved: SavedSettings, isCurrent: (AdministrationRoute) -> Boolean, cards: List<AdministrationCard>,
                                        routerOwner: (RouterAdminBinding, AdministrationAccess) -> String?, retry: () -> Unit, onClose: () -> Unit) {
    val owner = (access.route ?: access.legacySsh)?.commandBinding
    val state = model.administrationScreen(card.id, card.identity, owner)
    key(state) { AdministrationContent(card, access, state, model, saved, isCurrent, cards, routerOwner, retry, onClose) }
}

@Composable
private fun AdministrationContent(card: AdministrationCard, access: AdministrationAccess, state: AdministrationScreenState,
                                  model: MigaViewModel, saved: SavedSettings, isCurrent: (AdministrationRoute) -> Boolean,
                                  cards: List<AdministrationCard>, routerOwner: (RouterAdminBinding, AdministrationAccess) -> String?,
                                  retry: () -> Unit, onClose: () -> Unit) {
    val context = LocalContext.current
    val latestAccess by rememberUpdatedState(access)
    val selectOwner by rememberUpdatedState(routerOwner)
    fun mirrorLabel(address: String?) = address?.let { ip ->
        cards.singleOrNull { it.address == ip }?.let { "${it.name} ($ip)" } ?: ip
    }
    val targetLabel = "${card.name} (${card.address})"
    val latestProfiles by rememberUpdatedState(card.profiles)
    val liveRoute by rememberUpdatedState(isCurrent)
    val controller = remember(card.id) {
        ProfileAdministration(model.adminOperations, { latestAccess }, { card }) { liveRoute(it) }
    }
    val scope = rememberCoroutineScope()
    val form = state.draft
    var config by state.routerConfig
    val journalAliases = setOf(card.id) + card.grants.mapNotNull { profile -> card.identity?.copy(host = profile.address)?.cardId }
    val journal = remember(card.identity?.publicKey, journalAliases) {
        AccessJournal(context.applicationContext, card.identity?.let { "invitation/${it.publicKey}" } ?: card.id, journalAliases)
    }
    val removalJournal = remember(card.id) { InvitationRemovals(context.applicationContext, card.id) }
    var pendingRemovals by remember(card.id) { mutableStateOf(emptyList<JSONObject>()) }
    var confirmedRemovals by state.confirmedRemovals
    var progress by remember { mutableStateOf("") }
    var checking by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    var serverTime by remember(card.id) { mutableStateOf<Long?>(null) }
    var usage by remember(card.id) { mutableStateOf<JSONObject?>(null) }

    val entries = cards.filter { c ->
        c.identity != null && c.identity.publicKey != card.identity?.publicKey && c.address != card.address &&
            (c.ssh.any { it.confirmedIdentity != null } || c.grants.any { !it.pinned && !it.awg && !it.requiresInvitation })
    }
    val latestEntries by rememberUpdatedState(entries)
    val latestCard by rememberUpdatedState(card)
    val portBinding = access.route?.let { runCatching { it.routerBinding(card) }.getOrNull() }
    val ports = remember(state, access.route, portBinding, access.bindingFailure, access.ports, access.accessV1) {
        AdministrationPortsState()
    }
    val activePorts by rememberUpdatedState(ports)
    fun portsCurrent(owner: AdministrationRoute) = activePorts === ports && portBinding != null &&
        latestAccess.route == owner && liveRoute(owner) &&
        runCatching { owner.routerBinding(latestCard) }.getOrNull() == portBinding
    fun transportJournal(id: String) = AccessJournal(context.applicationContext, "transport/${card.id}/$id")

    var busy by state.busy
    var error by state.error
    var details by state.details
    var tab by state.tab
    var clients by state.clients
    var sessions by state.sessions
    var selected by state.selected
    var invitationEditor by state.invitationEditor
    var name by state.name
    var clientLimit by state.clientLimit
    var days by state.days
    var admin by state.admin
    var settings by state.settings
    var dns by state.dns
    var log by state.log
    var maxSessions by state.maxSessions
    var issued by state.issued
    var issuedForAdmin by state.issuedForAdmin
    var probe by remember { mutableStateOf<kotlinx.coroutines.Job?>(null) }
    var actionLabel by remember { mutableStateOf<String?>(null) }
    var confirmation by remember(access) { mutableStateOf<Pair<String, suspend () -> Unit>?>(null) }
    var controlPorts by ports.controlPorts
    var firstPort by ports.firstPort
    var lastPort by ports.lastPort
    var pendingPorts by ports.pendingPorts
    var packageId by ports.packageId
    var exportPackage by ports.exportPackage

    val savePorts = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
        val output = exportPackage
        exportPackage = null
        if (uri != null && output != null) scope.launch {
            try {
                withContext(Dispatchers.IO) {
                    checkNotNull(context.contentResolver.openOutputStream(uri)).bufferedWriter().use { it.write(output) }
                }
            } catch (failure: CancellationException) { throw failure }
            catch (_: Exception) { error = "Не удалось сохранить обновление портов." }
        }
    }

    fun edit(row: JSONObject?) {
        selected = row
        name = row?.let(::clientName) ?: ""
        clientLimit = row?.optLong("limit")?.toString() ?: "1"
        admin = row?.optString("role") == "admin"
        val remaining = (row?.optLong("expires_at") ?: 0L) - (serverTime ?: Instant.now().epochSecond)
        state.draft = AccessDraft().apply {
            timed = (row?.optLong("expires_at") ?: 0L) > 0
            expanded = row != null
            protocol = row?.optString("protocol", "miga") ?: "miga"
        }
        days = if (remaining > 0) ((remaining + 86399) / 86400).toString() else "7"
    }
    fun applySettings(value: JSONObject) {
        settings = value
        dns = value.getString("dns_server")
        log = value.getString("log_level")
        maxSessions = (value.opt("max_sessions") as? Number)?.toInt()?.toString().orEmpty()
    }
    suspend fun readSettings() {
        val route = access.route ?: access.legacySsh ?: return
        val reply = if (route === access.legacySsh) {
            val owner = checkNotNull(access.legacySsh)
            owner.connection.legacySettings(owner.identity, null) { liveRoute(owner) }
        } else controller.request("settings", "get", route = route)
        if (liveRoute(route) && (latestAccess.route ?: latestAccess.legacySsh) == route) applySettings(reply)
    }
    suspend fun refreshSessions() {
        sessions = emptyList()
        usage = null
        val owner = access.route ?: return
        val rows = controller.rows("session", "sessions")
        if (latestAccess.route != owner || !liveRoute(owner)) return
        sessions = rows
        if (access.accessV1) usage = optionalAccess { controller.accessCommand("status", mutation = false) }
    }
    suspend fun loadClients() {
        usage = null
        clients = null
        serverTime = null
        state.savedAttempt = withContext(Dispatchers.IO) { journal.load() }
        val owner = access.route ?: return
        val snapshot = try {
            readInvitationSnapshot(access.accessV1, { controller.rows("client", "clients") }) { op, params ->
                if (latestAccess.route != owner || !liveRoute(owner)) throw AdministrationError("admin_route_changed")
                controller.accessCommand(op, params, false)
            }
        } catch (failure: CancellationException) { throw failure }
        catch (failure: Exception) {
            state.invitationsPartial = true
            if (latestAccess.route == owner && liveRoute(owner)) model.markAdministrationRead(card.identity, "invitations", true)
            error = if ((failure as? AdministrationError)?.code == "snapshot_expired")
                "Снимок статистики повторно устарел. Данные неполные. Обновите приглашения."
            else "Не удалось получить все приглашения. Данные неполные. Обновите приглашения."
            return
        }
        if (latestAccess.route != owner || !liveRoute(owner)) return
        state.invitationsPartial = !snapshot.complete
        model.markAdministrationRead(card.identity, "invitations", !snapshot.complete)
        clients = if (snapshot.complete) withInvitationRemovals(snapshot.rows, pendingRemovals, confirmedRemovals) else snapshot.rows
        usage = snapshot.status
        if (access.accessV1 && usage == null)
            error = "Приглашения загружены без сводки. Общая статистика недоступна. Обновите приглашения."
        serverTime = (snapshot.status?.opt("server_time") as? Number)?.toLong()
        val id = selected?.optString("id")
        if (id != null) {
            val refreshed = clients.orEmpty().firstOrNull { it.isTransit == selected?.isTransit && it.optString("id") == id }
            edit(refreshed)
        if (refreshed == null || !snapshot.complete) invitationEditor = false
        }
    }
    suspend fun perform(action: suspend () -> Unit) {
        if (busy) return
        busy = true
        error = ""
        try { action() }
        catch (failure: CancellationException) { throw failure }
        catch (failure: Exception) {
            if (tab == 4 && activePorts === ports && failure.portAuthorizationLost()) {
                ports.clear()
                model.markAdministrationRead(card.identity, "ports", true)
            }
            error = if (failure is ReservationRejected) {
                val reason = when (failure.code) {
                    "permission_denied" -> "Нет прав на управление зеркалом."
                    "vpn_paused" -> "Служба VPN на зеркале остановлена."
                    else -> adminMessage(failure)
                }
                reason + if (failure.cleanupPending)
                    " На цели настройка отменена. Сверим зеркало автоматически после восстановления доступа."
                else " Настройка отменена. Введённые данные сохранены."
            } else if (failure is TransitPending) {
                listOfNotNull(adminMessage(failure), transitReason(failure.reason)).joinToString(" ")
            } else adminMessage(failure)
            if ((failure as? AdministrationError)?.code in setOf("revision_conflict", "client_revoked", "client_not_found")) {
                invitationEditor = false
                selected = null
                optionalAccess { loadClients() }
            }
        }
        finally { checking = null; progress = ""; busy = false }
    }
    fun run(action: suspend () -> Unit) { scope.launch { perform(action) } }
    suspend fun readTransport(row: JSONObject, side: ProfileAdministration = controller): JSONObject {
        val id = row.getString("id")
        val result = side.transit("inspect", JSONObject().put("id", id))
        check(result.opt("version") == 2 && result.getString("id") == id)
        return result
    }

    suspend fun readRemoteTransport(row: JSONObject): JSONObject? {
        val mirror = latestEntries.singleOrNull { it.address == row.peerIp } ?: return null
        return kotlinx.coroutines.withTimeoutOrNull(5000) {
            transitReadOrNull { withEntry(context, model, mirror) { readTransport(row, it) } }
        }
    }

    suspend fun reconcileTransport(row: JSONObject) {
        val local = readTransport(row)
        val peer = entries.singleOrNull { it.address == row.peerIp }
        val remote = readRemoteTransport(row)
        form.transitDetail = local
        form.transitConflict = local.flag("pending")
        if (!form.transitConflict && form.transitEditedRevision != null) {
            form.transitEditedRevision = transitEditorRevision(local, form.transitMode)
        }
        val localMode = TransitMode.read(local.optString("mode"))?.title ?: "—"
        val remoteMode = remote?.optString("mode")?.let(TransitMode::read)?.title
        val label = peer?.name ?: row.peerIp
        form.transitNotice = if (remoteMode == null) "Сервер ${card.name}: $localMode. Зеркало $label пока недоступно."
            else "Сервер ${card.name}: $localMode. Зеркало $label: $remoteMode."
    }

    suspend fun saveTransport(row: JSONObject) {
        val id = row.getString("id")
        val commandRoute = controller.currentRemovalRoute()
        val initiator = commandRoute.initiator
        val storage = transportJournal(id)
        var detail = checkNotNull(form.transitDetail)
        var wanted = form.transitChange?.mode ?: form.transitMode
        while (true) {
            val previous = form.transitChange
            val revision = detail.getLong("revision")
            val upgrade = if (previous != null) previous.upgrade else {
                if (form.transitEditedRevision != revision || detail.flag("pending")) {
                    form.transitConflict = true
                    throw AdministrationError("transport_revision_conflict")
                }
                val caps = if (!detail.flag("managed") && wanted != TransitMode.TLS) controller.transitCapabilities(id) else null
                when (planTransitEdit(detail, wanted, caps)) {
                    TransitEditAction.NONE -> {
                        form.transitEditedRevision = null
                        return
                    }
                    TransitEditAction.SET_MODE -> false
                    TransitEditAction.UPGRADE -> true
                }
            }
            val change = previous ?: TransitChange(id, initiator, wanted, revision, UUID.randomUUID(), upgrade)
            if (change.initiator != initiator || change.id != id) throw AdministrationError("admin_retry_mismatch")
            if (change.requiresManaged && !detail.flag("managed")) throw TransitPending(true)
            if (previous == null) {
                withContext(kotlinx.coroutines.NonCancellable + Dispatchers.IO) { storage.save(change.encode()) }
                form.transitChange = change
            }

            suspend fun clearChange() {
                withContext(kotlinx.coroutines.NonCancellable + Dispatchers.IO) { storage.clear() }
                form.transitChange = null
            }

            val result = try {
                settleTransitChange(change, previous != null) { action, params, request ->
                    controller.transit(action, params, request, route = commandRoute)
                }
            } catch (failure: AdministrationError) {
                val conflict = failure.code == "transport_revision_conflict"
                if (conflict || (previous == null && failure.code in setOf("transport_unavailable", "transport_profile_unavailable",
                        "permission_denied", "transport_compatibility_unknown", "transport_change_pending", "access_unavailable"))) {
                    clearChange()
                }
                if (conflict) form.transitConflict = true
                throw failure
            }
            detail = readTransport(row)
            form.transitDetail = detail
            if (result.getString("phase") != "cancelled") {
                val confirmed = result.getLong("revision")
                val current = detail.getLong("revision")
                if (current > confirmed) {
                    clearChange()
                    form.transitConflict = true
                    throw AdministrationError("transport_revision_conflict")
                }
                if (current != confirmed || ((upgrade || change.requiresManaged) && !detail.flag("managed")) ||
                    (!upgrade && detail.getString("mode") != wanted.wire))
                    throw TransitPending(true)
            }
            if (result.getString("phase") == "cancelled") {
                clearChange()
                form.transitEditedRevision = null
                form.transitMode = checkNotNull(TransitMode.read(detail.getString("mode")))
                throw AdministrationError("setup_cancelled")
            }
            if (!upgrade) {
                clearChange()
                form.transitEditedRevision = null
                return
            }
            // Preserve the requested mode across interruption between upgrade and set_mode.
            val next = change.copy(revision = detail.getLong("revision"), request = UUID.randomUUID(),
                upgrade = false, requiresManaged = true)
            withContext(kotlinx.coroutines.NonCancellable + Dispatchers.IO) { storage.save(next.encode()) }
            form.transitChange = next
            wanted = next.mode
        }
    }

    fun portFields(): JSONObject {
        val first = firstPort.toIntOrNull()
        val last = lastPort.toIntOrNull()
        if (first == null || last == null || first < 1024 || last !in (first + 2)..65535)
            throw AdministrationError("invalid_control_range")
        return JSONObject().put("first_port", first).put("last_port", last)
    }
    suspend fun readPorts() {
        val owner = access.route ?: return
        if (!portsCurrent(owner)) return
        ports.portsStale = true
        model.markAdministrationRead(card.identity, "ports", true)
        val result = try { controller.request("control_ports", "get", route = owner) }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (failure: Exception) {
            if (portsCurrent(owner)) {
                if (failure.portAuthorizationLost()) ports.clear()
                model.markAdministrationRead(card.identity, "ports", true)
            }
            throw failure
        }
        val range = result.getJSONArray("control_ports")
        if (!portsCurrent(owner)) return
        controlPorts = result
        firstPort = range.getInt(0).toString()
        lastPort = range.getInt(1).toString()
        pendingPorts = result.optString("pending_id").ifEmpty { null }
        packageId = result.optString("package_id").ifEmpty { null }
        ports.refreshAwg(access.accessV1, { portsCurrent(owner) }) {
            AwgPorts.read(controller.request("access", "ports", JSONObject().put("params", JSONObject()), route = owner))
        }
        if (!portsCurrent(owner)) return
        ports.portsStale = false
        model.markAdministrationRead(card.identity, "ports", ports.portsPartial)
    }
    suspend fun readPortPackage(id: String): String {
        val owner = access.route ?: throw AdministrationError("admin_route_changed")
        if (!portsCurrent(owner) || ports.portsStale || id != packageId)
            throw AdministrationError("admin_route_changed")
        val reply = controller.request("control_ports", "package", JSONObject().put("id", id), route = owner)
        if (!portsCurrent(owner)) throw AdministrationError("admin_route_changed")
        return reply.toString()
    }
    suspend fun applyPortPackage(id: String) {
        val owner = access.route ?: throw AdministrationError("admin_route_changed")
        if (!ports.canChange || !portsCurrent(owner)) throw AdministrationError("admin_route_changed")
        val text = readPortPackage(id)
        val update = withContext(Dispatchers.IO) { PortUpdate.parse(text) }
        val targets = model.portTargets(update).map { it.id }.toSet()
        for (profile in latestProfiles.filter { it.id in targets }) {
            if (!ports.canChange || !portsCurrent(owner)) throw AdministrationError("admin_route_changed")
            model.applyOnlinePorts(profile.id, text)
        }
    }
    suspend fun waitForPorts(id: String) {
        val owner = access.route ?: throw AdministrationError("admin_route_changed")
        val deadline = SystemClock.elapsedRealtime() + 35000
        while (true) {
            if (!portsCurrent(owner)) throw AdministrationError("admin_route_changed")
            val result = controller.request("control_ports", "status", JSONObject().put("id", id), route = owner).getString("state")
            if (!portsCurrent(owner)) throw AdministrationError("admin_route_changed")
            if (result == "committed" || result == "rolled_back") {
                pendingPorts = null
                readPorts()
                if (!portsCurrent(owner)) return
                if (result == "committed") {
                    packageId = id
                    details = "Новый диапазон подтверждён. Подписанный пакет готов."
                    if (latestProfiles.isNotEmpty() && ports.canChange) applyPortPackage(id)
                } else details = "Смена отменена. Прежний диапазон действует."
                return
            }
            if (SystemClock.elapsedRealtime() >= deadline) {
                details = "Смена ещё обрабатывается. Проверьте исход операции."
                return
            }
            delay(600)
        }
    }
    LaunchedEffect(access.route, access.legacySsh, ports, tab) {
        if (invitationEditor) return@LaunchedEffect
        when (tab) {
            0 -> if (access.route != null) perform { loadClients() }
            1 -> if (access.route != null) perform { refreshSessions() }
            3 -> if (settings == null && (access.route != null || access.legacySsh != null)) perform { readSettings() }
            4 -> if (access.route != null && access.ports) perform { readPorts() }
        }
    }
    LaunchedEffect(access.route?.initiator, invitationEditor, tab, entries, state.savedAttempt) {
        if (access.route == null || tab != 0 || state.invitationsPartial) return@LaunchedEffect
        var delayMs = 5000L
        while (true) {
            val tasks = withContext(Dispatchers.IO) { journal.deferred() }
            if (tasks.isEmpty()) break
            state.notice = "Настройка на цели отменена. Ожидаем сверки зеркала."
            delay(delayMs)
            if (busy) continue
            for (task in tasks) {
                if (checkDeferredCleanup(context, model, controller, card.address, task, entries))
                    withContext(Dispatchers.IO) { journal.complete(task) }
            }
            if (withContext(Dispatchers.IO) { journal.deferred().isEmpty() })
                state.notice = "Настройка отменена. Сверка зеркала завершена."
            delayMs = minOf(60000L, delayMs * 2)
        }
    }
    LaunchedEffect(card.id) {
        val restored = withContext(Dispatchers.IO) { removalJournal.load() }
        pendingRemovals = (pendingRemovals + restored).distinctBy { removalKey(it.getJSONObject("row")) }
        if (!state.invitationsPartial) clients = clients?.let { withInvitationRemovals(it, pendingRemovals, confirmedRemovals) }
    }
    for (savedRemoval in pendingRemovals) key("invitation-removal", savedRemoval.getString("operation")) {
        LaunchedEffect(Unit) {
            try {
                runInvitationRemoval(card.id, savedRemoval, advance = { removal, publish ->
                    advanceInvitationRemoval(context, model, controller, latestCard, latestEntries, removal, publish)
                }, publish = publish@{ removal, done ->
                    val updated = withContext(Dispatchers.IO) { removalJournal.update(removal, done) }
                    if (!updated) return@publish false
                    val removedRow = removal.getJSONObject("row")
                    val key = removalKey(removedRow)
                    val operation = removal.getString("operation")
                    if (done || removal.flag("closed")) {
                        val firstClose = key !in confirmedRemovals
                        confirmedRemovals += key
                        clients = clients?.filter { removalKey(it) != key }
                        if (selected?.let(::removalKey) == key) {
                            edit(null)
                            invitationEditor = false
                        }
                        val saved = state.savedAttempt
                        if (firstClose && removedRow.has("protocol") &&
                            saved?.optString("id")?.replace("-", "") == removedRow.getString("id")) {
                            scope.launch {
                                try {
                                    if (withContext(Dispatchers.IO) { journal.finishRemovedDraft(removedRow) }) {
                                        if (state.savedAttempt?.optString("id") == saved?.optString("id"))
                                            state.savedAttempt = null
                                        if (state.draft.attempt?.optString("id") == saved?.optString("id"))
                                            state.draft.attempt = null
                                    }
                                } catch (failure: CancellationException) { throw failure }
                                catch (_: Exception) { error = "Не удалось сохранить состояние удалённого приглашения." }
                            }
                        }
                    }
                    pendingRemovals = pendingRemovals.mapNotNull { item ->
                        if (item.getString("operation") != operation) item else if (done) null else removal
                    }
                    if (done) state.notice = "Приглашение удалено."
                    true
                })
            } catch (failure: CancellationException) { throw failure }
            catch (_: Exception) {
                error = "Не удалось сохранить состояние удаления."
            }
        }
    }
    LaunchedEffect(access.route?.initiator, clients, invitationEditor, tab) {
        if (access.route == null || invitationEditor || tab != 0 || state.invitationsPartial) return@LaunchedEffect
        val waiting = clients.orEmpty().filter { row -> row.flag("revoked") && row.peerIp != null &&
            pendingRemovals.none { removalKey(it.getJSONObject("row")) == removalKey(row) } }
        if (waiting.isEmpty()) return@LaunchedEffect
        delay(5000)
        if (!busy) perform {
            for (row in waiting) reconcileAccess(context, model, controller, card.address, row, entries)
            loadClients()
            if (!state.invitationsPartial && clients != null && waiting.none { old -> clients.orEmpty().any { it.opt("id") == old.opt("id") } })
                state.notice = "Список обновлён. Доступ удалён."
        }
    }
    val dirty = settings?.let {
        dns != it.getString("dns_server") || log != it.getString("log_level") ||
            it.has("max_sessions") && maxSessions != it.getInt("max_sessions").toString()
    } == true
    var discard by remember { mutableStateOf<(() -> Unit)?>(null) }
    fun leave(action: () -> Unit) {
        if (!busy) {
            if (dirty) discard = action else action()
        }
    }
    fun back() = leave {
        if (form.showTransitDetails) {
            form.showTransitDetails = false
            return@leave
        }

        if (invitationEditor) {
            invitationEditor = false
            edit(null)
            error = ""
        } else onClose()
    }
    BackHandler { back() }
    if (access.route != null && form.showTransitDetails) VpsHeader("Сведения о маршруте", back = ::back, detail = selected?.let(::clientName))
    else if (access.route != null && invitationEditor) VpsHeader(if (selected == null) "Приглашение" else "Параметры доступа", back = ::back)
    else VpsHeader("Приглашения и настройки", back = ::back, detail = card.name + " · " +
        if (access.route is AdministrationRoute.Ssh || access.legacySsh != null) "SSH · владелец" else access.description)
    discard?.let { action ->
        AlertDialog(onDismissRequest = { discard = null }, title = { Text("Отменить изменения настроек?") },
            confirmButton = { TextButton({
                discard = null
                settings?.let(::applySettings)
                action()
            }) { Text("Отменить изменения") } },
            dismissButton = { TextButton({ discard = null }) { Text("Продолжить редактирование") } })
    }
    val visibleTab = tab
    val tabs = listOf("Приглашения", "Сеансы", "Проверка", "Настройки", "Порты")
    val available = access.route != null && (tab != 4 || access.ports) || tab == 3 && access.legacySsh != null
    if (!invitationEditor || !available) {
        var expanded by remember { mutableStateOf(false) }
        Box(Modifier.padding(horizontal = 12.dp)) {
            val colors = MaterialTheme.colorScheme
            Surface(onClick = { expanded = !expanded }, enabled = !busy,
                modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp),
                shape = RoundedCornerShape(9.dp), color = colors.surfaceContainer,
                border = BorderStroke(1.dp, colors.outlineVariant)) {
                Row(Modifier.padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
                    Text(tabs[visibleTab], Modifier.weight(1f), fontSize = 15.sp, fontWeight = FontWeight.Medium)
                    VpsChevron(expanded, colors.onSecondaryContainer)
                }
            }
            DropdownMenu(expanded, { expanded = false }) {
                tabs.forEachIndexed { index, label ->
                    DropdownMenuItem(text = { Text(if (visibleTab == index) "✓ $label" else label) }, onClick = {
                        expanded = false
                        if (index != visibleTab) leave {
                            tab = index
                            details = ""
                            error = ""
                            if (!available && invitationEditor) { invitationEditor = false; edit(null) }
                        }
                    })
                }
            }
        }
    }
    if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
    if (error.isNotEmpty()) Text(error, Modifier.padding(horizontal = 12.dp), color = MaterialTheme.colorScheme.error)
    if (!available) {
        Column(Modifier.fillMaxWidth().vpsScroll(rememberScrollState()).padding(12.dp)) {
            VpsPanel {
                VpsTitle(if (tab == 3) "Настройки службы" else tabs[tab])
                VpsWarning(when {
                    access.stopped -> "Запустите службу в разделе «Служба MIGA»."
                    access.checking -> "Проверяем возможности VPS…"
                    access.bindingFailure == "permission_denied" -> "Не хватает прав управления. Войдите по SSH владельца или подключите приглашение администратора."
                    access.route != null || access.legacy -> "Эта команда не поддерживается сервером."
                    else -> access.reason.ifBlank { "VPS временно недоступен. Проверьте подключение." }
                })
                VpsButton({}, enabled = false) { Text(listOf("Новое приглашение", "Обновить сеансы", "Проверить состояние", "Сохранить", "Проверить диапазон")[tab]) }
                VpsButton({ leave(retry) }, enabled = !busy && !access.checking) { Text("Проверить снова") }
            }
        }
        return
    }
    if (!invitationEditor && tab == 0 && !state.invitationsPartial) pendingRemovals.forEach {
        Text(clientName(it.getJSONObject("row")) + " · " + it.getString("status"),
            Modifier.padding(horizontal = 12.dp).semantics { liveRegion = LiveRegionMode.Polite })
    }
    val list = visibleTab == 0 && !invitationEditor
    val listScroll = rememberScrollState()
    val detailsScroll = rememberScrollState()

    val scroll = if (form.showTransitDetails) detailsScroll else if (list) listScroll
        else key(visibleTab, selected?.optString("id")) { rememberScrollState() }
    if (list && access.route != null) {
        Column(Modifier.padding(start = 12.dp, end = 28.dp, top = 10.dp, bottom = 7.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            VpsButton({ edit(null); error = ""; invitationEditor = true }, enabled = !busy && !state.invitationsPartial,
                primary = true, modifier = Modifier.fillMaxWidth()) { Text("Новое приглашение", fontSize = 15.sp) }
            VpsButton({ run { loadClients() } }, enabled = !busy, modifier = Modifier.fillMaxWidth()) {
                Text("Обновить приглашения", fontSize = 15.sp)
            }
        }
    }
    Column(Modifier.fillMaxWidth().vpsScroll(scroll).padding(horizontal = 12.dp, vertical = if (list) 0.dp else 12.dp),
        verticalArrangement = Arrangement.spacedBy(if (list) 0.dp else 12.dp)) {
        when (visibleTab) {
            0 -> {
                if (!invitationEditor) {
                    if (state.invitationsPartial) VpsWarning("Не все приглашения получены. Показаны подтверждённые данные. Изменения временно недоступны. Закреплённый вход сохранён.")
                    else if (state.notice.isNotEmpty()) VpsHint(state.notice)
                    state.savedAttempt?.takeUnless { state.invitationsPartial }?.let { saved ->
                        val params = saved.getJSONObject("params")
                        VpsButton({
                            edit(null)
                            name = params.getString("name")
                            admin = params.optString("role") == "admin"
                            clientLimit = params.getLong("limit").toString()
                            days = saved.getString("days")
                            state.draft.apply {
                                timed = params.optLong("expires_at") > 0
                                protocol = params.getString("protocol")
                                mirror = saved.opt("mirror") as? String
                                attempt = saved
                                transitMode = saved.optJSONObject("transport")?.let(TransitIssuePlan::decode)?.mode ?: TransitMode.TLS
                                expanded = true
                            }
                            invitationEditor = true
                        }, enabled = !busy) { Text("Продолжить выдачу · " + params.getString("name")) }
                    }
                    if (access.accessV1) VpsHint("Свои (MIGA и AmneziaWG) · " + (usage?.metric("own") ?: "Нет данных") +
                        "   Транзит · " + (usage?.metric("transit") ?: "Нет данных"))
                    if (clients?.isEmpty() == true && !busy) VpsHint("Пока нет приглашений")
                    clients.orEmpty().forEachIndexed { index, row ->
                        val classified = !access.accessV1 || row.has("protocol") && row.has("revision")
                        InvitationRow(row, green = index % 2 == 0,
                            enabled = !busy && !state.invitationsPartial && classified && !row.has("name_unavailable") &&
                                (!row.isOwnAccess(access.clientId) || row.peerIp != null), classified = classified) {
                            edit(row)
                            error = ""
                            invitationEditor = true
                        }
                    }
                } else if (form.showTransitDetails && selected?.peerIp != null) {
                    val row = checkNotNull(selected)
                    val peer = checkNotNull(row.peerIp)
                    val mirrorIp = if (row.isTransit) card.address else peer
                    val targetIp = if (row.isTransit) peer else card.address
                    val mirrorName = cards.firstOrNull { it.address == mirrorIp }?.name ?: mirrorIp
                    val targetName = cards.firstOrNull { it.address == targetIp }?.name ?: targetIp
                    var latest by remember(row) { mutableStateOf<JSONObject?>(null) }
                    var failure by remember(row) { mutableStateOf<String?>(null) }
                    var fetchedAt by remember(row) { mutableLongStateOf(0L) }
                    LaunchedEffect(row, access.route?.initiator) {
                        while (true) {
                            try {
                                val requestStarted = SystemClock.elapsedRealtime()
                                latest = try { readTransport(row) } catch (problem: AdministrationError) {
                                    if (problem.code != "unknown_operation" || row.isTransit) throw problem
                                    readRemoteTransport(row) ?: throw problem
                                }
                                fetchedAt = requestStarted
                                failure = null
                            } catch (cancelled: CancellationException) { throw cancelled }
                            catch (problem: Exception) {
                                failure = if ((problem as? AdministrationError)?.code == "unknown_operation")
                                    adminMessage(AdministrationError("transport_unsupported")) else adminMessage(problem)
                            }
                            delay(if (failure == null) 3000L else 5000L)
                        }
                    }
                    TransitDiagnostics(row, mirrorName, targetName, mirrorIp, latest, fetchedAt, failure, usage?.flag("paused") == true)
                } else VpsPanel {
                    VpsTitle(if (selected == null) "Новое приглашение" else "Изменить приглашение")
                    selected?.let { item ->
                        VpsHint("ID " + item.optString("id"))
                        (item.opt("actor") as? String)?.let { VpsHint("Создал · $it") }
                        if (item.optLong("created") > 0) VpsHint("Создано · " +
                            java.text.DateFormat.getDateTimeInstance().format(java.util.Date(item.getLong("created") * 1000)))
                        pendingRemovals.firstOrNull { removalKey(it.getJSONObject("row")) == removalKey(item) }?.let {
                            Text(it.getString("status"), Modifier.semantics { liveRegion = LiveRegionMode.Polite })
                        }
                    }
                    val creatorWarning = if (selected?.optString("role") == "admin" && selected?.isTransit == false &&
                        usage?.flag("dependencies_v1") == true) {
                        var dependents by remember(selected) { mutableStateOf<Int?>(null) }
                        LaunchedEffect(selected, access.route?.initiator) {
                            val item = selected ?: return@LaunchedEffect
                            val client = item.opt("client_id") as? String ?: item.getString("id")
                            dependents = optionalAccess {
                                controller.accessCommand("dependencies", JSONObject().put("client_id", client), false).getInt("count")
                            }
                        }
                        "При утрате прав администратор потеряет управление. Выданные им приглашения останутся действующими " +
                            "(количество — " + (dependents?.toString() ?: "нет данных") + "). Владелец сохранит управление."
                    } else ""
                    if (creatorWarning.isNotEmpty()) VpsWarning(creatorWarning)
                    if (selected?.flag("creator_inactive") == true) VpsHint("Создавший администратор потерял права. Владелец сохраняет управление.")
                    else selected?.optLong("actor_expires_at")?.takeIf { it > 0 }?.let { end ->
                        VpsHint("Права создавшего администратора истекут " +
                            java.text.DateFormat.getDateTimeInstance().format(java.util.Date(end * 1000)) +
                            ". Приглашение продолжит действовать.")
                    }
                    val revoked = selected?.flag("revoked") == true
                    val removingSelected = selected?.let { row -> pendingRemovals.any {
                        !it.flag("stopped") && removalKey(it.getJSONObject("row")) == removalKey(row)
                    } } == true
                    val incomplete = selected?.let { it.has("issued") && !it.flag("issued") } == true
                    val transit = selected?.isTransit == true
                    val own = selected?.isOwnAccess(access.clientId) == true
                    val locked = busy || removingSelected || form.attempt != null || revoked || incomplete || transit
                    val accessFieldsLocked = locked || own || form.transitChange != null
                    if (progress.isNotEmpty()) VpsHint(progress)
                    checking?.let { job ->
                        VpsButton({
                            if (checking === job) {
                                checking = null
                                progress = ""
                                error = "Проверка остановлена. Доступ не создан."
                                job.cancel()
                            }
                        }) { Text("Отменить проверку") }
                    }
                    if (name.isNotEmpty()) invitationNameError(name)?.let { VpsWarning(it) }
                    VpsInput("Имя", name, !accessFieldsLocked) { name = it }
                    VpsInput("Количество", clientLimit, !accessFieldsLocked && !admin) { clientLimit = it }
                    VpsHint("Одновременные подключения по приглашению. 0 — общий лимит сервера.")
                    val pendingClaim = selected?.optBoolean("one_time") == true
                    val ordinary = selected?.optString("role") == "user"
                    val extended = selected?.has("protocol") == true
                    if (selected == null) VpsButton({ form.expanded = !form.expanded }) {
                        Text("Дополнительные настройки " + if (form.expanded) "⌃" else "⌄")
                    }
                    if (transit) {
                        VpsHint("Транзит · " + selected?.peerIp + " · " + protocolTitle(form.protocol))
                    } else if (selected != null) {
                        val ip = selected?.opt("mirror_ip") as? String
                        VpsHint(protocolTitle(form.protocol) + if (ip == null) " · Напрямую" else
                            " · Через зеркало · " + (cards.firstOrNull { it.address == ip }?.name ?: ip))
                        VpsHint("Для смены протокола выдайте другое приглашение. При замене в профиле правила сохранятся.")
                    }
                    val expired = selected?.optLong("expires_at")?.let { it in 1..(serverTime ?: 0L) } == true
                    if (expired) VpsWarning("Срок истёк. Создайте новое приглашение.")
                    if (form.expanded && access.expiry && !expired) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Switch(form.timed, { form.timed = it; form.issuedAt = null; form.changed = true }, enabled = !accessFieldsLocked)
                            Text("Ограничить срок приглашения")
                        }
                        if (form.timed) VpsInput("Срок в днях", days, !accessFieldsLocked) {
                            days = it
                            form.issuedAt = null
                            form.changed = true
                        }
                    }
                    if (selected == null && form.expanded) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Checkbox(admin, { admin = it; if (it) clientLimit = "1" },
                                enabled = !locked && access.adminClaim && form.protocol == "miga")
                            Text("Администратор")
                        }
                        if (form.protocol != "miga") VpsHint("AmneziaWG · только VPN-доступ.")
                        if (admin) VpsHint("Одноразовый доступ для одного устройства. Управление только через MIGA.")
                        VpsHint("Протокол")
                        var choosing by remember { mutableStateOf(false) }
                        Box {
                            VpsButton({ choosing = true }, enabled = !locked) { Text(protocolTitle(form.protocol) + " ▾") }
                            DropdownMenu(choosing, { choosing = false }) {
                                listOf("miga", "awg2", "awg31").forEach { type ->
                                    DropdownMenuItem(text = { Text(protocolTitle(type)) }, enabled = access.accessV1 || type == "miga",
                                        onClick = { form.protocol = type; choosing = false; if (type != "miga") admin = false })
                                }
                            }
                        }
                        MirrorPicker(entries.map { MirrorOption(it.id, it.name, it.address) }, form.mirror,
                            enabled = !locked && access.accessV1, caption = "Через зеркало") { form.mirror = it }
                        if (!access.accessV1) VpsHint("Обновите сервер MIGA для AmneziaWG и закрепления зеркала.")
                    } else if (selected != null && !extended) {
                    if (ordinary) {
                        Text("Права этого VPN-приглашения не изменятся. Для управления выдайте отдельное приглашение на одно устройство.")
                        VpsButton({
                            val originalName = name
                            edit(null)
                            name = originalName
                            admin = true
                            state.draft.expanded = true
                        }, enabled = !busy && access.adminClaim) { Text("Новое приглашение администратора") }
                        if (!access.adminClaim) Text("Обновите сервер MIGA для выдачи одноразовых приглашений.")
                    } else if (pendingClaim) {
                        Text("Приглашение ещё не активировано. Чтобы отменить выдачу, отзовите его. Для VPN выдайте новое.")
                    } else Row {
                        Checkbox(admin, { admin = it }, enabled = !busy)
                        Text("Администратор", Modifier.padding(top = 12.dp))
                    }
                    Text(when {
                        admin && selected == null && access.adminClaim -> "Доступ к VPN и управлению MIGA для одного устройства."
                        admin && selected == null -> "Сервер не поддерживает привязку к устройству. Обновите MIGA перед передачей доступа."
                        admin -> "Доступ к VPN и управлению установленной MIGA."
                        else -> "Доступ только к VPN."
                    },
                        style = MaterialTheme.typography.bodySmall)
                    }
                    val entry = entries.singleOrNull { it.id == form.mirror }
                    val selectedRoute = selected?.takeIf { it.peerIp != null }
                    val routeId = selectedRoute?.optString("id")
                    if (selectedRoute != null) {
                        VpsButton({ form.showTransitDetails = true }, enabled = !busy) { Text("Сведения о маршруте") }
                    }
                    val canReadTransport = routeId != null && !transit && !revoked && !incomplete && !expired
                    var loadingTransport by remember(routeId) { mutableStateOf(canReadTransport) }
                    var readFailed by remember(routeId) { mutableStateOf(false) }
                    var reloadTransport by remember(routeId) { mutableIntStateOf(0) }
                    LaunchedEffect(routeId, access.route?.initiator, reloadTransport) {
                        if (!canReadTransport || routeId == null) return@LaunchedEffect
                        loadingTransport = true
                        try {
                            val saved = withContext(Dispatchers.IO) { transportJournal(routeId).load() }
                            form.transitChange = saved?.toString()?.let(TransitChange::decode)
                            val latest = readTransport(checkNotNull(selectedRoute))
                            val localMode = checkNotNull(TransitMode.read(latest.getString("mode")))
                            val editor = refreshTransitEditor(latest, form.transitMode, form.transitEditedRevision)
                            form.transitDetail = latest
                            form.transitLegacyConfirmed = false
                            val pendingChange = form.transitChange
                            form.transitMode = pendingChange?.mode ?: editor.mode
                            if (editor.conflict && pendingChange == null) {
                                form.transitConflict = true
                                form.transitNotice = adminMessage(AdministrationError("transport_revision_conflict"))
                            } else if (!form.transitConflict) {
                                form.transitNotice = ""
                            }
                            readFailed = false
                            if (!latest.flag("managed") && form.transitChange == null) {
                                val remoteMode = readRemoteTransport(checkNotNull(selectedRoute))
                                    ?.optString("mode")?.let(TransitMode::read)
                                if (remoteMode != null && remoteMode != localMode) {
                                    val location = cards.firstOrNull { it.address == selectedRoute.peerIp }?.name ?: selectedRoute.peerIp
                                    form.transitNotice = "Настройки различаются. Сервер ${card.name}: ${localMode.title}. " +
                                        "Зеркало $location: ${remoteMode.title}."
                                }
                            }
                        } catch (cancelled: CancellationException) { throw cancelled }
                        catch (problem: Exception) {
                            val unsupported = (problem as? AdministrationError)?.code == "unknown_operation"
                            form.transitDetail = null
                            form.transitLegacyConfirmed = false
                            readFailed = !unsupported || form.transitEditedRevision != null
                            val remoteMode = if (unsupported) readRemoteTransport(checkNotNull(selectedRoute))
                                ?.optString("mode")?.let(TransitMode::read) else null
                            if (form.transitChange == null && form.transitEditedRevision == null && unsupported)
                                form.transitMode = remoteMode ?: TransitMode.TLS
                            form.transitLegacyConfirmed = unsupported
                            form.transitNotice = when {
                                remoteMode != null -> "Режим сохранён на зеркале. Целевой сервер поддерживает только TLS 1.3."
                                unsupported -> adminMessage(AdministrationError("transport_unsupported"))
                                else -> adminMessage(problem)
                            }
                        } finally {
                            loadingTransport = false
                        }
                    }
                    val editingTransport = selectedRoute != null && !transit
                    if (selected == null && form.expanded && entry != null) {
                        TransitModePicker(form.transitMode, entry.name, card.name, !locked, false) { form.transitMode = it; error = "" }
                    } else if (editingTransport) {
                        val ip = checkNotNull(selectedRoute?.peerIp)
                        val mirror = cards.firstOrNull { it.address == ip }?.name ?: ip
                        val displayMode = displayTransitEditorMode(form.transitMode,
                            form.transitDetail != null || form.transitLegacyConfirmed, form.transitChange, form.transitEditedRevision)
                        TransitModePicker(displayMode, mirror, card.name,
                            !locked && !expired && !loadingTransport && form.transitDetail != null &&
                                form.transitChange == null && !form.transitConflict,
                            editing = true, checking = loadingTransport) { mode ->
                            val detail = checkNotNull(form.transitDetail)
                            form.transitEditedRevision = transitEditorRevision(detail, mode)
                            form.transitMode = mode
                            error = ""
                        }
                        if (loadingTransport) VpsHint("Проверяем связь и настройки серверов…")
                        if (form.transitNotice.isNotEmpty()) VpsHint(form.transitNotice)
                        if (form.transitConflict || readFailed) VpsButton({
                            if (readFailed) reloadTransport++ else run { reconcileTransport(checkNotNull(selectedRoute)) }
                        }, enabled = !busy && !loadingTransport) { Text("Обновить данные") }
                        val pendingChange = form.transitChange
                        if (pendingChange != null) {
                            VpsButton({ run {
                                if (form.transitDetail == null) form.transitDetail = readTransport(checkNotNull(selectedRoute))
                                saveTransport(checkNotNull(selectedRoute))
                                loadClients()
                            } }, enabled = !busy && !loadingTransport) { Text("Проверить результат") }
                            VpsButton({ run {
                                if (controller.currentRemovalRoute().initiator != pendingChange.initiator)
                                    throw AdministrationError("admin_retry_mismatch")
                                val request = UUID.nameUUIDFromBytes((pendingChange.request.toString() + "/cancel").encodeToByteArray())
                                controller.transit("cancel", pendingChange.query(), request)
                                if (form.transitDetail == null) form.transitDetail = readTransport(checkNotNull(selectedRoute))
                                saveTransport(checkNotNull(selectedRoute))
                                loadClients()
                            } }, enabled = !busy && !loadingTransport) { Text("Отменить изменение протокола") }
                        }
                    }
                    val modeChanged = transitModeSaveRequested(form.transitDetail, form.transitEditedRevision,
                        form.transitConflict, loadingTransport)
                    if (!revoked && !incomplete && !transit && !expired && (!own || modeChanged) &&
                        form.transitChange == null) VpsButton(onClick = { run {
                        val row = selected
                        val count = clientLimit.toLongOrNull()?.takeIf { it in 0..4294967295L }
                            ?: throw AdministrationError("invalid_limit")
                        if (name.isBlank() || name.toByteArray().size > 256 || '\u0000' in name)
                            throw AdministrationError("invalid_invitation_name")
                        progress = "Проверяем " + (entries.singleOrNull { it.id == form.mirror }?.let { it.name + " и " } ?: "") +
                            card.name + "… Права, версии, службы, свободные места."
                        val advanced = form.protocol != "miga" || form.mirror != null
                        if (row == null && advanced && form.attempt == null)
                            checking = kotlinx.coroutines.currentCoroutineContext()[kotlinx.coroutines.Job]
                        val status = if (access.accessV1 && (advanced || form.timed))
                            controller.accessCommand("status", mutation = false) else null
                        if (advanced && row == null && form.attempt == null) checkAccessStatus(checkNotNull(status), count, form.mirror != null)
                        val fields = JSONObject()
                        if (!own) {
                            applyInvitationRole(row, admin, access.adminClaim, fields)
                            if (access.expiry && (row == null || form.changed))
                                fields.put("expires_at", if (form.timed) invitationExpiry(days, (status?.optLong("server_time", 0L) ?: 0L).takeIf { it > 0 } ?: form.issuedAt ?: Instant.now().epochSecond.also { form.issuedAt = it }) else 0L)
                            if (row == null || name != clientName(row)) fields.put("name", name)
                            if (row == null || count != row.getLong("limit")) fields.put("limit", count)
                        }
                        if (row != null && modeChanged) {
                            progress = "Проверяем связь и настройки обоих серверов…"
                            saveTransport(row)
                            // Read the latest policy revision before an ordinary access edit.
                            if (fields.length() != 0) {
                                val current = controller.accessCommand("inspect", JSONObject().put("id", row.getString("id")), false)
                                check(current.flag("found") && current.getString("id") == row.getString("id"))
                                fields.put("id", row.getString("id")).put("revision", current.getLong("revision"))
                                controller.accessCommand("update", fields)
                            }
                            invitationEditor = false
                            selected = null
                            loadClients()
                            return@run
                        }
                        if (fields.length() == 0) return@run
                        if (row != null) {
                            fields.put("id", row.getString("id"))
                            if (row.has("revision")) fields.put("revision", row.getLong("revision"))
                        }
                        val reply = when {
                            extended -> controller.accessCommand("update", fields)
                            row == null && (form.protocol != "miga" || form.mirror != null) ->
                                issueAccess(context, controller, model, entries.singleOrNull { it.id == form.mirror }, fields, form,
                                    journal, days, checkNotNull(status), {
                                        checking = null
                                        progress = "Создаём приглашение…"
                                    }) { state.savedAttempt = it }
                            else -> controller.request("client", if (row == null) "add" else "update", fields, true)
                        }
                        if (row == null) {
                            val invitation = reply.getString("versioned_invitation")
                            val qr = parseServerQr(invitation)
                            if (admin && !qr.needsClaim) throw AdministrationError("admin_claim_required")
                            qr.requireShareable()
                            if (form.protocol in setOf("awg2", "awg31")) {
                                val id = checkNotNull(form.attempt).getString("id").replace("-", "")
                                val via = form.attempt?.getJSONObject("params")?.opt("mirror_ip") as? String
                                check(qr.awg && qr.protocol == form.protocol && qr.clientId == id && reply.getString("id") == id &&
                                    qr.pinned == (via != null) && qr.address == (via ?: card.address))
                                config = RouterExport(id, form.protocol, qr.address, checkNotNull(access.route).initiator,
                                    "Keenetic", via, title = name, initialPort = qr.firstPort,
                                    targetLabel = targetLabel, mirrorLabel = mirrorLabel(via),
                                    binding = checkNotNull(access.route).routerBinding(card))
                            }
                            issued = invitation
                            if (form.attempt != null) {
                                withContext(Dispatchers.IO) { journal.clear() }
                                state.savedAttempt = null
                            }
                            issuedForAdmin = admin
                            edit(null)
                        }
                        invitationEditor = false
                        selected = null
                        loadClients()
                    } }, primary = true, modifier = Modifier.fillMaxWidth(),
                        enabled = !busy && !removingSelected &&
                            invitationNameError(name) == null && (form.mirror == null || entries.any { it.id == form.mirror }) &&
                            (!admin || selected != null || access.adminClaim)) {
                        Text(when {
                            selected != null -> "Сохранить"
                            form.attempt?.has("transport") == true -> "Проверить результат"
                            form.attempt != null -> "Повторить"
                            else -> "Создать"
                        })
                    }
                    if (form.attempt != null && !busy) VpsButton({
                        actionLabel = "Отменить настройку"
                        confirmation = "Доступ ещё не выдан. Освободим зарезервированные места." to suspend {
                            val attempt = checkNotNull(form.attempt)
                            val id = attempt.getString("id").replace("-", "")
                            val current = controller.accessCommand("inspect", JSONObject().put("id", id), false)
                            check(current.opt("found") is Boolean)
                            if (current.flag("found")) {
                                check(current.getString("id") == id && current.getString("mode") == "target")
                                if (current.flag("issued") && !current.flag("revoked"))
                                    throw AdministrationError("access_already_issued")
                                controller.stopAccess(current, true)
                            }
                            val queued = current.flag("found") && !attempt.isNull("mirror")
                            withContext(kotlinx.coroutines.NonCancellable + Dispatchers.IO) {
                                if (queued) journal.defer(attempt, current.opt("binding") as? String)
                                journal.clear()
                            }
                            state.savedAttempt = null
                            form.attempt = null
                            error = if (queued) "На цели настройка отменена. Ждём подтверждения очистки зеркала."
                                else "Настройка отменена. Введённые данные сохранены."
                            loadClients()
                        }
                    }) { Text("Отменить настройку") }
                    val row = selected
                    if (row != null && !row.isOwnAccess(access.clientId)) {
                        if (revoked) {
                            VpsWarning("Доступ отозван. Второй сервер не подтвердил очистку. Повторим автоматически.")
                        } else if (extended && !incomplete && !transit && !removingSelected) {
                            val id = row.getString("id")
                            val disabled = row.optInt("disabled") == 1
                            VpsButton({ run {
                                controller.accessCommand("update", JSONObject().put("id", id)
                                    .put("revision", row.getLong("revision")).put("enabled", disabled))
                                loadClients()
                            } }, enabled = !busy && !expired) { Text(if (disabled) "Включить" else "Отключить") }
                            if (form.protocol in setOf("awg2","awg31") && access.accessV1) {
                                VpsButton({ run {
                                    form.devices = controller.accessRows(id)
                                    form.router = true
                                    val owner = checkNotNull(access.route).initiator
                                    val pending = withContext(Dispatchers.IO) {
                                        AccessJournal(context.applicationContext, "router/${card.id}/$owner/$id").load()
                                    }
                                    if (pending != null) {
                                        val via = row.opt("mirror_ip") as? String
                                        config = RouterExport(id, form.protocol, via ?: card.address, owner,
                                            pending.getJSONObject("params").optString("name", "Keenetic"), via,
                                            title = row.getString("name"), targetLabel = targetLabel,
                                            mirrorLabel = mirrorLabel(via),
                                            binding = checkNotNull(access.route).routerBinding(card)).also { it.selected = true; it.recovery = true }
                                    }
                                } },
                                    enabled = !busy) { Text("Роутер / AmneziaWG") }
                                if (form.router) {
                                    VpsInput("Имя устройства", form.deviceName, !busy) { form.deviceName = it }
                                    val nameError = invitationNameError(form.deviceName)
                                    if (nameError != null) VpsWarning(nameError)
                                    fun openRouter(device: JSONObject? = null) {
                                        val via = row.opt("mirror_ip") as? String
                                        config = RouterExport(id, form.protocol, via ?: card.address,
                                            checkNotNull(access.route).initiator, device?.getString("name") ?: form.deviceName,
                                            via, device?.getString("id"), row.getString("name"), targetLabel = targetLabel,
                                            mirrorLabel = mirrorLabel(via),
                                            binding = checkNotNull(access.route).routerBinding(card)).also { it.selected = true }
                                    }
                                    VpsButton({ openRouter() }, enabled = !busy && !expired && !disabled && nameError == null) { Text("Выдать конфигурацию") }
                                    form.devices.orEmpty().filter { it.optInt("revoked") == 0 }.forEach { device ->
                                        VpsTitle(device.getString("name"))
                                        VpsHint((if (device.optString("kind") == "router") "Роутер" else "Приложение") +
                                            " · " + device.getString("id"))
                                        VpsHint(device.getString("address") + " · Отправлено " + device.metric("rx") +
                                            " Б · Получено " + device.metric("tx") + " Б")
                                        val last = device.optLong("last_seen")
                                        VpsHint("Последняя активность · " + if (last > 0L)
                                            java.text.DateFormat.getDateTimeInstance().format(java.util.Date(last * 1000)) else "нет данных")
                                        val params = JSONObject().put("id", id).put("device_id", device.getString("id"))
                                        if (device.optString("kind") == "router") VpsButton({
                                            confirmation = "Перевыпустить ключ? " + device.deviceLabel() +
                                                ". Все прежние копии перестанут работать. Сохраните новый профиль." to suspend {
                                                openRouter(device)
                                            }
                                        }, enabled = !busy && !expired && !disabled) { Text("Перевыпустить ключ") }
                                        VpsButton({
                                            confirmation = "Отозвать доступ устройства " + device.deviceLabel() + "?" to suspend {
                                                controller.accessCommand("revoke_device", params)
                                                form.devices = controller.accessRows(id)
                                            }
                                        }, enabled = !busy) { Text("Отозвать устройство") }
                                    }
                                }
                            }
                        }
                        VpsButton({ edit(null) }, enabled = !busy) { Text("Новое приглашение") }
                        if (!extended && !revoked && !incomplete) VpsButton({
                            confirmation = "Отключить сеансы для выбранного приглашения?" to suspend {
                                controller.request("client", "disconnect", JSONObject().put("id", row.getString("id")), true)
                                loadClients()
                            }
                        }, enabled = !busy && !removingSelected) { Text("Отключить сеансы") }
                        val existingRemoval = pendingRemovals.firstOrNull { removalKey(it.getJSONObject("row")) == removalKey(row) }
                        VpsButton({
                            actionLabel = DELETE_INVITATION
                            val detail = if (incomplete || pendingClaim)
                                "Выдача прекратится. По этому приглашению нельзя будет подключиться."
                            else "Текущие сеансы завершатся. Повторный вход по этому приглашению станет невозможен."
                            val initiator = access.route?.initiator ?: return@VpsButton
                            confirmation = listOf("«" + clientName(row) + "»", detail, creatorWarning)
                                .filter { it.isNotEmpty() }.joinToString("\n") to suspend {
                                val peer = entries.singleOrNull { it.address == row.peerIp }
                                val proposed = removalJournal.prepare(row, clientName(row), initiator, peer)
                                val removal = withContext(Dispatchers.IO) { removalJournal.enqueue(proposed) }
                                pendingRemovals = pendingRemovals.filterNot {
                                    removalKey(it.getJSONObject("row")) == removalKey(row)
                                } + removal
                            }
                        }, enabled = !busy && (existingRemoval == null || existingRemoval.flag("stopped")),
                            modifier = Modifier.heightIn(min = 48.dp)) { Text(DELETE_INVITATION) }
                    }
                }
            }
            1 -> {
                VpsTitle("Сеансы MIGA · " + sessions.size)
                usage?.let { counters ->
                    VpsHint("Свои (MIGA и AmneziaWG) · " + counters.metric("own") + "   Транзит · " + counters.metric("transit"))
                    VpsHint("Всего · " + counters.metric("total") + " из " + counters.metric("max_sessions"))
                }
                access.sessionId?.let { VpsHint("Ваш сеанс · $it") }
                VpsButton({ run { refreshSessions() } }, enabled = !busy) {
                    Text("Обновить сеансы")
                }
                if (sessions.isEmpty() && !busy) Text("Открытых сеансов MIGA нет.")
                sessions.forEach { row -> VpsPanel {
                    val client = clients.orEmpty().sessionClient(row.getString("client_id"))
                    Text(client?.let(::clientName) ?: row.getString("client_id"), fontWeight = FontWeight.Bold)
                    if (access.ownSession(row)) VpsHint("Ваш сеанс")
                    val status = if (row.optString("state") == "active") "Активен" else "Ожидает подключения"
                    VpsHint("$status · client_id ${row.getString("client_id")} · ${row.getString("protocol")}")
                    VpsHint("ID " + row.getString("id"))
                    if (access.canDisconnect(row)) VpsButton({
                        confirmation = "Отключить выбранный сеанс?" to suspend {
                            controller.request("session", "disconnect", JSONObject().put("id", row.getString("id")), true)
                            sessions = emptyList()
        usage = null
        sessions = controller.rows("session", "sessions")
                        }
                    }, enabled = !busy && access.canDisconnect(row)) { Text("Отключить", color = MaterialTheme.colorScheme.error) }
                } }
            }
            2 -> {
                var resultPanel by state.resultPanel
                VpsPanel {
                    VpsTitle("Состояние сервера")
                    VpsButton({ run {
                        resultPanel = 0
                        details = ""
                        val state = controller.request("server", "status")
                        val version = state.getString("version")
                        details = "Версия $version. Сеансов ${state.metric("sessions")} из ${state.metric("max_sessions")}."
                    } }, enabled = !busy) { Text("Состояние и версия") }
                    VpsButton({ run {
                        resultPanel = 0
                        details = ""
                        val network = controller.request("server", "network")
                        details = networkDiagnostics(network)
                    } }, enabled = !busy) { Text("Проверить сеть") }
                    if (resultPanel == 0 && details.isNotEmpty()) VpsHint(details)
                }
                VpsPanel {
                    VpsTitle("Время сервера")
                    VpsButton({ run {
                        resultPanel = 1
                        details = ""
                        val time = controller.request("server", "time")
                        val ntp = if (time.isNull("ntp_synchronized")) "недоступна"
                            else if (time.getBoolean("ntp_synchronized")) "подтверждена" else "не подтверждена"
                        val request = when (time.optString("sync_request")) {
                            "running" -> " Синхронизация запущена."
                            "failed" -> " Команда синхронизации завершилась с ошибкой."
                            "requested" -> " Команда синхронизации выполнена."
                            else -> ""
                        }
                        details = "${Instant.ofEpochSecond(time.getLong("unix_time"))}\nРасхождение ${time.getLong("unix_time") - Instant.now().epochSecond} с. Синхронизация NTP $ntp.$request"
                    } }, enabled = !busy) { Text("Проверить время") }
                    VpsButton({
                        confirmation = "Запустить синхронизацию часов на сервере?" to suspend {
                            resultPanel = 1
                            details = ""
                            controller.request("server", "sync_time", mutation = true)
                            details = "Запрос принят. Для проверки обновите состояние часов."
                        }
                    }, enabled = !busy) { Text("Синхронизировать время") }
                    if (resultPanel == 1 && details.isNotEmpty()) VpsHint(details)
                }
                VpsPanel {
                    var low by remember(card.id) { mutableStateOf(card.profile?.firstPort?.toString().orEmpty()) }
                    var high by remember(card.id) { mutableStateOf("") }
                    fun checkUdp(custom: Boolean, server: Boolean = false) {
                        resultPanel = 2
                        probe = scope.launch {
                            try {
                                perform {
                                    details = ""
                                    val ports = if (custom) probeRange(low, high) else null
                                    details = controller.verifyUdp(context, ports, server)
                                }
                            } finally { probe = null }
                        }
                    }
                    VpsTitle("Диагностика UDP")
                    Text("Проверка связи в обоих направлениях не меняет порты службы.")
                    VpsButton({ checkUdp(false) }, enabled = !busy) { Text("Проверить UDP") }
                    VpsInput("Порт или начало диапазона", low, !busy) { low = it }
                    VpsHint("UDP · от 1024 до 65535")
                    VpsInput("Конец диапазона", high, !busy) { high = it }
                    VpsHint("Для одного порта оставьте пустым")
                    Text(if (access.route is AdministrationRoute.Ssh || access.udpPort) "Проверка использует свободный порт на выбранной стороне."
                        else "Диапазон задаёт порт телефона. Порт сервера выбирает MIGA." )
                    if (probe != null) {
                        VpsButton({
                            probe?.cancel()
                            details = "Проверка UDP отменена."
                        }) { Text("Отменить проверку UDP") }
                    } else {
                        VpsButton({ checkUdp(true) }, enabled = !busy) { Text("Проверить с телефона") }
                        VpsButton({ checkUdp(true, server = true) }, enabled = !busy && (access.route is AdministrationRoute.Ssh || access.udpPort)) {
                            Text("Проверить с сервера")
                        }
                        if (access.route !is AdministrationRoute.Ssh && !access.udpPort)
                            Text("Для выбора порта на VPS обновите MIGA или подключитесь по SSH.")
                    }
                    if (resultPanel == 2 && details.isNotEmpty()) VpsHint(details)
                }
            }
            4 -> {
                val portsEditable = ports.canChange && !busy
                val throughMirror = when (val owner = access.route) {
                    is AdministrationRoute.Ssh -> owner.endpoint.adminMirrorId != null
                    is AdministrationRoute.Direct -> card.grants.any { it.id == owner.target.profileId && (it.pinned || it.adminMirrorId != null) }
                    is AdministrationRoute.Vpn -> card.grants.any { it.id == owner.target.profileId && (it.pinned || it.adminMirrorId != null) }
                    null -> false
                }
                VpsPanel {
                    VpsTitle("Управляющие порты UDP")
                    if (ports.portsStale && controlPorts != null) VpsWarning("Показано последнее подтверждённое состояние. Проверьте диапазон повторно.")
                    else if (ports.portsPartial && !ports.portsStale) VpsWarning("Получена только часть портов. Изменения временно недоступны.")
                    val original = controlPorts
                    if (original != null) {
                        var checkedRange by remember(original, firstPort, lastPort, access.route) { mutableStateOf(false) }
                        val range = original.getJSONArray("control_ports")
                        VpsHint("Сейчас ${range.getInt(0)}–${range.getInt(1)} · для сеансов используются свободные порты вне этого диапазона.")
                        VpsInput("Первый порт", firstPort, portsEditable && !throughMirror) { firstPort = it.take(5) }
                        VpsHint("От 1024")
                        VpsInput("Последний порт", lastPort, portsEditable && !throughMirror) { lastPort = it.take(5) }
                        VpsHint("До 65535 · минимум три порта")
                        VpsButton({ run {
                            val checked = controller.request("control_ports", "check", portFields())
                            details = "Диапазон доступен. Резерв для сеансов ${checked.getInt("available")}."
                            checkedRange = true
                        } }, enabled = portsEditable && !throughMirror, primary = true) { Text("Проверить диапазон") }
                        VpsButton({
                            confirmation = "Сменить управляющие порты после проверки нового входа?" to suspend {
                                val owner = access.route ?: throw AdministrationError("admin_route_changed")
                                if (!ports.canChange || !portsCurrent(owner) || controlPorts !== original)
                                    throw AdministrationError("revision_conflict")
                                val fields = portFields().put("revision", original.getLong("revision"))
                                val id = controller.beginControlPorts(context, fields) { pendingPorts = it }
                                waitForPorts(id)
                            }
                        }, enabled = portsEditable && !throughMirror && checkedRange && pendingPorts == null) { Text("Сменить диапазон") }
                        if (throughMirror) VpsHint("Проверка через зеркало недоступна. Используйте прямой доступ владельца.")
                        pendingPorts?.let { id ->
                            VpsButton({ run { waitForPorts(id) } }, enabled = !busy && !ports.portsStale) { Text("Проверить исход") }
                        }
                        packageId?.let { id ->
                            if (card.profiles.isNotEmpty()) {
                                VpsButton({ run { applyPortPackage(id) } }, enabled = portsEditable) { Text("Обновить профили") }
                            }
                            VpsButton({ run {
                                exportPackage = readPortPackage(id)
                                savePorts.launch("miga-control-ports.miga-ports")
                            } }, enabled = !busy && !ports.portsStale) { Text("Сохранить пакет") }
                        }
                    }
                    if (details.isNotEmpty()) Text(details)
                    VpsButton({ run { readPorts() } }, enabled = !busy) { Text("Обновить диапазон") }
                }
                key(ports) { PortUpdateImport(model, card = card, locked = !portsEditable || state.invitationsPartial) }
                if (access.accessV1) ports.awgPorts?.let { current ->
                    var v2 by remember(ports, current, ports.canChange) { mutableStateOf(current.v2.toString()) }
                    var v31 by remember(ports, current, ports.canChange) { mutableStateOf(current.v31.toString()) }
                    var proposal by remember(ports, current, v2, v31, ports.canChange) { mutableStateOf<Pair<AwgPorts, JSONObject>?>(null) }
                    VpsPanel {
                        VpsTitle("Порты AmneziaWG")
                        if (ports.canChange) VpsHint("Сейчас 2.0 — ${current.v2}, 3.1 — ${current.v31}")
                        else VpsWarning("Последние подтверждённые порты устарели. 2.0 — ${current.v2}, 3.1 — ${current.v31}.")
                        VpsInput("AmneziaWG 2.0", v2, portsEditable) { v2 = it.take(5) }
                        VpsInput("AmneziaWG 3.1", v31, portsEditable) { v31 = it.take(5) }
                        VpsButton({ run {
                            val desired = AwgPorts(v2.toIntOrNull() ?: 0, v31.toIntOrNull() ?: 0)
                            val result = controller.accessCommand("check_ports", desired.params(), false)
                            check(AwgPorts.read(result) == desired)
                            proposal = desired to result
                        } }, enabled = portsEditable && (v2.toIntOrNull() != current.v2 || v31.toIntOrNull() != current.v31)) {
                            Text("Применить")
                        }
                    }
                    proposal?.let { (next, impact) ->
                        val affected = "Приглашений — " + impact.metric("invitations") + ", устройств — " + impact.metric("affected")
                        AlertDialog(onDismissRequest = { proposal = null }, title = { Text("Изменить порты AmneziaWG?") },
                            text = { Text("2.0 — ${current.v2} → ${next.v2}\n3.1 — ${current.v31} → ${next.v31}\n" +
                                "$affected. Прямые приглашения и файлы .conf со старым портом могут перестать работать. В MIGA выдайте новое приглашение или перевыпустите конфигурацию нужного роутера. Подключения через зеркало сохранятся.") },
                            confirmButton = { TextButton(enabled = portsEditable, onClick = {
                                proposal = null
                                run {
                                    val owner = access.route ?: throw AdministrationError("admin_route_changed")
                                    if (!portsCurrent(owner) || !ports.canChange || ports.awgPorts != current)
                                        throw AdministrationError("admin_route_changed")
                                    val fields = next.params(current)
                                    (impact.opt("impact_token") as? String)?.let { fields.put("expected_impact", it) }
                                    try {
                                        val result = AwgPorts.read(controller.accessCommand("set_ports", fields))
                                        if (portsCurrent(owner)) ports.awgPorts = result
                                    } catch (failure: AdministrationError) {
                                        if (failure.code != "revision_conflict") throw failure
                                        readPorts()
                                        if (!portsCurrent(owner)) return@run
                                        if (ports.canChange && ports.awgPorts == current) {
                                            val updated = controller.accessCommand("check_ports", next.params(), false)
                                            check(AwgPorts.read(updated) == next)
                                            proposal = next to updated
                                        }
                                        error = "Данные изменились. Проверьте последствия смены портов ещё раз."
                                    }
                                }
                            }) { Text("Изменить") } },
                            dismissButton = { TextButton({ proposal = null }) { Text("Отмена") } })
                    }
                }
            }
            3 -> {
                VpsPanel {
                    VpsTitle("Настройки службы")
                    if (dirty) Text("Есть несохранённые изменения")
                    val original = settings
                    val legacy = access.legacySsh
                    if (legacy != null) VpsHint("Параметры доступны по SSH. Применение перезапустит службу.")
                    if (original != null) {
                        VpsInput("Сервер DNS (IPv4)", dns, !busy) { dns = it }
                        VpsHint("Например, 1.1.1.1")
                        var showLevels by remember { mutableStateOf(false) }
                        Box {
                            VpsButton({ showLevels = true }, enabled = !busy) { Text("Журналирование: $log") }
                            DropdownMenu(showLevels, { showLevels = false }) {
                                listOf("none", "error", "warning", "info", "debug").forEach { level ->
                                    DropdownMenuItem(text = { Text(level) }, onClick = { log = level; showLevels = false })
                                }
                            }
                        }
                        if (legacy == null) {
                            VpsInput("Максимум сеансов", maxSessions, !busy) { maxSessions = it }
                            VpsHint("От 1 до 512 · общий лимит сервера")
                        }
                        suspend fun saveSettings() {
                            if (settings !== original) throw AdministrationError("revision_conflict")
                            val newDns = dns.trim()
                            if (newDns != original.getString("dns_server") && (legacy == null || newDns.isNotEmpty()) && newDns.split('.').let { parts -> parts.size != 4 ||
                                parts.any { part -> part.toIntOrNull()?.let { it !in 0..255 || it.toString() != part } != false } })
                                throw AdministrationError("invalid_dns_server")
                            val fields = JSONObject()
                            if (newDns != original.getString("dns_server")) fields.put("dns_server", newDns)
                            if (log != original.getString("log_level")) fields.put("log_level", log)
                            val owner = access.route ?: legacy ?: throw AdministrationError("admin_route_changed")
                            if (latestAccess.route != access.route || latestAccess.legacySsh != legacy || !liveRoute(owner))
                                throw AdministrationError("admin_route_changed")
                            if (legacy == null) {
                                val count = maxSessions.toIntOrNull()?.takeIf { it in 1..512 }
                                    ?: throw AdministrationError("invalid_limit")
                                if (count != original.getInt("max_sessions")) fields.put("max_sessions", count)
                            }
                            if (fields.length() == 0) return
                            val reply = if (legacy != null) {
                                fields.put("baseline", original.getString("legacy_baseline"))
                                legacy.connection.legacySettings(legacy.identity, fields) { liveRoute(legacy) && latestAccess.legacySsh == legacy }
                            } else controller.request("settings", "set", fields.put("revision", original.getLong("revision")), true, route = owner)
                            if (liveRoute(owner) && (latestAccess.route ?: latestAccess.legacySsh) == owner) {
                                applySettings(reply)
                                details = "Настройки применены и сохранены."
                            }
                        }
                        VpsButton(onClick = {
                            if (legacy == null) run { saveSettings() }
                            else confirmation = "Применить настройки и перезапустить службу MIGA? Сеансы прервутся." to suspend { saveSettings() }
                        }, enabled = !busy && dirty, primary = true) { Text("Сохранить") }
                    }
                    VpsButton({ leave { run { readSettings() } } }, enabled = !busy) {
                        Text("Обновить настройки")
                    }
                    if (details.isNotEmpty()) Text(details)
                }
                VpsHint("Лимит отдельного приглашения задаётся в разделе «Приглашения».")
            }
        }
    }
    confirmation?.let { (message, action) ->
        val caption = actionLabel
        fun dismiss() { confirmation = null; actionLabel = null }
        AlertDialog(onDismissRequest = ::dismiss, title = if (caption == null) null else { { Text("$caption?") } },
            text = { Text(message, modifier = Modifier.verticalScroll(rememberScrollState())) },
            confirmButton = { TextButton({
                dismiss()
                run {
                    val owner = access.route ?: access.legacySsh ?: throw AdministrationError("admin_route_changed")
                    if (latestAccess != access || !liveRoute(owner)) throw AdministrationError("admin_route_changed")
                    action()
                }
            }) { Text(caption ?: "Подтвердить") } },
            dismissButton = { TextButton(::dismiss) { Text("Отмена") } })
    }
    val router = config
    if (issued != null || router != null) {
        LaunchedEffect(router, access.bindingFailure) {
            if (router?.config != null && access.bindingFailure != null)
                router.discard(adminMessage(AdministrationError(access.bindingFailure)))
        }
        val coordinator = router?.let {
            RouterCoordinator(controller, AccessJournal(context.applicationContext, "router/${card.id}/${it.owner}/${it.route}"), it) {
                selectOwner(checkNotNull(it.binding), latestAccess)
            }
        }
        PackageActions(saved, false, model, issuedInvitation = issued, issuedForAdmin = issuedForAdmin,
            router = router, coordinator = coordinator, controller = controller, onFinish = {
                issued = null
                config = null
                if (router != null && form.router) run { form.devices = controller.accessRows(router.route) }
            })
    }
}

internal fun JSONObject.metric(key: String): String {
    val value = opt(key)
    return if ((value is Int || value is Long) && (value as Number).toLong() >= 0) value.toString() else "нет данных"
}

internal fun networkDiagnostics(network: JSONObject): String {
    fun label(key: String) = (network.opt(key) as? String)?.takeIf { it.isNotBlank() } ?: "нет данных"
    return "Интерфейс " + label("interface") + " · " + label("tun") +
        "\nОтправлено UDP · " + network.metric("udp_sent") + " · записано TUN · " + network.metric("tun_written") +
        "\nОшибки UDP (приём / отправка) · " + network.metric("udp_receive_errors") + " / " + network.metric("udp_send_errors") +
        "\nОшибки TUN (чтение / запись) · " + network.metric("tun_read_errors") + " / " + network.metric("tun_write_errors")
}

internal data class VpnOverview(val paused: Boolean, val version: String, val sessions: Int) {
    val command get() = if (paused) "Возобновить VPN" else "Остановить VPN"
    val description get() = (if (paused) "VPN приостановлен" else "VPN работает") +
        " · MIGA $version · сеансов MIGA $sessions"
}

internal fun vpnOverview(reply: JSONObject) = VpnOverview(reply.getBoolean("vpn_paused"),
    reply.optString("version", "—"), reply.getInt("sessions"))

internal class VpsStatus(private val controller: ProfileAdministration, private val showAccess: Boolean = false) {
    var value by mutableStateOf<VpnOverview?>(null)
        private set
    var counters by mutableStateOf<JSONObject?>(null)
        private set
    var busy by mutableStateOf(false)
        private set
    var message by mutableStateOf("")
        private set
    suspend fun refresh(action: String? = null) {
        if (busy) return
        busy = true
        message = ""
        try {
            if (action != null) controller.request("server", action, mutation = true)
            counters = null
            value = vpnOverview(controller.request("server", "status"))
            if (showAccess) counters = optionalAccess { controller.accessCommand("status", mutation = false) }
        } catch (e: CancellationException) { throw e }
        catch (e: Exception) { value = null; message = adminMessage(e) }
        finally { busy = false }
    }
}

internal enum class VpsSection { VPN, REMOVE }

@Composable
internal fun ServerActions(card: AdministrationCard, access: AdministrationAccess, model: MigaViewModel,
                           controller: ProfileAdministration, status: VpsStatus, section: VpsSection,
                           isCurrent: (AdministrationRoute) -> Boolean) {
    val current by rememberUpdatedState(isCurrent)
    val latestAccess by rememberUpdatedState(access)
    val scope = rememberCoroutineScope()
    var busy by remember { mutableStateOf(false) }
    val route = access.route ?: return
    var summary by remember(access.route) { mutableStateOf<String?>(null) }
    var title by remember(access.route) { mutableStateOf("") }
    val context = LocalContext.current
    val journal = remember { context.getSharedPreferences("admin_restarts", 0) }
    val restartKey = route.operationTarget.publicKey
    val legacyKeys = (card.grants.map { route.operationTarget.copy(host = it.address).cardId } + card.id).distinct()
    var previous by remember(restartKey, legacyKeys) {
        mutableStateOf(journal.getString(restartKey, null) ?: legacyKeys.firstNotNullOfOrNull { journal.getString(it, null) })
    }
    var restart by remember(access.route) { mutableStateOf(false) }
    fun inspect(label: String, action: suspend () -> String) {
        if (busy) return
        title = label
        busy = true
        scope.launch {
            try { summary = action() }
            catch (e: CancellationException) { throw e }
            catch (e: Exception) { summary = adminMessage(e) }
            finally { busy = false }
        }
    }
    if (section == VpsSection.VPN) {
        val overview = status.value
        var confirm by remember(access.route) { mutableStateOf<VpnOverview?>(null) }
        if (route !is AdministrationRoute.Ssh) {
            if (previous != null) VpsButton({
                inspect("Перезапуск MIGA") {
                    val saved = previous ?: throw AdministrationError("admin_route_changed")
                    val receipt = runCatching { JSONObject(saved) }.getOrNull()
                    if (receipt != null && receipt.getString("binding") != route.commandBinding)
                        throw AdministrationError("admin_retry_mismatch")
                    val original = receipt?.getString("instance") ?: saved
                    val reply = try {
                        kotlinx.coroutines.withTimeoutOrNull(20_000L) {
                            controller.request("server", "status", route = route)
                        }
                    } catch (error: CancellationException) {
                        // A cancelled request must not silence the still-open card.
                        if (kotlinx.coroutines.currentCoroutineContext()[kotlinx.coroutines.Job]?.isActive != true) throw error
                        null
                    } ?: throw AdministrationError("admin_response_unavailable")
                    if (!current(route) || latestAccess.route != route || previous != saved)
                        throw AdministrationError("admin_route_changed")
                    if (reply.optBoolean("running") && reply.getString("instance_id").isNotBlank() &&
                        reply.getString("instance_id") != original) {
                        val edit = journal.edit().remove(restartKey)
                        legacyKeys.filter { journal.getString(it, null) == saved }.forEach(edit::remove)
                        check(edit.commit())
                        previous = null
                        status.refresh()
                        "MIGA запущена с новым идентификатором процесса."
                    } else "Перезапуск не подтверждён. Проверьте состояние через SSH."
                }
            }, enabled = !busy) { Text("Получить результат") }
            else VpsButton({ restart = true }, enabled = !busy && access.restart) { Text("Перезапустить MIGA") }
        }
        if (access.vpnControl && overview != null) VpsButton({ confirm = overview },
            enabled = !busy && !status.busy, primary = overview.paused) {
            Text(overview.command, color = if (overview.paused) LocalContentColor.current else MaterialTheme.colorScheme.error)
        }
        confirm?.let { original ->
            AlertDialog(onDismissRequest = { confirm = null },
                title = { Text(original.command + "?") },
                text = { Text(if (original.paused) "VPN снова начнёт принимать подключения."
                    else "Трафик VPN приостановится, сеансы прервутся. Управление останется доступно.") },
                confirmButton = { TextButton(enabled = !status.busy && status.value == original,
                    onClick = {
                        confirm = null
                        if (latestAccess == access && current(route)) scope.launch {
                            status.refresh(if (original.paused) "start" else "pause")
                        }
                    }) { Text("Подтвердить") } },
                dismissButton = { TextButton({ confirm = null }, modifier = safeDialogFocus()) { Text("Отмена") } })
        }
    }
    if (section == VpsSection.REMOVE && route !is AdministrationRoute.Ssh) VariantPanel {
        VariantRow("Удаление с VPS", "Требуется подтверждение плана удаления")
        var plan by remember(access.route) { mutableStateOf<FullRemovalPlan?>(null) }
        VariantRow("Полностью удалить MIGA с VPS",
            if (access.removalPreview) "Показать план" else "Сервер не поддерживает план по приглашению. Подключитесь по SSH.",
            destructive = true, enabled = access.removalPreview && !busy && !model.removalBusy.value &&
                !model.administrationReadIncomplete(card.identity)) {
            val selected = access.route ?: return@VariantRow
            scope.launch {
                busy = true
                try {
                    plan = FullRemovalPlan.parse(controller.request("lifecycle", "preview", route = selected), card.address)
                } catch (e: CancellationException) { throw e }
                catch (e: Exception) { title = "План полного удаления"; summary = adminMessage(e) }
                finally { busy = false }
            }
        }
        plan?.let { selected ->
            var agreed by remember(selected) { mutableStateOf(false) }
            var reviewed by remember(selected) { mutableStateOf(false) }
            AlertDialog(onDismissRequest = { plan = null },
                title = { Text(if (reviewed) "Окончательно удалить MIGA с VPS?" else "План полного удаления") },
                text = { Column(Modifier.verticalScroll(rememberScrollState())) {
                    Text(card.name + " · " + selected.host)
                    Text("Будут удалены служба, ключи, настройки и приглашения. VPN-сеансы завершатся. Для новой установки потребуется SSH.")
                    Text("Приглашения ${selected.invitations} · архивы ${selected.backups}")
                    if (selected.site.isNotBlank()) Text("Сайт ${selected.site} будет отключён, данные сохранятся в архиве на VPS")
                    if (!access.removalReceipt) Text("Сервер не поддерживает подтверждение результата. Для выполнения подключитесь по SSH.")
                    else if (!reviewed) Row {
                        Checkbox(agreed, { agreed = it })
                        Text("Я понимаю, что удаление необратимо")
                    }
                } },
                confirmButton = {
                    if (access.removalReceipt) TextButton(enabled = agreed, onClick = {
                        if (!reviewed) reviewed = true
                        else {
                            if (latestAccess != access || !current(route) || model.administrationReadIncomplete(card.identity)) return@TextButton
                            plan = null
                            model.removeServer(card, selected, route) { current(route) }
                        }
                    }) { Text(if (reviewed) "Удалить MIGA" else "Продолжить") }
                },
                dismissButton = { TextButton({ plan = null }) { Text("Отмена") } })
        }
    }
    if (restart) AlertDialog(onDismissRequest = { restart = false }, title = { Text("Перезапустить MIGA?") },
        text = { Text("Сеансы прервутся. После подключения проверьте результат.") },
        confirmButton = { TextButton({
            restart = false
            inspect("Перезапуск MIGA") {
                if (latestAccess != access || !current(route) || previous != null)
                    throw AdministrationError("admin_route_changed")
                val instance = controller.request("server", "status", route = route).getString("instance_id")
                if (latestAccess != access || !current(route) || previous != null)
                    throw AdministrationError("admin_route_changed")
                val receipt = JSONObject().put("binding", route.commandBinding).put("instance", instance).toString()
                check(instance.isNotBlank() && journal.edit().putString(restartKey, receipt).commit())
                previous = receipt
                val reply = controller.request("server", "restart", mutation = true, route = route)
                check(reply.getBoolean("accepted") && reply.getString("instance_id") == instance)
                "Запрос принят. Подключитесь повторно и проверьте результат."
            }
        }) { Text("Подтвердить") } },
        dismissButton = { TextButton({ restart = false }) { Text("Отмена") } })
    summary?.let { value ->
        AlertDialog(onDismissRequest = { summary = null }, title = { Text(title) }, text = { Text(value) },
            confirmButton = { TextButton({ summary = null }) { Text("Закрыть") } })
    }
}

internal fun invitationExpiry(days: String, now: Long): Long {
    val count = days.toLongOrNull()?.takeIf { it in 1..((253402300799L - now) / 86400L) }
        ?: throw AdministrationError("invalid_expiry")
    return now + count * 86400L
}

internal fun vpnUpdateCommand(id: String, checksum: String? = null, channel: String = BuildConfig.UPDATE_CHANNEL): JSONObject {
    require(id.matches(Regex("[0-9a-f]{32}")))
    val fields = JSONObject().put("id", id)
    if (checksum != null) {
        require(checksum.matches(Regex("[0-9a-f]{64}")))
        require(channel == "stable" || channel == "qa")
        fields.put("sha256", checksum).put("channel", channel)
    }
    return fields
}

@Composable
internal fun VpnUpdate(cardId: String, controller: ProfileAdministration, refresh: suspend () -> Unit) {
    val context = LocalContext.current
    val journal = remember { context.getSharedPreferences("vpn_updates", 0) }
    var pending by remember(cardId) { mutableStateOf(journal.getString(cardId, null)) }
    var action by remember { mutableStateOf<String?>(null) }
    var note by remember { mutableStateOf("") }
    var busy by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    fun checkUpdate(start: Boolean) {
        if (busy) return
        busy = true
        scope.launch {
            try {
                val id = pending ?: UUID.randomUUID().toString().replace("-", "")
                if (start) {
                    check(pending == null)
                    val hash = serverBundleHash(context)
                    check(journal.edit().putString(cardId, id).commit())
                    pending = id
                    val first = controller.request("vpn", "update", vpnUpdateCommand(id, hash))
                    if (first.optString("state") == "failed") {
                        check(journal.edit().remove(cardId).commit())
                        pending = null
                        note = "Сервер отклонил установку. Проверьте состояние MIGA."
                        return@launch
                    }
                }
                repeat(6) {
                    val reply = controller.request("vpn", "update_status", vpnUpdateCommand(id))
                    when (reply.optString("state")) {
                        "succeeded", "failed" -> {
                            note = if (reply.getString("state") == "succeeded")
                                "Установка подтверждена. MIGA " + reply.optString("version")
                            else "Ошибка установки. Проверьте состояние MIGA."
                            check(journal.edit().remove(cardId).commit())
                            pending = null
                            refresh()
                            return@launch
                        }
                        "accepted", "running" -> {
                            note = "Сервер устанавливает MIGA. После перезапуска проверьте результат."
                            delay(2000)
                        }
                        else -> {
                            note = "Исход неизвестен. Проверьте результат после восстановления связи."
                            return@launch
                        }
                    }
                }
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) {
                note = if (pending == null) "Не удалось подготовить комплект MIGA."
                    else "Сервер не подтвердил результат. Повторно проверьте исход по сохранённому номеру."
            } finally { busy = false }
        }
    }
    if (pending != null) {
        VpsHint(pending.orEmpty())
        VpsButton({ checkUpdate(false) }, enabled = !busy) { Text("Проверить результат установки") }
    } else listOf("Обновить MIGA", "Переустановить с сохранением данных").forEach { label ->
        VpsButton({ action = label }, enabled = !busy) { Text(label) }
    }
    if (note.isNotEmpty()) VpsHint(note)
    action?.let { title ->
        AlertDialog(onDismissRequest = { action = null }, title = { Text("$title?") },
            text = { Text("Сервер проверит официальный комплект. Ключи, настройки и приглашения сохранятся. Сеансы прервутся.") },
            confirmButton = { TextButton({ action = null; checkUpdate(true) }) { Text("Подтвердить") } },
            dismissButton = { TextButton({ action = null }) { Text("Отмена") } })
    }
}

internal suspend fun serverBundleHash(context: Context) = withContext(Dispatchers.IO) {
    context.assets.open("vpn-server/server-bundle.dat").use { archive ->
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(65536)
        while (true) {
            val size = archive.read(buffer)
            if (size < 0) break
            digest.update(buffer, 0, size)
        }
        val actual = digest.digest().joinToString("") { "%02x".format(it) }
        val expected = context.assets.open("vpn-server/SHA256SUMS").bufferedReader().use { it.readText().trimEnd() }
        check(expected == "$actual  miga-server-linux-x86_64.tar.gz") { "Хеш комплекта MIGA не совпал" }
        actual
    }
}
