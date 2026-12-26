package org.miga.android

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import com.jcraft.jsch.Proxy
import com.jcraft.jsch.SocketFactory
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.Closeable
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket
import java.net.SocketException
import java.net.SocketTimeoutException

internal fun mirrorLimitMessage(reason: Int): String = when (reason) {
    2 -> "У приглашения зеркала нет свободных подключений. Закройте ненужный сеанс этого приглашения. Для своего VPN и зеркала одновременно нужны два."
    1 -> "На сервере зеркала достигнут общий лимит подключений. Освободите сеанс на зеркале и повторите."
    else -> "Зеркало не приняло подключение."
}

internal class SshMirror(val name: String, val open: () -> SshTunnel)
internal class SshMirrorFailure(message: String, cause: Throwable? = null) : IllegalStateException(message, cause)

internal fun SavedSettings.sshMirrorOptions(target: Vps, identities: Map<String, VpnIdentity>) =
    vpnMirrorOptions(null, target.host, true, identities, target.identity?.publicKey)

private fun Vps.targetIp(): Int {
    val address = try { SessionValidator.endpoint(host, port.toString(), port.toString()).first }
    catch (_: IllegalArgumentException) { throw SshMirrorFailure("Для SSH через зеркало укажите IPv4-адрес сервера.") }
    val ip = address.split('.').fold(0) { result, part -> (result shl 8) or part.toInt() }
    if (!org.miga.core.PublicRoutes.isPublic(ip))
        throw SshMirrorFailure("Для SSH через зеркало нужен публичный IPv4-адрес сервера.")
    return ip
}

internal fun Vps.resolveMirror(saved: SavedSettings, identities: Map<String, VpnIdentity> = emptyMap()): ServerProfile? {
    val id = adminMirrorId ?: return null
    val ip = targetIp()
    val profile = saved.profiles.singleOrNull { it.id == id }
        ?: throw SshMirrorFailure("Выберите VPN-профиль зеркала.")
    if (id.isBlank() || id.startsWith("obsolete-ssh:") ||
        saved.sshMirrorOptions(this, identities).none { it.id == id } ||
        profile.address.split('.').fold(0) { result, part -> (result shl 8) or part.toInt() } == ip)
        throw SshMirrorFailure("Зеркало не подходит. Выберите другой сервер без своего зеркала.")
    return profile
}

internal fun Vps.mirrorSession(saved: SavedSettings, secret: InvitationSecret): ServerSession {
    val profile = checkNotNull(resolveMirror(saved))
    val endpoint = SessionValidator.server(profile, secret, saved.protocolLimit.transport)
    val qr = parseServerQr(endpoint.invitation)
    if (qr.needsClaim || qr.publicKey == identity?.publicKey || endpoint.serverIp == targetIp())
        throw SshMirrorFailure("Выберите активное приглашение другого VPN-сервера.")
    return endpoint
}

internal suspend fun Vps.readMirror(context: Context): SshMirror? {
    if (adminMirrorId == null) return null
    return withContext(Dispatchers.IO) {
        val saved = DataStoreSettings(context).read().decode()
        val profile = checkNotNull(resolveMirror(saved))
        val endpoint = try { mirrorSession(saved, KeystoreSecretStore(context).get(profile.secretRef)) }
        catch (e: CancellationException) { throw e }
        catch (e: SshMirrorFailure) { throw e }
        catch (e: Exception) { throw SshMirrorFailure("Проверьте приглашение зеркала ${profile.name}.", e) }
        val manager = checkNotNull(context.getSystemService(ConnectivityManager::class.java))
        fun physical(network: android.net.Network) = manager.getNetworkCapabilities(network)?.let {
            it.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                it.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                !it.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        } == true
        val network = manager.activeNetwork?.takeIf(::physical) ?: manager.availableNetworks().firstOrNull(::physical)
            ?: throw SshMirrorFailure("Нет физической сети для подключения к зеркалу.")
        val ip = targetIp()
        SshMirror(profile.name) {
            val path = PhysicalPathProbe(context, endpoint).measure(network)
            val outer = protocols.open(context, network, endpoint, path, "ssh-transit/$host/$port")
            MigaSshTunnel(MirrorChannel(endpoint, outer), ip, port)
        }
    }
}

internal interface SshTunnel : Closeable {
    fun start()
    fun read(): ByteArray?
    fun write(bytes: ByteArray): Int
}

private class MigaSshTunnel(private val channel: MirrorChannel, private val ip: Int, private val port: Int) : SshTunnel {
    @Volatile private var id = 0L
    private var closed = false

    // Start TCP only once the ordinary VPN session is up, so its SYN retry budget is intact.
    @Synchronized private fun tcp(): Long {
        if (closed) throw SocketException("Mirror closed")
        if (id == 0L) id = ProtocolV2Native.tcpCreate(ip, port).also { check(it != 0L) }
        return id
    }

    override fun start() {
        channel.start({ packet ->
            val current = id
            if (current != 0L) ProtocolV2Native.tcpAccept(current, packet)
        }, { ProtocolV2Native.tcpPoll(tcp(), 50) })
        val deadline = System.nanoTime() + 26_000_000_000L
        while (id == 0L || !ProtocolV2Native.tcpReady(id)) {
            channel.checkAlive()
            if (System.nanoTime() >= deadline) throw SocketTimeoutException()
            Thread.sleep(25)
        }
    }

    override fun read(): ByteArray? {
        channel.checkAlive()
        return ProtocolV2Native.tcpRead(id, 100)
    }

    override fun write(bytes: ByteArray): Int {
        channel.checkAlive()
        return ProtocolV2Native.tcpWrite(id, bytes)
    }

    @Synchronized override fun close() {
        if (closed) return
        closed = true
        try { channel.close() } finally { if (id != 0L) ProtocolV2Native.tcpClose(id) }
    }
}

// JSch still negotiates the target host key and authenticates the user end to end.
// The mirror transports IP packets only, without an SSH account or a local listener.
internal class SshMirrorProxy(private val mirror: SshMirror) : Proxy {
    @Volatile var refusal: SshMirrorFailure? = null
        private set
    @Volatile private var tunnel: SshTunnel? = null
    @Volatile private var closed = false

    override fun connect(factory: SocketFactory?, host: String, port: Int, timeout: Int) {
        val opened = mirror.open()
        synchronized(this) {
            if (closed || tunnel != null) {
                opened.close()
                throw SocketException("Mirror closed")
            }
            tunnel = opened
        }
        try { opened.start() } catch (failure: Throwable) {
            refusal = failure as? SshMirrorFailure
            close()
            throw failure
        }
    }

    private fun current() = tunnel ?: throw SocketException("Mirror closed")

    private val input = object : InputStream() {
        private var pending = byteArrayOf()
        private var position = 0
        private var eof = false
        override fun read(): Int {
            val byte = ByteArray(1)
            return if (read(byte) < 0) -1 else byte[0].toInt() and 255
        }
        override fun read(bytes: ByteArray, offset: Int, length: Int): Int {
            checkRange(bytes, offset, length)
            if (length == 0) return 0
            if (eof) return -1
            val deadline = System.nanoTime() + 15_000_000_000L
            while (position == pending.size) {
                if (System.nanoTime() >= deadline) throw SocketTimeoutException()
                pending = current().read() ?: continue
                position = 0
                if (pending.isEmpty()) { eof = true; return -1 }
            }
            val count = minOf(length, pending.size - position)
            pending.copyInto(bytes, offset, position, position + count)
            position += count
            return count
        }
        override fun close() = this@SshMirrorProxy.close()
    }
    private val output = object : OutputStream() {
        override fun write(value: Int) = write(byteArrayOf(value.toByte()))
        override fun write(bytes: ByteArray, offset: Int, length: Int) {
            checkRange(bytes, offset, length)
            var position = offset
            val end = offset + length
            var deadline = System.nanoTime() + 30_000_000_000L
            while (position < end) {
                val chunk = bytes.copyOfRange(position, minOf(end, position + 16384))
                var written = current().write(chunk)
                while (written == 0) {
                    if (System.nanoTime() >= deadline) throw SocketTimeoutException()
                    Thread.sleep(5)
                    written = current().write(chunk)
                }
                if (written !in 1..chunk.size) throw SocketException("Mirror TCP write failed")
                position += written
                deadline = System.nanoTime() + 30_000_000_000L
            }
        }
        override fun close() = this@SshMirrorProxy.close()
    }

    private fun checkRange(bytes: ByteArray, offset: Int, length: Int) {
        if (offset < 0 || length < 0 || offset > bytes.size - length) throw IndexOutOfBoundsException()
    }

    override fun getInputStream(): InputStream = input
    override fun getOutputStream(): OutputStream = output
    override fun getSocket(): Socket? = null
    @Synchronized override fun close() {
        closed = true
        val retiring = tunnel
        tunnel = null
        retiring?.close()
    }
}
