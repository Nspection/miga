package org.miga.android

import org.miga.core.ConnectionState

/** Main-thread state for one VPN start. A local socket alone does not establish a working route. */
internal class ConnectionProgress {
    data class Summary(val phase: Phase, val ready: Int, val authenticated: Int)
    private val failedOrReady = mutableSetOf<String>()

    fun reset() = failedOrReady.clear()

    fun measure(servers: Map<String, ServerStatus>, direct: ConnectionState?,
                authenticated: (String) -> Boolean, legacy: (String) -> Boolean): Summary {
        var ready = 0
        var verified = 0
        var failure = false
        failedOrReady.retainAll(servers.keys)
        for ((id, server) in servers) {
            val rejected = server.noResponse || server.refusalReason != 0 ||
                server.state == ConnectionState.RETRYING || server.revision == -1
            val running = server.state == ConnectionState.RUNNING && !rejected
            val valid = running && authenticated(id)
            if (valid || (running && legacy(id))) {
                ready++
                if (valid) verified++
                failedOrReady.add(id)
            } else {
                if (rejected) failedOrReady.add(id)
                if (id in failedOrReady) failure = true
            }
        }
        val phase = when {
            direct != ConnectionState.RUNNING && ready > 0 -> Phase.PARTIAL
            direct == ConnectionState.RETRYING -> Phase.RETRYING
            direct != ConnectionState.RUNNING -> Phase.WAITING
            servers.isEmpty() -> Phase.RUNNING
            servers.values.all { it.state == ConnectionState.WAITING_NETWORK } -> Phase.WAITING
            servers.values.all { it.refusalReason != 0 } -> Phase.BUSY
            servers.values.all { it.noResponse } -> Phase.NO_RESPONSE
            ready == servers.size -> if (ready == verified) Phase.REPLIED else Phase.LEGACY_REPLY
            ready > 0 && failure -> Phase.PARTIAL
            servers.values.any { it.state == ConnectionState.RUNNING } -> Phase.RUNNING
            servers.values.any { it.state == ConnectionState.RETRYING } -> Phase.RETRYING
            else -> Phase.STARTING
        }
        return Summary(phase, ready, verified)
    }
}
