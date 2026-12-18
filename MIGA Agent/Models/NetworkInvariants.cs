namespace MIGA_Agent.Models;

public sealed record ActivationReasons(bool Base, bool Primary, IReadOnlyList<string> RuleRefs, bool ManualOn, bool ManualOff)
{
    public bool DesiredEnabled => !ManualOff && (ManualOn || Base || Primary || RuleRefs.Count != 0);
}

/// <summary>
/// Pure activation/validator contract for MIGA-32. Persisted keeps only the final
/// enabled bool; PRIMARY, RULE, MANUAL and BASE are recomputed from the current draft.
/// </summary>
public static class NetworkInvariants
{
    public static ActivationReasons Reasons(ClientConfig baseline, ClientConfig draft, string profileId, bool? manualOverride = null)
    {
        var baseEnabled = baseline.Servers.FirstOrDefault(server => server.ProfileId == profileId)?.Enabled == true;
        var primaryIds = new HashSet<string>(StringComparer.Ordinal) { draft.PrimaryProfileId, draft.FullRoutingProfileId };
        if (draft.RoutingMode == "split" && draft.PrimaryProfileId.Length == 0)
            primaryIds.Add(draft.Servers.FirstOrDefault(server => server.Enabled && !server.RequiresInvitation)?.ProfileId ?? "");
        // F12: refs belong to the TARGET profile only (same facts as production
        // HasRuleReasons / Android ruleUsers): its own redirect rules and its enabled list
        // bindings. Other servers' bindings and global RuleLists flags are not its reasons.
        var refs = new List<string>();
        var server = draft.Servers.FirstOrDefault(row => row.ProfileId == profileId);
        if (server != null)
        {
            if (server.RedirectProcesses.Count != 0) refs.Add("Процессы: " + string.Join(", ", server.RedirectProcesses));
            if (server.RedirectDomains.Count != 0) refs.Add("Домены: " + string.Join(", ", server.RedirectDomains));
            if (server.RedirectIps.Count != 0) refs.Add("IP: " + string.Join(", ", server.RedirectIps));
            var label = string.IsNullOrWhiteSpace(server.ConnectionName)
                ? (string.IsNullOrWhiteSpace(server.ServerIp) ? server.ProfileId : server.ServerIp)
                : server.ConnectionName;
            foreach (var binding in server.Binding.Lists.Where(item => item.Value))
                refs.Add("Список " + binding.Key + " профиля " + label);
        }
        return new(baseEnabled, primaryIds.Contains(profileId), refs, manualOverride == true, manualOverride == false);
    }

    public static IReadOnlyList<string> Validate(ClientConfig config, string stage = "конфигурация")
    {
        var problems = new List<string>();
        foreach (var (label, id) in new[] { ("Основной сервер", config.PrimaryProfileId), ("Сервер полного режима", config.FullRoutingProfileId) })
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var server = config.Servers.FirstOrDefault(row => row.ProfileId == id);
            if (server is null) problems.Add($"{label} ссылается на отсутствующий профиль.");
            else if (!server.Enabled || server.HiddenFromRoutes || server.RequiresInvitation || !HasVpnAccess(server))
                problems.Add($"{label} «{Label(server)}» должен быть активен и доступен.");
        }
        foreach (var server in config.Servers)
        {
            var ruleRefs = server.RedirectProcesses.Concat(server.RedirectDomains).Concat(server.RedirectIps).ToArray();
            // A hidden admin-only row keeps its dormant routes for a later restore: it is
            // deliberately outside the VPN projection, not a rule on an "active" server.
            if (ruleRefs.Length != 0 && !server.HiddenFromRoutes && (!server.Enabled || server.RequiresInvitation))
                problems.Add($"Правила профиля «{Label(server)}» ссылаются на неактивный сервер: {string.Join(", ", ruleRefs)}.");
            foreach (var binding in server.Binding.Lists.Where(item => item.Value && !server.Enabled && !server.HiddenFromRoutes))
                problems.Add($"Список «{binding.Key}» ссылается на неактивный сервер «{Label(server)}».");
        }
        if (config.RoutingMode == "full" && config.FullRoutingProfileId.Length == 0)
            problems.Add("Полный режим не может быть включён без основного сервера.");
        return problems;
    }

    public static bool HasVpnAccess(ServerEntry server) =>
        server.Enabled && !server.HiddenFromRoutes && !server.RequiresInvitation && server.ProfileId is { Length: > 0 };
    private static string Label(ServerEntry server) =>
        string.IsNullOrWhiteSpace(server.ConnectionName) ? server.ServerIp : server.ConnectionName;
}
