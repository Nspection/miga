package org.miga.android

import android.content.Context
import com.jcraft.jsch.ChannelDirectTCPIP
import com.jcraft.jsch.Proxy
import com.jcraft.jsch.Session
import com.jcraft.jsch.SocketFactory
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket

internal class SshMirror(val server: Vps, val password: String)
internal class SshMirrorFailure(message: String, cause: Throwable? = null) : IllegalStateException(message, cause)
internal class MirrorPasswordRequired(val server: Vps) : IllegalStateException("Введите пароль SSH зеркала")

internal fun Vps.canMirror(target: Vps) =
    id != target.id && adminMirrorId == null && pin.isNotBlank() && user.isNotBlank() &&
        !host.trimEnd('.').equals(target.host.trimEnd('.'), ignoreCase = true) &&
        (identity == null || identity.publicKey != target.identity?.publicKey)

internal fun Vps.resolveMirror(rows: List<Vps>): Vps? {
    val id = adminMirrorId ?: return null
    val mirror = rows.singleOrNull { it.id == id } ?: throw SshMirrorFailure("Зеркало удалено. Выберите другое.")
    if (!mirror.canMirror(this)) throw SshMirrorFailure("Зеркало не подходит. Выберите другой сервер без своего зеркала.")
    return mirror
}

internal suspend fun Vps.readMirror(context: Context, passwords: ProtectedFiles,
                                    entered: SshMirror? = null): SshMirror? {
    if (adminMirrorId == null) return null
    val mirror = withContext(Dispatchers.IO) {
        resolveMirror(VpsDirectoryStore(context).read().orEmpty().sshRows())
    } ?: return null
    if (SshSessionService.changedHost(context, mirror.id) != null)
        throw SshMirrorFailure("Сначала проверьте ключ SSH зеркала ${mirror.name}.")
    if (entered?.server == mirror) return entered
    val password = withContext(Dispatchers.IO) {
        try { mirror.credentialRef?.let { passwords.read(it, mirror.credentialContext(mirror.pin)) } }
        catch (_: SecretUnavailable) { null }
    } ?: throw MirrorPasswordRequired(mirror)
    return SshMirror(mirror, password)
}

// The target JSch session keeps its own host, key repository and authentication.
// The mirror receives only a direct-tcpip channel. No TCP port is exposed on the phone.
internal class SshMirrorProxy(private val outer: Session) : Proxy {
    private lateinit var channel: ChannelDirectTCPIP
    private lateinit var input: InputStream
    private lateinit var output: OutputStream

    override fun connect(factory: SocketFactory?, host: String, port: Int, timeout: Int) {
        channel = outer.openChannel("direct-tcpip") as ChannelDirectTCPIP
        channel.setHost(host)
        channel.setPort(port)
        channel.setOrgIPAddress("127.0.0.1")
        channel.setOrgPort(0)
        input = channel.inputStream
        output = channel.outputStream
        channel.connect(timeout)
    }
    override fun getInputStream() = input
    override fun getOutputStream() = output
    override fun getSocket(): Socket? = null
    override fun close() {
        try { if (::channel.isInitialized) channel.disconnect() }
        finally { outer.disconnect() }
    }
}
