package org.miga.android

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import kotlinx.coroutines.CancellationException
import org.json.JSONObject
import java.security.KeyStore
import java.util.Base64
import javax.crypto.KeyGenerator
import javax.crypto.Mac
import javax.crypto.SecretKey

private val pendingPrefix = "MIGA16".encodeToByteArray()
private val boundPrefix = "MIGA17".encodeToByteArray()

private fun ServerQr.hasPrefix(prefix: ByteArray) = !awg &&
    Base64.getUrlDecoder().decode(clientId).copyOf(prefix.size).contentEquals(prefix)

internal val ServerQr.needsClaim get() = hasPrefix(pendingPrefix)
internal fun isBoundClientId(id: String) = id.startsWith(Base64.getUrlEncoder().withoutPadding().encodeToString(boundPrefix))
internal val ServerQr.deviceBound get() = !awg && isBoundClientId(clientId)

internal class BoundInvitation : IllegalArgumentException(
    "Доступ привязан к этому устройству. Создайте новое приглашение для передачи."
)

internal class UnverifiedBoundInvitation : IllegalArgumentException(
    "Этот доступ не подтверждён на данном устройстве. Запросите новое одноразовое приглашение."
)

internal fun ServerQr.requireShareable() {
    if (deviceBound) throw BoundInvitation()
}

internal fun ServerQr.sameBoundAccess(other: ServerQr): Boolean {
    if (!deviceBound || !other.deviceBound || publicKey != other.publicKey || clientId != other.clientId) return false
    return sameInvitationSecrets(other)
}

internal fun ServerQr.sameInvitationSecrets(other: ServerQr): Boolean {
    if (awg || other.awg) return invitation == other.invitation
    if (entryPort != other.entryPort) return false
    val left = invitationFields(invitation)
    val right = invitationFields(other.invitation)
    return listOf("server_secret", "client_secret").all { left.getString(it) == right.getString(it) }
}

internal fun ServerQr.sameVpnInvitation(other: ServerQr): Boolean =
    publicKey == other.publicKey && clientId == other.clientId &&
        address.equals(other.address, ignoreCase = true) && firstPort == other.firstPort &&
        lastPort == other.lastPort && protocol == other.protocol && sameInvitationSecrets(other)

internal class UnconfirmedInvitationClaim(refusal: SshMirrorFailure? = null) : IllegalStateException(
    (refusal?.message?.plus(" ") ?: "") +
        "Исход активации неизвестен. Проверьте связь и продолжите проверку доступа. " +
        "Если доступ не подтверждается, завершите этот импорт и попросите администратора отозвать прежнее приглашение и выдать новое."
)

@Synchronized
internal fun deviceClaimKey(create: Boolean = true): SecretKey? {
    val alias = "miga_admin_claim_v1"
    val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
    if (store.containsAlias(alias)) return store.getKey(alias, null) as SecretKey
    if (!create) return null
    val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_HMAC_SHA256, "AndroidKeyStore")
    generator.init(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
        .setDigests(KeyProperties.DIGEST_SHA256).setKeySize(256).build())
    return generator.generateKey()
}

// Stable after process death, even if the server consumed the invitation before replying.
// The invitation alone cannot regenerate either value on a different installation.
internal fun boundAdminInvitation(source: ServerQr, key: SecretKey): ServerQr {
    require(source.needsClaim)
    val fields = invitationFields(source.invitation).put("protocol", "2.1")
    fun derive(label: String): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(key)
        mac.update("MIGA Android claim v1/$label".encodeToByteArray())
        for (field in listOf("server_key", "server_secret", "client_id", "client_secret"))
            mac.update(Base64.getUrlDecoder().decode(fields.getString(field)))
        return mac.doFinal()
    }
    fun encode(bytes: ByteArray) = Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
    fields.put("client_id", encode(boundPrefix + derive("id").copyOf(10)))
    fields.put("client_secret", encode(derive("secret")))
    return source.withInner("miga2:" + encode(fields.toString().encodeToByteArray()))
}

internal suspend fun claimAdminInvitation(source: ServerQr, key: SecretKey,
    request: suspend (ServerQr, JSONObject) -> JSONObject): ServerQr = claimAdminInvitation(source, key, null, request)

internal suspend fun claimAdminInvitation(source: ServerQr, key: SecretKey, canClaim: (() -> Boolean)?,
                                         request: suspend (ServerQr, JSONObject) -> JSONObject): ServerQr {
    require(source.needsClaim)
    val fields = invitationFields(source.invitation).put("protocol", "2.1")
    fun derive(label: String): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(key)
        mac.update("MIGA Android claim v1/$label".encodeToByteArray())
        for (field in listOf("server_key", "server_secret", "client_id", "client_secret"))
            mac.update(Base64.getUrlDecoder().decode(fields.getString(field)))
        return mac.doFinal()
    }
    fun encode(bytes: ByteArray) = Base64.getUrlEncoder().withoutPadding().encodeToString(bytes)
    fun invitation() = source.withInner("miga2:" + encode(fields.toString().encodeToByteArray()))
    fun hex(bytes: ByteArray) = bytes.joinToString("") { "%02x".format(it) }
    val original = invitation()
    val id = boundPrefix + derive("id").copyOf(10)
    val secret = derive("secret")
    fields.put("client_id", encode(id)).put("client_secret", encode(secret))
    val bound = invitation()
    suspend fun verify(): Boolean = try { verifyBoundInvitation(bound, request) }
    catch (failure: SshMirrorFailure) {
        if (canClaim?.invoke() == false) throw UnconfirmedInvitationClaim(failure)
        throw failure
    }
    if (canClaim != null && verify()) return bound
    if (canClaim?.invoke() != false) {
        try {
            request(original, JSONObject().put("scope", "client").put("operation", "claim")
                .put("id", hex(id)).put("secret", hex(secret)))
        } catch (cancelled: CancellationException) { throw cancelled }
        catch (storage: AdministrationExclusionsUnavailable) { throw storage }
        catch (failure: SshMirrorFailure) {
            if (canClaim?.invoke() != false) throw failure
            // A dispatched claim must still be verified using the device-bound credentials.
        }
        catch (_: Exception) { /* A fresh authenticated session proves ownership after a lost reply. */ }
        if (verify()) return bound
    }
    if (canClaim?.invoke() == false) throw UnconfirmedInvitationClaim()
    error("Не удалось подтвердить права администратора. Проверьте связь с VPS. Приглашение могло быть использовано на другом устройстве или отозвано.")
}

internal suspend fun verifyBoundInvitation(bound: ServerQr, request: suspend (ServerQr, JSONObject) -> JSONObject): Boolean =
    try {
        request(bound, JSONObject().put("scope", "client").put("operation", "capabilities"))
            .optInt("management") == 1
    } catch (cancelled: CancellationException) { throw cancelled }
    catch (storage: AdministrationExclusionsUnavailable) { throw storage }
    catch (failure: SshMirrorFailure) { throw failure }
    catch (_: Exception) { false }
