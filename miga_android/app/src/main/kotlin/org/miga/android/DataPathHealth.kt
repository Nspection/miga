package org.miga.android

internal class DataPathHealth {
    private var generation = 0L
    private var unansweredSince: Long? = null
    private var lastSend = 0L
    private var deadline: Long? = null
    private var nextIdleCheck: Long? = null
    private var failures = 0
    private var blockedSince: Long? = null
    private var localRecoveryRequested = false
    private var lastEscalation = 0L

    fun sent(now: Long) {
        lastSend = now
        if (unansweredSince == null) unansweredSince = now
    }

    fun replied() {
        nextIdleCheck = null
        blockedSince = null
        localRecoveryRequested = false
        unansweredSince = null
        deadline = null
        failures = 0
    }

    fun usePath(path: Long) {
        if (generation == path) return
        generation = path
        replied()
    }

    private fun idle(now: Long): Boolean = now - lastSend >= 60_000

    fun noResponse(now: Long, passiveOnly: Boolean = false): Boolean {
        if (passiveOnly) return unansweredSince?.let { now - it > 15_000 } == true
        return !idle(now) && (failures > 0 || deadline?.let { now >= it } == true)
    }

    // Local queue pressure is not a missed server response. Give the channel
    // 30s to make progress, then signal at most once until the path recovers.
    fun probeBlocked(now: Long): Boolean {
        val start = blockedSince ?: now.also { blockedSince = it }
        if (localRecoveryRequested || now - start < 30_000) return false
        localRecoveryRequested = true
        return true
    }

    // The control channel may survive a lost data path. Verify idle paths
    // even when no app is generating packets, using the usual retry budget.
    fun checkIncludingIdle(now: Long, probe: () -> Boolean): Boolean {
        if (generation != 0L && unansweredSince == null) {
            val due = nextIdleCheck ?: (now + 45_000).also { nextIdleCheck = it }
            if (now >= due) {
                val queued = try { probe() } catch (_: Exception) { return true }
                if (!queued) return probeBlocked(now)
                sent(now)
                deadline = now + 5_000
            }
            return false
        }
        return check(now, probe)
    }

    fun check(now: Long, probe: () -> Boolean): Boolean {
        val since = unansweredSince ?: return false
        if (idle(now)) {
            replied()
            return false
        }
        if (generation == 0L || now - since < 15_000) return false
        deadline?.let {
            if (now < it) return false
            deadline = null
            if (++failures >= 3) {
                replied()
                if (lastEscalation != 0L && now - lastEscalation < 15_000) return false
                lastEscalation = now
                return true
            }
        }
        val queued = try { probe() } catch (_: Exception) {
            replied()
            return true
        }
        if (!queued) return probeBlocked(now)
        blockedSince = null
        deadline = now + 5_000
        return false
    }
}
