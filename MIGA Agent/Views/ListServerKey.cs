using System.Linq;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views;

/// <summary>Lists always bind to "vpn:" + ProfileId; RuleKey is only the compiled-row key.</summary>
internal static class ListServerKey
{
    internal static string Of(ServerEntry row) =>
        !string.IsNullOrEmpty(row.ProfileId) ? "vpn:" + row.ProfileId : RoutingListsCompiler.RuleKey(row);

    internal static bool Matches(ServerEntry row, string? key) => key != null && Of(row) == key;

    internal static ServerTabViewModel? Find(MainViewModel model, string? key) =>
        key == null ? null : model.SavedClientProfiles.FirstOrDefault(tab =>
            !tab.RequiresInvitation && Of(tab.ToServerEntry()) == key);
}
