using System.IO;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent;

internal sealed record DeviceDestination(string Key, Func<Task<bool>> Current, Func<string, Task<bool>> Save);

public partial class AdminPanel
{
    private async void RetryLookup_Click(object sender, RoutedEventArgs e) => await RefreshQuickProfilesAsync();

    private async void UnlinkInvitation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } ||
            !ReferenceEquals(card, VpsDetails.Content) || !card.CanUnlinkInvitation || !CanRemoveCard(card)) return;
        var target = card.Profiles.Count == 1 ? card.Profiles[0] :
            PickDeviceItem("Какое приглашение удалить?", card.Profiles,
                item => $"{item.Profile.SelectionLabel} · {item.Id[^6..]}");
        if (target == null || !MessageDialog.ConfirmAction(Window.GetWindow(this),
            $"Для «{card.DisplayName}» останется SSH. Приглашение на сервере, «Мои серверы» и работающий VPN не изменятся.",
            "Удалить приглашение из администрирования?", "Удалить приглашение", "Отмена")) return;
        if (ReferenceEquals(card, VpsDetails.Content)) await UnlinkInvitationAsync(card, target);
    }

    internal async Task UnlinkInvitationAsync(ServerAdministrationCard card, AdminCardProfile target)
    {
        pendingWrites++;
        IsEnabled = false;
        await saveLock.WaitAsync();
        try
        {
            if (!CanRemoveCard(card) || !card.CanUnlinkInvitation || !card.Profiles.Contains(target) ||
                target.Id != target.Profile.ProfileId || !card.SshRecords.Any(server => server.CardFingerprint == card.Fingerprint && savedEntries.ContainsKey(server))) return;
            // Keep the shared credential and the VPN projection, including unapplied edits.
            var removed = new HashSet<string>(removedProfileIds, StringComparer.OrdinalIgnoreCase) { target.Id };
            await config.SaveAsync(servers.Select(server => savedEntries[server]), removed);
            removedProfileIds = removed;
            RefreshCards();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            dialogs.ShowError("Не удалось сохранить изменения. Приглашение осталось в администрировании.");
        }
        finally
        {
            saveLock.Release();
            if (--pendingWrites == 0) IsEnabled = true;
        }
    }

    private T? PickDeviceItem<T>(string title, IEnumerable<T> items, Func<T, string> label) where T : class
    {
        var body = new StackPanel { Margin = new Thickness(20) };
        var dialog = LocalDialog(title, body);
        T? selected = null;
        foreach (var item in items)
        {
            var button = LocalButton(label(item));
            button.Click += (_, _) => { selected = item; dialog.DialogResult = true; };
            body.Children.Add(button);
        }
        var cancel = LocalButton("Отмена");
        cancel.IsCancel = true;
        body.Children.Add(cancel);
        return dialog.ShowDialog() == true ? selected : null;
    }

    private Task<DeviceDestination?> PrepareSshDeviceAsync(ManagedServerViewModel server, string host, string? key) =>
        VpsDetails.Content is ServerAdministrationCard card && card.Ssh == server && !card.HasProfile
            ? PrepareDeviceAsync(card, host, key, null) : Task.FromResult<DeviceDestination?>(null);

    private async Task<DeviceDestination?> PrepareDeviceAsync(ServerAdministrationCard card, string host,
        string? key, AdminCardProfile? grant)
    {
        if (AdminModel is not { } model || card.Fingerprint is not { } fingerprint) return null;
        bool CurrentCard() => ReferenceEquals(VpsDetails.Content, card) && VpsDetails.IsVisible && card.CanConnectDevice &&
            (grant == null ? !card.HasProfile && card.Ssh?.HasLiveCardBinding(fingerprint) == true :
                card.Profiles.Contains(grant) && !removedProfileIds.Contains(grant.Id));
        var snapshot = await model.ReadDeviceSnapshotAsync();
        if (!CurrentCard() || !await model.CanAddDeviceAsync(snapshot, fingerprint, grant))
        {
            dialogs.ShowWarning("Проверьте доступ в «Моих серверах» и завершите изменения выбранного профиля.");
            return null;
        }
        var choices = snapshot.Config.Servers.Where(row => !row.HiddenFromRoutes && row.RequiresInvitation &&
            ManagedServerEntry.SameHost(row.ServerIp, host)).ToArray();
        ServerEntry? target = key != null ? choices.SingleOrDefault(row => UserPackageExchange.ExchangeId(row) == key)
            : choices.Length > 1 ? PickDeviceItem("Куда добавить доступ?", choices,
                row => $"{UserPackageExchange.DisplayName(row)} · №{snapshot.Config.Servers.IndexOf(row) + 1}")
            : choices.SingleOrDefault();
        if (key != null && (target == null ? "new" : UserPackageExchange.ExchangeId(target)) != key ||
            target == null && choices.Length != 0)
        {
            if (key != null) dialogs.ShowWarning("Запись изменилась. Проверьте «Мои серверы» перед продолжением.");
            return null;
        }
        var name = card.DisplayName;
        var mirrors = model.Servers.Where(s => s.CanUseForFullRouting && s.MirrorProfileId == null &&
            !ManagedServerEntry.SameHost(s.ServerIp, host) && s.ProfileId != grant?.Id)
            .Select(s => new Controls.MirrorOption(s.ProfileId!, s.DisplayName, s.ServerIp)).ToArray();
        string? suggested = grant?.Profile.MirrorProfileId;
        if (card.Ssh?.AdminMirrorId is Guid mirrorId &&
            savedEntries.Values.SingleOrDefault(x => x.ServerId == mirrorId && x.AdminMirrorId == null) is { } entry)
        {
            var linked = await model.FindVpsProfilesAsync(entry, SshManager.MatchesPinnedIdentity);
            var matches = mirrors.Where(m => linked?.Any(p => p.Profile.ProfileId == m.Id) == true).ToArray();
            if (matches.Length == 1) suggested = matches[0].Id;
        }
        var picker = new Controls.MirrorPicker();
        picker.Configure(mirrors, suggested);
        var notice = (target == null ? "" : $"Сохраним имя «{UserPackageExchange.DisplayName(target)}» и правила. ") +
            (grant != null ? "Используем сохранённое приглашение. Права, срок и лимит останутся прежними." :
             key != null ? "Продолжим добавление без повторной выдачи приглашения." :
             "Создадим обычное приглашение на 5 одновременных подключений без прав администратора.") +
            " VPN не запустится автоматически.";
        if (!CurrentCard() || !MessageDialog.ConfirmAction(Window.GetWindow(this), notice, $"Добавить «{name}» в «Мои серверы»?",
            "Добавить", "Отмена", picker)) return null;
        var choice = (Explicit: true, Id: picker.SelectedId);
        async Task<bool> Current()
        {
            if (await model.CanAddDeviceAsync(snapshot, fingerprint, grant) &&
                (await model.ReadDeviceSnapshotAsync()).Revision == snapshot.Revision && CurrentCard()) return true;
            dialogs.ShowWarning("Настройки или доступ изменились. Повторите проверку.");
            return false;
        }
        return new(target == null ? "new" : UserPackageExchange.ExchangeId(target), Current, async value =>
        {
            if (!await Current()) return false;
            if (grant == null) return await model.SaveDeviceAccessAsync(snapshot, target, null, name, value, mirror: choice);

            // A working owner session does not prove the selected invitation is still valid.
            var channel = await FindChannelAsync(card, candidate => candidate.Ssh != null || candidate.Supports("management"));
            async Task<System.Text.Json.JsonElement> ReadGrant(Guid id, string scope, string operation,
                IReadOnlyDictionary<string, object?>? fields)
            {
                var response = await channel.Request(id, scope, operation, fields);
                if (!CurrentCard() || channel.Ssh != null && !channel.Ssh.HasLiveCardBinding(fingerprint))
                    throw new ServerAdminAccessException("Привязка сервера изменилась.");
                return response;
            }
            if (await model.SaveDeviceAccessAsync(snapshot, target, grant, name, value, ReadGrant, choice)) return true;
            dialogs.ShowWarning("Сервер не подтвердил действующее приглашение администратора. Проверьте его права и срок действия. VPN-доступ не добавлен.");
            return false;
        });
    }
}
