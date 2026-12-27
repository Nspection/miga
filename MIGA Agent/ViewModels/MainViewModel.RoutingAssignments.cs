namespace MIGA_Agent.ViewModels;

public sealed record RoutingAssignment(string Value, string Servers);

public partial class MainViewModel
{
    private bool _hadRoutingRules;
    private Services.RulePlan? _routingOverviewPlan;

    internal Services.CatalogImports CatalogImports { get; } = new();
    internal List<Models.RuleList> RuleLists { get; private set; } = [];

    private bool HasRoutingRules => RouteClientProfiles.Any(tab => tab.Enabled &&
        ((!UsingRoutingLibrary || tab.RuleBinding.Manual) && (tab.RedirectProcesses.Count > 0 || tab.RedirectDomains.Count > 0 || tab.RedirectIps.Count > 0)
        || UsingRoutingLibrary && RuleLists.Any(list => list.Count > 0 && tab.RuleBinding.Lists.GetValueOrDefault(list.Id))));

    internal void ListsChanged()
    {
        RecalculateConflicts();
        RefreshEditedRouting(offerSplit: true);
        UpdatePendingEdits();
    }

    internal Services.RulePlan PlanLists() =>
        _routingOverviewPlan ??= Services.RulePlan.Create(CaptureClientConfig(validateMss: false), checkPaused: true);

    internal Models.ClientConfig RoutingSnapshot() => CaptureClientConfig(validateMss: false);

    internal void ApplyManualActivation(ServerTabViewModel server, Models.RuleList kept)
    {
        _editingRoutingBatch = true;
        try
        {
            ReplaceIfChanged(server.RedirectProcesses, kept.Apps);
            ReplaceIfChanged(server.RedirectDomains, kept.Domains);
            ReplaceIfChanged(server.RedirectIps, kept.Ips);
            server.RuleBinding = server.RuleBinding with { Manual = true };
        }
        finally { _editingRoutingBatch = false; }

        static void ReplaceIfChanged(IList<RedirectItemViewModel> items, string[] keep)
        {
            if (items.Select(item => item.Value).SequenceEqual(keep)) return;
            items.Clear();
            foreach (var value in keep) items.Add(new RedirectItemViewModel(value));
        }
    }

    private bool CanDisableRoutes(ServerTabViewModel server)
    {
        if (_reconcilingActivation) return true;
        if (_restoringEdits || server.HiddenFromRoutes) return true;
        bool primary = server.ProfileId is { Length: > 0 } id &&
            ((IsFullRouting && FullRoutingProfileId == id) || (!IsFullRouting && PrimaryProfileId == id));
        var refs = server.RedirectProcesses.Select(item => item.Value)
            .Concat(server.RedirectDomains.Select(item => item.Value))
            .Concat(server.RedirectIps.Select(item => item.Value)).ToArray();
        if (primary || refs.Length != 0 || server.RuleBinding.Lists.Values.Any(value => value))
        {
            string reason = primary
                ? "Нельзя отключить основной сервер. Сначала выберите другой основной сервер."
                : $"Сервер «{server.DisplayName}» используется правилами: {string.Join(", ", refs)}. " +
                  "Сначала переназначьте или удалите эти правила.";
            _dialogService.ShowWarning(reason, "Сервер используется VPN");
            return false;
        }
        if (!_editingRoutingBatch && server.ProfileId is { Length: 32 } disabledId)
            _manualOverrides[disabledId] = false;
        return true;
    }

    private bool CanEnableRoutes(ServerTabViewModel server)
    {
        if (_reconcilingActivation) return true;
        if (!_restoringEdits && !_editingRoutingBatch && server.ProfileId is { Length: 32 } enabledId)
            _manualOverrides[enabledId] = true;
        if (!UsingRoutingLibrary || _restoringEdits || server.HiddenFromRoutes) return true;
        int index = SavedClientProfiles.ToList().IndexOf(server);
        if (index < 0) return true;
        var candidate = RoutingSnapshot();
        candidate.Servers[index].Enabled = true;
        try
        {
            Services.RulePlan.Validate(candidate);
            return true;
        }
        catch (System.IO.InvalidDataException ex)
        {
            _dialogService.ShowWarning($"Сервер «{server.DisplayName}» остался выключенным. Откройте «Маршрутизация» и отключите конфликтующие списки.\n\n{ex.Message}",
                "Конфликты маршрутов");
            return false;
        }
    }

    private void RefreshEditedRouting(bool offerSplit)
    {
        bool hasRules = HasRoutingRules;
        bool firstRule = hasRules && !_hadRoutingRules;
        _hadRoutingRules = hasRules;
        var primary = HomePrimary;
        bool fullAvailable = primary != null && !Servers.Any(tab => tab.Enabled && tab.RequiresInvitation) &&
            HomeProfiles.Count(tab => tab.ProfileId == primary.ProfileId) == 1;

        if (!hasRules || IsFullRouting && FullRoutingServer?.CanUseForFullRouting != true)
        {
            // Loading a saved split configuration must not expand the scope of its tunnel.
            bool savedEmptySplit = _effectiveConfig is { RoutingMode: "split" } saved &&
                saved.Servers.Any(row => !string.IsNullOrEmpty(row.ProfileId)) &&
                !saved.Servers.Any(row => row.Enabled && !row.HiddenFromRoutes &&
                    (row.RedirectProcesses.Count > 0 || row.RedirectDomains.Count > 0 || row.RedirectIps.Count > 0));
            bool full = fullAvailable && (IsFullRouting ||
                !hasRules && !savedEmptySplit && !_keepSplitAfterLastProfile && !HasRoutingLibrary);
            if (RoutingMode != (full ? "full" : "split") || full && FullRoutingServer != primary)
                SetRoutingSelection(primary, full);
        }
        if (offerSplit && firstRule && fullAvailable)
        {
            bool split = _dialogService.ShowYesNo("Добавлено первое правило маршрутизации. Включить раздельное туннелирование?", "Маршрутизация");
            SetRoutingSelection(primary, full: !split);
        }

        NotifyHomeStatus();
    }

    public IReadOnlyList<RoutingAssignment> GetRoutingAssignments(RedirectKind kind, ServerTabViewModel? excludeServer = null) =>
        IndexRoutingAssignments(kind, excludeServer)
            .Select(entry => new RoutingAssignment(entry.Key,
                string.Join(", ", entry.Value.Select(owner => owner.Server).Distinct().Select(RoutingServerLabel))))
            .ToList();

    // A null result leaves the ordinary edit path intact. A resolved conflict
    // commits its checked snapshot once, including any changed list assignments.
    private bool? ResolveManualEdit(RedirectKind kind, ServerTabViewModel target,
        List<(ServerTabViewModel Server, int Index)> removals, IEnumerable<string> values, bool replace, ref string report,
        Func<Models.ClientConfig, int, List<string>, bool>? resolve)
    {
        if (!UsingRoutingLibrary || !target.Enabled || !target.RuleBinding.Manual || IsFullRouting) return null;
        var servers = SavedClientProfiles.ToArray();
        int index = Array.IndexOf(servers, target);
        if (index < 0) return null;
        var candidate = RoutingSnapshot();
        List<string> Category(int i) => kind switch
        {
            RedirectKind.Process => candidate.Servers[i].RedirectProcesses,
            RedirectKind.Domain => candidate.Servers[i].RedirectDomains,
            _ => candidate.Servers[i].RedirectIps
        };
        foreach (var group in removals.GroupBy(row => row.Server))
        {
            int owner = Array.IndexOf(servers, group.Key);
            if (owner < 0) continue;
            foreach (int removed in group.Select(row => row.Index).OrderDescending()) Category(owner).RemoveAt(removed);
        }
        if (replace) Category(index).Clear();
        Category(index).AddRange(values);
        var warnings = Services.RulePlan.Create(candidate).Warnings;
        if (warnings.Count == 0) return null;
        if (resolve == null)
        {
            report = "Список не изменён. Правила активны на разных серверах. " + string.Join(Environment.NewLine, warnings.Take(5));
            return false;
        }
        try
        {
            if (!resolve(candidate, index, warnings))
            {
                report = "Изменения отменены. Черновик сохранён.";
                return false;
            }
            Services.RulePlan.Validate(candidate);
            Services.RulePlan.Create(candidate).EnsureUnambiguous();
            if (Category(index).Count > Services.ClientConfigCodec.MaxRuleCount)
                throw new System.IO.InvalidDataException("После разделения диапазонов слишком много правил.");
        }
        catch (System.IO.InvalidDataException ex)
        {
            report = ex.Message;
            return false;
        }
        ApplyRoutingChanges(kind, removals, () =>
        {
            for (int i = 0; i < servers.Length; i++)
                foreach (var (id, active) in candidate.Servers[i].Binding.Lists)
                    servers[i].RuleBinding.Lists[id] = active;
            var items = ItemsOf(target, kind);
            items.Clear();
            foreach (var rule in Category(index)) items.Add(new RedirectItemViewModel(rule));
        });
        report = "Пересечения устранены. Примените изменения для сохранения.";
        return true;
    }

    public bool AssignRoutingRules(RedirectKind kind, ServerTabViewModel target,
        IEnumerable<string> selected, string pasted, Func<string, IReadOnlyList<string>, bool> confirmTransfer, out string report,
        Func<Models.ClientConfig, int, List<string>, bool>? resolve = null, bool allowOverlaps = false)
    {
        if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning || Servers.Any(server => server.IsBusy) ||
            !Servers.Contains(target) || !target.CanShareProfile)
        {
            report = "Выберите сохранённый сервер для редактирования правил.";
            return false;
        }

        var indexed = IndexRoutingAssignments(kind);
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int duplicates = 0;
        int invalid = 0;
        int retained = 0;
        int added = 0;
        int moved = 0;
        var conflicts = new List<string>();
        var insertions = new List<string>();
        var removals = new List<(ServerTabViewModel Server, int Index)>();

        var input = selected.Select(value => (Value: value, Selected: true)).Concat(
            pasted.Split(['\r', '\n', ';', ','], StringSplitOptions.RemoveEmptyEntries)
                .Select(value => (Value: value, Selected: false)));

        foreach (var entry in input)
        {
            if (string.IsNullOrWhiteSpace(entry.Value)) continue;
            var value = RoutingRuleInput.Normalize(kind, entry.Value);
            if (value == null) { invalid++; continue; }
            if (!values.Add(value)) { duplicates++; continue; }

            if (!indexed.TryGetValue(value, out var owners))
            {
                insertions.Add(value);
                added++;
                continue;
            }

            // In library mode typed rules belong to this manual list. Only an
            // explicit transfer may remove rules from another manual list.
            if ((allowOverlaps || UsingRoutingLibrary && resolve != null) && !entry.Selected)
            {
                if (owners.Any(owner => owner.Server == target)) duplicates++;
                else { insertions.Add(value); added++; }
                continue;
            }
            var otherServers = owners.Select(owner => owner.Server).Where(server => server != target).Distinct().ToArray();
            if (otherServers.Length > 0)
            {
                if (!entry.Selected && kind != RedirectKind.Process) { retained++; continue; }
                conflicts.Add($"{value}: {string.Join(", ", otherServers.Select(RoutingServerLabel))} → {RoutingServerLabel(target)}");
                moved++;
            }
            else
            {
                duplicates++;
            }

            bool keep = false;
            foreach (var owner in owners)
            {
                if (owner.Server == target && !keep && ItemsOf(target, kind)[owner.Index].Value == value) keep = true;
                else removals.Add(owner);
            }
            if (!keep) insertions.Add(value);
        }

        report = $"Добавлено: {added}. Перенесено: {moved}. Повторы: {duplicates}. Некорректные строки: {invalid}.";
        if (retained > 0) report += $" Прежние назначения сохранены: {retained}.";
        if (values.Count == 0 && invalid == 0) report = "Выберите или введите хотя бы одно правило.";
        if (insertions.Count == 0 && removals.Count == 0) return false;
        // Manual-off veto (§3.11.1/AC-F3): a rule on a manually disabled server is rejected
        // before the draft changes; the user must enable the server explicitly first.
        if (insertions.Count > 0 && target.ProfileId is { Length: > 0 } vetoId && ManualOverrideOf(vetoId) == false)
        {
            report = $"Сервер «{target.DisplayName}» отключён вручную. Включите его явно, чтобы использовать в правиле.";
            return false;
        }

        int targetCount = ItemsOf(target, kind).Count + insertions.Count - removals.Count(owner => owner.Server == target);
        if (targetCount > Services.ClientConfigCodec.MaxRuleCount)
        {
            report = $"На одном сервере может быть до {Services.ClientConfigCodec.MaxRuleCount} правил каждого типа.";
            return false;
        }

        if (conflicts.Count > 0 && !confirmTransfer(RoutingServerLabel(target), conflicts))
        {
            report = "Перенос отменён. Назначения прежние.";
            return false;
        }

        if (!allowOverlaps && ResolveManualEdit(kind, target, removals, insertions, false, ref report, resolve) is bool handled) return handled;
        ApplyRoutingChanges(kind, removals, () =>
        {
            foreach (string value in insertions)
                ItemsOf(target, kind).Add(new RedirectItemViewModel(value));
        });
        return true;
    }

    public string GetRoutingRuleList(RedirectKind kind, ServerTabViewModel server) =>
        string.Join(Environment.NewLine, ItemsOf(server, kind).Select(rule => rule.Value));

    public bool ReplaceRoutingRules(RedirectKind kind, ServerTabViewModel target, string replacement,
        Func<string, IReadOnlyList<string>, bool> confirmReplacement, out string report,
        Func<Models.ClientConfig, int, List<string>, bool>? resolve = null, bool allowOverlaps = false)
    {
        report = string.Empty;
        if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning || Servers.Any(server => server.IsBusy) ||
            !Servers.Contains(target)) return false;

        var items = ItemsOf(target, kind);
        var original = items.Select(item => item.Value).ToList();
        var originalValues = original.ToHashSet(StringComparer.Ordinal);
        var originalKeys = original.Select(value => RoutingRuleInput.Normalize(kind, value) ?? value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var replacementKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newRules = new List<string>();
        var invalidLines = new List<int>();

        var lines = replacement.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            bool alreadyPresent = originalValues.Contains(line);
            string? key = RoutingRuleInput.Normalize(kind, line);
            if (key == null && !alreadyPresent) { invalidLines.Add(i + 1); continue; }

            if (replacementKeys.Add(key ?? line))
                newRules.Add(alreadyPresent ? line : key!);
        }

        if (invalidLines.Count > 0)
        {
            report = $"Исправьте строки: {string.Join(", ", invalidLines.Take(12))}. " +
                $"Некорректных строк: {invalidLines.Count}.";
            return false;
        }
        if (newRules.Count > Services.ClientConfigCodec.MaxRuleCount)
        {
            report = $"На одном сервере может быть до {Services.ClientConfigCodec.MaxRuleCount} правил каждого типа.";
            return false;
        }
        if (original.SequenceEqual(newRules)) return false;

        var preview = original.Where(value => !replacementKeys.Contains(RoutingRuleInput.Normalize(kind, value) ?? value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(value => $"Удалить: {value}").ToList();
        var indexed = IndexRoutingAssignments(kind);
        var transfers = new List<(ServerTabViewModel Server, int Index)>();
        foreach (string value in newRules)
        {
            string key = RoutingRuleInput.Normalize(kind, value) ?? value;
            if (originalKeys.Contains(key)) continue;
            if (!allowOverlaps && (!UsingRoutingLibrary || resolve == null) && indexed.TryGetValue(key, out var owners))
            {
                transfers.AddRange(owners);
                preview.Add($"Перенести: {value} · {string.Join(", ", owners.Select(owner => owner.Server).Distinct().Select(RoutingServerLabel))} → {RoutingServerLabel(target)}");
            }
            else
            {
                preview.Add($"Добавить: {value}");
            }
        }

        if (preview.Count == 0) preview.Add("Обновить порядок или запись правил в списке.");
        bool clear = newRules.Count == 0;
        if (!confirmReplacement(clear ? "Удалить все правила" : "Заменить список", preview)) return false;

        if (!allowOverlaps && ResolveManualEdit(kind, target, transfers, newRules, true, ref report, resolve) is bool handled) return handled;
        ApplyRoutingChanges(kind, transfers, () =>
        {
            items.Clear();
            foreach (string value in newRules) items.Add(new RedirectItemViewModel(value));
        });
        report = clear ? "Список очищен." : $"Список заменён. Правил: {newRules.Count}.";
        return true;
    }

    internal IReadOnlyList<RedirectItemViewModel> GetServerRoutingRules(RedirectKind kind, ServerTabViewModel server) =>
        ItemsOf(server, kind).ToArray();

    internal int DeleteServerRoutingRules(RedirectKind kind, ServerTabViewModel server,
        IReadOnlyCollection<RedirectItemViewModel> selected, Func<int, bool>? confirm = null)
    {
        if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning ||
            Servers.Any(tab => tab.IsBusy) || !Servers.Contains(server)) return 0;
        var items = ItemsOf(server, kind);
        var requested = selected.ToHashSet();
        var removals = new List<(ServerTabViewModel, int)>();
        for (int i = 0; i < items.Count; i++)
            if (requested.Contains(items[i])) removals.Add((server, i));
        if (removals.Count == 0 || confirm?.Invoke(removals.Count) == false) return 0;
        ApplyRoutingChanges(kind, removals, () => { });
        return removals.Count;
    }

    private void ApplyRoutingChanges(RedirectKind kind, List<(ServerTabViewModel Server, int Index)> removals, Action updateTarget)
    {
        _editingRoutingBatch = true;
        try
        {
            foreach (var group in removals.GroupBy(owner => owner.Server))
                foreach (int index in group.Select(owner => owner.Index).OrderDescending())
                    ItemsOf(group.Key, kind).RemoveAt(index);

            updateTarget();
        }
        finally
        {
            _editingRoutingBatch = false;
            RecalculateConflicts();
            RefreshEditedRouting(offerSplit: true);
            UpdatePendingEdits();
        }
    }

    internal string RoutingServerLabel(ServerTabViewModel server)
    {
        if (Servers.Count(other => other.TabTitle == server.TabTitle) == 1) return server.TabTitle;
        if (Servers.Count(other => other.TabTitle == server.TabTitle && other.ServerIp == server.ServerIp) == 1)
            return $"{server.TabTitle} · {server.ServerIp}";
        return $"{server.TabTitle} · вкладка {Servers.IndexOf(server) + 1}";
    }

    private Dictionary<string, List<(ServerTabViewModel Server, int Index)>> IndexRoutingAssignments(
        RedirectKind kind, ServerTabViewModel? excludeServer = null)
    {
        var index = new Dictionary<string, List<(ServerTabViewModel, int)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in Servers)
        {
            if (server == excludeServer || server.HiddenFromRoutes) continue;
            var items = ItemsOf(server, kind);
            for (int i = 0; i < items.Count; i++)
            {
                string? key = RoutingRuleInput.Normalize(kind, items[i].Value);
                if (key == null) continue;
                if (!index.TryGetValue(key, out var owners)) index.Add(key, owners = []);
                owners.Add((server, i));
            }
        }
        return index;
    }
}
