package org.miga.android

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.provider.OpenableColumns
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.UUID
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

internal interface SiteConnection {
    suspend fun site(expected: VpnIdentity, operation: String): JSONObject
    suspend fun manageSite(expected: VpnIdentity, origin: String, mode: String? = null,
                           owner: JSONObject? = null, lightCheck: Boolean = false): JSONObject
    suspend fun siteOwnerCheck(expected: VpnIdentity, origin: String, login: String): String
    suspend fun releaseOperation(context: Context, expected: VpnIdentity, args: List<String>, pair: SiteFolder?): JSONObject
    suspend fun saveSource(expected: VpnIdentity, origin: String, channel: String, source: String): JSONObject
    suspend fun siteOwner(expected: VpnIdentity, reset: SiteAccess? = null): String
    suspend fun removeSite(expected: VpnIdentity, origin: String): String
    suspend fun setupSite(expected: VpnIdentity, origin: String, mode: String, channel: String,
                          replace: Boolean, owner: SiteAccess?, source: String): JSONObject
    suspend fun syncMirror(context: Context, expected: VpnIdentity, command: SiteSyncRequest): VpsLifecycleReceipt
    suspend fun recoverMirror(context: Context, expected: VpnIdentity, id: UUID): VpsLifecycleReceipt
    suspend fun updateSiteTool(context: Context, expected: VpnIdentity, revision: String?)
}

internal fun sitePinMatches(pin: String, certificate: ByteArray): Boolean {
    if (!pin.matches(Regex("[a-f0-9]{64}"))) return false
    val expected = ByteArray(32) { pin.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
    return MessageDigest.isEqual(expected, MessageDigest.getInstance("SHA-256").digest(certificate))
}

private class SitePeer(private val pin: String) : X509TrustManager {
    override fun getAcceptedIssuers() = emptyArray<X509Certificate>()
    override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {
        throw CertificateException()
    }
    override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
        if (chain.isEmpty() || !sitePinMatches(pin, chain.first().encoded)) throw CertificateException()
    }
}

internal fun readSiteResponse(stream: InputStream): JSONObject {
    val line = ByteArrayOutputStream()
    while (true) {
        val byte = stream.read()
        if (byte == 10) break
        check(byte >= 0 && line.size() < 512 * 1024)
        line.write(byte)
    }
    return JSONObject(line.toByteArray().decodeToString(throwOnInvalidSequence = true))
}

internal fun siteHeader(key: String, args: List<String>, stdin: JSONObject?, files: List<Pair<String, Long>>): ByteArray {
    require(key.matches(Regex("[a-f0-9]{64}")))
    require(args.isNotEmpty() && args.none { it.substringBefore('=') in setOf("--folder", "--staging") })
    require(files.size <= 16 && files.map { it.first.lowercase() }.distinct().size == files.size)
    require(files.all { it.second in 1..(512L * 1024 * 1024) } && files.sumOf { it.second } <= 1024L * 1024 * 1024)
    val manifest = JSONArray()
    files.forEach { (name, size) ->
        require(size > 0 && name.matches(Regex("[a-zA-Z0-9_.-]+[.](msi|apk|msp|json)")))
        manifest.put(JSONObject().put("name", name).put("size", size))
    }
    val header = JSONObject().put("key", key).put("args", JSONArray(args))
        .put("stdin", stdin ?: JSONObject.NULL).put("files", manifest)
    return (header.toString() + "\n").encodeToByteArray().also { require(it.size <= 16384) }
}

internal class SessionSite(private val context: Context, private val identity: VpnIdentity,
                           private val route: AdministrationRoute, private val current: () -> Boolean) : SiteConnection {
    private suspend fun exchange(expected: VpnIdentity, args: List<String>, owner: JSONObject? = null,
                                 folder: SiteFolder? = null, raw: Boolean = false): JSONObject = withContext(Dispatchers.IO) {
        check(identity == expected && route !is AdministrationRoute.Ssh)
        val documents = if (folder == null) emptyList() else
            listOf(folder.msi to "MIGA.msi", folder.apk to "MIGA.apk") + folder.extra.map { it to it.name }
        val sizes = documents.map { (doc, name) ->
            val size = checkNotNull(context.contentResolver.query(doc.uri, arrayOf(OpenableColumns.SIZE), null, null, null)).use {
                check(it.moveToFirst() && !it.isNull(0))
                it.getLong(0)
            }
            name to size
        }
        val manager = checkNotNull(context.getSystemService(ConnectivityManager::class.java))
        val network = manager.availableNetworks().first { network ->
            manager.getNetworkCapabilities(network)?.let {
                it.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                    it.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                    !it.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
            } == true
        }
        val host = InetAddress.getByAddress(identity.host.split('.').map { it.toInt().toByte() }.toByteArray())
        requireAdministrationRoute(current)
        val ticket = route.request(UUID.randomUUID(), JSONObject().put("scope", "site").put("operation", "open"), current)
        val port = ticket.getInt("port").also { require(it in 1024..65535) }
        val pin = ticket.getString("pin")
        val tls = SSLContext.getInstance("TLS")
        tls.init(null, arrayOf(SitePeer(pin)), null)
        val result = Socket().use { socket ->
            check(MigaVpnService.current?.protect(socket) != false)
            network.bindSocket(socket)
            socket.connect(InetSocketAddress(host, port), 10_000)
            (tls.socketFactory.createSocket(socket, identity.host, port, true) as SSLSocket).use { secure ->
                secure.soTimeout = 10_000
                secure.startHandshake()
                check(sitePinMatches(pin, secure.session.peerCertificates.first().encoded))
                requireAdministrationRoute(current)
                currentCoroutineContext().ensureActive()
                val output = secure.outputStream.buffered()
                val header = siteHeader(ticket.getString("key"), args, owner, sizes)
                try { output.write(header); output.flush() } finally { header.fill(0) }
                val buffer = ByteArray(64 * 1024)
                documents.forEachIndexed { index, (document, _) ->
                    var remaining = sizes[index].second
                    checkNotNull(context.contentResolver.openInputStream(document.uri)).use { input ->
                        while (remaining > 0) {
                            currentCoroutineContext().ensureActive()
                            requireAdministrationRoute(current)
                            val count = input.read(buffer, 0, minOf(remaining, buffer.size.toLong()).toInt())
                            check(count > 0)
                            output.write(buffer, 0, count)
                            remaining -= count
                        }
                        check(input.read() == -1)
                    }
                }
                output.flush()
                secure.soTimeout = if (args.first() == "status") 35_000 else 900_000
                readSiteResponse(secure.inputStream.buffered())
            }
        }
        if ((!raw && result.opt("ok") == false) || result.has("error") && (!raw || !result.has("ok")))
            throw AdminCommandFailure(result.optString("error", "mirror_failed"))
        result
    }

    override suspend fun site(expected: VpnIdentity, operation: String) = exchange(expected, listOf(operation))

    override suspend fun manageSite(expected: VpnIdentity, origin: String, mode: String?, owner: JSONObject?,
                                    lightCheck: Boolean): JSONObject {
        require(owner == null || mode == "full")
        return exchange(expected, siteArguments(origin, mode, lightCheck), owner).also {
            check(it.optBoolean("ok") && (mode == null || it.optString("mode") == mode))
        }
    }

    override suspend fun siteOwnerCheck(expected: VpnIdentity, origin: String, login: String) =
        ownerCheckState(exchange(expected, siteOwnerCheckArguments(origin, login), raw = true))

    override suspend fun releaseOperation(context: Context, expected: VpnIdentity, args: List<String>, pair: SiteFolder?) =
        exchange(expected, args, folder = pair, raw = true)

    override suspend fun saveSource(expected: VpnIdentity, origin: String, channel: String, source: String) =
        exchange(expected, listOf("site-source", "--origin", origin, "--channel", channel, "--source", source, "--json"))
            .also { check(it.optBoolean("ok")) }

    override suspend fun siteOwner(expected: VpnIdentity, reset: SiteAccess?): String {
        val args = listOf("site-owner", "--json") + if (reset == null) emptyList() else listOf("--reset")
        val response = exchange(expected, args, reset?.stdin())
        return response.getString("login").also {
            check(response.optBoolean("ok") && it.isNotBlank() &&
                (reset == null || it == reset.login && response.optBoolean("owner_reset")))
        }
    }

    override suspend fun removeSite(expected: VpnIdentity, origin: String) =
        exchange(expected, listOf("site-remove", "--origin", origin, "--json")).getString("archive")

    override suspend fun setupSite(expected: VpnIdentity, origin: String, mode: String, channel: String,
                                   replace: Boolean, owner: SiteAccess?, source: String): JSONObject {
        require(owner == null || mode == "full")
        val args = siteArguments(origin, mode, channel = channel, replaceLegacy = replace) +
            listOf("--no-publish", "--source", source)
        return exchange(expected, args, owner?.stdin()).also { check(it.optBoolean("ok") && it.opt("mode") == mode) }
    }

    override suspend fun syncMirror(context: Context, expected: VpnIdentity, command: SiteSyncRequest): VpsLifecycleReceipt {
        val response = exchange(expected, mirrorArguments(JSONObject(command.body)))
        return if (response.optBoolean("ok")) VpsLifecycleReceipt.SUCCEEDED else VpsLifecycleReceipt.UNKNOWN
    }

    override suspend fun recoverMirror(context: Context, expected: VpnIdentity, id: UUID) = VpsLifecycleReceipt.UNKNOWN

    override suspend fun updateSiteTool(context: Context, expected: VpnIdentity, revision: String?) {
        check(expected == identity)
        val journal = context.getSharedPreferences("site_updates", 0)
        val existing = journal.getString(identity.cardId, null)
        val id = existing ?: UUID.randomUUID().toString().replace("-", "")
        suspend fun request(operation: String, fields: JSONObject): JSONObject {
            requireAdministrationRoute(current)
            return route.request(UUID.randomUUID(), fields.put("scope", "vpn").put("operation", operation), current)
        }
        if (existing == null) {
            val fields = vpnUpdateCommand(id, serverBundleHash(context)).put("site_only", true)
            check(journal.edit().putString(identity.cardId, id).commit())
            val first = request("update", fields)
            if (first.optString("state") == "failed") {
                check(journal.edit().remove(identity.cardId).commit())
                throw AdminCommandFailure("components_outdated")
            }
        }
        repeat(150) {
            val response = request("update_status", vpnUpdateCommand(id))
            when (response.optString("state")) {
                "accepted", "running" -> kotlinx.coroutines.delay(2000)
                "failed", "succeeded" -> {
                    check(journal.edit().remove(identity.cardId).commit())
                    if (response.optString("state") != "succeeded") throw AdminCommandFailure("components_outdated")
                    return
                }
                else -> throw AdminCommandFailure("update_unknown")
            }
        }
        throw AdminCommandFailure("update_unknown")
    }
}
