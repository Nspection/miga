package org.miga.android.update

import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

/**
 * Presentation state machine for the single in-app update card (MIGA-22 review 3).
 *
 * Invariants:
 *  - nothing is admitted before the persisted reminder mark has been read: a slow DataStore
 *    read after a restart is not the same as "no mark" (the initial null must not allow a show);
 *  - a late mark that makes the reminder not due cancels a pending (not yet reserved) show;
 *  - a rejected reservation cancels the losing show and picks up the mark that won the race;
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
    /** True only after the first read of the persisted mark has completed. */
    var readComplete by mutableStateOf(false)
        private set
    var lastShownUtcMillis by mutableStateOf<Long?>(null)
        private set

    /** Offer admitted for display and waiting for its first rendered frames/reservation. */
    var pendingKey by mutableStateOf<String?>(null)
        private set

    /** Offer whose first frame was rendered and whose DataStore reservation succeeded. */
    var openKey by mutableStateOf<String?>(null)
        private set

    /** Key of the card that should be rendered right now (pending or open). */
    val visibleKey: String? get() = openKey ?: pendingKey

    /** Completes the first DataStore read. Before this [evaluate] never admits anything. */
    fun onStoredMarkRead(value: Long?, nowUtcMillis: Long) {
        readComplete = true
        applyStoredMark(value, nowUtcMillis)
    }

    /**
     * A later observation of the persisted mark (return to foreground, re-entered page).
     * It never un-reads the mark and never hides a successfully opened card.
     */
    fun onStoredMarkObserved(value: Long?, nowUtcMillis: Long) {
        if (!readComplete) readComplete = true
        applyStoredMark(value, nowUtcMillis)
    }

    private fun applyStoredMark(value: Long?, nowUtcMillis: Long) {
        lastShownUtcMillis = value
        val pending = pendingKey
        if (pending != null && !UpdateReminderRules.isDue(nowUtcMillis, value)) {
            // The mark belongs to a presentation that was actually made (another instance won
            // or a slow read arrived): the not-yet-confirmed card must not stay visible.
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
            // Already reserved: continue the open presentation even though the mark written by
            // its own first frame makes "due" false. Only loss of eligibility hides it.
            return eligible
        }
        if (pendingKey == offerKey) {
            if (!eligible) return false
            if (!readComplete || !UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) {
                pendingKey = null
                return false
            }
            return true
        }
        // New admission: only after the persisted mark is known and the interval is due.
        if (!eligible || !readComplete) return false
        if (!UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) return false
        pendingKey = offerKey
        return true
    }

    /**
     * Called after the card has been part of two real frames. Returns true only when the show
     * is still admitted, so the caller may call reserveNotificationShown. Anything else
     * (key change, late mark, lost eligibility) cancels the pending show and returns false.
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
     * Result of coordinator.reserveNotificationShown(key, now). A granted reservation opens
     * the card; a rejected one cancels the losing show and picks up the persisted mark that
     * won the race. An already opened card is never reset by a rejected/slow read.
     */
    fun onReservationResult(key: String, granted: Boolean, storedAfter: Long?, nowUtcMillis: Long) {
        if (granted) {
            if (pendingKey == key) {
                pendingKey = null
                openKey = key
                lastShownUtcMillis = nowUtcMillis
            } else if (storedAfter != null && storedAfter > (lastShownUtcMillis ?: Long.MIN_VALUE)) {
                // The show was canceled while the write was in flight (key change or late
                // mark): do not open it, but remember the mark that was actually written.
                lastShownUtcMillis = storedAfter
            } else if (storedAfter == null && pendingKey == null && openKey == null) {
                lastShownUtcMillis = nowUtcMillis
            }
            return
        }
        if (pendingKey == key) pendingKey = null
        if (storedAfter != null) {
            lastShownUtcMillis = storedAfter
            val pending = pendingKey
            if (pending != null && !UpdateReminderRules.isDue(nowUtcMillis, storedAfter)) pendingKey = null
        }
    }

    /** "Позже" / ×: ends this presentation; the mark written at the first frame stays. */
    fun dismiss() {
        pendingKey = null
        openKey = null
    }
}
