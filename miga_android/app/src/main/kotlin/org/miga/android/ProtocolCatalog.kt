package org.miga.android

import android.content.Context
import android.net.Network
import java.util.UUID
import org.json.JSONObject
import org.miga.core.DatagramTransport
import org.miga.core.SessionCodec

internal data class SessionRefusal(val reason: Int, val retryAfterMs: Int)

internal interface ProtocolTransport : DatagramTransport, SessionCodec {
    fun negotiatedRevision(): Int = 0
    fun sessionReady(): Boolean
    fun canRebind(): Boolean = sessionReady() || refusal() != null
    fun transportStatus(): String = ""
    fun refusal(): SessionRefusal?
    fun dataPathReady(): Boolean
    fun legacyDataPathActive(): Boolean = false
    fun dataPathNoResponse(now: Long): Boolean
    fun readyPath3(): Pair<Network, Long>? = null
    fun updatePhysicalPath(target: Network, observed: PhysicalPath?): Boolean
    fun rebind(target: Network, path: PhysicalPath?)
    fun checkDataPath(now: Long): Boolean
    fun lease(): DatagramTransport
    fun setControlPorts(updated: ServerSession): Unit = throw UnsupportedOperationException()
    suspend fun requestSessionAdmin(operation: UUID, command: ByteArray, isCurrent: () -> Boolean): JSONObject =
        throw AdministrationPreflightError("session_admin_unsupported")
    fun checkAdministrationUdp(ticket: JSONObject, confirmEntry: Boolean, measurement: UdpMeasurement?, isCurrent: () -> Boolean): Boolean = false
}

internal data class ProtocolProvider(
    val prefix: String,
    val parse: (String) -> ServerQr,
    val clientId: (String) -> String,
    val open: (Context, Network, ServerSession, PhysicalPath?) -> ProtocolTransport,
    val validatePackage: (String) -> Unit = {},
    val replacePorts: ((ServerQr, Int, Int) -> String)? = null,
)

internal class ProtocolCatalog(vararg providers: ProtocolProvider) {
    private val registered = providers.associateBy { it.prefix }

    init {
        require(registered.size == providers.size && registered.keys.all { it.length > 1 && it.indexOf(':') == it.lastIndex })
    }

    private fun find(value: String) = registered[value.substring(0, value.indexOf(':') + 1)]
    fun recognizes(value: String) = find(value) != null
    fun provider(value: String) = requireNotNull(find(value)) { "Неизвестный формат приглашения MIGA" }
    fun open(context: Context, network: Network, profile: ServerSession, path: PhysicalPath?,
             purposeRole: String = ""): ProtocolTransport {
        val provider = provider(profile.invitation)
        if (purposeRole.isEmpty() || provider.prefix !in setOf("miga2:", "miga37:"))
            return provider.open(context, network, profile, path)
        if (provider.prefix == "miga37:") {
            require(profile.outer == null)
            if (parseAccess37(profile.invitation).awg) return provider.open(context, network, profile, path)
        }
        return ProtocolV2Transport(context, network, profile, path, purposeRole)
    }
}

internal val protocols = ProtocolCatalog(
    ProtocolProvider("miga37:", ::parseAccess37, { parseAccess37(it).clientId },
        { context, network, profile, path ->
            require(profile.outer == null)
            if (parseAccess37(profile.invitation).awg) AwgTransport(context, network, profile)
            else ProtocolV2Transport(context, network, profile, path)
        }, { parseAccess37(it).requireShareable() }),
    ProtocolProvider("miga2:", ::parseV2Invitation, ::v2ClientId,
        { context, network, profile, path -> ProtocolV2Transport(context, network, profile, path) },
        ::validateV2Package, ::replaceV2Ports),
)
