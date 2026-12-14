using System.IO;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    private RoutingState? _routingState;
    private bool _keepSplitAfterLastProfile;
    public bool HasRoutingLibrary => _routingState != null;
    public bool UsingRoutingLibrary => _routingState?.Enabled == true;
    public bool CanEditOrdinaryRules => !UsingRoutingLibrary;

    private void RestoreRoutingLibrary(ClientConfig config)
    {
        _keepSplitAfterLastProfile = config.KeepSplitAfterLastProfile;
        _routingState = config.RoutingState;
        NotifyLibraryChanged();
    }

    private void NotifyLibraryChanged()
    {
        OnPropertyChanged(nameof(HasRoutingLibrary));
        OnPropertyChanged(nameof(UsingRoutingLibrary));
        OnPropertyChanged(nameof(CanEditOrdinaryRules));
    }

    private void CaptureRoutingLibrary(ClientConfig config, bool includeRules)
    {
        config.KeepSplitAfterLastProfile = _keepSplitAfterLastProfile;
        if (includeRules) config.RoutingState = _routingState;
    }

    internal void SwitchRoutingLibrary(bool enabled)
    {
        if (!CanInteractWithConfiguration || enabled == UsingRoutingLibrary) return;
        var config = CaptureClientConfig(validateMss: false);
        if (enabled && _routingState?.Seeded != true && config.RuleLists.Count == 0)
        {
            foreach (var server in config.Servers)
            {
                if (server.ProfileId == null || server.RequiresInvitation) continue;
                var id = UserPackageCodec.StableId("miga-list/seed/vpn:" + server.ProfileId);
                var name = string.IsNullOrWhiteSpace(server.ConnectionName) ? server.ServerIp : server.ConnectionName.Trim();
                var list = new RuleList(id, name,
                    RuleCatalog.Normalize(RedirectKind.Process, [.. server.RedirectProcesses]),
                    RuleCatalog.Normalize(RedirectKind.Domain, [.. server.RedirectDomains]),
                    RuleCatalog.Normalize(RedirectKind.Ip, [.. server.RedirectIps]));
                config.RuleLists.Add(list);
                server.Binding = new(false, new() { [id] = list.Count != 0 });
            }
        }
        config.RoutingState = new(1, enabled, true);
        ClientConfigCodec.Validate(config);
        RulePlan.Create(config).EnsureUnambiguous();
        var tabs = SavedClientProfiles.ToArray();
        for (int i = 0; i < tabs.Length; i++) tabs[i].RuleBinding = config.Servers[i].Binding;
        RuleLists = config.RuleLists;
        _routingState = config.RoutingState;
        NotifyLibraryChanged();
        RecalculateConflicts();
        UpdatePendingEdits();
        NotifyHomeStatus();
    }
}
