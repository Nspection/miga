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
        /// <summary>The admission is no longer valid (context changed or the reminder is not due).</summary>
        Hide = 3
    }

    /// <summary>
    /// Pure presentation controller for the in-app update notice (MIGA-22 review 2).
    /// It separates continuing an already-open presentation from admitting a new one:
    ///  - <see cref="Evaluate"/> admits a fresh offer only when the 24 h reminder is due;
    ///  - an open card (first frame committed) is continued by later ticks/activations and is
    ///    not re-gated by the mark that its own first frame just wrote;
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
        private string? offerKey;
        private bool awaitingFirstFrame;
        private bool open;
        private bool wantVisible;

        public UpdateNoticeController(DateTimeOffset? lastShownAtUtc = null)
        {
            this.lastShownAtUtc = lastShownAtUtc;
        }

        /// <summary>The persisted mark observed at startup, or the last recorded presentation.</summary>
        public DateTimeOffset? LastShownAtUtc => lastShownAtUtc;

        /// <summary>Offer key the current admission/presentation belongs to.</summary>
        public string? OfferKey => offerKey;

        public bool IsAwaitingFirstFrame => awaitingFirstFrame;

        /// <summary>True after the first frame was committed and before dismissal/invalidation.</summary>
        public bool IsOpen => open;

        /// <summary>True while the card should be visible according to the last evaluation.</summary>
        public bool WantsVisible => wantVisible;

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
                // New admission: only after the persisted mark is known and the 24 h
                // installation-wide interval elapsed.
                if (!UpdateNotificationRules.IsReminderDue(nowUtc, lastShownAtUtc))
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
        /// instant as the actual show time.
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

            if (!UpdateNotificationRules.IsReminderDue(nowUtc, lastShownAtUtc))
            {
                // A persisted mark (or another window) owns the interval now.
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
