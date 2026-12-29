using System;

namespace MIGA_Agent.Updater
{
    /// <summary>What the window has to do with the single update notice after an evaluation.</summary>
    public enum UpdateNoticeDecision
    {
        None = 0,
        Show = 1,
        Hide = 2
    }

    /// <summary>Result of the first rendered frame of an admitted notice.</summary>
    public enum UpdateNoticeCommitResult
    {
        None = 0,
        /// <summary>Blocked before the frame: no timestamp is consumed; retry when unblocked.</summary>
        Deferred = 1,
        /// <summary>The card was really rendered: persist <see cref="UpdateNoticeController.LastShownAtUtc"/>.</summary>
        Recorded = 2,
        /// <summary>The admission is no longer valid (context changed, failed read or the reminder is not due).</summary>
        Hide = 3
    }

    /// <summary>
    /// Pure presentation controller for the in-app update notice (MIGA-22 review 2, 4).
    /// It separates continuing an already-open presentation from admitting a new one:
    ///  - <see cref="Evaluate"/> admits a fresh offer only when the persisted reminder mark
    ///    was read successfully and the 24 h interval elapsed;
    ///  - a failed read (corrupt/unreadable last-shown.json) is not an empty history: new
    ///    admissions stay blocked until a later read succeeds (manual update is unaffected);
    ///  - an open card (first frame committed) is continued by later ticks/activations and is
    ///    not re-gated by the mark that its own first frame just wrote, nor hidden by a
    ///    later read error;
    ///  - observations only ever raise the known mark: a late older/null read never undoes a
    ///    newer write made by this window (the first-frame in-memory mark also covers a
    ///    failed <see cref="UpdateLastShownStore.RecordShown"/>);
    ///  - a temporary blocker (minimized window, dialog, install operation) hides the card but
    ///    keeps the admission, so the same presentation comes back when unblocked without a
    ///    second "shown" record;
    ///  - a different offer/context ends the admission;
    ///  - dismissing before the first frame records nothing and cannot be committed later.
    /// All times are explicit UTC values so the behaviour is covered without a WPF dispatcher.
    /// </summary>
    public sealed class UpdateNoticeController
    {
        private DateTimeOffset? lastShownAtUtc;
        private bool markKnown;
        private string? offerKey;
        private bool awaitingFirstFrame;
        private bool open;
        private bool wantVisible;

        public UpdateNoticeController(DateTimeOffset? lastShownAtUtc = null)
        {
            this.lastShownAtUtc = lastShownAtUtc;
            markKnown = true;
        }

        public UpdateNoticeController(UpdateStoredMark storedMark)
        {
            ApplyMark(storedMark, out var known);
            markKnown = known;
        }

        /// <summary>The persisted mark observed at startup, or the last recorded presentation.</summary>
        public DateTimeOffset? LastShownAtUtc => lastShownAtUtc;

        /// <summary>True when the most recent mark read produced a definite answer.</summary>
        public bool IsMarkKnown => markKnown;

        /// <summary>Offer key the current admission/presentation belongs to.</summary>
        public string? OfferKey => offerKey;

        public bool IsAwaitingFirstFrame => awaitingFirstFrame;

        /// <summary>True after the first frame was committed and before dismissal/invalidation.</summary>
        public bool IsOpen => open;

        /// <summary>True while the card should be visible according to the last evaluation.</summary>
        public bool WantsVisible => wantVisible;

        internal bool TryReplaceOpenOffer(string previousKey, string newKey)
        {
            if (!open || !string.Equals(offerKey, previousKey, StringComparison.Ordinal)) return false;
            offerKey = newKey;
            return true;
        }

        /// <summary>
        /// Applies a new observation of the persisted mark (startup read, a periodic re-read
        /// or a window-presence re-read).
        ///  - Present raises the known mark (an older value never lowers a newer in-memory one);
        ///  - Missing is a known "no mark": it never clears a newer in-memory mark;
        ///  - Unreadable makes the history unknown again: new admissions are blocked until a
        ///    later successful read, but an open presentation is not destroyed.
        /// A pending (not yet rendered) admission is reconsidered by the next
        /// <see cref="Evaluate"/> call using the same rules as any other evaluation.
        /// </summary>
        public void ObserveStoredMark(UpdateStoredMark mark, DateTimeOffset nowUtc)
        {
            ApplyMark(mark, out var known);
            markKnown = known;
        }

        private void ApplyMark(UpdateStoredMark mark, out bool known)
        {
            switch (mark.Status)
            {
                case UpdateStoredMarkStatus.Present:
                    known = true;
                    if (mark.LastShownAtUtc is { } value && (lastShownAtUtc is null || value > lastShownAtUtc.Value))
                        lastShownAtUtc = value;
                    break;
                case UpdateStoredMarkStatus.Missing:
                    known = true;
                    // No mark on disk. Never clear a newer mark already known in memory (e.g.
                    // the first-frame mark whose RecordShown failed): that would re-admit the
                    // same card before the 24 h interval.
                    break;
                default:
                    // Unreadable/corrupt is not the same as absent. Keep the last known value
                    // (monotonic observations) but block new admissions until a good read.
                    known = false;
                    break;
            }
        }

        /// <summary>
        /// Applies one evaluation of the current state.
        /// <paramref name="offerKey"/> is the key of the verified, fresh offer matching the
        /// current source/channel/installed version (null when there is none).
        /// <paramref name="presentationAllowed"/> is true only when the window is shown,
        /// restored, not minimized, has no visible owned window/dialog and no install
        /// operation is in progress.
        /// </summary>
        public UpdateNoticeDecision Evaluate(string? offerKey, bool presentationAllowed, DateTimeOffset nowUtc)
        {
            if (offerKey == null)
                return Reset(wantVisible);

            if (this.offerKey != null && !string.Equals(this.offerKey, offerKey, StringComparison.Ordinal))
            {
                // A different offer/context invalidates both the admission and the open card.
                Reset(false);
            }

            if (!presentationAllowed)
            {
                // Temporary blocker: hide the card, keep the admission/open presentation so
                // the same show continues when the block clears.
                var wasVisible = wantVisible;
                wantVisible = false;
                return wasVisible ? UpdateNoticeDecision.Hide : UpdateNoticeDecision.None;
            }

            if (this.offerKey == null)
            {
                // New admission: only after a successful read of the persisted mark and the
                // 24 h installation-wide interval elapsed. A failed/corrupt read blocks it.
                if (!markKnown || !UpdateNotificationRules.IsReminderDue(nowUtc, lastShownAtUtc))
                {
                    var wasVisible = wantVisible;
                    wantVisible = false;
                    return wasVisible ? UpdateNoticeDecision.Hide : UpdateNoticeDecision.None;
                }
                this.offerKey = offerKey;
                awaitingFirstFrame = true;
                open = false;
                wantVisible = true;
                return UpdateNoticeDecision.Show;
            }

            if (awaitingFirstFrame && (!markKnown || !UpdateNotificationRules.IsReminderDue(nowUtc, lastShownAtUtc)))
            {
                // The pending admission is no longer valid (a newer mark arrived, or the
                // reminder mark became unreadable before the first frame): withdraw it
                // without recording anything. The card is re-admitted later only when due.
                return Reset(wantVisible);
            }

            // Same offer: a pending first frame stays visible; an open presentation is
            // continued by later ticks and reactivations without re-checking the due period
            // (its own first frame has just written lastShownAtUtc) and without a new record.
            if (!wantVisible)
            {
                wantVisible = true;
                return UpdateNoticeDecision.Show;
            }
            return UpdateNoticeDecision.None;
        }

        /// <summary>
        /// Called for the first rendered frame of the admitted card. Re-validates the same
        /// inputs as <see cref="Evaluate"/>. Returns <see cref="UpdateNoticeCommitResult.Recorded"/>
        /// exactly once per admitted presentation; the caller then persists the current UTC
        /// instant as the actual show time. The instant stays in memory even if that write
        /// fails, so the same card is not re-admitted before its 24 h interval.
        /// </summary>
        public UpdateNoticeCommitResult CommitFirstFrame(string? offerKey, bool presentationAllowed, DateTimeOffset nowUtc)
        {
            if (this.offerKey == null || !awaitingFirstFrame)
                return UpdateNoticeCommitResult.None;

            if (offerKey == null || !string.Equals(this.offerKey, offerKey, StringComparison.Ordinal))
            {
                // Context changed before the card got its first frame: nothing is recorded.
                Reset(wantVisible);
                return UpdateNoticeCommitResult.Hide;
            }

            if (!presentationAllowed)
            {
                // Minimized/dialog/operation before the frame: do not consume the reminder.
                // The admission stays pending and is retried when the window is eligible again.
                wantVisible = false;
                return UpdateNoticeCommitResult.Deferred;
            }

            if (!markKnown || !UpdateNotificationRules.IsReminderDue(nowUtc, lastShownAtUtc))
            {
                // A persisted mark (or another window) owns the interval now, or the history
                // is unreadable: nothing is recorded and the pending admission is withdrawn.
                Reset(wantVisible);
                return UpdateNoticeCommitResult.Hide;
            }

            awaitingFirstFrame = false;
            open = true;
            wantVisible = true;
            lastShownAtUtc = nowUtc;
            return UpdateNoticeCommitResult.Recorded;
        }

        /// <summary>
        /// "Позже" / "×": ends this presentation. When the first frame was already committed,
        /// <see cref="LastShownAtUtc"/> stays as the anchor of the 24 h interval. Dismissing
        /// a card that was never rendered consumes nothing.
        /// </summary>
        public void Dismiss()
        {
            offerKey = null;
            awaitingFirstFrame = false;
            open = false;
            wantVisible = false;
        }

        private UpdateNoticeDecision Reset(bool wasVisible)
        {
            offerKey = null;
            awaitingFirstFrame = false;
            open = false;
            wantVisible = false;
            return wasVisible ? UpdateNoticeDecision.Hide : UpdateNoticeDecision.None;
        }
    }
}
