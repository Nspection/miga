package org.miga.android

import android.content.Context
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.util.UUID

internal enum class InvitationOrigin { MY_SERVERS, ADMINISTRATION, EXCHANGE, EXTERNAL, REPLACEMENT, LOCAL_ISSUE }

internal data class ImportInvitation(
    val name: String, val qr: ServerQr, val origin: InvitationOrigin, val replacement: String? = null,
    val mirrorId: String? = null,
    val administrationMirror: Boolean = origin == InvitationOrigin.ADMINISTRATION,
    val configureMirror: Boolean = mirrorId != null,
) {
    val id get() = UUID.nameUUIDFromBytes("${qr.publicKey}:${qr.clientId}".encodeToByteArray()).toString()
}

internal data class InvitationDestination(val id: String, val label: String)

internal data class InvitationProfileSnapshot(
    val settings: SavedSettings, val targets: Map<String, VpnAdminTarget>, val identicalVpn: Set<String>,
)

internal data class InvitationPlan(
    val input: ImportInvitation, val before: SavedSettings, val target: ServerProfile?,
    val vpn: Boolean, val admin: Boolean, val replace: Boolean, val choices: List<InvitationDestination>,
    val conflict: String? = null,
    val replaceAdministrationId: String? = null,
) {
    // Origin controls the picker, but only the accepted plan determines which roles are added.
    fun mirrorFor(administration: Boolean): String? {
        if (input.qr.fixedRoute) return null
        val previous = target?.mirrorId(administration) ?: if (administration)
            before.profiles.firstOrNull { it.id == replaceAdministrationId }?.adminMirrorId else null
        if (!input.configureMirror || !(if (administration) admin else vpn)) return previous
        if (vpn && admin && input.administrationMirror != administration && previous != null) return previous
        return input.mirrorId
    }

    fun validateMirrors(settings: SavedSettings, identities: Map<String, VpnIdentity> = emptyMap(),
                        ssh: () -> List<Vps> = { emptyList() }): ServerProfile? {
        if (input.qr.fixedRoute && target != null && (replace || target.requiresInvitation)) {
            val uses = buildList {
                for (p in settings.profiles) {
                    if (p.vpnMirrorId == target.id) add("VPN «"+p.name+"»")
                    if (p.adminMirrorId == target.id) add("управление «"+p.name+"»")
                }
                ssh().filter { it.adminMirrorId == target.id }.forEach { add("SSH «"+it.name+"»") }
            }
            check(uses.isEmpty()) { "Профиль используется как зеркало для " + uses.joinToString() + ". Добавьте приглашение отдельно." }
        }
        fun validate(management: Boolean) = settings.requireMirrorAssignment(mirrorFor(management), target?.id,
            input.qr.address, management, identities, input.qr.publicKey, ssh)
        val vpnMirror = if (vpn) validate(false) else null
        return if (admin) validate(true) else vpnMirror
    }

    val deferredVpnReplacement get() = vpn && replace
    val empty get() = !vpn && !admin
    val effects get() = "$vpn:$admin:$replace:${replaceAdministrationId.orEmpty()}:${target?.id.orEmpty()}:${target?.secretRef.orEmpty()}:${target?.name.orEmpty()}"
    val description get() = buildString {
        appendLine(input.name)
        appendLine("Протокол — " + input.qr.protocolLabel)
        if (input.qr.pinned) appendLine("Через зеркало · " + input.qr.address)
        appendLine("${input.qr.address}:${input.qr.firstPort}–${input.qr.lastPort}")
        if (vpn) {
            appendLine()
            appendLine(if (replace) "Подготовить замену VPN-доступа. Новый доступ вступит в силу после команды «Применить изменения»."
                else "Добавить VPN-доступ в «Мои серверы».")
        }
        if (admin) appendLine(if (replace || replaceAdministrationId != null)
            "Заменить выбранный доступ администратора. Действующий VPN сохранится."
            else "Добавить управление тем же VPS в «Администрирование».")
        if (input.qr.needsClaim) {
            appendLine()
            append("Одноразовый доступ привяжется к этому устройству.")
        }
    }.trimEnd()
}

internal data class ContinuingInvitation(
    val input: ImportInvitation, val choice: String?, val effects: String, val credentialRef: String,
)

internal data class InvitationRecoveryEntry(val id: String, val name: String, val operation: ContinuingInvitation?)

internal fun readInvitationRecovery(ids: List<String>, read: (String) -> ContinuingInvitation?): List<InvitationRecoveryEntry> =
    ids.sorted().map { id ->
        val operation = try { read(id) }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (_: Exception) { null }
        InvitationRecoveryEntry(id, operation?.input?.name ?: "Недоступное приглашение", operation)
    }

/** Journal metadata and an Android Keystore-protected invitation for explicit recovery after restart. */
internal class InvitationImportJournal(context: Context) {
    private val prefs = context.getSharedPreferences("invitation_imports", 0)
    private val secrets = ProtectedFiles(context, "invitation-imports", "miga_invitation_imports_v1")

    suspend fun pending(): List<InvitationRecoveryEntry> = withContext(Dispatchers.IO) {
        readInvitationRecovery(prefs.all.keys.filter { it.startsWith("pending:") }.map { it.removePrefix("pending:") }, ::readPending)
    }

    suspend fun prepare(input: ImportInvitation, choice: String?, effects: String, checkStorage: () -> Unit): ContinuingInvitation =
        withContext(Dispatchers.IO) {
            val id = input.id
            val prior = prefs.getString("pending:$id", null)?.let { runCatching { JSONObject(it) }.getOrNull() }
            val fingerprint = accessFingerprint(input.qr.invitation)
            val ref = prior?.takeIf { it.optString("fingerprint") == fingerprint }
                ?.optString("credentialRef")?.takeIf { it.isNotEmpty() } ?: UUID.randomUUID().toString()
            val entry = JSONObject().put("name", input.name).put("origin", input.origin.name)
                .put("replacement", input.replacement).put("choice", choice).put("effects", effects).put("credentialRef", ref)
                .put("mirrorId", input.mirrorId).put("administrationMirror", input.administrationMirror)
                .put("configureMirror", input.configureMirror)
                .put("fingerprint", fingerprint)
            checkStorage()
            check(prefs.edit().putString("pending:$id", entry.toString()).commit()) {
                "Не удалось сохранить журнал импорта"
            }
            secrets.put(id, id, input.qr.invitation, replace = true)
            ContinuingInvitation(input, choice, effects, ref)
        }

    private fun readPending(id: String): ContinuingInvitation? {
        val raw = prefs.getString("pending:$id", null) ?: return null
        val data = JSONObject(raw)
        val value = secrets.read(id, id)
        check(data.optString("fingerprint", accessFingerprint(value)) == accessFingerprint(value))
        val input = ImportInvitation(data.getString("name"), parseServerQr(value),
            InvitationOrigin.valueOf(data.getString("origin")), data.optString("replacement").ifEmpty { null },
            data.optString("mirrorId").ifEmpty { null }, data.optBoolean("administrationMirror"), data.optBoolean("configureMirror"))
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
    grants: Set<String>, choice: String?, identicalVpn: Set<String> = emptySet(),
): InvitationPlan {
    val administrative = input.qr.needsClaim || input.qr.deviceBound
    val wantsVpn = !administrative || input.origin == InvitationOrigin.MY_SERVERS
    val exact = settings.profiles.filter { profile -> targets[profile.id]?.let {
        it.identity.publicKey == identity.publicKey && it.clientId == identity.clientId &&
            (administrative || profile.id in identicalVpn)
    } == true }
    val vpn = exact.firstOrNull { !it.hiddenFromRoutes }
    val admin = exact.firstOrNull { it.id in grants }
    val addVpn = wantsVpn && vpn == null
    val addAdmin = administrative && admin == null
    val target = vpn ?: admin ?: exact.firstOrNull()
    if (input.replacement != null && (addVpn || addAdmin || administrative && target?.id != input.replacement)) {
        val previous = settings.profiles.firstOrNull { it.id == input.replacement }
        val previousAccess = targets[input.replacement]
        if (!administrative && previous?.requiresInvitation == true && target == null) {
            if (previous.address.equals(identity.address, ignoreCase = true))
                return InvitationPlan(input, settings, previous, true, false, false, emptyList())
            return InvitationPlan(input, settings, previous.takeIf { choice == "update-profile" }, true, false, false,
                listOf(InvitationDestination("update-profile", "Добавить доступ в «${previous.name}» и обновить адрес"),
                    InvitationDestination("separate", "Добавить приглашение отдельно")),
                "Адрес приглашения отличается от прежнего адреса выбранного профиля.")
        }
        val sameServer = if (previousAccess != null) previousAccess.identity.publicKey == identity.publicKey
            else previous?.address.equals(identity.address, ignoreCase = true)
        if (!sameServer) return InvitationPlan(input, settings, target, addVpn, addAdmin, false,
            listOf(InvitationDestination("separate", "Добавить приглашение отдельно")),
            "Это приглашение относится к другому VPS.")
        if (administrative && previous != null && (previous.id in grants || previous.requiresInvitation)) {
            val choices = listOf(
                InvitationDestination("replace-admin", "Заменить доступ администратора · ${previous.name}"),
                InvitationDestination("separate", "Сохранить текущий доступ и добавить приглашение отдельно"),
            )
            val plan = InvitationPlan(input, settings, target, false, addAdmin || choice != "separate", false, choices,
                "Выберите, что сделать с существующим административным доступом.")
            if (choice != "replace-admin") return plan
            return if (previous.hiddenFromRoutes && target == null) plan.copy(target = previous, replace = true)
            else plan.copy(replaceAdministrationId = previous.id)
        }
    }
    if (target != null || !addVpn)
        return InvitationPlan(input, settings, target, addVpn, addAdmin, false, emptyList())
    val related = settings.profiles.filter {
        (!it.hiddenFromRoutes || it.id == input.replacement) &&
            (!identity.fixedRoute && !it.pinned && !it.awg && it.address.equals(identity.address, ignoreCase = true) || targets[it.id]?.identity?.publicKey == identity.publicKey)
    }
    if (related.isEmpty())
        return InvitationPlan(input, settings, null, addVpn, addAdmin, false, emptyList())
    related.singleOrNull()?.takeIf {
        it.requiresInvitation && it.firstPort == identity.firstPort && it.lastPort == identity.lastPort
    }?.let {
        return InvitationPlan(input, settings, it, addVpn, addAdmin, false, emptyList())
    }
    val choices = listOf(InvitationDestination("separate", "Сохранить текущие данные и добавить отдельный профиль")) +
        related.filter { it.requiresInvitation || !administrative && it.id !in grants }.map {
            val action = if (it.requiresInvitation) "Добавить доступ в" else "Заменить доступ в"
            InvitationDestination(it.id, "$action «${it.name}» · ${it.address}")
        }
    val selected = related.firstOrNull { it.id == choice && choices.any { option -> option.id == choice } }
    val changedVpn = !administrative && related.any { profile ->
        targets[profile.id]?.let { it.identity.publicKey == identity.publicKey && it.clientId == identity.clientId } == true
    }
    return InvitationPlan(input, settings, selected, addVpn, addAdmin, selected?.requiresInvitation == false, choices,
        if (changedVpn) "Приглашение меняет адрес, порты или реквизиты сохранённого доступа. Выберите, куда его добавить."
        else "У этого VPS уже есть профили. Выберите, куда добавить доступ.")
}
