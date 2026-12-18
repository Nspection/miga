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

private fun ServerQr.hasPrefix(prefix: ByteArray) = invitation.startsWith("miga2:") &&
    Base64.getUrlDecoder().decode(clientId).copyOf(prefix.size).contentEquals(prefix)

internal val ServerQr.needsClaim get() = hasPrefix(pendingPrefix)
internal fun isBoundClientId(id: String) = id.startsWith(Base64.getUrlEncoder().withoutPadding().encodeToString(boundPrefix))
internal val ServerQr.deviceBound get() = invitation.startsWith("miga2:") && isBoundClientId(clientId)

internal class BoundInvitation : IllegalArgumentException(
    "Доступ привязан к этому устройству. Создайте новое приглашение для передачи."
)

internal fun ServerQr.requireShareable() {
    if (deviceBound) throw BoundInvitation()
}

@Synchronized
internal fun deviceClaimKey(): SecretKey {
    val alias = "miga_admin_claim_v1"
    val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
    if (store.containsAlias(alias)) return store.getKey(alias, null) as SecretKey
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
    return parseServerQr("miga2:" + encode(fields.toString().encodeToByteArray()))
}

internal suspend fun claimAdminInvitation(source: ServerQr, key: SecretKey,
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
    fun invitation() = parseServerQr("miga2:" + encode(fields.toString().encodeToByteArray()))
    fun hex(bytes: ByteArray) = bytes.joinToString("") { "%02x".format(it) }
    val original = invitation()
    val id = boundPrefix + derive("id").copyOf(10)
    val secret = derive("secret")
    fields.put("client_id", encode(id)).put("client_secret", encode(secret))
    val bound = invitation()
    try {
        request(original, JSONObject().put("scope", "client").put("operation", "claim")
            .put("id", hex(id)).put("secret", hex(secret)))
    } catch (cancelled: CancellationException) { throw cancelled }
    catch (_: Exception) { /* Only a fresh authenticated session proves ownership. */ }
    val verified = try {
        request(bound, JSONObject().put("scope", "client").put("operation", "capabilities"))
            .optInt("management") == 1
    } catch (cancelled: CancellationException) { throw cancelled }
    catch (_: Exception) { false }
    check(verified) {
        "Не удалось подтвердить права. Проверьте соединение и повторите импорт на этом устройстве. Приглашение может быть уже использовано."
    }
    return bound
}

internal fun administrationImportNotice(qr: ServerQr): String {
    if (!qr.needsClaim) return "Сервер " + qr.address + "\nПроверим права при подключении. " +
        "Приглашение администратора откроет управление, обычное приглашение добавит VPN в «Мои серверы». Маршруты сохранятся."
    val type = "Одноразовое приглашение администратора"
    return "Сервер " + qr.address + "\n" + type + "\n\n" +
        "Сервер добавится в администрирование. VPN не включится. Маршруты и текущие подключения не изменятся." +
        if (qr.needsClaim) "\n\nУправление будет доступно сразу после успешного импорта и только на этом устройстве. Для другого понадобится новое приглашение." else ""
}
