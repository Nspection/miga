package org.miga.android.update

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.launch

/**
 * Long-lived owner of the reminder-mark persistence for a show confirmed after two real
 * rendered frames (MIGA-22 D1).
 *
 * [confirmFirstFrames] is synchronous: [UpdateNoticeController.confirmFirstFrames] commits
 * the open presentation and its UTC to memory before any suspension, then the DataStore write
 * is started in [scope]. That scope belongs to the coordinator (application / ViewModel
 * lifetime), NOT to the composable that rendered the card: dismiss ("Позже" / "×"), background,
 * navigation, install confirmation or a recomposition can cancel the screen's waiting effect
 * without losing the mark, without re-admitting the card and without starting a second write
 * for the same presentation.
 *
 * The store serializes competing grabs, and its production DataStore write is an atomic
 * compare-and-store that never lowers a newer mark. Late outcomes are applied monotonically
 * by the controller and can never reopen a dismissed card or undo a completed show.
 */
internal class UpdateNoticeOwner(
    private val controller: UpdateNoticeController,
    private val scope: CoroutineScope,
    private val store: UpdateLastShownStore,
    private val clock: () -> Long = { System.currentTimeMillis() },
) {
    /**
     * Called on the UI thread right after the second rendered frame. Returns true when this
     * call confirmed the show; at that moment [UpdateNoticeController.openKey] and
     * [UpdateNoticeController.lastShownUtcMillis] are already updated in memory.
     */
    fun confirmFirstFrames(key: String, eligible: Boolean, nowUtcMillis: Long = clock()): Boolean {
        if (!controller.confirmFirstFrames(key, eligible, nowUtcMillis)) return false
        // The in-memory commit is done. The write is handed to the long-lived scope in the
        // same synchronous call, so cancelling the caller right now cannot drop it.
        scope.launch {
            // reserve() never swallows CancellationException: cancellation of the owner's
            // scope simply stops this coroutine; the in-memory mark stays recorded.
            val outcome = store.reserve(nowUtcMillis)
            controller.onReservationResult(
                key,
                outcome,
                shownAtUtcMillis = nowUtcMillis,
                nowUtcMillis = clock(),
            )
        }
        return true
    }
}
