package org.miga.android

/** Owned by one ordinary mirrored VPN route. Only IP traffic on the replacement
 * can confirm recovery. A handshake or a reply from the retiring target cannot. */
internal class MirrorCascade {
    enum class Action { CONTINUE, CLOSE_TARGET, OPEN_TARGET, REBUILD_ROUTE, COMPATIBILITY }
    private enum class Phase { NORMAL, CLOSING, VERIFYING, STALLED }
    private var phase = Phase.NORMAL
    private var deadline = 0L
    private var discoveryStarted = false
    val recovering get() = phase != Phase.NORMAL
    val closing get() = phase == Phase.CLOSING
    val verifying get() = phase == Phase.VERIFYING
    val stalled get() = phase == Phase.STALLED

    fun verifyNewTransit(now: Long) {
        phase = Phase.VERIFYING
        discoveryStarted = false
        deadline = now + 35_000
    }

    fun step(now: Long, ended: Boolean, dataReply: Boolean, probeFailed: Boolean,
             discoveryExpired: Boolean = false, ready: Boolean = false): Action {
        if (verifying && !ended && !dataReply && discoveryExpired) {
            phase = Phase.NORMAL
            return Action.COMPATIBILITY
        }
        if (verifying && dataReply && !ended) {
            phase = Phase.NORMAL
            return Action.CONTINUE
        }
        // A slow login can consume most of the retry window. Allow one complete
        // discovery round before deciding whether this server supports IP probes.
        if (verifying && ready && !discoveryStarted) {
            discoveryStarted = true
            deadline = maxOf(deadline, now + 16_000)
        }
        if (stalled || recovering && now >= deadline || verifying && (ended || probeFailed)) {
            phase = Phase.STALLED
            return Action.REBUILD_ROUTE
        }
        if (closing && ended) {
            phase = Phase.VERIFYING
            discoveryStarted = false
            return Action.OPEN_TARGET
        }
        if (!recovering && probeFailed) {
            deadline = now + 35_000
            phase = Phase.CLOSING
            return Action.CLOSE_TARGET
        }
        return Action.CONTINUE
    }
}

internal class V3Recovery(now: Long) {
    enum class Action { NORMAL, WAIT, PROBE, RESTART }

    private var lastCheck = now
    private var verifySince: Long? = null
    private var resumeSince: Long? = null
    private var probeQueued = false
    val verifying get() = verifySince != null || resumeSince != null
    var restart = false
        private set

    fun replied(now: Long) {
        lastCheck = now
        verifySince = null
        probeQueued = false
        restart = false
    }

    fun resuming(now: Long) {
        if (resumeSince == null) resumeSince = now
    }

    fun resumed(now: Long) {
        resumeSince = null
        replied(now)
    }

    fun resumeFailed(now: Long) {
        resumeSince = null
        if (verifySince == null) verifySince = now
    }

    fun probeSent() {
        probeQueued = true
    }

    fun check(now: Long): Action {
        val gap = now - lastCheck
        if (gap >= 600_000) restart = true
        if (gap >= 60_000) {
            verifySince = now
            probeQueued = false
        }
        lastCheck = now
        val resume = resumeSince
        val since = verifySince
        val timeout = if (resume != null) 10_000 else 2_250
        if ((resume != null && now - resume >= 35_000) || (since != null && now - since >= timeout))
            restart = true
        return when {
            restart -> Action.RESTART
            resume != null || probeQueued -> Action.WAIT
            since != null -> Action.PROBE
            else -> Action.NORMAL
        }
    }
}

/** Data readiness after a failed direct route is independent of Resume's control exchange. */
internal class V3DataRecovery {
    enum class Action { WAIT, CHECK_IP, REOPEN, VERIFIED, COMPATIBILITY }
    private enum class Phase { NORMAL, RESUMING, CHECKING_REPLACEMENT, RESUME_FAILED }
    private var phase = Phase.NORMAL
    val pending get() = phase != Phase.NORMAL

    fun failed() {
        if (!pending) phase = Phase.RESUMING
    }

    fun checkActivePath(checkIp: () -> Boolean): Boolean {
        if (checkIp()) return true
        failed()
        return false
    }

    fun replacement() {
        phase = Phase.CHECKING_REPLACEMENT
    }

    fun resumeFailed() {
        if (pending) phase = Phase.RESUME_FAILED
    }

    fun ipReply() {
        phase = Phase.NORMAL
    }

    fun check(dataReply: Boolean, discoveryExpired: Boolean): Action = when (phase) {
        Phase.NORMAL, Phase.RESUMING -> Action.WAIT
        Phase.RESUME_FAILED -> Action.REOPEN
        Phase.CHECKING_REPLACEMENT -> when {
            dataReply -> Action.VERIFIED.also { ipReply() }
            discoveryExpired -> Action.COMPATIBILITY.also { ipReply() }
            else -> Action.CHECK_IP
        }
    }
}
