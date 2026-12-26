package org.miga.android.update

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch

/**
 * Main-thread only. Keep a pending system request across Activity recreation,
 * never retain a paused Activity or persist an Intent supplied by the installer.
 * Process death falls back to the verified, explicit continuation.
 */
internal class InstallConfirmation<T> {
    private var launcher: ((T) -> Unit)? = null
    private var session: Int? = null
    private var pending: (((T) -> Unit) -> Unit)? = null

    fun attach(host: (T) -> Unit) {
        launcher = host
        deliver()
    }

    fun detach(host: (T) -> Unit) {
        if (launcher === host) launcher = null
    }

    fun offer(id: Int, request: ((T) -> Unit) -> Unit) {
        if (session == id) return
        session = id
        pending = request
        deliver()
    }

    fun finish(id: Int) {
        if (session == id) {
            session = null
            pending = null
        }
    }

    private fun deliver() {
        val host = launcher ?: return
        val request = pending ?: return
        pending = null // consume before calling out, including reentrant callbacks
        request(host)
    }
}

/** One tap may race the final IO sweep after the UI has already become actionable. */
internal class InstallAfterCleanup(private val scope: CoroutineScope) {
    private var waitingFor: Job? = null

    fun defer(current: Job?, stillCurrent: () -> Boolean, action: () -> Unit): Boolean {
        if (current == null || !current.isActive) return false
        if (waitingFor === current) return true
        waitingFor = current
        scope.launch {
            current.join()
            if (waitingFor !== current) return@launch
            waitingFor = null
            if (!current.isCancelled && stillCurrent()) action()
        }
        return true
    }
}

internal fun restoreAfterUpdate(
    previouslyActive: Boolean, success: Boolean, stoppedForInstall: Boolean,
    installed: Long?, target: Long,
): Boolean = previouslyActive && if (success) installed == target else stoppedForInstall

internal enum class ForegroundRestore { WAIT, START, DONE }

internal fun foregroundRestore(wanted: Boolean, busyOrActive: Boolean, applied: Boolean): ForegroundRestore = when {
    !wanted || applied -> ForegroundRestore.DONE
    busyOrActive -> ForegroundRestore.WAIT
    else -> ForegroundRestore.START
}
