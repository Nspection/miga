using System.IO;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    private RoutingListsDocument? _routingLibrary;
    private bool _keepSplitAfterLastProfile;
    public bool HasRoutingLibrary => _routingLibrary != null;
    public bool UsingRoutingLibrary => _routingLibrary?.Enabled == true;
    public bool CanEditOrdinaryRules => !UsingRoutingLibrary;
    internal ILookup<string, string> RuleSources(ServerTabViewModel server, RedirectKind kind)
    {
        var lists = RoutingListsCompiler.Normalize(_routingLibrary!).Lists;
        return lists.Where(list => list.Enabled && list.Server == "vpn:" + server.ProfileId)
            .SelectMany(list => (kind switch
            {
                RedirectKind.Process => list.Apps,
                RedirectKind.Domain => list.Domains,
                _ => list.Ipv4
            }).Select(value => (value, list.Name)))
            .ToLookup(pair => pair.value, pair => pair.Name, StringComparer.OrdinalIgnoreCase);
    }

    private void RestoreRoutingLibrary(ClientConfig config)
    {
        _keepSplitAfterLastProfile = config.KeepSplitAfterLastProfile;
        _routingLibrary = config.RoutingLists == null ? null : RoutingListsCompiler.Clone(config.RoutingLists);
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
        if (includeRules && _routingLibrary != null)
        {
            config.RoutingLists = RoutingListsCompiler.Clone(_routingLibrary);
            RoutingListsCompiler.BindOrdinaryToSharedIds(config.RoutingLists, config.Servers);
        }
    }

    internal void SwitchRoutingLibrary(bool enabled)
    {
        if (!CanInteractWithConfiguration || _routingLibrary == null || enabled == UsingRoutingLibrary) return;
        var config = CaptureClientConfig(validateMss: false);
        var library = config.RoutingLists!;
        if (enabled) library.Ordinary = RoutingListsCompiler.SnapshotOrdinary(config);
        library.Enabled = enabled;
        // Compile on a copy. A failed validation must not mutate the visible draft.
        RoutingListsCompiler.Compile(config, library, _routingLibrary);
        ClientConfigCodec.Validate(config);
        var tabs = SavedClientProfiles.ToArray();
        _editingRoutingBatch = true;
        try
        {
            _routingLibrary = library;
            for (int i = 0; i < tabs.Length; i++)
                tabs[i].ReplaceRoutingSnapshot(config.Servers[i]);
        }
        finally { _editingRoutingBatch = false; }
        NotifyLibraryChanged();
        RecalculateConflicts();
        UpdatePendingEdits();
        NotifyHomeStatus();
    }
}
