namespace MIGA_Agent.Models;

public enum ApplyIssueKind { None, Validation, SaveFailed, ServiceRejected }

/// <summary>
/// Structured Apply failure/action state. UI actions are derived from the actual layers:
/// a draft allows retry/discard; saved-not-applied allows Apply saved without discard.
/// </summary>
public sealed record ApplyIssue(
    ApplyIssueKind Kind,
    bool HasDraft,
    bool HasAppliedLag,
    bool CanRetry,
    bool CanDiscard,
    bool CanApplyPersisted)
{
    public static ApplyIssue From(bool hasDraft, bool hasAppliedLag, bool failed) => failed
        ? new(ApplyIssueKind.ServiceRejected, hasDraft, hasAppliedLag, true, hasDraft, !hasDraft && hasAppliedLag)
        : new(ApplyIssueKind.None, hasDraft, hasAppliedLag, false, false, !hasDraft && hasAppliedLag);
}
