package org.miga.android

import android.content.Context
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.util.UUID

internal enum class InvitationOrigin { MY_SERVERS, ADMINISTRATION, EXCHANGE, EXTERNAL, REPLACEMENT, LOCAL_ISSUE }

internal data class ImportInvitation(
    val name: String, val qr: ServerQr, val origin: InvitationOrigin, val replacement: String? = null,
) {
    val id get() = UUID.nameUUIDFromBytes("${qr.publicKey}:${qr.clientId}".encodeToByteArray()).toString()
}

internal data class InvitationDestination(val id: String, val label: String)

internal data class InvitationPlan(
    val input: ImportInvitation, val before: SavedSettings, val target: ServerProfile?,
    val vpn: Boolean, val admin: Boolean, val replace: Boolean, val choices: List<InvitationDestination>,
    val conflict: String? = null,
) {
    val empty get() = !vpn && !admin
    val effects get() = "$vpn:$admin:$replace:${target?.id.orEmpty()}:${target?.secretRef.orEmpty()}:${target?.name.orEmpty()}"
    val description get() = buildString {
        appendLine(input.name)
        appendLine("${input.qr.address}:${input.qr.firstPort}–${input.qr.lastPort}")
        if (vpn) {
            appendLine()
            appendLine(if (replace) "Заменить доступ к VPN в «Моих серверах»." else "Добавить VPN-доступ в «Мои серверы».")
        }
        if (admin) appendLine("Добавить управление тем же VPS в «Администрирование».")
        if (input.qr.needsClaim) {
            appendLine()
            append("Одноразовый доступ привяжется к этому устройству.")
        }
    }.trimEnd()
}

internal data class ContinuingInvitation(
    val input: ImportInvitation, val choice: String?, val effects: String, val credentialRef: String,
)

/** Journal metadata and an Android Keystore-protected invitation for explicit recovery after restart. */
internal class InvitationImportJournal(context: Context) {
    private val prefs = context.getSharedPreferences("invitation_imports", 0)
    private val secrets = ProtectedFiles(context, "invitation-imports", "miga_invitation_imports_v1")

    suspend fun pending(): List<ContinuingInvitation> = withContext(Dispatchers.IO) {
        prefs.all.keys.filter { it.startsWith("pending:") }.map { id ->
            readPending(id.removePrefix("pending:")) ?: error("Не удалось прочитать журнал импорта")
        }
    }

    suspend fun prepare(input: ImportInvitation, choice: String?, effects: String): ContinuingInvitation =
        withContext(Dispatchers.IO) {
            val id = input.id
            val ref = readPending(id)?.credentialRef ?: UUID.randomUUID().toString()
            secrets.put(id, id, input.qr.invitation, replace = true)
            val entry = JSONObject().put("name", input.name).put("origin", input.origin.name)
                .put("replacement", input.replacement).put("choice", choice).put("effects", effects).put("credentialRef", ref)
            check(prefs.edit().putString("pending:$id", entry.toString()).commit()) {
                "Не удалось сохранить журнал импорта"
            }
            ContinuingInvitation(input, choice, effects, ref)
        }

    private fun readPending(id: String): ContinuingInvitation? {
        val raw = prefs.getString("pending:$id", null) ?: return null
        val data = JSONObject(raw)
        val input = ImportInvitation(data.getString("name"), parseServerQr(secrets.read(id, id)),
            InvitationOrigin.valueOf(data.getString("origin")), data.optString("replacement").ifEmpty { null })
        return ContinuingInvitation(input, data.optString("choice").ifEmpty { null },
            data.getString("effects"), data.getString("credentialRef"))
    }

    fun claimStarted(id: String) = prefs.getBoolean("claim:$id", false)

    fun markClaimStarted(id: String) {
        check(!claimStarted(id) && prefs.edit().putBoolean("claim:$id", true).commit()) {
            "Не удалось записать начало активации"
        }
    }

    suspend fun complete(id: String) = withContext(Dispatchers.IO) {
        if (!prefs.contains("pending:$id")) return@withContext
        check(prefs.edit().remove("pending:$id").commit()) { "Не удалось завершить журнал импорта" }
        runCatching { secrets.delete(id) }
    }
}

internal fun planInvitation(
    input: ImportInvitation, identity: ServerQr, settings: SavedSettings, targets: Map<String, VpnAdminTarget>,
    grants: Set<String>, choice: String?,
): InvitationPlan {
    val administrative = input.qr.needsClaim || input.qr.deviceBound
    val wantsVpn = !administrative || input.origin == InvitationOrigin.MY_SERVERS
    val exact = settings.profiles.filter { profile -> targets[profile.id]?.let {
        it.identity.publicKey == identity.publicKey && it.clientId == identity.clientId
    } == true }
    val vpn = exact.firstOrNull { !it.hiddenFromRoutes }
    val admin = exact.firstOrNull { it.id in grants }
    val addVpn = wantsVpn && vpn == null
    val addAdmin = administrative && admin == null
    val target = vpn ?: admin ?: exact.firstOrNull()
    if (input.replacement != null && (addVpn || addAdmin)) {
        val previous = settings.profiles.firstOrNull { it.id == input.replacement }
        val previousAccess = targets[input.replacement]
        val sameServer = if (previousAccess != null) previousAccess.identity.publicKey == identity.publicKey
            else previous?.address.equals(identity.address, ignoreCase = true)
        if (!sameServer) return InvitationPlan(input, settings, target, addVpn, addAdmin, false,
            listOf(InvitationDestination("separate", "Добавить приглашение отдельно")),
            "Это приглашение относится к другому VPS.")
    }
    if (target != null || !addVpn)
        return InvitationPlan(input, settings, target, addVpn, addAdmin, false, emptyList())
    val related = settings.profiles.filter {
        (!it.hiddenFromRoutes || it.id == input.replacement) &&
            (it.address.equals(identity.address, ignoreCase = true) || targets[it.id]?.identity?.publicKey == identity.publicKey)
    }
    if (related.isEmpty())
        return InvitationPlan(input, settings, null, addVpn, addAdmin, false, emptyList())
    related.singleOrNull()?.takeIf {
        it.requiresInvitation && it.firstPort == identity.firstPort && it.lastPort == identity.lastPort
    }?.let {
        return InvitationPlan(input, settings, it, addVpn, addAdmin, false, emptyList())
    }
    val choices = listOf(InvitationDestination("separate", "Сохранить текущие данные и добавить отдельный профиль")) +
        related.filter { it.requiresInvitation || it.id !in grants }.map {
            val action = if (it.requiresInvitation) "Добавить доступ в" else "Заменить доступ в"
            InvitationDestination(it.id, "$action «${it.name}» · ${it.address}")
        }
    val selected = related.firstOrNull { it.id == choice && choices.any { option -> option.id == choice } }
    return InvitationPlan(input, settings, selected, addVpn, addAdmin, selected?.requiresInvitation == false, choices,
        "У этого VPS уже есть профили. Выберите, куда добавить доступ.")
}
