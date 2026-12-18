package org.miga.android.update

import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue

/**
 * Presentation state machine for the single in-app update card (MIGA-22 review 3, 4; D1).
 *
 * Invariants:
 *  - nothing is admitted before the persisted reminder mark has been read successfully: a
 *    slow DataStore read is not "no mark", and a failed read is never an empty history;
 *  - a late mark that makes the reminder not due cancels a pending (not yet confirmed) show;
 *  - observations only ever raise the known mark: an older/null read started before a
 *    reservation (or arriving after dismissal) never undoes a newer write;
 *  - [confirmFirstFrames] is the single commit point of a real show: after two rendered
 *    frames it synchronously records the open presentation and its UTC in memory, before any
 *    suspension. Dismissal, background, navigation, install confirmation or a late
 *    Unavailable/AlreadyShown/Rejected result of the persistence therefore cannot lose the
 *    time of the show or re-admit the card before the 24 h interval;
 *  - a late result only ever raises the mark (never lowers it) and never changes which
 *    presentation is visible;
 *  - an already confirmed/open show is continued (also after its own first frame wrote the
 *    mark) and is never hidden by that mark or by a result of another presentation;
 *  - a different offer key ends the presentation; loss of page/lifecycle eligibility only
 *    hides it temporarily.
 *
 * The controller is owned by the long-lived UpdateCoordinator (MigaApp reads
 * coordinator.notice) so switching pages, backgrounding and configuration changes do not
 * forget the open presentation or its in-memory mark. The DataStore write is owned by
 * [UpdateNoticeOwner] in the coordinator scope, not by the composable effects. All clock
 * values are passed in explicitly, so the behaviour is covered by JVM regression tests.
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
        if (value != null) raiseMark(value, nowUtcMillis) else dropPendingIfNotDue(nowUtcMillis)
    }

    /**
     * Monotonic: a slow read that started before our own write (or a stale file value
     * observed after dismissal) may be older than the mark we already know. It must never
     * roll the 24 h interval back. Only a not-yet-confirmed admission is reconsidered.
     */
    private fun raiseMark(value: Long, nowUtcMillis: Long) {
        val current = lastShownUtcMillis
        if (current == null || value > current) lastShownUtcMillis = value
        dropPendingIfNotDue(nowUtcMillis)
    }

    private fun dropPendingIfNotDue(nowUtcMillis: Long) {
        val pending = pendingKey
        if (pending != null && !UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) {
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
     * Called after the card has been part of two real rendered frames. THIS is the commit
     * point of a show: on success the open presentation and [lastShownUtcMillis] are
     * recorded synchronously in memory, before the caller performs its first suspension.
     * The caller then hands the same instant to [UpdateNoticeOwner] for persistence in the
     * long-lived coordinator scope. Anything else (key change, late mark, failed read, lost
     * eligibility) cancels the pending show and returns false without recording anything:
     * a show is only charged after a confirmed visible frame.
     */
    fun confirmFirstFrames(key: String, eligible: Boolean, nowUtcMillis: Long): Boolean {
        if (pendingKey != key) return false
        if (!eligible || !readComplete || !UpdateReminderRules.isDue(nowUtcMillis, lastShownUtcMillis)) {
            pendingKey = null
            return false
        }
        // Two real frames were rendered: the show has happened. Record it NOW (no suspend),
        // so cancellation of the waiting screen effect cannot lose it, and open the card so a
        // following tick can never admit the same offer again before the 24 h interval.
        pendingKey = null
        openKey = key
        raiseMark(nowUtcMillis, nowUtcMillis)
        return true
    }

    /**
     * Late outcome of the long-lived persistence started by [UpdateNoticeOwner]. When it
     * arrives the show is already recorded in memory ([confirmFirstFrames]) and the card may
     * already be dismissed, hidden by background or replaced. A result may therefore ONLY
     * raise the known mark; it never changes which presentation is visible and never lowers
     * a newer mark:
     *  - Granted / Unavailable: the instant of this show is already the in-memory mark; it is
     *    raised once more (monotonic, a no-op when it is already recorded);
     *  - AlreadyShown: another presentation may have persisted a newer mark (clock rollback
     *    or a real competing show): adopt it only when it is newer than what we know;
     *  - Rejected: no mark won; nothing to adopt and nothing to undo.
     * [shownAtUtcMillis] is the confirmed instant of this show, [nowUtcMillis] the current
     * clock used to re-check only a pending admission of some other offer.
     */
    fun onReservationResult(
        key: String,
        outcome: UpdateShownReservation,
        shownAtUtcMillis: Long,
        nowUtcMillis: Long = shownAtUtcMillis,
    ) {
        when (outcome) {
            UpdateShownReservation.Granted -> raiseMark(shownAtUtcMillis, nowUtcMillis)
            is UpdateShownReservation.AlreadyShown -> raiseMark(outcome.atUtcMillis, nowUtcMillis)
            UpdateShownReservation.Unavailable -> raiseMark(shownAtUtcMillis, nowUtcMillis)
            UpdateShownReservation.Rejected -> Unit
        }
    }

    /** "Позже" / ×: ends this presentation; the mark of the rendered frames stays. */
    fun dismiss() {
        pendingKey = null
        openKey = null
    }
}
