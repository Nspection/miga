using System;
using System.Collections.Generic;
using System.Linq;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    /// <summary>Черновик и применённая библиотека списков (раздел 5.2).</summary>
    public RoutingListsViewModel Lists { get; } = new();

    /// <summary>
    /// Обычный редактор уже показывает восстановленный <c>Ordinary</c> выключаемого режима списков,
    /// поэтому его строки — источник истины вплоть до Apply.
    /// </summary>
    private bool _ordinaryEditorActive;

    /// <summary>
    /// Строки применённой конфигурации. Экран туннеля считает действующие списки по ним,
    /// а не по черновику вкладок: иначе несохранённое добавление сервера меняло бы счётчик.
    /// </summary>
    internal IReadOnlyList<ServerEntry> ConfirmedServerEntries => _effectiveConfig?.Servers
        .Where(server => !server.RequiresInvitation && !string.IsNullOrEmpty(server.ProfileId))
        .ToArray() ?? Array.Empty<ServerEntry>();

    /// <summary>Переключатель режима в настройках. Меняет только черновик, не config.json.</summary>
    public bool SetRoutingListsEnabled(bool enabled)
    {
        if (_effectiveConfig is null) return false;
        if (enabled)
        {
            Lists.Enable(_effectiveConfig);
            _ordinaryEditorActive = false;
        }
        else
        {
            Lists.Disable();
            ShowOrdinaryRulesFromLibrary();
            PersistPreparedDraft();
        }
        OnPropertyChanged(nameof(HasPreparedChanges));
        return true;
    }

    /// <summary>
    /// Выключение режима: обычный редактор сразу получает прежний набор <c>Ordinary</c>, а не
    /// скомпилированное объединение списков. Apply иначе восстановил бы снимок и молча выбросил правки.
    /// </summary>
    private void ShowOrdinaryRulesFromLibrary()
    {
        if (_effectiveConfig?.RoutingLists is not { Enabled: true } || Lists.Draft is not { Enabled: false } draft)
            return;
        var ordinary = draft.Ordinary.ToLookup(rules => rules.Server, StringComparer.Ordinal);
        _editingRoutingBatch = true;
        try
        {
            foreach (var tab in SavedClientProfiles)
            {
                var rules = ordinary[RoutingListsCompiler.RuleKey(tab.ToServerEntry())].FirstOrDefault();
                SetTabRules(tab, RedirectKind.Process, rules?.Apps);
                SetTabRules(tab, RedirectKind.Ip, rules?.Ipv4);
                SetTabRules(tab, RedirectKind.Domain, rules?.Domains);
            }
        }
        finally { _editingRoutingBatch = false; }
        _ordinaryEditorActive = true;
        RecalculateConflicts();
        NotifyHomeStatus();
    }

    /// <summary>
    /// Пока выключение режима списков не применено, правки обычных строк живут и в <c>Ordinary</c>:
    /// иначе Apply заменил бы их снимком до включения списков. Записи серверов, которых нет среди
    /// строк, сохраняются; ключи и порядок применённого набора не меняются.
    /// </summary>
    private void SyncOrdinaryEditor()
    {
        if (!_ordinaryEditorActive || _editingRoutingBatch || _restoringDraft ||
            _effectiveConfig?.RoutingLists?.Enabled != true || Lists.Draft is not { Enabled: false })
            return;
        Lists.SyncOrdinary(SavedClientProfiles.Select(tab => tab.ToServerEntry()).ToArray());
    }

    private static void SetTabRules(ServerTabViewModel tab, RedirectKind kind, IReadOnlyList<string>? values)
    {
        var items = ItemsOf(tab, kind);
        items.Clear();
        if (values == null) return;
        foreach (string value in values) items.Add(new RedirectItemViewModel(value));
    }

    private void OnListsChanged()
    {
        if (_restoringDraft) return;
        PersistPreparedDraft();
        OnPropertyChanged(nameof(HasPreparedChanges));
        NotifyHomeStatus();
    }

    /// <summary>
    /// После Apply вкладки должны показывать записанные правила, иначе обычный экран маршрутизации
    /// останется со скомпилированными правилами списков.
    /// </summary>
    private void SyncTabsFromConfig(ClientConfig config)
    {
        _editingRoutingBatch = true;
        try
        {
            foreach (var tab in SavedClientProfiles)
            {
                var row = config.Servers.FirstOrDefault(server =>
                    RoutingListsCompiler.RuleKey(server) == RoutingListsCompiler.RuleKey(tab.ToServerEntry()));
                if (row == null) continue;
                SetTabRules(tab, RedirectKind.Process, row.RedirectProcesses);
                SetTabRules(tab, RedirectKind.Ip, row.RedirectIps);
                SetTabRules(tab, RedirectKind.Domain, row.RedirectDomains);
            }
        }
        finally { _editingRoutingBatch = false; }
        RecalculateConflicts();
        NotifyHomeStatus();
    }

    /// <summary>Замена приглашения может сменить ключ строки: переносим привязки и Ordinary.</summary>
    private void RemapLibraryKeys(ClientConfig intended)
    {
        foreach (var tab in SavedClientProfiles)
        {
            // Keyed by the tab, not by the position in the fresh config: reordering stays safe.
            if (!_savedProfileRows.TryGetValue(tab, out int row) || row < 0 || row >= _boundProfileRows.Count) continue;
            RemapRow(intended.RoutingLists, _boundProfileRows[row], tab.ToServerEntry());
        }
    }

    private void RemapRow(RoutingListsDocument? library, ServerEntry previous, ServerEntry fresh)
    {
        void Remap(string oldKey, string newKey)
        {
            if (oldKey == newKey) return;
            if (library != null) RoutingListsCompiler.RemapServer(library, oldKey, newKey);
            // A pending draft must follow the same key, otherwise it shows «Сервер недоступен».
            Lists.RemapServer(oldKey, newKey);
        }
        Remap(RoutingListsCompiler.RuleKey(previous), RoutingListsCompiler.RuleKey(fresh));
        // Списки всегда привязаны к "vpn:" + ProfileId, даже если у строки есть SharedId.
        if (!string.IsNullOrEmpty(previous.ProfileId) && !string.IsNullOrEmpty(fresh.ProfileId))
            Remap("vpn:" + previous.ProfileId, "vpn:" + fresh.ProfileId);
    }
}
