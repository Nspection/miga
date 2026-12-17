package org.miga.android.update

import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

/**
 * Presentation state machine for the single in-app update card (MIGA-22 review 3, 4).
 *
 * Invariants:
 *  - nothing is admitted before the persisted reminder mark has been read successfully: a
 *    slow DataStore read is not "no mark", and a failed read is never an empty history;
 *  - a late mark that makes the reminder not due cancels a pending (not yet reserved) show;
 *  - observations only ever raise the known mark: an older/null read started before a
 *    reservation (or arriving after dismissal) never undoes a newer write;
 *  - a rejected reservation caused by a competing show cancels the losing card and adopts
 *    the mark that won the race;
 *  - a visible frame whose mark could not be persisted is remembered in memory: the same
 *    card stays open (no flicker, no write loop) and is not re-admitted on the next tick;
 *  - an already reserved/open show is continued (also after its own first frame wrote the
 *    mark) and is never hidden by that mark or by a rejection of another presentation;
 *  - a different offer key ends the presentation; loss of page/lifecycle eligibility only
 *    hides it temporarily.
 *
 * The controller is hoisted out of the page composables (MigaApp.kt) so switching pages or
 * returning from the background does not forget the open presentation. All clock values are
 * passed in explicitly, so the behaviour is covered by JVM regression tests.
 */
@Stable
internal class UpdateNoticeController {
    /** True after the most recent read of the persisted mark completed successfully. */
    var readComplete by mutableStateOf(false)
        private set
    var lastShownUtcMillis by mutableStateOf<Long?>(null)
        private set

    /** Offer admitted for display and waiting for its first rendered frames/reservation. */
    var pendingKey by mutableStateOf<String?>(null)
        private set

    /** Offer whose first frame was rendered and whose presentation stays open. */
    var openKey by mutableStateOf<String?>(null)
        private set

    /** Key of the card that should be rendered right now (pending or open). */
    val visibleKey: String? get() = openKey ?: pendingKey

    /** First successful read. `null` means the store was read and holds no mark yet. */
    fun onStoredMarkRead(value: Long?, nowUtcMillis: Long) =
        onStoredMarkRead(UpdateLastShownRead.Known(value), nowUtcMillis)

    fun onStoredMarkRead(result: UpdateLastShownRead, nowUtcMillis: Long) =
        applyReadResult(result, nowUtcMillis)

    /**
     * A later observation of the persisted mark (return to foreground, re-entered page).
     * It never removes a newer mark known in this process and never hides an open card.
     */
    fun onStoredMarkObserved(value: Long?, nowUtcMillis: Long) =
        onStoredMarkObserved(UpdateLastShownRead.Known(value), nowUtcMillis)

    fun onStoredMarkObserved(result: UpdateLastShownRead, nowUtcMillis: Long) =
        applyReadResult(result, nowUtcMillis)

    private fun applyReadResult(result: UpdateLastShownRead, nowUtcMillis: Long) {
        when (result) {
            is UpdateLastShownRead.Known -> {
                readComplete = true
                applyStoredMark(result.atUtcMillis, nowUtcMillis)
            }
            UpdateLastShownRead.Failed -> {
                // Unknown history is not an empty history. New admissions stay blocked until
                // a later read succeeds; the already known (in-memory) mark is not erased.
                readComplete = false
            }
        }
    }

    private fun applyStoredMark(value: Long?, nowUtcMillis: Long) {
        if (value != null) {
            val current = lastShownUtcMillis
            // Monotonic: a slow read that started before our own reservation (or a stale
            // file value observed after dismissal) may be older than the mark we already
            // know. It must never roll the 24 h interval back.
            if (current == null || value > current) lastShownUtcMillis = value
        }
        val pending = pendingKey
        if (pending != null && !UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) {
            // The mark belongs to a presentation that was actually made (another instance
            // won or a slow read arrived): the not-yet-confirmed card must not stay visible.
            pendingKey = null
        }
    }

    /**
     * Admission / continuation. [offerKey] is the key of the currently fresh verified offer
     * (null when there is none); [eligible] says whether the current page, resumed lifecycle,
     * stage and dialogs allow presenting it. Returns true while the card should be rendered.
     */
    fun evaluate(offerKey: String?, eligible: Boolean, nowUtcMillis: Long): Boolean {
        if (offerKey == null) {
            pendingKey = null
            openKey = null
            return false
        }
        // A different offer/context invalidates the previous admission and its open card.
        if ((pendingKey != null && pendingKey != offerKey) || (openKey != null && openKey != offerKey)) {
            pendingKey = null
            openKey = null
        }
        if (openKey == offerKey) {
            // Already reserved (or a visible frame whose write failed): continue the open
            // presentation even though the mark written by its own first frame makes
            // "due" false. Only loss of eligibility hides it.
            return eligible
        }
        if (pendingKey == offerKey) {
            if (!eligible) return false
            if (!readComplete || !UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) {
                // A failed read means the history is unknown: the pending card must not be
                // shown (and is re-admitted only after a successful read and a due check).
                pendingKey = null
                return false
            }
            return true
        }
        // New admission: only after the persisted mark was read successfully and the
        // installation-wide interval elapsed.
        if (!eligible || !readComplete) return false
        if (!UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) return false
        pendingKey = offerKey
        return true
    }

    /**
     * Called after the card has been part of two real frames. Returns true only when the show
     * is still admitted, so the caller may call reserveNotificationShown. Anything else
     * (key change, late mark, failed read, lost eligibility) cancels the pending show and
     * returns false.
     */
    fun confirmFirstFrames(key: String, eligible: Boolean, nowUtcMillis: Long): Boolean {
        if (pendingKey != key) return false
        if (!eligible || !readComplete || !UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) {
            pendingKey = null
            return false
        }
        return true
    }

    /**
     * Result of coordinator.reserveNotificationShown(key, now).
     *  - Granted opens the card and remembers the written instant;
     *  - AlreadyShown (a competing presentation won) cancels the losing card and adopts the
     *    persisted mark that makes it not due;
     *  - Unavailable means the card's visible frames could not be persisted and no mark won:
     *    the frame is remembered in memory, the same card stays open and no new admission
     *    (and therefore no new write attempt) happens on the following ticks;
     *  - Rejected means the offer/context/operation is no longer valid: withdraw it.
     * An already opened card is never reset by a rejected/slow read.
     */
    fun onReservationResult(key: String, outcome: UpdateShownReservation, nowUtcMillis: Long) {
        when (outcome) {
            UpdateShownReservation.Granted -> {
                if (pendingKey == key) {
                    pendingKey = null
                    openKey = key
                }
                // A write may have succeeded even if the show was canceled while in flight
                // (key change or a late mark): do not open it, but remember the mark.
                raiseMark(nowUtcMillis)
            }
            is UpdateShownReservation.AlreadyShown -> {
                if (pendingKey == key) pendingKey = null
                raiseMark(outcome.atUtcMillis)
                val pending = pendingKey
                if (pending != null && !UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) {
                    pendingKey = null
                }
            }
            UpdateShownReservation.Unavailable -> {
                if (pendingKey == key) {
                    // Two real frames were visible: count the show in memory so the next
                    // 500 ms tick cannot admit the same offer again (no flicker/write loop).
                    pendingKey = null
                    openKey = key
                    raiseMark(nowUtcMillis)
                }
            }
            UpdateShownReservation.Rejected -> {
                if (pendingKey == key) pendingKey = null
            }
        }
    }

    private fun raiseMark(value: Long) {
        val current = lastShownUtcMillis
        if (current == null || value > current) lastShownUtcMillis = value
    }

    /** "Позже" / ×: ends this presentation; the mark of the rendered frames stays. */
    fun dismiss() {
        pendingKey = null
        openKey = null
    }
}
