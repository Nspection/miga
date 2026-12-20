package org.miga.android

import android.content.Context
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.*
import org.json.JSONObject
import java.util.UUID

internal suspend fun ProfileAdministration.accessCommand(op: String, params: JSONObject = JSONObject(),
                                                        mutation: Boolean = true, operationId: UUID? = null) =
    request("access", op, JSONObject().put("params", params), mutation, operationId = operationId)

internal suspend fun ProfileAdministration.accessRows(id: String? = null) =
    readAccessPages(id) { op, params -> accessCommand(op, params, false) }

internal suspend fun readAccessPages(id: String?, fetch: suspend (String, JSONObject) -> JSONObject): List<JSONObject> {
    val rows = mutableListOf<JSONObject>()
    val params = JSONObject().put("id", id)
    val cursors = mutableSetOf<String>()
    do {
        val result = fetch(if (id == null) "list" else "devices", params)
        val records = result.getJSONArray("rows")
        repeat(records.length()) { rows.add(records.getJSONObject(it)) }
        if (result.isNull("next")) break
        val next = result.getString("next")
        check(cursors.size < 512 && next.isNotBlank() && cursors.add(next))
        params.put("after", next)
    } while (true)
    return rows
}

internal class AccessDraft {
    var issuedAt: Long? = null
    var expanded by mutableStateOf(false)
    var protocol by mutableStateOf("miga")
    var mirror by mutableStateOf<String?>(null)
    var timed by mutableStateOf(false)
    var changed by mutableStateOf(false)
    var attempt by mutableStateOf<JSONObject?>(null)
    var devices by mutableStateOf<List<JSONObject>?>(null)
    var router by mutableStateOf(false)
    var deviceName by mutableStateOf("Keenetic")
}

internal suspend fun issueAccess(context: Context, controller: ProfileAdministration,
                                model: MigaViewModel, mirror: AdministrationCard?, fields: JSONObject,
                                form: AccessDraft, journal: AccessJournal, days: String, status: JSONObject,
                                begin: () -> Unit, rememberAttempt: (JSONObject?) -> Unit): JSONObject {
    fields.remove("one_time")
    fields.put("protocol", form.protocol)
    if (form.mirror != mirror?.id) throw AdministrationError("entry_incompatible")
    if (mirror != null) fields.put("mirror_ip", mirror.address)

    suspend fun issue(entry: ProfileAdministration?): JSONObject {
        val previous = withContext(Dispatchers.IO) { journal.load() }
        if (previous?.getString("id") != form.attempt?.getString("id"))
            throw AdministrationError("access_incomplete")
        val attempt = previous ?: JSONObject().put("id", UUID.randomUUID().toString())
            .put("params", fields).put("mirror", mirror?.id).put("days", days)
        val operation = UUID.fromString(attempt.getString("id"))
        val id = operation.toString().replace("-", "")
        val params = attempt.getJSONObject("params")
        if (params.opt("mirror_ip") != mirror?.address) throw AdministrationError("entry_incompatible")
        if (previous != null && status.flag("recovery_v1")) {
            val current = controller.accessCommand("inspect", JSONObject().put("id", id), false)
            if (current.flag("found") && (current.flag("revoked") || current.flag("issued"))) {
                withContext(Dispatchers.IO) { journal.clear() }
                form.attempt = null
                rememberAttempt(null)
                throw AdministrationError(if (current.flag("revoked")) "client_revoked" else "access_lost")
            }
        }
        currentCoroutineContext().ensureActive()
        begin()
        if (previous == null) withContext(Dispatchers.IO) { journal.save(attempt) }
        form.attempt = attempt
        rememberAttempt(attempt)
        val offer = controller.accessCommand("create", params, operationId = operation)
        if (entry == null) return offer
        check(offer.getString("route_id") == id)
        fun phase(key: String) = UUID.nameUUIDFromBytes("$id/$key".encodeToByteArray())
        val reserved = entry.accessCommand("reserve", offer, operationId = phase("reserve"))
        check(reserved.getString("entry_ip") == mirror?.address && reserved.getString("route_id") == id)
        return controller.accessCommand("commit", reserved, operationId = phase("commit"))
    }
    if (mirror == null) return issue(null)
    return withEntry(context, model, mirror) { entry ->
        val remote = entry.accessCommand("status", mutation = false)
        val limit = fields.getLong("limit").takeIf { it > 0 } ?: status.getLong("max_sessions")
        checkAccessStatus(remote, limit, true)
        if (kotlin.math.abs(remote.getLong("server_time") - status.getLong("server_time")) > 300)
            throw AdministrationError("clock_skew")
        issue(entry)
    }
}

internal suspend fun withEntry(context: Context, model: MigaViewModel, mirror: AdministrationCard,
                               action: suspend (ProfileAdministration) -> JSONObject): JSONObject {
    val identity = checkNotNull(mirror.identity)
    suspend fun issue(route: AdministrationRoute, valid: () -> Boolean): JSONObject {
        val caps = route.request(UUID.randomUUID(), JSONObject().put("operation", "capabilities"), valid)
        if (!caps.optBoolean("access_v1") || caps.optInt("management") != 1)
            throw AdministrationError("entry_incompatible")
        val access = AdministrationAccess(route = route)
        val entry = ProfileAdministration(model.adminOperations(mirror.id), { access }) { valid() }
        return action(entry)
    }
    val grant = mirror.grants.firstOrNull { !it.awg && !it.pinned && !it.requiresInvitation }
    var entered = false
    if (grant != null) try {
        return model.withEntryGrant(grant, identity) { route, valid ->
            entered = true
            issue(route, valid)
        }
    } catch (failure: CancellationException) { throw failure }
    catch (failure: Exception) {
        if (entered || mirror.ssh.none { it.confirmedIdentity == identity && it.credentialRef != null }) throw failure
    }
    val endpoint = mirror.ssh.firstOrNull { it.confirmedIdentity == identity && it.credentialRef != null }
        ?: throw AdministrationError("entry_incompatible")
    val password = withContext(Dispatchers.IO) {
        ProtectedFiles(context, "vps-ssh", "miga_vps_ssh_v1")
            .read(checkNotNull(endpoint.credentialRef), endpoint.credentialContext(endpoint.pin))
    }
    val connection = VpsAccess.connect(endpoint.host, endpoint.port, endpoint.user, endpoint.pin,
        password, endpoint.readMirror(context)) {}
    try {
        return issue(AdministrationRoute.Ssh(endpoint, connection, identity)) {
            connection.connected && connection.identity == identity
        }
    } finally { connection.close() }
}

@Composable
internal fun RouterConfig(config: String, close: () -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var message by remember { mutableStateOf("") }
    var qr by remember { mutableStateOf(false) }
    val file = rememberLauncherForActivityResult(ActivityResultContracts.CreateDocument("application/octet-stream")) { uri ->
        if (uri != null) scope.launch {
            message = try {
                withContext(Dispatchers.IO) {
                    checkNotNull(context.contentResolver.openOutputStream(uri, "wt")).use { it.write(config.toByteArray()) }
                }
                "Файл сохранён."
            } catch (_: Exception) { "Не удалось сохранить файл." }
        }
    }
    AlertDialog(onDismissRequest = close, title = { Text("Роутер / AmneziaWG") },
        properties = androidx.compose.ui.window.DialogProperties(securePolicy = androidx.compose.ui.window.SecureFlagPolicy.SecureOn),
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                VpsWarning("Конфигурация содержит закрытый ключ. Сохраните её сейчас и не передавайте другим. После закрытия потребуется перевыпуск.")
                VpsButton({ file.launch("miga.conf") }) { Text("Сохранить .conf") }
                VpsButton({
                    val clip = android.content.ClipData.newPlainText("AmneziaWG", config)
                    clip.description.extras = android.os.PersistableBundle().apply {
                        putBoolean("android.content.extra.IS_SENSITIVE", true)
                    }
                    context.getSystemService(android.content.ClipboardManager::class.java).setPrimaryClip(clip)
                    message = "Скопировано."
                }) { Text("Копировать текст") }
                VpsButton({ qr = !qr }) { Text("QR-код") }
                if (qr) {
                    val image = remember(config) { runCatching { invitationQrBitmap(config) }.getOrNull() }
                    if (image == null) VpsWarning("Конфигурация не помещается в QR. Сохраните файл или скопируйте текст.")
                    else Image(image.asImageBitmap(), "QR-код", Modifier.fillMaxWidth().aspectRatio(1f))
                }
                if (message.isNotEmpty()) VpsHint(message)
                VpsHint("На Keenetic импортируйте .conf в разделе VPN-подключений и назначьте подключение нужным устройствам в политиках доступа. Правила MIGA не переносятся.")
            }
        }, confirmButton = { TextButton(close) { Text("Закрыть") } })
}

internal data class AwgPorts(val v2: Int, val v31: Int) {
    init {
        if (v2 !in 1..65535 || v31 !in 1..65535 || v2 == v31) throw AdministrationError("invalid_port")
    }
    fun params(before: AwgPorts? = null): JSONObject = JSONObject().put("awg2", v2).put("awg31", v31).apply {
        if (before != null) put("expected_awg2", before.v2).put("expected_awg31", before.v31)
    }
    companion object {
        fun read(reply: JSONObject) = AwgPorts(reply.getInt("awg2"), reply.getInt("awg31"))
    }
}

internal val JSONObject.isTransit get() = !isNull("target_ip")

internal data class TransitInvitation(val title: String, val description: String)

internal fun JSONObject.transitInvitation(now: Long): TransitInvitation? {
    if (!isTransit) return null
    val status = when {
        flag("revoked") -> "Транзит закрыт. Ждём подтверждения второго сервера."
        optInt("disabled") != 0 || optBoolean("disabled") -> "Отключено"
        optLong("expires_at") in 1..now -> "Срок истёк"
        !optBoolean("issued", true) -> "Настройка не завершена"
        else -> "Действует"
    }
    val active = metric("active").replaceFirstChar { it.uppercaseChar() }
    val protocol = protocolTitle(getString("protocol"))
    return TransitInvitation(getString("name") + " — Зеркало " + getString("target_ip"),
        "$status · $protocol\nПодключено $active / " + metric("limit"))
}

internal fun JSONObject.isOwnAccess(client: String?): Boolean =
    !isTransit && client != null && (optString("id") == client || optString("client_id") == client)

internal fun List<JSONObject>.sessionClient(id: String): JSONObject? =
    firstOrNull { !it.isTransit && (it.opt("client_id") as? String ?: it.optString("id")) == id }

internal fun mergeAccessRows(clients: List<JSONObject>, routes: List<JSONObject>): List<JSONObject> {
    val rows = clients.toMutableList()
    val index = clients.mapIndexed { position, client -> client.getString("id") to position }.toMap()
    for (route in routes) {
        val position = if (route.isTransit) null else (route.opt("client_id") as? String)?.let { index[it] }
        if (position == null) rows.add(route)
        else {
            val client = clients[position]
            val merged = JSONObject(client.toString())
            for (key in route.keys()) {
                if (key == "role" && client.has(key)) continue
                merged.put(key, route.get(key))
            }
            rows[position] = merged
        }
    }
    return rows
}
