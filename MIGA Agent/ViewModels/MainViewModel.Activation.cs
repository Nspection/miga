namespace MIGA_Agent.ViewModels;

/// <summary>
/// MIGA-32 / AC-F activation reasons (v4):
/// desiredEnabled = manualOverride ?? (BASE || PRIMARY || RULE).
/// A server used by a rule/list/redirect, or selected as the main one, is active in the
/// draft; when the last automatic reason disappears the automatic activation is reverted.
/// An explicit user decision (manual override) survives rule removal and is never
/// overridden by automation.
/// </summary>
public partial class MainViewModel
{
    private readonly Dictionary<string, bool> _manualOverrides = new(StringComparer.Ordinal);
    private bool _reconcilingActivation;

    internal bool IsAutoActivationReconciling => _reconcilingActivation;

    private static bool HasRuleReasons(ServerTabViewModel tab) =>
        tab.RedirectProcesses.Count != 0 || tab.RedirectDomains.Count != 0 || tab.RedirectIps.Count != 0 ||
        tab.RuleBinding.Lists.Values.Any(value => value);

    private bool IsSelectedPrimary(ServerTabViewModel tab) =>
        !string.IsNullOrWhiteSpace(tab.ProfileId) &&
        (IsFullRouting ? ReferenceEquals(FullRoutingServer, tab) : ReferenceEquals(SplitPrimaryServer, tab));

    internal bool? ManualOverrideOf(string profileId) =>
        _manualOverrides.TryGetValue(profileId, out bool value) ? value : null;

    private void ClearManualOverrides() => _manualOverrides.Clear();

    internal void ReconcileActivation()
    {
        if (_effectiveConfig is not { } baseline || _reconcilingActivation || _restoringEdits) return;
        _reconcilingActivation = true;
        try
        {
            foreach (var tab in SavedClientProfiles.ToArray())
            {
                if (tab.ProfileId is not { Length: > 0 } id || tab.HiddenFromRoutes || tab.RequiresInvitation) continue;
                // A brand-new unsaved tab has no persisted baseline row: its Enabled flag is
                // an editor choice until the first Apply (nothing to derive base from).
                if (!baseline.Servers.Any(row => row.ProfileId == id)) continue;
                bool baseEnabled = baseline.Servers.Any(row => row.ProfileId == id && row.Enabled && !row.HiddenFromRoutes);
                bool rules = HasRuleReasons(tab);
                bool primary = IsSelectedPrimary(tab);
                bool desired = _manualOverrides.TryGetValue(id, out bool manual)
                    ? manual
                    : baseEnabled || primary || rules;
                if (tab.Enabled == desired) continue;
                // Never derive a disabled state for a server that still has active reasons.
                if (!desired && (rules || primary)) continue;
                tab.Enabled = desired;
            }
        }
        finally { _reconcilingActivation = false; }
    }
}
