package org.miga.android

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import org.json.JSONObject
import org.miga.core.*
import java.io.*
import java.net.*
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import javax.net.ssl.*
import kotlin.concurrent.thread

internal inline fun <S : Any> sendAwgFrame(socket: S, current: () -> S, send: (S) -> Unit) {
    try {
        send(socket)
    } catch (failure: IOException) {
        // A rebind publishes the successor before closing the old socket.
        // Discard this frame only. Replaying encrypted data could duplicate it.
        if (socket === current()) throw failure
    }
}

private fun ServerQr.deviceRef() = UUID.nameUUIDFromBytes(invitation.toByteArray()).toString()
private fun Context.devices() = ProtectedFiles(this, "awg_devices", "miga_awg_devices_v1")

internal fun activateAwg(context: Context, qr: ServerQr) {
    val files = context.devices()
    val ref = qr.deviceRef()
    if (files.exists(ref)) return
    val recovery = ProtectedFiles(context, "awg_recovery", "miga_awg_recovery_v1")
    val token = if (recovery.exists(ref)) recovery.read(ref, qr.clientId) else
        ByteArray(32).also { java.security.SecureRandom().nextBytes(it) }
            .joinToString("") { "%02x".format(it) }.also { recovery.put(ref, qr.clientId, it, false) }
    val tls = SSLContext.getInstance("TLSv1.3")
    tls.init(null, arrayOf(object : X509TrustManager {
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) = throw CertificateException()
        override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
            val fingerprint = MessageDigest.getInstance("SHA-256").digest(chain.first().encoded)
                .joinToString("") { "%02x".format(it) }
            if (fingerprint != qr.publicKey) throw CertificateException()
        }
    }), null)
    val manager = context.getSystemService(ConnectivityManager::class.java)
    fun usable(network: Network): Boolean {
        val c = manager.getNetworkCapabilities(network)
        return c != null && c.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) &&
            !c.hasTransport(NetworkCapabilities.TRANSPORT_VPN) && c.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
            c.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
    }
    val active = manager.activeNetwork
    val networks = (listOfNotNull(active) + manager.availableNetworks()).distinct().filter { network ->
        usable(network) && (network == active ||
            manager.restrictBackgroundStatus != ConnectivityManager.RESTRICT_BACKGROUND_STATUS_ENABLED ||
            manager.getNetworkCapabilities(network)?.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED) == true)
    }
    check(networks.isNotEmpty()) { "Нет подключения к сети. Проверьте интернет и повторите." }
    val prefs = context.getSharedPreferences("awg_activation", 0)
    val request = prefs.getString(ref, null) ?: UUID.randomUUID().toString().replace("-", "").also {
        check(prefs.edit().putString(ref, it).commit())
    }
    fun exchange(network: Network, recover: Boolean): JSONObject = network.socketFactory.createSocket().use { socket ->
        socket.soTimeout = 12000
        socket.connect(InetSocketAddress(qr.address, qr.firstPort), 10000)
        (tls.socketFactory.createSocket(socket, qr.address, qr.firstPort, true) as SSLSocket).use {
            it.enabledProtocols = arrayOf("TLSv1.3")
            it.startHandshake()
            val message = JSONObject().put("id", qr.clientId).put("name", "Android")
                .put("activation", qr.invitation.accessEnvelope().getString("activation")).put("request_id", request)
            if (recover) message.put("recover_id", token)
            it.outputStream.write((message.toString() + "\n").toByteArray())
            val data = ByteArrayOutputStream()
            val input = it.inputStream.buffered()
            while (data.size() < 8192) {
                val b = input.read()
                if (b == 10) break
                check(b >= 0)
                data.write(b)
            }
            JSONObject(data.toString("UTF-8"))
        }
    }
    for (network in networks) {
        val result = try {
            val reply = exchange(network, true)
            if (reply.optString("error") == "activation_unavailable") exchange(network, false) else reply
        } catch (failure: SSLHandshakeException) {
            throw IllegalStateException("Не удалось проверить сертификат сервера.", failure)
        } catch (_: IOException) { continue }
        check(result.has("config")) {
            "Не удалось активировать AmneziaWG. Повторите с тем же приглашением или запросите перевыпуск."
        }
        val config = result.getString("config")
        require(config.lines().single { line -> line.startsWith("Endpoint") }.substringAfter('=').trim() ==
            qr.address + ":" + qr.firstPort)
        files.put(ref, qr.clientId, config, false)
        recovery.delete(ref)
        return
    }
    error("Сервер не ответил. Проверьте подключение и повторите с тем же приглашением.")
}

internal fun translateAwg(bytes: ByteArray, address: ByteArray, outgoing: Boolean): ByteArray? {
    val p = Ipv4Packet.parse(bytes, false)?.takeUnless { it.ipv6 } ?: return null
    val data = p.clampMss(1240) ?: return null
    address.copyInto(data, if (outgoing) 12 else 16)
    Checksum.writeIpv4(data, p.headerLength)
    Checksum.writeTransport(data, p.headerLength, p.protocol)
    return data
}

internal class AwgTransport(context: Context, network: Network, profile: ServerSession) :
    AccessTransport(context, profile, profile.firstPort) {
    private val qr = parseAccess37(profile.invitation)
    private val config = context.devices().read(qr.deviceRef(), qr.clientId)
    private val address = InetAddress.getByName(config.lines().single { it.startsWith("Address") }
        .substringAfter('=').substringBefore('/').trim()).address.also { require(it.size == 4) }
    private val queue = ArrayBlockingQueue<ByteArray>(256)
    private val executable = File(context.applicationInfo.nativeLibraryDir,
        if (qr.protocol == "awg2") "libmigaawg20.so" else "libmigaawg31.so")
    private val process = ProcessBuilder(executable.absolutePath, "--confirm-handshake").redirectError(File("/dev/null")).start()
    @Volatile private var confirmed = false
    private val writer = DataOutputStream(process.outputStream.buffered())
    private val reader = DataInputStream(process.inputStream.buffered())
    @Volatile private var socket = try { open(network) } catch (e: Exception) { process.destroy(); throw e }
    @Volatile private var current = network
    @Volatile private var closed = false

    // Serialize the identity check and shutdown with rebind. A fatal error on
    // the current socket must not race a successful replacement in finally.
    @Synchronized private fun closeIfCurrent(active: DatagramSocket): DatagramSocket {
        if (active === socket) close()
        return socket
    }

    private fun write(type: Int, data: ByteArray) = synchronized(writer) {
        require(data.size <= 65535)
        writer.writeByte(type)
        writer.writeShort(data.size)
        writer.write(data)
        writer.flush()
    }

    init {
        try {
            write(0, config.toByteArray())
            thread(isDaemon = true, name = "MIGA AWG frames") {
                try {
                    while (!closed) {
                        val type = reader.readUnsignedByte()
                        val data = ByteArray(reader.readUnsignedShort())
                        reader.readFully(data)
                        when (type) {
                            3 -> { check(data.isEmpty()); confirmed = true }
                            1 -> queue.offer(data)
                            2 -> {
                                val active = socket
                                sendAwgFrame(active, { closeIfCurrent(active) }) {
                                    it.send(DatagramPacket(data, data.size, peer))
                                }
                            }
                            else -> break
                        }
                    }
                } catch (_: IOException) { } finally { close() }
            }
            thread(isDaemon = true, name = "MIGA AWG UDP") {
                val buf = ByteArray(65535)
                try {
                    while (!closed) {
                        val p = DatagramPacket(buf, buf.size)
                        val active = socket
                        try { active.receive(p) }
                        catch (e: IOException) { if (active !== closeIfCurrent(active)) continue else throw e }
                        write(2, buf.copyOf(p.length))
                    }
                } catch (_: IOException) { } finally { close() }
            }
        } catch (e: Exception) { close(); throw e }
    }
    override fun lease() = object : DatagramTransport {
        @Volatile var retired = false
        override fun receive(): ReceivedDatagram? {
            while (!retired && !closed) {
                val bytes = queue.poll(150, TimeUnit.MILLISECONDS) ?: continue
                return ReceivedDatagram(bytes, profile.serverIp, port)
            }
            return null
        }
        override fun send(bytes: ByteArray, destinationPort: Int) = this@AwgTransport.send(bytes, destinationPort)
        override fun close() { retired = true }
    }
    override fun receive() = lease().receive()
    override fun encode(packet: ByteArray, port: Int) = translateAwg(packet, address, true)
    override fun decode(datagram: ByteArray, port: Int) = translateAwg(datagram, byteArrayOf(10,-2,83,2), false)
    override fun send(bytes: ByteArray, destinationPort: Int) = write(1, bytes)
    override fun sessionReady() = confirmed && !closed && process.isAlive
    override fun transportStatus() = qr.protocolLabel
    override fun checkDataPath(now: Long) = closed || !process.isAlive
    override fun updatePhysicalPath(target: Network, observed: PhysicalPath?) = target != current
    @Synchronized override fun rebind(target: Network, path: PhysicalPath?) {
        check(!closed)
        val old = socket
        socket = open(target)
        current = target
        old.close()
    }
    @Synchronized override fun close() {
        if (closed) return
        closed = true
        socket.close()
        process.destroyForcibly()
    }
}
