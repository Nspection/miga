package org.miga.android

import android.content.Context
import android.net.Uri
import android.os.ParcelFileDescriptor
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.*
import org.json.JSONObject
import java.util.Base64
import java.util.UUID

internal fun validateRouter(text: String, protocol: String, host: String, port: Int, address: String) {
    require(protocol == "awg2" || protocol == "awg31")
    require(port in 1..65535 && text.length <= 16384)
    for (ip in listOf(host, address)) {
        val parts = ip.split('.')
        require(parts.size == 4 && parts.all { it.toIntOrNull() in 0..255 && it.toInt().toString() == it })
    }
    val lines = text.lineSequence().map(String::trim).filter(String::isNotEmpty).toList()
    require(lines.first() == "[Interface]")
    val peer = lines.indexOf("[Peer]")
    fun fields(lines: List<String>): Map<String, String> = lines.associate {
        require('=' in it)
        it.substringBefore('=').trim() to it.substringAfter('=').trim()
    }.also { require(it.size == lines.size) }
    val local = fields(lines.subList(1, peer))
    val remote = fields(lines.drop(peer + 1))
    val numeric = setOf("Jc","Jmin","Jmax","S1","S2","S3","S4","H1","H2","H3","H4")
    require(local.keys == numeric + setOf("PrivateKey","Address","DNS","MTU") +
        (if (protocol == "awg31") setOf("HeaderProtectionKey") else emptySet()))
    require(remote.keys == setOf("PublicKey","AllowedIPs","Endpoint","PersistentKeepalive"))
    val expected = listOf(4, 40, 80, 32, 24, 16, 12) +
        if (protocol == "awg31") listOf(1, 2, 3, 4) else listOf(101101, 202202, 303303, 404404)
    require(numeric.zip(expected).all { (key, value) -> local[key] == value.toString() })
    require(local["Address"] == "$address/32" && local["DNS"] == "1.1.1.1" && local["MTU"] == "1280")
    require(remote["Endpoint"] == "$host:$port" && remote["AllowedIPs"] == "0.0.0.0/0" &&
        remote["PersistentKeepalive"] == "25")
    for (key in listOfNotNull(local["PrivateKey"], remote["PublicKey"], local["HeaderProtectionKey"])) {
        val bytes = Base64.getDecoder().decode(key)
        require(bytes.size == 32 && bytes.any { it.toInt() != 0 } && Base64.getEncoder().encodeToString(bytes) == key)
    }
}

internal fun JSONObject.deviceLabel() =
    (if (optString("kind") == "router") "Роутер" else "Приложение") +
        " · " + getString("name") + " · " + getString("address") + " · ID " + getString("id")

internal fun JSONObject.awgCount(): String {
    val limit = when {
        optString("limit_mode") == "shared" || (!isTransit && metric("limit") == "0" && isNull("limit_mode")) -> "общий"
        has("effective_limit") && !isNull("effective_limit") -> metric("effective_limit")
        else -> metric("limit").let { if (it == "0") "Нет данных" else it }
    }
    val active = metric("active").takeUnless { it == "нет данных" }
    val reason = if (active != null) "" else if (has("error")) " · ошибка службы" else " · статистика недоступна"
    return (if (isTransit) "Транзитных " else "Сеансов ") + (active ?: "Нет данных") + " / $limit$reason"
}

private fun writeNewProfile(context: Context, uri: Uri, text: String) {
    require(uri.scheme == "content")
    // ACTION_CREATE_DOCUMENT allocates a new document. Never open a provider in truncating mode.
    val descriptor = checkNotNull(context.contentResolver.openFileDescriptor(uri, "rw"))
    ParcelFileDescriptor.AutoCloseOutputStream(descriptor).use {
        check(descriptor.statSize == 0L)
        it.write(text.encodeToByteArray())
        it.flush()
        it.fd.sync()
    }
}

private enum class Output { FILE, TEXT, QR, COPY, REFRESH }

internal class RouterExport(
    val route: String, val protocol: String, val host: String, val owner: String, val name: String,
    val via: String?, val old: String? = null, val title: String = "", val initialPort: Int? = null,
    val targetLabel: String = host, val mirrorLabel: String? = via,
    val binding: RouterAdminBinding? = null
) {
    val routeLabel get() = if (via == null) "Напрямую · $targetLabel" else "$mirrorLabel → $targetLabel"
    var previousKey by mutableStateOf("")
    var selected by mutableStateOf(false)
    var closing by mutableStateOf(false)
    var revoke by mutableStateOf(false)
    var busy by mutableStateOf(false)
    var saved by mutableStateOf(false)
    var message by mutableStateOf("")
    var warning by mutableStateOf("")
    var config by mutableStateOf<String?>(null)
    var device by mutableStateOf<JSONObject?>(null)
    var lost by mutableStateOf(false)
    var terminal by mutableStateOf(false)
    var generation by mutableIntStateOf(0)
    var picker by mutableStateOf<String?>(null)
    fun accepts(token: Int) = selected && !closing && !terminal && generation == token

    var port = 0
    var pending by mutableStateOf(false)
    var recovery by mutableStateOf(false)
    var legacyUnknown by mutableStateOf(false)
    fun hide() { generation++ }
    fun discard(reason: String) {
        config = null
        terminal = true
        warning = ""
        picker = null
        revoke = false
        message = reason
        closing = false
        hide()
    }
}

private fun randomId() = UUID.randomUUID().toString().replace("-", "")

internal class RouterCoordinator(
    private val state: RouterExport,
    private val owner: () -> String?,
    private val readAttempt: () -> JSONObject?,
    private val writeAttempt: (JSONObject?) -> Unit,
    private val request: suspend (String, JSONObject, UUID?) -> JSONObject
) {
    constructor(controller: ProfileAdministration, journal: AccessJournal, state: RouterExport, owner: () -> String?) :
        this(state, owner, journal::load, { if (it == null) journal.clear() else journal.save(it) },
            { op, args, id -> controller.accessCommand(op, args, id != null, id) })

    private suspend fun rows(route: String? = null) =
        readAccessPages(route) { op, args -> command(op, args) }

    fun sameOwner() = runCatching { owner() == state.owner }.getOrDefault(false)
    private fun requireOwner() {
        val current = owner() ?: throw AdministrationError("admin_route_unavailable")
        if (current != state.owner) throw AdministrationError("admin_route_changed")
    }
    private fun checkDenials(revoked: Set<RevokedAccess>) {
        if (state.config == null) return
        val id = state.device?.getString("id") ?: return
        if (RevokedAccess(state.route, id) in revoked) throw AdministrationError("device_revoked")
        if (RevokedAccess(state.route) in revoked) throw AdministrationError("client_revoked")
    }

    private suspend fun command(op: String, args: JSONObject = JSONObject()): JSONObject {
        requireOwner()
        val response = try { request(op, args, null) }
        catch (failure: AdministrationTransportLost) {
            if (state.config != null) {
                failure.denial?.let { throw AdministrationError(it) }
                checkDenials(failure.revoked)
            }
            throw failure
        }
        // Consume a matching revocation before checking the connection again or
        // requesting the next page. Positive results still require a complete read.
        if (state.config != null) checkDenials(revokedAccess(op, args, response))
        requireOwner()
        return response
    }
    suspend fun confirmManualReview() {
        check(state.legacyUnknown)
        clear()
    }

    suspend fun finish() {
        if (state.config != null || state.terminal) clear()
        state.config = null
    }
    private suspend fun clear() {
        withContext(Dispatchers.IO) { writeAttempt(null) }
        state.pending = false
    }
    private suspend fun remember(value: JSONObject) {
        withContext(Dispatchers.IO) { writeAttempt(value) }
        state.pending = true
    }

    private fun verifiedDevice(devices: List<JSONObject>, id: String, revoked: Boolean): JSONObject {
        val row = devices.singleOrNull { it.opt("id") == id }
        val actual = when (row?.opt("revoked")) {
            true, 1 -> true
            false, 0 -> false
            else -> null
        }
        if (row == null || row.opt("kind") != "router" || actual != revoked)
            throw AdministrationError("router_state_conflict")
        return row
    }

    private fun verifyPrevious(devices: List<JSONObject>, id: String, revoked: Boolean) {
        verifiedDevice(devices, id, revoked)
        state.previousKey = if (revoked) "Прежний ключ отозван · ID $id."
            else "Прежний ключ не отозван · ID $id."
    }

    suspend fun prepare() = with(state) {
        if (config != null || terminal || lost) return
        val previous = withContext(Dispatchers.IO) { readAttempt() }
        if (previous != null) {
            pending = true
            val args = previous.getJSONObject("params")
            val operation = previous.getString("operation")
            check(args.getString("id") == route && operation in setOf("router", "reissue"))
            // Only reject names which Linux could never have committed. A stricter
            // client-side validation rule is not proof that a request failed.
            if (operation == "router") {
                val original = args.get("name") as String
                if (original.encodeToByteArray().size > 256 || '\u0000' in original || original.isEmpty()) {
                    clear()
                    discard("Сервер не мог принять прежнее имя. Закройте окно и исправьте имя устройства в карточке.")
                    return
                }
            }
            if (!previous.flag("modern")) {
                message = "Сервер не поддерживает сверку. Проверьте ID устройства в карточке. Операция " + previous.getString("request")
                lost = true
                legacyUnknown = true
                return
            }
            val query = JSONObject(args.toString()).put("operation", operation)
                .put("request", previous.getString("request"))
            val reply = command("router_status", query)
            check(reply.getString("id") == route)
            val result = reply.getString("state")
            check(result in setOf("issued", "revoked", "absent"))
            val replaced = if (operation == "reissue") args.getString("device_id") else null
            val devices = if (result != "absent" || replaced != null) rows(route) else emptyList()
            if (replaced != null) {
                val revoked = reply.opt("old_revoked") as? Boolean
                if (reply.opt("old_device_id") != replaced || revoked == null ||
                    result != "absent" && !revoked || reply.opt("device_id") == replaced)
                    throw AdministrationError("router_state_conflict")
                verifyPrevious(devices, replaced, revoked)
            }
            if (result == "absent") {
                clear()
                if (replaced == null) message = "Выдача не выполнена. Повторите действие."
                else discard("Перевыпуск не выполнен. Проверьте устройство в карточке.")
                return
            }
            check(reply.getString("kind") == "router" && reply.getString("protocol") == protocol &&
                reply.getString("entry_ip") == host)
            val id = reply.getString("device_id")
            val confirmed = verifiedDevice(devices, id, result == "revoked")
            check(confirmed.getString("address") == reply.getString("address"))
            device = confirmed
            if (result == "revoked") discard("Устройство отозвано.")
            else {
                lost = true
                message = "Копия ключа недоступна. Для получения новой копии подтвердите перевыпуск этого ID в карточке устройства."
            }
            clear()
            return
        }
        if (recovery || pending) { recovery = false; pending = false; return }
        if (old == null && invitationNameError(name) != null) throw AdministrationError("invalid_router_name")
        val status = command("status")
        val modern = status.flag("export_v1")
        val row = rows().single { !it.isTransit && it.getString("id") == route }
        check(row.getString("protocol") == protocol && row.opt("mirror_ip") as? String == via)
        if (row.flag("revoked") || !row.flag("issued")) throw AdministrationError("device_revoked")
        if (status.flag("paused") || row.flag("disabled")) throw AdministrationError("vpn_paused")
        if (row.optLong("expires_at") in 1..status.getLong("server_time")) throw AdministrationError("expired")
        if (modern) check(row.getString("entry_ip") == host)
        requireOwner()
        if (old != null) verifiedDevice(rows(route), old, false)
        port = when {
            modern -> row.getInt("entry_port")
            via == null -> command("ports").getInt(protocol)
            else -> initialPort ?: throw AdministrationError("recovery_required")
        }
        check(port in 1..65535)
        val operation = if (old == null) "router" else "reissue"
        val args = JSONObject().put("id", route)
        if (old == null) args.put("name", name) else args.put("device_id", old)
        if (modern) args.put("initiator", randomId())
        val id = UUID.randomUUID()
        val attempt = JSONObject().put("modern", modern).put("operation", operation)
            .put("request", id.toString().replace("-", "")).put("params", args)
        remember(attempt)
        requireOwner()
        val reply = try { request(operation, args, id) }
        catch (failure: AdministrationError) {
            if (failure.code in setOf("address_unavailable","permission_denied","awg_address_limit","address_limit","awg_ip_limit",
                    "awg_slot_limit","server_limit","mirror_limit","invitation_limit","expired","vpn_paused",
                    "device_revoked","response_too_large","router_required","awg_unavailable","route_limit")) clear()
            throw failure
        }
        requireOwner()
        val did = reply.getString("device_id")
        check(did.matches(Regex("[a-f0-9]{32}")) && old != did)
        if (modern) check(reply.getString("id") == route && reply.getString("protocol") == protocol &&
            reply.getString("entry_ip") == host && reply.getInt("entry_port") == port)
        val text = reply.getString("config")
        val devices = if (!modern || old != null) rows(route) else null
        val confirmed = devices?.let { verifiedDevice(it, did, false) }
        val address = if (modern) reply.getString("address") else checkNotNull(confirmed).getString("address")
        if (confirmed != null) check(confirmed.getString("address") == address)
        if (old != null) verifyPrevious(checkNotNull(devices), old, true)
        validateRouter(text, protocol, host, port, address)
        device = confirmed ?: JSONObject().put("kind", "router").put("name", name).put("id", did).put("address", address)
        config = text
        pending = false
    }

    suspend fun checkCopy() = with(state) {
        if (terminal) return
        val d = checkNotNull(device)
        val id = d.getString("id")
        validateRouter(checkNotNull(config), protocol, host, port, d.getString("address"))
        warning = ""
        try {
            requireOwner()
            val current = rows(route).singleOrNull { it.getString("id") == id }
            if (current == null || current.flag("revoked") || current.getString("kind") != "router" ||
                current.getString("address") != d.getString("address")) {
                discard("Устройство отозвано или заменено. Прежняя копия недоступна.")
                return
            }
            requireOwner()
            val row = rows().singleOrNull { !it.isTransit && it.getString("id") == route }
            requireOwner()
            if (row == null || row.flag("revoked")) { discard("Приглашение отозвано."); return }
            val actual = if (row.has("entry_port")) row.optInt("entry_port", -1)
                else if (via == null) command("ports").getInt(protocol) else initialPort
            if (actual != port || row.optString("entry_ip", host) != host || row.getString("protocol") != protocol) {
                discard("Порт или маршрут изменился. Перевыпустите профиль в карточке устройства.")
                return
            }
            val status = command("status")
            if (row.optLong("expires_at") in 1..status.getLong("server_time")) {
                discard("Срок истёк. Создайте новое приглашение.")
                return
            }
            if (row.flag("disabled") || status.flag("paused")) warning = "Приглашение временно отключено."
        } catch (e: CancellationException) { throw e }
        catch (e: Exception) {
            val code = (e as? AdministrationError)?.code
            // Re-read local credentials even after a transport error. The user or another
            // administrator may have changed the binding while the request was in flight.
            val currentOwner = try { owner() }
            catch (failure: AdministrationError) { discard(adminMessage(failure)); return }
            catch (_: Exception) { discard("Не удалось подтвердить привязку канала управления."); return }
            val lostSelection = (e as? AdministrationPreflightError)?.staleSelection == true && currentOwner == null
            when {
                currentOwner != null && currentOwner != state.owner ->
                    discard("Канал управления изменился. Проверьте устройство в карточке.")
                lostSelection || e is AdministrationTransportLost ->
                    warning = "Нет связи с сервером. Актуальность конфигурации не проверена"
                code == "identity_changed" || e is VpsAccess.HostKeyChanged ->
                    discard("Ключ сервера изменился. Проверьте VPS.")
                code == "admin_route_changed" || code == "identity_unavailable" ->
                    discard("Не удалось подтвердить привязку канала управления. Проверьте VPS.")
                code in setOf("device_revoked","route_not_found","client_revoked","permission_denied") ->
                    discard(adminMessage(e))
                e is java.io.IOException || e is com.jcraft.jsch.JSchException ||
                    code in setOf("admin_route_unavailable","admin_timeout","admin_connection_unavailable",
                        "admin_socket_unavailable","admin_send_failed","operation_outcome_unknown",
                        "session_not_ready","server_unavailable","server_not_running","admin_response_unavailable") ->
                    warning = "Нет связи с сервером. Актуальность конфигурации не проверена"
                else -> discard("Не удалось проверить данные профиля. Проверьте устройство в карточке.")
            }
        }
    }
}

@Composable
internal fun RouterPane(state: RouterExport, coordinator: RouterCoordinator, controller: ProfileAdministration,
                        finish: () -> Unit) = with(state) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var output by remember(generation) { mutableStateOf<Output?>(null) }
    var ticket by androidx.compose.runtime.saveable.rememberSaveable { mutableStateOf<String?>(null) }
    fun performRouterAction(action: suspend () -> Unit) {
        if (busy || picker != null || terminal) return
        busy = true
        message = ""
        scope.launch {
            try { action() }
            catch (e: CancellationException) { throw e }
            catch (e: Exception) {
                message = if (e is AdministrationError) adminMessage(e)
                    else "Не удалось проверить выдачу. Повторите действие для сверки или откройте список устройств."
            } finally { busy = false }
        }
    }
    val file = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
        if (ticket != null && ticket == picker) {
            ticket = null
            picker = null
            if (uri != null && selected && config != null) performRouterAction {
                coordinator.checkCopy()
                val text = config ?: return@performRouterAction
                try {
                    withContext(Dispatchers.IO) { writeNewProfile(context, uri, text) }
                    saved = true
                    message = "Файл сохранён."
                } catch (e: CancellationException) { throw e }
                catch (_: Exception) { message = "Запись не подтверждена. Новый файл может быть неполным. Выберите другое имя или место." }
            }
        }
    }
    fun act(type: Output) {
        val token = generation
        performRouterAction {
            if (config == null) coordinator.prepare()
            if (config == null || !accepts(token)) return@performRouterAction
            coordinator.checkCopy()
            val text = config ?: return@performRouterAction
            if (!accepts(token)) return@performRouterAction
            when (type) {
                Output.FILE -> {
                    ticket = randomId()
                    picker = ticket
                    try { file.launch("Keenetic.conf") }
                    catch (_: Exception) { ticket = null; picker = null; message = "Не удалось открыть выбор файла." }
                }
                Output.COPY -> message = try {
                    copyInvitationToClipboard(context, text)
                    "Скопировано."
                } catch (_: Exception) { "Буфер недоступен. Сохраните файл или откройте QR-код." }
                Output.REFRESH -> Unit
                else -> output = type
            }
        }
    }
    LaunchedEffect(state, selected) {
        if (selected && recovery && !busy) performRouterAction {
            coordinator.prepare()
            recovery = false
        }
    }
    LaunchedEffect(state, selected, terminal) {
        while (selected && !terminal) {
            delay(15000)
            if (!busy && picker == null && config != null && !closing && !revoke) {
                busy = true
                try { coordinator.checkCopy() } finally { busy = false }
            }
        }
    }
    if (!selected && !closing) return@with
    val enabled = !busy && picker == null
    val full = Modifier.fillMaxWidth().heightIn(min = 48.dp)
    if (closing) {
        VpsTitle("Сохранить профиль?")
        device?.let { VpsHint(it.deviceLabel()) }
        VpsWarning("После закрытия копия ключа будет недоступна. Устройство останется активным. Показ QR и копирование не подтверждают импорт.")
        VpsButton({ selected = true; closing = false; act(Output.FILE) }, enabled, full, true) { Text("Сохранить .conf") }
        VpsButton({ closing = false }, enabled, full) { Text("Вернуться") }
        VpsButton(finish, enabled, full) { Text("Копия уже получена") }
        VpsButton(finish, enabled, full) { Text("Закрыть без сохранения") }
        VpsButton({ revoke = true }, enabled, full) { Text("Отозвать устройство") }
    } else {
        VpsHint(listOf(title, protocolTitle(protocol), routeLabel)
            .filter(String::isNotEmpty).joinToString(" · "))
        VpsTitle("$name · для роутера или клиента AmneziaWG")
        VpsWarning("Профиль содержит закрытый ключ. Все форматы дают один доступ. Подключив MIGA и роутер одновременно, вы займёте два места.")
        device?.let { VpsHint(it.deviceLabel()) }
        if (!terminal && !lost && pending) {
            VpsButton({ performRouterAction { coordinator.prepare() } }, enabled, full, true) { Text("Сверить результат") }
        } else if (!terminal && !lost) {
            VpsButton({ act(Output.FILE) }, enabled, full, true) { Text("Сохранить .conf") }
            VpsButton({ act(Output.TEXT) }, enabled, full) { Text("Показать и скопировать текст") }
            VpsButton({ act(Output.QR) }, enabled, full) { Text("Показать QR-код") }
        }
        if (legacyUnknown) VpsButton({ performRouterAction { coordinator.confirmManualReview(); finish() } }, enabled, full) {
            Text("Устройства сверены вручную")
        }
        if (previousKey.isNotEmpty()) VpsHint(previousKey)
        if (busy) VpsHint("Проверяем выдачу…")
        if (warning.isNotEmpty()) VpsWarning(warning)
        if (message.isNotEmpty()) VpsHint(message)
        config?.let { text ->
            when (output) {
                Output.TEXT -> {
                    Text(text)
                    VpsWarning("Буфер помечается как конфиденциальный. Некоторые версии Android и клавиатуры могут сохранить копию.")
                    VpsButton({ act(Output.COPY) }, enabled, full) { Text("Копировать") }
                }
                Output.QR -> {
                    val bitmap = remember(text) { runCatching { invitationQrBitmap(text) }.getOrNull() }
                    if (bitmap == null) VpsWarning("Конфигурация не помещается в QR. Сохраните файл или скопируйте текст.")
                    else Image(bitmap.asImageBitmap(), "QR-код AmneziaWG", Modifier.fillMaxWidth().aspectRatio(1f))
                }
                else -> Unit
            }
            VpsHint("На Keenetic импортируйте .conf в разделе VPN-подключений. Правила MIGA не переносятся.")
            VpsButton({ act(Output.REFRESH) }, enabled, full) { Text("Обновить состояние") }
        }
    }
    if (revoke) device?.let { d ->
        AlertDialog(onDismissRequest = { revoke = false }, title = { Text("Отозвать устройство?") },
            text = { Text(d.deviceLabel()) }, dismissButton = { TextButton({ revoke = false }) { Text("Отмена") } },
            confirmButton = { TextButton({
                revoke = false
                closing = false
                selected = true
                performRouterAction {
                    try {
                        check(coordinator.sameOwner())
                        controller.accessCommand("revoke_device", JSONObject().put("id", route).put("device_id", d.getString("id")))
                        discard("Устройство отозвано.")
                    } catch (e: CancellationException) { throw e }
                    catch (failure: Exception) {
                        val lost = failure as? AdministrationTransportLost
                        when {
                            lost?.denial != null -> discard(adminMessage(AdministrationError(lost.denial)))
                            lost == null && failure is AdministrationError && failure.code in setOf(
                                "device_revoked", "device_not_found", "client_revoked", "route_not_found",
                                "permission_denied", "identity_changed", "identity_unavailable", "session_changed"
                            ) -> discard(adminMessage(failure))
                            else -> {
                                coordinator.checkCopy()
                                if (!terminal) message = "Отзыв не подтверждён. Обновите состояние."
                            }
                        }
                    }
                }
            }, enabled = enabled) { Text("Отозвать") } })
    }
}
