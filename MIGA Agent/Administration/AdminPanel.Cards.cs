using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent;

public partial class AdminPanel
{
    private Task? accessCheck;
    private long cardSelection;
    private bool directSessionsDisposed;
    internal MainViewModel? AdminModel { get; set; }
    internal Func<AdminCardProfile, Task<DirectServerAdminSession>>? OpenDirectSession { get; set; }
    internal Func<string, int, string, bool>? CardPinCheck { get; set; }

    private ServerAdministrationCard GetSshCard(ManagedServerViewModel server)
    {
        if (server.CardFingerprint is { } fingerprint) return GetIdentityCard(fingerprint);
        var anchor = server.IsDraft ? server : servers.FirstOrDefault(candidate =>
            candidate.ServerSshUser == server.ServerSshUser &&
            candidate.VerifiedManagement == server.VerifiedManagement && candidate.AcceptedManagement == server.AcceptedManagement &&
            candidate.ManagementInspectionOnly == server.ManagementInspectionOnly &&
            ManagedServerEntry.SameHost(candidate.ServerIp, server.ServerIp)) ?? server;
        if (!sshCards.TryGetValue(anchor, out var card))
        {
            sshCards.Add(anchor, card = new(null));
            card.Update([server], []);
        }
        return card;
    }

    private ServerAdministrationCard GetIdentityCard(string fingerprint)
    {
        if (!identityCards.TryGetValue(fingerprint, out var card))
            identityCards.Add(fingerprint, card = new(fingerprint));
        return card;
    }

    private void RefreshCards()
    {
        var selected = VpsTable.SelectedItem as ServerAdministrationCard;
        var opened = VpsDetails.Content as ServerAdministrationCard;
        var openedSsh = opened?.Ssh;
        var entries = servers.Select(server => (Server: server, Card: GetSshCard(server))).ToArray();
        var next = entries.Select(item => item.Card).Concat(AdministrativeProfiles
                .Select(item => GetIdentityCard(item.Fingerprint)))
            .Distinct().ToArray();
        foreach (var card in next)
        {
            card.OtherVpnAccess = cardProfiles.Any(row => !row.Profile.HiddenFromRoutes &&
                string.Equals(row.Fingerprint, card.Fingerprint, StringComparison.OrdinalIgnoreCase));
            card.ProfileLookupFailed = AdminModel is { } model && model.SavedClientProfiles.Any(tab =>
                !tab.RequiresInvitation && tab.AccessProtocol == null && tab.ProfileId is { Length: 32 } &&
                !cardProfiles.Any(row => ReferenceEquals(row.Profile, tab) && row.Id == tab.ProfileId));
            card.Update(entries.Where(item => ReferenceEquals(item.Card, card)).Select(item => item.Server).ToArray(),
                AdministrativeProfiles.Where(row => string.Equals(row.Fingerprint, card.Fingerprint, StringComparison.OrdinalIgnoreCase)).ToArray());
        }
        foreach (var removed in cards.Except(next))
        {
            removed.VpnAtSameHost = null;
            if (removed.DirectSession is not null) removed.SetDirectSession(null);
        }
        cards = next;
        RefreshServerRows();
        if (openedSsh is { IsDraft: false } &&
            entries.FirstOrDefault(item => ReferenceEquals(item.Server, openedSsh)).Card is { } replacement &&
            !ReferenceEquals(replacement, opened))
        {
            SetDetailsCard(replacement);
        }
        else if (opened != null && openedSsh?.IsDraft != true && !cards.Contains(opened)) ShowVpsList();
        if (VpsDetails.Content is ServerAdministrationCard current && cards.Contains(current))
            VpsTable.SelectedItem = RowFor(current);
        else if (selected != null && cards.Contains(selected))
            VpsTable.SelectedItem = RowFor(selected);
        else if (selected?.Ssh is { } selectedSsh && cards.Contains(GetSshCard(selectedSsh)))
            VpsTable.SelectedItem = GetSshCard(selectedSsh);
    }

    private ServerAdministrationCard RowFor(ServerAdministrationCard card) =>
        serverRows.FirstOrDefault(row => ReferenceEquals(row.VpnAtSameHost, card)) ?? card;

    private void RefreshServerRows()
    {
        var paired = new HashSet<ServerAdministrationCard>();
        foreach (var row in cards)
        {
            bool blocked = row.HasNoSsh && row.Profiles.Any(profile => !profile.Profile.FixedTransport && servers.Any(server =>
                ManagedServerEntry.SameHost(profile.Host, server.ServerIp) && server.NeedsSshVerification));
            if (blocked != row.RelatedKeyChanged)
            {
                row.RelatedKeyChanged = blocked;
                if (blocked && row.IsDirectConnected) row.SetDirectSession(null);
                row.Notify();
            }
            var vpn = FindSeparateVpn(row);
            row.VpnAtSameHost = vpn;
            if (vpn != null) paired.Add(vpn);
        }
        var visible = cards.Where(card => !paired.Contains(card)).ToArray();
        for (int index = serverRows.Count - 1; index >= 0; index--)
            if (!visible.Contains(serverRows[index])) serverRows.RemoveAt(index);
        for (int index = 0; index < visible.Length; index++)
        {
            int prior = serverRows.IndexOf(visible[index]);
            if (prior < 0) serverRows.Insert(index, visible[index]);
            else if (prior != index) serverRows.Move(prior, index);
        }
    }

    private ServerAdministrationCard? FindSeparateVpn(ServerAdministrationCard row)
    {
        if (row.HasIdentity || row.Ssh is not { IsDraft: false } ssh) return null;
        bool Matches(string host) => ManagedServerEntry.SameHost(host, ssh.ServerIp);
        if (cards.Any(other => other != row && other.SshRecords.Any(record => Matches(record.ServerIp))))
            return null;
        var matches = cards.Where(card => card.Profiles.Any(profile => !profile.Profile.FixedTransport && Matches(profile.Host))).Take(2).ToArray();
        return matches is [{ HasNoSsh: true } vpn] && vpn.Profiles.All(profile =>
            Matches(profile.Host) && Matches(profile.Profile.ServerIp)) ? vpn : null;
    }

    internal async Task<bool> OpenProfileCardAsync(ServerTabViewModel profile)
    {
        if (!ready) return false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var item = AdministrativeProfiles.FirstOrDefault(row => ReferenceEquals(row.Profile, profile) && row.Id == profile.ProfileId);
            if (item != null && identityCards.TryGetValue(item.Fingerprint, out var card) && cards.Contains(card))
            {
                ShowDetails(card, autoConnect: false);
                return true;
            }
            if (attempt == 0) await RefreshQuickProfilesAsync();
        }
        return false;
    }

    private async Task<ServerAdminChannel?> FindVpnChannelAsync(ServerAdministrationCard card, string? requiredInitiator = null,
        Func<ServerAdminChannel, bool>? supported = null, Func<bool>? isCurrent = null)
    {
        if (isCurrent?.Invoke() == false || !card.HasIdentity || AdminModel is not { } model || card.Profiles.Count == 0) return null;
        if (card.DirectSession is { } stale && !card.IsDirectConnected)
        {
            card.SetDirectSession(null);
            await stale.Closed;
            if (isCurrent?.Invoke() == false) return null;
        }
        if (requiredInitiator == null && card.ChosenGrant is { } chosen)
            requiredInitiator = "vpn:" + chosen.ClientId;
        long check = card.BeginVpnCheck();
        if (card.IsDirectConnected && card.DirectSession is { } direct && card.DirectProfile is { } target &&
            (requiredInitiator == null || requiredInitiator == "vpn:" + target.ClientId))
        {
            try
            {
                var channel = await ReadDirectChannelAsync(card, direct, target, () =>
                    ReferenceEquals(card.DirectSession, direct) && card.IsDirectConnected && isCurrent?.Invoke() != false);
                if (supported?.Invoke(channel) != false) return channel;
            }
            catch (Exception error) when (IsChannelUnavailable(error) || error is ServerAdminAccessException or SshCommandFailure)
            {
                if (ReferenceEquals(card.DirectSession, direct) && isCurrent?.Invoke() != false)
                {
                    card.SetDirectSession(null);
                    await direct.Closed;
                    if (isCurrent?.Invoke() == false) return null;
                }
            }
        }
        if (card.HasNoSsh && card.CanStartDirectSession &&
            card.Profiles.All(item => item.Profile.HiddenFromRoutes && !item.Profile.Enabled))
        {
            card.ObserveVpnAccess(check, null, "Сеанс управления MIGA не открыт.");
            return null;
        }
        if (!model.AdminLocalServiceRunning())
        {
            card.ObserveVpnAccess(check, null, "M.I.G.A.: локальная служба отключена.");
            return null;
        }

        AdminCardProfile? verified = null;
        var reasons = new List<string>();
        foreach (var candidate in card.Profiles.OrderByDescending(item => ReferenceEquals(item.Profile, model.HomePrimary)))
        {
            if (isCurrent?.Invoke() == false) return null;
            var initiator = "vpn:" + candidate.ClientId;
            if (requiredInitiator != null && requiredInitiator != initiator) continue;
            if (!candidate.Profile.Enabled || candidate.Profile.ProfileId != candidate.Id)
            {
                reasons.Add("профиль отключён");
                continue;
            }
            if (!model.CanReuseAdminVpn(candidate))
            {
                reasons.Add("для управления выбран другой путь подключения");
                continue;
            }
            try
            {
                var session = await model.ReadAdminCardProfileStatusAsync(candidate.Id);
                if (isCurrent?.Invoke() == false) return null;
                if (session.State != "ready" || !session.AdminReady)
                {
                    var reason = session.State == "ready" ? "канал администрирования недоступен" : "сеанс ещё не готов";
                    reasons.Add(session.Protocol is { } version ? $"{version} · {reason}" :
                        session.State == "ready" ? "согласованная версия недоступна" : reason);
                    continue;
                }
                string profileId = candidate.Id;
                string host = candidate.Profile.ServerIp;
                var request = model.AdminCardRequest(candidate);
                var capabilities = await request(Guid.Empty, "client", "capabilities", null);
                if (isCurrent?.Invoke() == false) return null;
                if (capabilities.ValueKind != JsonValueKind.Object || !model.AdminLocalServiceRunning() ||
                    !card.Profiles.Contains(candidate) || !model.CanReuseAdminVpn(candidate))
                    continue;
                var channel = new ServerAdminChannel($"M.I.G.A. {session.Protocol}", initiator, host, capabilities, request,
                    ProfileId: profileId, CheckPortTarget: () => model.CheckOnlineControlPortsTargetAsync(profileId, host));
                if (supported?.Invoke(channel) == false)
                {
                    verified ??= candidate;
                    reasons.Add($"{session.Protocol} · команда не поддерживается");
                    continue;
                }
                card.ObserveVpnAccess(check, candidate,
                    $"M.I.G.A. {session.Protocol} · сеанс готов · Администратор сервера ({candidate.Profile.DisplayName})", channel);
                return channel;
            }
            catch (SshCommandFailure error) when (error.ServerErrorCode == "permission_denied")
            {
                reasons.Add("недостаточно прав администратора");
            }
            catch (Exception error) when (IsChannelUnavailable(error))
            {
                reasons.Add("не удалось подтвердить сеанс и права");
            }
        }
        if (isCurrent?.Invoke() != false && (requiredInitiator is null || verified != null))
            card.ObserveVpnAccess(check, verified, "M.I.G.A.: " + (reasons.Count == 0 ? "административный сеанс недоступен"
                : string.Join(" · ", reasons.Distinct())) + ".");
        return null;
    }

    private static async Task<ServerAdminChannel> ReadDirectChannelAsync(ServerAdministrationCard card,
        DirectServerAdminSession session, AdminCardProfile target, Func<bool> current, bool preserveTransportError = false)
    {
        var request = ServerAdministration.ViaVpn((id, command) => session.RequestAsync(id, command, current));
        JsonElement capabilities;
        try { capabilities = await request(Guid.Empty, "client", "capabilities", null); }
        catch (ServerAdminOutcomeUnknownException) when (!preserveTransportError)
        {
            throw new ServerAdminAccessException("Сеанс MIGA прервался при проверке прав администратора. Подключитесь повторно.");
        }
        var channel = new ServerAdminChannel("MIGA", "vpn:" + target.ClientId, target.Host,
            capabilities, request, ProfileId: target.Id, Direct: true);
        if (preserveTransportError && !session.IsAlive && channel.Supports("management") && channel.Supports("access_v1"))
            throw new AdminTransportUnavailableException();
        if (!current() || !card.Profiles.Contains(target) || !channel.Supports("management"))
            throw new ServerAdminAccessException("Сервер не подтвердил права администратора по этому приглашению.");
        return channel;
    }

    private async void ToggleDirectAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } button || AdminModel is not { } model ||
            directSessionsDisposed || !card.IsAvailable || !ReferenceEquals(VpsDetails.Content, card)) return;
        if (card.IsDirectConnected)
        {
            card.SetDirectSession(null);
            await RefreshCardStatusAsync(card, vpnOnly: true);
            return;
        }
        if (!card.CanStartDirectSession) return;
        var candidates = card.Profiles.Where(ServerAdministrationCard.NeedsSeparateSession).ToArray();
        if (candidates.Length == 1) await ConnectAsync(candidates[0]);
        else if (candidates.Length > 1)
        {
            var menu = new ContextMenu { PlacementTarget = button };
            foreach (var profile in candidates)
            {
                var item = new MenuItem { Header = $"{profile.Profile.SelectionLabel} · {profile.Id[^6..]}" };
                item.Click += async (_, _) => await ConnectAsync(profile);
                menu.Items.Add(item);
            }
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        Task ConnectAsync(AdminCardProfile target) => ConnectInvitationAsync(card, model, target, cardSelection);
    }

    private Task ConnectInvitationAsync(ServerAdministrationCard card, MainViewModel model,
        AdminCardProfile target, long selection) => WithCardAsync(card, async () =>
        {
            var credential = target.Profile.StoredCredentialId;
            bool Current() => selection == cardSelection && !directSessionsDisposed && ReferenceEquals(VpsDetails.Content, card) &&
                card.CanStartDirectSession && card.SshRecords.All(record => record.IsNotBusy) &&
                card.Profiles.Contains(target) && ServerAdministrationCard.NeedsSeparateSession(target) && target.Profile.ProfileId == target.Id &&
                target.Profile.StoredCredentialId == credential;
            if (!Current()) return;
            card.SelectGrant(target);
            var session = await (OpenDirectSession ?? model.OpenDirectAdminSessionAsync)(target);
            try
            {
                var features = await ReadDirectChannelAsync(card, session, target, () => model.DirectAdminAllowed && Current());
                if (!model.DirectAdminAllowed || !Current())
                {
                    session.Dispose();
                    return;
                }
                card.SetDirectSession(session, target, features);
                card.VpnStatus = "MIGA · Администратор сервера";
                await ReadServiceStatusAsync(card);
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }, viaMiga: true);

    private async Task<(ServerAdminChannel? Channel, string? Failure)> FindSshChannelAsync(ServerAdministrationCard card,
        Func<ServerAdminChannel, bool>? supported = null, bool onlinePorts = false, Func<bool>? isCurrent = null)
    {
        if (card.Fingerprint is not { } fingerprint || isCurrent?.Invoke() == false) return (null, null);
        string? failure = null;
        ServerAdminChannel? verified = null;
        foreach (var server in card.OrderedSshRecords)
        {
            if (isCurrent?.Invoke() == false) return (null, null);
            if (!server.HasLiveCardBinding(fingerprint)) continue;
            try
            {
                var channel = await server.ReadLiveCardChannelAsync(fingerprint);
                if (isCurrent?.Invoke() == false) return (null, null);
                if (channel != null)
                {
                    verified ??= channel;
                    if (supported?.Invoke(channel) != false && (!onlinePorts ||
                        await IsOnlinePortsAvailableAsync(channel)))
                    {
                        card.ObserveSshAccess(channel);
                        return (channel, null);
                    }
                }
                failure = channel == null ? "SSH: не подтверждены права или ключ службы." : "SSH: команда недоступна.";
            }
            catch (Exception error) when (IsChannelUnavailable(error))
            {
                failure = "SSH: не удалось подтвердить права и привязку.";
            }
        }
        if (isCurrent?.Invoke() != false) card.ObserveSshAccess(verified);
        return (null, failure);
    }

    internal async Task<ServerAdminChannel> FindChannelAsync(ServerAdministrationCard card,
        Func<ServerAdminChannel, bool>? supported = null, string? requiredInitiator = null, bool onlinePorts = false)
    {
        if (card.BlockedByKeyChange) throw new ServerAdminAccessException("Сначала сверьте отпечаток SSH.");
        if (card.HasPinnedAccess && card.SshActionServer?.IsSshConnected != true && requiredInitiator == null)
            requiredInitiator = "vpn:" + card.MirrorGrant!.ClientId;
        var ssh = requiredInitiator is null or "ssh" ? await FindSshChannelAsync(card, supported, onlinePorts) : default;
        return ssh.Channel ?? (requiredInitiator != "ssh" ? await FindVpnChannelAsync(card, requiredInitiator, supported) : null)
            ?? throw new ServerAdminAccessException(card.HasNoSsh || requiredInitiator?.StartsWith("vpn:", StringComparison.Ordinal) == true
                ? card.VpnStatus : $"{ssh.Failure ?? card.AccessStatus} {card.VpnStatus}");
    }

    private static bool IsChannelUnavailable(Exception error) => error is IOException or JsonException or
        InvalidDataException or OperationCanceledException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or
        Renci.SshNet.Common.SshException or NotSupportedException;

    private void SetDetailsCard(ServerAdministrationCard? card)
    {
        if (ReferenceEquals(VpsDetails.Content, card)) return;
        var previous = VpsDetails.Content as ServerAdministrationCard;
        cardSelection++;
        VpsDetails.Content = card;
        lastInput = Environment.TickCount64;
        if (previous != null) ReleaseWhenUnused(previous);
    }

    private async Task RefreshCardStatusAsync(ServerAdministrationCard card, bool vpnOnly = false)
    {
        long selection = cardSelection;
        bool IsCurrent() => cardSelection == selection && (VpsDetails.IsVisible || SectionHost.IsVisible) &&
            ReferenceEquals(VpsDetails.Content, card) && card.IsAvailable;
        if (!IsCurrent() || card.BlockedByKeyChange) return;
        if (accessCheck is { } active)
        {
            if (vpnOnly) return;
            await active;
            if (!IsCurrent() || accessCheck != null) return;
        }
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accessCheck = completed.Task;
        try { await ProbeCardAccessAsync(card, IsCurrent, vpnOnly); }
        finally
        {
            if (accessCheck == completed.Task) accessCheck = null;
            completed.SetResult();
        }
    }

    internal Task RefreshSelectedAdminAccessAsync(bool vpnOnly = false) =>
        VpsDetails.Content is ServerAdministrationCard card && card.HasIdentity && !card.Busy && (!vpnOnly || card.Profiles.Count > 0)
            ? RefreshCardStatusAsync(card, vpnOnly) : Task.CompletedTask;

    internal async Task ProbeCardAccessAsync(ServerAdministrationCard card, Func<bool>? isCurrent = null, bool vpnOnly = false)
    {
        if (!vpnOnly)
        {
            await FindSshChannelAsync(card, isCurrent: isCurrent);
            if (isCurrent?.Invoke() != false && card.Ssh is { } server)
                await server.RefreshQuickProfilesAsync();
        }
        try { await FindVpnChannelAsync(card, isCurrent: isCurrent); }
        catch (Exception error) when (IsChannelUnavailable(error))
        {
            if (isCurrent?.Invoke() != false)
                card.ObserveVpnAccess(card.BeginVpnCheck(), null, "M.I.G.A.: состояние локальной службы недоступно.");
        }
    }

    private async void ShareCardInvitation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } button || AdminModel is not { } model ||
            !card.IsAvailable || !ReferenceEquals(VpsDetails.Content, card)) return;
        await ChooseHiddenInvitationAsync(button, card, target =>
        {
            if (Window.GetWindow(this) is { } owner)
                PackageExchangeWindow.ShareAccess(owner, model, target.Profile.ToServerEntry(),
                    () => dialogs.ShowInfo("Приглашение сохранено.", "Экспорт .miga"),
                    () => model.ReadHiddenAdminInvitationAsync(target)).ShowDialog();
            return Task.CompletedTask;
        }, share: true);
    }

    internal static string AdministrationImportMessage(Exception error) =>
        error is InvalidDataException or ProfileImportException ? error.Message : "Не удалось сохранить приглашение на этом устройстве.";

    internal async Task<bool> ImportAdministrativeProfileAsync(MainViewModel model, string value, string name)
    {
        var id = await model.SaveAdminInvitationProfileAsync(value, name, replaceObsolete: false);
        if (id == null) return false;
        await RestoreAdministrativeProfileAsync(id);
        return true;
    }

    internal async Task RestoreAdministrativeProfileAsync(string id, string? superseded = null)
    {
        if (!ready) throw new IOException("Не удалось открыть список администрирования.");
        if (removedProfileIds.Contains(id) || superseded != null && superseded != id)
        {
            pendingWrites++;
            IsEnabled = false;
            await saveLock.WaitAsync();
            try
            {
                var removed = new HashSet<string>(removedProfileIds, StringComparer.OrdinalIgnoreCase);
                bool changed = removed.Remove(id);
                if (superseded != null && superseded != id) changed |= removed.Add(superseded);
                if (changed)
                {
                    await config.SaveAsync(servers.Select(server => savedEntries[server]), removed);
                    removedProfileIds = removed;
                }
            }
            finally
            {
                saveLock.Release();
                if (--pendingWrites == 0) IsEnabled = true;
            }
        }
        await RefreshQuickProfilesAsync();
    }

    private async void ImportAdminInvitation_Click(object sender, RoutedEventArgs e)
    {
        if (!ready || Window.GetWindow(this) is not MainWindow owner) return;
        var dialog = new MigaAddServerWindow(owner, PickAdministrativeInvitationFile, administration: true);
        if (dialog.Read() is (MigaAddServerWindow.Method.Import, string payload))
            await owner.OpenUserPackageAsync(payload, InvitationImportSource.Administration, mirror: (dialog.MirrorId != null, dialog.MirrorId));
    }

    private async Task RestoreRouteProfileAsync(object sender)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } button || AdminModel is not { } model) return;
        await ChooseHiddenInvitationAsync(button, card, async target =>
        {
            var destination = await PrepareDeviceAsync(card, target.Host, null, target);
            if (destination == null) return;
            try
            {
                var value = await model.ReadExchangeAccessAsync(target.Id);
                if (!await destination.Save(value)) return;
                await RefreshQuickProfilesAsync();
                dialogs.ShowInfo("Доступ сохранён. Изменения работы VPN можно применить отдельно.");
            }
            catch (Exception error) when (IsChannelUnavailable(error) || error is InvalidOperationException or
                SshCommandFailure or TimeoutException or KeyNotFoundException or FormatException)
            {
                dialogs.ShowWarning("Не удалось проверить приглашение на сервере или сохранить доступ. Проверьте подключение и повторите попытку.");
            }
        });
    }

    private async Task ChooseHiddenInvitationAsync(Button button, ServerAdministrationCard card, Func<AdminCardProfile, Task> action, bool share = false)
    {
        var candidates = card.Profiles.Where(item => item.Profile.HiddenFromRoutes && (!share || !item.Profile.LocalAdminOnly)).ToArray();
        if (candidates.Length == 1)
        {
            await SelectAsync(candidates[0]);
            return;
        }
        if (candidates.Length == 0) return;
        var menu = new ContextMenu { PlacementTarget = button };
        foreach (var candidate in candidates)
        {
            var item = new MenuItem { Header = $"{candidate.Profile.SelectionLabel} · {candidate.Id[^6..]}" };
            item.Click += async (_, _) => await SelectAsync(candidate);
            menu.Items.Add(item);
        }
        button.ContextMenu = menu;
        menu.IsOpen = true;

        async Task SelectAsync(AdminCardProfile target) => await WithCardAsync(card, async () =>
        {
            if (card.Profiles.Contains(target) && target.Profile.HiddenFromRoutes) await action(target);
        });
    }

    private async void LocalProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card, Tag: string task } button ||
            AdminModel == null || !ReferenceEquals(VpsDetails.Content, card)) return;
        if (task is not ("ports" or "replace")) return;
        var choices = task == "replace" ? card.Profiles.ToArray() :
            cardProfiles.Where(p => string.Equals(p.Fingerprint, card.Fingerprint, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (choices.Length == 0)
        {
            dialogs.ShowInfo("Для импорта обновления портов нужен сохранённый профиль этого сервера.");
            return;
        }
        if (choices.Length == 1) await SelectAsync(choices[0]);
        else if (choices.Length > 1)
        {
            var menu = new ContextMenu { PlacementTarget = button };
            foreach (var entry in choices)
            {
                var choice = new MenuItem { Header = $"{entry.Profile.SelectionLabel} · {entry.Id[^6..]}" };
                choice.Click += async (_, _) => await SelectAsync(entry);
                menu.Items.Add(choice);
            }
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        Task SelectAsync(AdminCardProfile target) => WithCardAsync(card, async () =>
        {
            if (Window.GetWindow(this) is not MainWindow main || !cardProfiles.Contains(target) ||
                target.Id != target.Profile.ProfileId || !ReferenceEquals(VpsDetails.Content, card)) return;
            if (task == "replace")
            {
                var dialog = new MigaAddServerWindow(main, PickAdministrativeInvitationFile, administration: true,
                    replacement: target.Profile);
                if (dialog.Read() is not (MigaAddServerWindow.Method.Import, string value)) return;
                await main.OpenUserPackageAsync(value, InvitationImportSource.Replacement, target.Id,
                    mirror: (true, dialog.MirrorId));
                return;
            }
            await ImportPortsAsync(main, target);
        }, viaMiga: true);
    }

    private async void ImportPortUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !ready || Window.GetWindow(this) is not { } owner) return;
        await ChoosePortProfileAsync(button, owner, null);
    }

    private async Task ChoosePortProfileAsync(Button button, Window owner, ServerAdministrationCard? card,
        Func<bool>? canImport = null, Func<Task>? verifyAccess = null)
    {
        var choices = cardProfiles.Where(p => card == null ||
            string.Equals(p.Fingerprint, card.Fingerprint, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (choices.Length == 0)
        {
            dialogs.ShowInfo("Для импорта обновления портов нужен сохранённый профиль.");
            return;
        }
        if (choices.Length == 1)
        {
            await ImportPortsAsync(owner, choices[0], canImport, verifyAccess);
            return;
        }
        var menu = new ContextMenu { PlacementTarget = button };
        foreach (var target in choices)
        {
            var item = new MenuItem { Header = $"{target.Profile.DisplayName} · {target.Host} · {target.Id[^6..]}" };
            item.Click += async (_, _) => await ImportPortsAsync(owner, target, canImport, verifyAccess);
            menu.Items.Add(item);
        }
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async Task ImportPortsAsync(Window owner, AdminCardProfile target, Func<bool>? canImport = null, Func<Task>? verifyAccess = null)
    {
        try
        {
            if (canImport?.Invoke() == false) return;
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Импорт обновления портов", Filter = "Обновление портов MIGA (*.miga-ports)|*.miga-ports"
            };
            if (picker.ShowDialog(owner) != true) return;
            if (new FileInfo(picker.FileName).Length > 16384)
                throw new InvalidDataException("Файл обновления портов слишком большой.");
            var portPackage = await File.ReadAllTextAsync(picker.FileName);
            if (canImport?.Invoke() == false) return;
            if (verifyAccess != null) await verifyAccess();
            if (canImport?.Invoke() != false && cardProfiles.Contains(target) && target.Id == target.Profile.ProfileId)
                await target.Profile.StageControlPortUpdateAsync(portPackage.Trim());
        }
        catch (Exception error) when (IsChannelUnavailable(error) || error is InvalidOperationException or ControlPortsProfileException)
        {
            dialogs.ShowWarning(error is InvalidDataException or ControlPortsProfileException ? error.Message :
                "Не удалось прочитать обновление портов.", "Импорт обновления портов");
        }
    }

    private async void ConnectCardDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } ||
            !ReferenceEquals(VpsDetails.Content, card)) return;
        if (!card.CanConnectDevice) return;
        if (card.HasProfile)
        {
            await RestoreRouteProfileAsync(sender);
            return;
        }
        if (card.Ssh is not { ShowConnectThisDevice: true } server) return;
        if (!card.HasIdentity)
        {
            await server.ConnectThisDeviceCommand.ExecuteAsync(null);
            return;
        }
        await WithCardAsync(card, async () =>
        {
            await FindChannelAsync(card, channel => ReferenceEquals(channel.Ssh, server) &&
                channel.Supports("add_request_id"), requiredInitiator: "ssh");
            await server.ConnectThisDeviceCommand.ExecuteAsync(null);
        });
    }

    private void VpsCards_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (sender is not Grid cardsGrid) return;
        bool wide = args.NewSize.Width >= 680;
        for (int index = 0; index < cardsGrid.Children.Count; index++)
        {
            var child = cardsGrid.Children[index];
            Grid.SetColumn(child, wide ? index % 2 : 0);
            Grid.SetColumnSpan(child, wide ? 1 : 2);
            Grid.SetRow(child, wide ? index / 2 : index);
        }
    }

    private async Task<bool?> ReadServiceStatusAsync(ServerAdministrationCard card)
    {
        if (!card.ShowDashboard) return null;
        var selection = cardSelection;
        try
        {
            var channel = await FindChannelAsync(card, candidate => candidate.Supports("management"));
            var status = await channel.Request(Guid.Empty, "server", "status", null);
            if (selection != cardSelection) return null;
            var state = status.TryGetProperty("vpn_paused", out var paused) && paused.ValueKind == JsonValueKind.True
                ? "VPN остановлен" : status.GetProperty("running").GetBoolean() ? "VPN работает" : "Служба остановлена";
            var counts = $"Сеансы MIGA · {status.GetProperty("sessions")}";
            if (channel.Supports("access_v1"))
            {
                try { counts = SessionSummary.Format(await channel.Request(Guid.Empty, "access", "status", null)); }
                catch (Exception) { counts += " · Все подключения — нет данных"; }
            }
            if (selection != cardSelection) return null;
            card.ServiceStatus = $"{state} · версия {status.GetProperty("version")} · {counts}";
            return channel.Supports("vpn_control") && paused.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? paused.GetBoolean() : null;
        }
        catch (Exception)
        {
            if (selection != cardSelection) return null;
            card.ServiceStatus = "Состояние VPN не подтверждено. Повторите проверку.";
            return null;
        }
    }

    private async void ContinueAccess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard { IsAvailable: true, OfferNextAction: true } card } ||
            !ReferenceEquals(VpsDetails.Content, card) || VpsDetails.Tag != null) return;
        var server = card.SshActionServer;
        switch (card.Action)
        {
            case ServerAdministrationCard.ActionKind.Credentials:
                EditOwner_Click(sender, e);
                break;
            case ServerAdministrationCard.ActionKind.Recover when server != null:
                if (server.NeedsRecoveryConfirmation && !dialogs.ShowYesNo(
                    $"Подтвердить привязку владельца через SSH на «{card.DisplayName}»? Переустановка не требуется.",
                    "Восстановить управление?")) return;
                await RunAccessAsync(card, false, () => server.RequiresRecovery ? server.DynamicDemoCommand.ExecuteAsync(null) :
                    Task.CompletedTask, "Восстанавливаем управление…", true);
                break;
            default:
                if (server?.IsSshConnected == true)
                    await RunAccessAsync(card, true, progress: "Проверяем SSH и службу…", retryTransport: true);
                else if (server != null && !server.CanAutoConnect && !card.HasProfile) OwnerSession_Click(sender, e);
                else await RunAccessAsync(card);
                break;
        }
    }

    private async void OwnerSession_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card }) return;
        if (card.HasNoSsh && RowFor(card) is { HasSsh: true } paired)
        {
            ShowDetails(paired);
            return;
        }
        if (card.SshActionServer is not { } server || !server.IsSshConnected && !server.CanAutoConnect && string.IsNullOrEmpty(server.ServerSshPassword))
        {
            if (card.HasNoSsh) AddOwner_Click(sender, e);
            else
            {
                card.EditingOwner = true;
                card.Notify();
                FocusOwnerPassword(card);
            }
            return;
        }
        if (!server.IsSshConnected)
        {
            card.EditingOwner = true;
            card.Notify();
        }
        await ToggleCardSshAsync(server);
    }

    private async void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } ||
            !card.IsAvailable || !card.SiteAvailable || sectionEditor != null || !ReferenceEquals(VpsDetails.Content, card)) return;
        var selection = cardSelection;
        async Task ShowSiteAsync(DownloadSiteWindow site)
        {
            if (selection != cardSelection || sectionEditor != null || !VpsDetails.IsVisible ||
                !ReferenceEquals(VpsDetails.Content, card) || Window.GetWindow(this) is not { } owner) return;
            site.PrepareEmbedded(owner, () => !directSessionsDisposed && ReferenceEquals(sectionEditor, site) &&
                ReferenceEquals(VpsDetails.Content, card) && !card.BlockedByKeyChange);
            try { await HostSectionAsync(site); }
            finally { if (sectionEditor == null) LeaveSection(); }
        }

        if (card.SiteSsh is { } server)
            await WithCardAsync(card, () => server.OpenDownloadSiteAsync(ShowSiteAsync));
        else if (card.CanTransferSite)
            await WithCardAsync(card, async () =>
            {
                var channel = await FindChannelAsync(card, candidate => candidate.Ssh == null && candidate.Supports("site_transfer"), card.SiteUpdate.Initiator);
                var transfer = new SiteTransfer(channel.Host, channel.Request, token => card.SiteUpdate.RunAsync(channel, true, token));
                await ShowSiteAsync(new DownloadSiteWindow(null, card.DisplayName, channel.Host, null, transfer: transfer));
            }, viaMiga: true);
        else if (card.ShowSiteStatus)
        {
            await WithCardAsync(card, async () =>
            {
                var page = new StackPanel { Margin = new Thickness(24) };
                var editor = new Window { Content = page };
                var back = new Button();
                back.Click += (_, _) => editor.Close();
                AdminLayout.Header(page, back, "Сайт загрузок", card.DisplayName + " · " + card.ChannelLabel);
                var summary = AdminLayout.Caption(card.UnavailableCommand("site_status"));
                page.Children.Add(summary);
                var refresh = new Button { Content = "Проверить состояние", Style = (Style)FindResource("VpsButton") };
                page.Children.Add(refresh);
                async Task ReadAsync()
                {
                    refresh.IsEnabled = false;
                    try
                    {
                        var channel = await FindChannelAsync(card, candidate => candidate.Ssh == null && candidate.Supports("site_status"));
                        var site = await channel.Request(Guid.Empty, "site", "status", null);
                        if (selection != cardSelection || !ReferenceEquals(sectionEditor, editor)) return;
                        summary.Text = $"{(site.GetProperty("enabled").GetBoolean() ? "Включён" : "Отключён")} · {site.GetProperty("origin")}\n" +
                            $"Режим · {site.GetProperty("mode")}\nКанал · {site.GetProperty("channel")}\n" +
                            $"Публикация · {site.GetProperty("revision")}\nДля полной настройки подключитесь по SSH.";
                    }
                    catch (Exception error) when (IsChannelUnavailable(error) || error is ServerAdminAccessException or SshCommandFailure)
                    {
                        summary.Text = card.ShowSiteStatus ? "VPS временно недоступен. Повторите проверку." :
                            card.UnavailableCommand("site_status");
                    }
                    finally { refresh.IsEnabled = true; }
                }
                refresh.Click += async (_, _) => await ReadAsync();
                var display = HostSectionAsync(editor, () => selection = cardSelection);
                if (card.ShowSiteStatus) await ReadAsync();
                try { await display; }
                finally { if (sectionEditor == null) LeaveSection(); }
            }, viaMiga: true);
        }
    }

    private async void OpenVpn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } button || card.Busy || sectionEditor != null) return;
        bool? paused = null;
        await WithCardAsync(card, async () => { paused = await ReadServiceStatusAsync(card); });
        if (!ReferenceEquals(VpsDetails.Content, card) || sectionEditor != null) return;
        var editor = new Window();
        var page = new DockPanel { Margin = new Thickness(24, 24, 24, 16), LastChildFill = true };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);
        var back = new Button();
        back.Click += (_, _) => editor.Close();
        AdminLayout.Header(header, back, "Служба MIGA", card.DisplayName + " · " + card.ChannelLabel);
        var panels = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, VerticalAlignment = VerticalAlignment.Top };
        page.Children.Add(new ScrollViewer { Content = panels, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        page.SizeChanged += (_, _) => panels.Columns = page.ActualWidth >= 660 ? 2 : 1;
        page.PreviewKeyDown += (_, key) =>
        {
            if (key.Key == System.Windows.Input.Key.Escape) { key.Handled = true; editor.Close(); }
        };
        Action? pending = null;
        WrapPanel Group(string heading, string hint)
        {
            var body = new StackPanel();
            var title = new TextBlock { Text = heading, Style = (Style)FindResource("VpsTitle") };
            if (panels.Children.Count == 0 && card.ShowDashboard)
                title.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(card.ServiceStatus)) { Source = card });
            body.Children.Add(title);
            body.Children.Add(new TextBlock { Text = hint, Style = (Style)FindResource("VpsHint") });
            var buttons = new WrapPanel();
            body.Children.Add(buttons);
            panels.Children.Add(new Border { Child = body, Style = (Style)FindResource("VpsCard") });
            return buttons;
        }
        Button Add(WrapPanel group, string label, Action action)
        {
            var choose = new Button { Content = label, Style = (Style)FindResource("VpsButton") };
            if (label == "Остановить службу") choose.SetResourceReference(Control.ForegroundProperty, "SiteBadIcon");
            choose.Click += (_, _) =>
            {
                if (!choose.IsEnabled || card.BlockedByKeyChange) return;
                pending = action;
                editor.Close();
            };
            group.Children.Add(choose);
            return choose;
        }
        var controls = Group(card.ShowDashboard ? card.ServiceStatus : card.SshActionServer?.ServerDemoStatus ?? "Состояние службы",
            card.ShowDashboard || card.SshActionServer?.ShowVpsActions == true
                ? "Состояние и действия службы MIGA" : card.UnavailableCommand("management"));
        var restart = Add(controls, "Перезапустить MIGA", () => RestartServer_Click(button, e));
        restart.IsEnabled = card.ShowRestart && !card.TimedOut && !card.BlockedByKeyChange;
        if (!restart.IsEnabled)
            ((StackPanel)controls.Parent).Children.Add(AdminLayout.Caption(card.UnavailableCommand("server_restart")));
        var refresh = new Button { Content = "Проверить состояние", Style = (Style)FindResource("VpsButton") };
        refresh.Click += async (_, _) =>
        {
            if (card.ShowDashboard) await WithCardAsync(card, () => ReadServiceStatusAsync(card));
            else if (card.SshActionServer is { IsSshConnected: true } owner)
            {
                await owner.CheckCardStatusCommand.ExecuteAsync(null);
                if (ReferenceEquals(sectionEditor, editor))
                {
                    pending = () => OpenVpn_Click(button, e);
                    editor.Close();
                }
            }
            else { editor.Close(); await RunAccessAsync(card); }
            if (ReferenceEquals(sectionEditor, editor) && !card.ShowDashboard && card.SshActionServer is { } ssh)
                ((TextBlock)((StackPanel)controls.Parent).Children[0]).Text = ssh.ServerDemoStatus;
        };
        controls.Children.Add(refresh);
        var outcomeHint = AdminLayout.Caption("");
        outcomeHint.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(card.PendingStatus)) { Source = card });
        ((StackPanel)controls.Parent).Children.Insert(2, outcomeHint);
        var outcome = new Button { Content = "Получить результат", Style = (Style)FindResource("VpsButton") };
        outcome.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(card.HasPending))
            { Source = card, Converter = new BooleanToVisibilityConverter() });
        outcome.Click += (_, _) => CheckAdminOutcome_Click(button, e);
        controls.Children.Add(outcome);
        var nextOutcome = new Button { Content = "Следующая операция", Style = (Style)FindResource("VpsButton") };
        nextOutcome.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(card.HasSeveralPending))
            { Source = card, Converter = new BooleanToVisibilityConverter() });
        nextOutcome.Click += (_, _) => card.Operations.SelectNext();
        controls.Children.Add(nextOutcome);
        if (paused is bool wasPaused)
        {
            var toggle = new Button { Style = (Style)FindResource("VpsButton") };
            void SetPauseState(bool value)
            {
                wasPaused = value;
                toggle.Content = value ? "Возобновить VPN" : "Остановить VPN";
                toggle.SetResourceReference(Control.ForegroundProperty, value ? "TextFillColorPrimaryBrush" : "SiteBadIcon");
            }
            SetPauseState(wasPaused);
            toggle.Click += async (_, _) =>
            {
                if (card.Busy || !ReferenceEquals(sectionEditor, editor)) return;
                panels.IsEnabled = false;
                try { await ControlVpnAsync(card, wasPaused, editor, SetPauseState); }
                finally { panels.IsEnabled = true; }
            };
            controls.Children.Add(toggle);
        }
        var maintenance = Group("Обслуживание", "Ключи, настройки и доступы сохранятся. При аварии или после полного удаления нужен SSH владельца.");
        Action? startService = null;
        Action? stopService = null;
        if (!card.TimedOut && !card.BlockedByKeyChange && card.SshActionServer is { IsSshConnected: true } server)
        {
            var installed = server.CanManageInstalled && server.DynamicDemoButtonText is
                "Остановить службу" or "Запустить службу" or "Обновить службу";
            if (installed)
            {
                var column = new StackPanel();
                var parent = (StackPanel)maintenance.Parent;
                parent.Children.Insert(parent.Children.IndexOf(maintenance), column);
                foreach (var reinstall in new[] { false, true })
                {
                    var line = new WrapPanel();
                    column.Children.Add(line);
                    var action = Add(line, reinstall ? "Переустановить с сохранением данных" : "Обновить MIGA",
                        async () => await server.MaintainPackageAsync(reinstall));
                    action.IsEnabled = ServerBundle.HasArchive || File.Exists(Path.Combine(AppContext.BaseDirectory, "miga_server"));
                }
                column.Children.Add(AdminLayout.Caption("Выходной интерфейс · " + server.OutgoingLabel));
            }
            if (server.ShowServerLifecycleAction && !card.ShowInstallation && !server.RequiresRecovery)
            {
                bool differing = installed && server.DynamicDemoButtonText == "Обновить службу";
                bool active = server.InstalledServiceActive;
                var label = differing ? active ? "Остановить службу" : "Запустить службу" : server.DynamicDemoButtonText;
                async void ChangeServiceState()
                {
                    if (card.Action == ServerAdministrationCard.ActionKind.Start)
                        await RunAccessAsync(card, false, server.StartStoppedServiceAsync, "Запускаем службу…", true);
                    else if (differing) await server.ToggleDifferentBuildAsync(active);
                    else if (server.IsSshConnected && server.DynamicDemoButtonText == label)
                        server.DynamicDemoCommand.Execute(null);
                }
                if (label == "Запустить службу") startService = ChangeServiceState;
                else if (label == "Остановить службу") stopService = ChangeServiceState;
                else Add(maintenance, label, ChangeServiceState);
            }
            if (server.CanReinstallFound) Add(maintenance, "Переустановить службу…", () => server.ReinstallFoundCommand.Execute(null));
            if (card.Action == ServerAdministrationCard.ActionKind.Update && !installed)
                Add(maintenance, "Обновить службу", async () => await RunAccessAsync(card, false,
                    server.UpgradeForManagementAsync, "Обновляем службу…", true));
        }
        if (card.CanUpdateViaInvitation)
        {
            if (card.VpnUpdate.Pending) Add(maintenance, "Получить результат обновления", () => UpdateVpnAsync(card, false));
            else
            {
                Add(maintenance, "Обновить MIGA", () => UpdateVpnAsync(card, false));
                Add(maintenance, "Переустановить с сохранением данных", () => UpdateVpnAsync(card, true));
            }
        }
        var lifecycleButtons = new WrapPanel();
        var lifecycleBlock = (StackPanel)maintenance.Parent;
        lifecycleBlock.Children.Add(lifecycleButtons);
        Add(lifecycleButtons, "Запустить службу", () => startService?.Invoke()).IsEnabled = startService != null;
        Add(lifecycleButtons, "Остановить службу", () => stopService?.Invoke()).IsEnabled = stopService != null;
        lifecycleBlock.Children.Add(AdminLayout.Caption(startService != null ? "Служба остановлена. Доступен запуск." :
            stopService != null ? "Служба работает. Доступна остановка." :
            card.ShowDashboard ? "Запуск и остановка службы требуют подключения по SSH владельца." : card.UnavailableCommand(null)));
        if (card.OfferRemoval)
        {
            var removal = Group("Полное удаление MIGA", card.RemovalHint);
            if (card.CanRemoveViaSsh && card.SshActionServer is { } owner)
                Add(removal, "Полностью удалить MIGA с VPS", () => owner.RemoveFromVpsCommand.Execute(null));
            else if (card.CanRemoveByInvitation)
                Add(removal, "Полностью удалить MIGA с VPS", () => RemoveByInvitation_Click(button, e));
            else
                Add(removal, "План полного удаления…", () => ReadAdminSummary_Click(new Button { DataContext = card, Tag = "removal_preview" }, e));
        }
        editor.Content = page;
        await HostSectionAsync(editor);
        LeaveSection();
        if (ReferenceEquals(VpsDetails.Content, card) && card.IsAvailable) pending?.Invoke();
    }

    private async void UpdateVpnAsync(ServerAdministrationCard card, bool reinstall)
    {
        await WithCardAsync(card, async () =>
        {
            var channel = await FindChannelAsync(card, candidate => candidate.Ssh == null && candidate.Supports("vpn_update"), card.VpnUpdate.Initiator);
            var action = reinstall ? "Переустановить" : "Обновить";
            const string title = "Служба MIGA";
            if (!card.VpnUpdate.Pending && !dialogs.ShowYesNo(
                $"{action} службу MIGA на {card.DisplayName} из официального выпуска MIGA? Сеансы прервутся.", title)) return;
            var progress = dialogs.ShowPersistent(title);
            dialogs.UpdatePersistent(progress, title, "Ожидаем подтверждения сервера…");
            try
            {
                await card.VpnUpdate.RunAsync(channel, false, CancellationToken.None);
                dialogs.ClosePersistent(progress, title, "Сервер подтвердил завершение обновления.", isError: false);
            }
            catch (Exception error)
            {
                dialogs.ClosePersistent(progress, title, SshCommandErrors.UserMessage(error, useSshFallback: false), isError: true);
            }
        }, viaMiga: true);
    }

    private async void ReadAdminSummary_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card, Tag: string feature }) return;
        await WithCardAsync(card, async () =>
        {
            var channel = await FindChannelAsync(card, candidate => candidate.Ssh == null && candidate.Supports(feature));
            var plan = await RemovalPlan.ReadAsync(channel.Request);
            dialogs.ShowInfo(plan.Summary + "\n\nТолько просмотр. Для полного удаления подключитесь по SSH.", "План полного удаления MIGA");
        }, viaMiga: true);
    }

    private async void RemoveByInvitation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard { Fingerprint: { } fingerprint } card } ||
            !card.CanRemoveByInvitation || card.HasPending) return;
        var selection = cardSelection;
        await WithCardAsync(card, async () =>
        {
            var channel = await FindChannelAsync(card, candidate => candidate.Ssh == null &&
                candidate.Supports("removal_preview") && candidate.Supports("removal_receipt"));
            var plan = await RemovalPlan.ReadAsync(channel.Request);
            bool Current() => !directSessionsDisposed && selection == cardSelection && !card.BlockedByKeyChange &&
                ReferenceEquals(VpsDetails.Content, card) && card.CanRemoveByInvitation &&
                card.Profiles.Any(profile => "vpn:" + profile.ClientId == channel.Initiator &&
                    (channel.Direct ? card.IsDirectConnected && card.DirectProfile == profile : profile.Id == channel.ProfileId));
            if (!Current()) return;
            var confirmation = new RemoveMigaWindow(channel.Host, plan) { Owner = Window.GetWindow(this) };
            if (confirmation.ShowDialog() != true || confirmation.Token != plan.Token || !Current() ||
                !dialogs.ShowYesNo($"Полностью удалить MIGA на {channel.Host}? Для повторной установки понадобится SSH владельца.",
                    "Подтверждение удаления")) return;

            const string title = "Полное удаление MIGA";
            var progress = dialogs.ShowPersistent(title);
            RemovalOutcome result;
            try
            {
                dialogs.UpdatePersistent(progress, title, "Повторно проверяем план и связь с сервером…");
                result = await RemovalReceipt.ExecuteAsync(channel, plan, Current, () =>
                    dialogs.UpdatePersistent(progress, title, "Ожидаем подтверждения удаления. Не закрывайте MIGA."));
            }
            catch (Exception) { result = RemovalOutcome.NotStarted; }
            var message = result switch
            {
                RemovalOutcome.Removed => "Сервер подтвердил полное удаление MIGA.",
                RemovalOutcome.Partial => "Удаление выполнено частично. Проверьте состояние VPS по SSH.",
                RemovalOutcome.Changed => "План изменился. Заново откройте удаление и проверьте состав.",
                RemovalOutcome.Failed => "Сервер сообщил об ошибке удаления. Проверьте состояние VPS по SSH.",
                RemovalOutcome.Unknown => "Исход неизвестен. Проверьте состояние VPS по SSH перед повтором.",
                _ => "Не удалось подтвердить план и доступность квитанций. Команда удаления не отправлена."
            };
            dialogs.ClosePersistent(progress, title, message, isError: result != RemovalOutcome.Removed);
            if (result == RemovalOutcome.Removed) await ClearRemovedInstallationAsync(fingerprint);
        }, viaMiga: true);
    }

    private async Task ClearRemovedInstallationAsync(string fingerprint)
    {
        try
        {
            if (identityCards.TryGetValue(fingerprint, out var card))
            {
                card.SetDirectSession(null);
                card.ObserveVpnAccess(card.BeginVpnCheck(), null, "MIGA удалена с VPS.");
                card.ObserveSshAccess(null);
                foreach (var server in card.SshRecords.ToArray())
                {
                    server.ClearRemovedBinding(fingerprint);
                    if (!server.IsDirty && !await SaveRecordAsync(server)) server.IsDirty = true;
                }
            }
            if (AdminModel is not { } model) return;
            var profiles = (await model.ReadAdminCardProfilesAsync()).Where(row =>
                string.Equals(row.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)).ToArray();
            await model.RemoveAdministrationInvitationsAsync(profiles);
            bool staged = await model.StageRemovedInstallationAsync(fingerprint);
            await RefreshQuickProfilesAsync();
            if (staged) dialogs.ShowInfo("Доступы удалённого сервера отключены. Правила сохранены. Нажмите «Применить изменения».");
        }
        catch (Exception)
        {
            dialogs.ShowWarning("MIGA удалена с VPS. Не удалось обновить все локальные профили. Проверьте их на этом устройстве.");
        }
    }

    internal static bool BeginDelayedRestartCheck(ServerAdministrationCard card, Guid restart)
    {
        if (card.Operations.HasSeveralPending || card.Operations.SelectedRestart != restart) return false;
        card.AccessNotice = "Перезапуск не подтверждён. После восстановления связи выберите «Проверить исход».";
        return true;
    }

    private async void RestartServer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card }) return;
        await WithCardAsync(card, async () =>
        {
            var channel = await FindChannelAsync(card, candidate => candidate.Supports("server_restart"));
            var selection = cardSelection;
            var binding = channel.RemovalBinding;
            var status = await channel.Request(Guid.Empty, "server", "status", null);
            var initial = status.GetProperty("instance_id").GetString();
            if (string.IsNullOrEmpty(initial)) throw new InvalidDataException("Не удалось определить экземпляр службы.");
            if (!dialogs.ShowYesNo($"Перезапустить MIGA на {card.DisplayName}? Сеансы прервутся.", "Служба MIGA")) return;
            channel = await FindChannelAsync(card, candidate => candidate.Supports("server_restart") &&
                candidate.RemovalBinding == binding, channel.Initiator);
            var confirmed = await channel.Request(Guid.Empty, "server", "status", null);
            if (selection != cardSelection || !ReferenceEquals(VpsDetails.Content, card) ||
                confirmed.GetProperty("instance_id").GetString() != initial)
                throw new ServerAdminAccessException("Состояние службы изменилось. Проверьте данные и подтвердите перезапуск снова.");
            var restart = Guid.NewGuid();
            await card.Operations.ExecuteAsync(channel, restart, "server", "restart", null, initial);
            card.AccessNotice = "Запрошен перезапуск. Проверяем состояние…";
            await Task.Delay(TimeSpan.FromSeconds(4));
            if (!ReferenceEquals(VpsDetails.Content, card) || !BeginDelayedRestartCheck(card, restart)) return;
            var result = await CheckRestartAsync(card, restart);
            if (selection != cardSelection) return;
            card.AccessNotice = result.Message;
            await ReadServiceStatusAsync(card);
        });
    }

    private async Task ControlVpnAsync(ServerAdministrationCard card, bool expectedPaused, Window editor, Action<bool> confirmed)
    {
        await WithCardAsync(card, async () =>
        {
            var channel = await FindChannelAsync(card, candidate => candidate.Supports("management"));
            var binding = channel.RemovalBinding;
            var status = await channel.Request(Guid.Empty, "server", "status", null);
            if (!ReferenceEquals(sectionEditor, editor)) return;
            var summary = $"{card.DisplayName} · {channel.Label} · версия {status.GetProperty("version")} · сеансов {status.GetProperty("sessions")}";
            if (!channel.Supports("vpn_control") || !status.TryGetProperty("vpn_paused", out var state))
            {
                dialogs.ShowInfo(summary + "\nСервер не поддерживает независимую остановку VPN.");
                return;
            }
            bool paused = state.GetBoolean();
            if (paused != expectedPaused)
            {
                if (await ReadServiceStatusAsync(card) is bool current) confirmed(current);
                dialogs.ShowInfo("Состояние VPN изменилось. Проверьте действие и повторите попытку.");
                return;
            }
            var question = paused ? "VPN остановлен. Возобновить VPN?" :
                "Остановить VPN? Сеансы прервутся. Управление останется доступно.";
            if (!dialogs.ShowYesNo(summary + "\n" + question, "Служба MIGA")) return;
            channel = await FindChannelAsync(card, candidate => candidate.Supports("vpn_control") &&
                candidate.RemovalBinding == binding, channel.Initiator);
            var confirmedStatus = await channel.Request(Guid.Empty, "server", "status", null);
            if (!ReferenceEquals(sectionEditor, editor)) return;
            if (confirmedStatus.GetProperty("vpn_paused").GetBoolean() != paused ||
                status.TryGetProperty("instance_id", out var instance) &&
                (!confirmedStatus.TryGetProperty("instance_id", out var confirmedInstance) || confirmedInstance.GetString() != instance.GetString()))
                throw new ServerAdminAccessException("Состояние службы изменилось. Проверьте данные и подтвердите действие снова.");
            var result = await card.Operations.ExecuteAsync(channel, Guid.NewGuid(), "server", paused ? "start" : "pause", null);
            confirmed(await ReadServiceStatusAsync(card) ?? result.GetProperty("vpn_paused").GetBoolean());
            dialogs.ShowInfo(result.GetProperty("vpn_paused").GetBoolean() ? "VPN остановлен." : "VPN работает.");
        });
    }

    private Window? sectionEditor;

    internal bool CloseSection()
    {
        sectionEditor?.Close();
        return sectionEditor == null;
    }

    private async Task HostSectionAsync(Window editor, Action? open = null)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sectionEditor = editor;
        editor.Closed += (_, _) =>
        {
            sectionEditor = null;
            closed.TrySetResult();
        };
        var content = (FrameworkElement)editor.Content;
        editor.Content = null;
        ServerBody.Visibility = Visibility.Collapsed;
        open?.Invoke();
        SectionHost.Content = content;
        SectionHost.IsEnabled = true;
        SectionHost.Visibility = Visibility.Visible;
        await closed.Task;
    }

    private void LeaveSection()
    {
        SectionHost.Content = null;
        SectionHost.Visibility = Visibility.Collapsed;
        SectionHost.IsEnabled = true;
        ServerBody.Visibility = Visibility.Visible;
    }

    private async void OpenAdminSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card, Tag: string section }) return;
        string? nextSection = section;
        var selection = cardSelection;
        if (card.Busy || sectionEditor != null) return;
        try
        {
            while (nextSection != null && ReferenceEquals(VpsDetails.Content, card) && card.IsAvailable)
            {
                section = nextSection;
                nextSection = null;
                await WithCardAsync(card, async () =>
                {
                    try { await OpenAsync(); }
                    catch (Exception error) when (IsChannelUnavailable(error) || error is ServerAdminAccessException or SshCommandFailure)
                    {
                        if (selection != cardSelection || !ReferenceEquals(VpsDetails.Content, card)) return;
                        await ShowUnavailableAsync(card.UnavailableCommand(section == "ports" ? "control_ports" :
                            section == "clients" ? null : "management"));
                    }
                });
            }
        }
        finally
        {
            LeaveSection();
        }

        async Task OpenAsync()
        {
            var owner = Window.GetWindow(this);
            var portOperationInitiator = section == "ports" ? card.Operations.PendingPortInitiator : null;
            var portOperationBinding = section == "ports" ? card.Operations.PendingPortBinding : null;
            var legacy = !card.HasIdentity && !card.BlockedByKeyChange &&
                card.SshActionServer is { ShowVpsActions: true } local ? local : null;
            var legacyIdentity = legacy?.LegacyAdministrationIdentity;
            var channel = legacy == null ? await FindChannelAsync(card, candidate => section switch
            {
                "sessions" => candidate.Supports("management"),
                "settings" => candidate.Ssh != null || candidate.Supports("management"),
                "ports" => (portOperationBinding == null || candidate.RemovalBinding == portOperationBinding) &&
                    (candidate.Supports("control_ports") || candidate.Ssh != null),
                _ => true
            }, portOperationInitiator) : legacy.LegacyAdministrationChannel();
            if (selection != cardSelection || !ReferenceEquals(VpsDetails.Content, card)) return;
            bool viaMirror = channel.Ssh != null ? channel.Ssh.AdminMirrorId != null :
                card.Profiles.Any(p => p.Id == channel.ProfileId && (p.Profile.PinnedPort > 0 || p.Profile.AdminMirrorProfileId != null));
            if (viaMirror && section == "ports")
            {
                await ShowUnavailableAsync(ServerAdministration.MirrorProbeWarning, channel.Label);
                return;
            }
            if (section == "settings" && channel.Ssh is { } legacySsh && !channel.Supports("management"))
            {
                if (legacySsh.CanManageInstalled)
                    await ShowTabAsync(CreateLegacySettingsWindow(card, legacySsh, channel), channel.Label);
                else
                    await ShowUnavailableAsync(card.UnavailableCommand(null), channel.Label);
                return;
            }
            if (section == "sessions" && !channel.Supports("management"))
            {
                await ShowUnavailableAsync(card.UnavailableCommand("management"), channel.Label);
                return;
            }

            Window? editor = null;
            string? editorTitle = null;
            var activeChannel = channel;
            var confirmedBinding = channel.RemovalBinding;
            bool Current() => selection == cardSelection && ReferenceEquals(VpsDetails.Content, card) &&
                ReferenceEquals(sectionEditor, editor) && !card.BlockedByKeyChange;
            async Task VerifySshSectionAsync()
            {
                if (!Current()) throw new OperationCanceledException();
                if (legacy != null && legacy.LegacyAdministrationIdentity != legacyIdentity)
                    throw new ServerAdminAccessException("Подключение SSH изменилось. Откройте раздел снова.");
                if (legacy == null) await FindChannelAsync(card, candidate => candidate.RemovalBinding == confirmedBinding, channel.Initiator);
                if (!Current()) throw new OperationCanceledException();
            }
            async Task<JsonElement> RequestSectionAsync(Guid id, string scope, string operation, IReadOnlyDictionary<string, object?>? fields)
            {
                if (!Current()) throw new ServerAdminAccessException("Карточка или раздел VPS изменились. Откройте раздел снова.");
                if (legacy != null || scope == "udp_probe")
                    return await channel.Request(id, scope, operation, fields);
                return await RequestAsync(card, id, scope, operation, fields, channel.Initiator, ShowChannel,
                    binding: confirmedBinding, isCurrent: Current,
                    requireAccessVersion: section is "clients" or "ports" ? channel.Supports("access_v1") : null);
            }
            ServerAdminRequest request = RequestSectionAsync;
            if (section == "clients")
            {
                Controls.MirrorOption[] DiscoverMirrors(bool availableOnly) => cards.Where(c =>
                        c != card && c.HasIdentity && c.Fingerprint != card.Fingerprint &&
                        !c.BlockedByKeyChange && (!availableOnly || c.IsAvailable) && !c.HasPinnedAccess &&
                        !ManagedServerEntry.SameHost(c.ServerIp, card.ServerIp) &&
                        System.Net.IPAddress.TryParse(c.ServerIp, out _))
                    .Select(c => new Controls.MirrorOption(c.Fingerprint!, c.DisplayName, c.ServerIp)).ToArray();
                await ShowAsync(new ServerClientsWindow(request, legacy == null ? ImportAsync : legacy.ImportClientInvitationAsync,
                    server: card.DisplayName,
                    syncLocalInvitations: channel.Ssh?.SyncLocalInvitations, ssh: channel.Ssh?.CardSshManager,
                    managedByCard: true, invitationDisplayed: card.Operations.AcknowledgeInvitation)
                {
                    TargetIdentity = card.Fingerprint ?? legacy?.LegacyAdministrationIdentity,
                    OpenServiceSettings = () =>
                    {
                        if (editor == null || !Current()) return;
                        editor.Close();
                        if (sectionEditor == null) nextSection = "settings";
                    },
                    BindRouterRequest = source => BindRouterRequest(card, source),
                    BindRemovalRequest = async (initiator, binding) => (await FindChannelAsync(card,
                        candidate => candidate.RemovalBinding == binding, requiredInitiator: initiator)).Request,
                    SupersedeRevocation = card.Operations.SupersedeRevocation,
                    SyncPinnedInvitations = AdminModel is { } admin && card.Fingerprint is { } fingerprint
                        ? send => admin.SyncPinnedInvitationsAsync(fingerprint, send) : null,
                    Mirrors = DiscoverMirrors(availableOnly: true),
                    RemovalMirrors = () => DiscoverMirrors(availableOnly: false),
                    MirrorChannel = async option =>
                    {
                        var mirror = cards.SingleOrDefault(c => c.Fingerprint == option.Id && c.ServerIp == option.Host);
                        if (mirror == null || mirror.BlockedByKeyChange || mirror.HasPinnedAccess)
                            throw new ServerAdminAccessException("Зеркало недоступно. Проверьте права управления.");
                        if (mirror.SshActionServer is { CanAutoConnect: true, IsSshConnected: false } saved)
                            await saved.ToggleSshCommand.ExecuteAsync(null);
                        var grant = mirror.MirrorGrant;
                        if (mirror.SshActionServer?.IsSshConnected != true && !mirror.IsDirectConnected &&
                            grant != null && !grant.Profile.FixedTransport && AdminModel is { } model &&
                            (!grant.Profile.Enabled || !model.CanReuseAdminVpn(grant)))
                        {
                            bool Current() => cards.Contains(mirror) && mirror.Profiles.Contains(grant) &&
                                !mirror.BlockedByKeyChange && !mirror.HasPinnedAccess && mirror.ServerIp == option.Host;
                            async Task<ServerAdminChannel> OpenAsync(DirectServerAdminSession session)
                            {
                                var channel = await ReadDirectChannelAsync(mirror, session, grant, Current);
                                if (!channel.Supports("access_v1"))
                                    throw new ServerAdminAccessException("Обновите MIGA на зеркале.");
                                return channel;
                            }
                            using (var probe = await model.OpenDirectAdminSessionAsync(grant)) await OpenAsync(probe);
                            return async (id, scope, op, fields) =>
                            {
                                if (!Current()) throw new ServerAdminAccessException("Права управления зеркалом изменились.");
                                using var session = await model.OpenDirectAdminSessionAsync(grant);
                                return await (await OpenAsync(session)).Request(id, scope, op, fields);
                            };
                        }
                        var verified = await FindChannelAsync(mirror, candidate => candidate.Supports("access_v1"));
                        return (id, scope, op, fields) =>
                        {
                            if (!cards.Contains(mirror) || mirror.Fingerprint != option.Id || mirror.ServerIp != option.Host ||
                                mirror.BlockedByKeyChange || mirror.HasPinnedAccess || !mirror.IsAvailable)
                                throw new ServerAdminAccessException("Права управления зеркалом изменились.");
                            return verified.Request(id, scope, op, fields);
                        };
                    }
                });
            }
            else if (section == "ports")
            {
                if (channel.Ssh is { } ssh && !await IsOnlinePortsAvailableAsync(channel))
                {
                    if (portOperationInitiator != null) throw new ServerAdminOutcomeUnknownException();
                    var legacyPorts = new ServerControlPortsWindow(ssh.CardSshManager, $"{card.DisplayName} · {channel.Host}",
                        VerifySshSectionAsync);
                    await ShowAsync(legacyPorts);
                    if (legacyPorts.ApplyAttempted && ssh.IsSshConnected)
                        await ssh.CheckCardStatusCommand.ExecuteAsync(null);
                    return;
                }
                Func<JsonElement, Task>? apply = AdminModel is { } model ? update =>
                    activeChannel.ProfileId is { } profileId
                        ? model.ApplyOnlineControlPortsAsync(profileId, activeChannel.Host, update, activeChannel.Direct ? activeChannel.Initiator : null)
                        : throw new ServerAdminAccessException("Для обновления профиля требуется готовый канал администрирования.") : null;
                await ShowAsync(new OnlineControlPortsWindow(request, channel.Host, apply, channel.ProfileId,
                    () => card.Operations.GetPendingPortId(activeChannel.Initiator),
                    () => (activeChannel.Host, activeChannel.ProfileId), () => activeChannel.Direct,
                    (importButton, canImport) => ChoosePortProfileAsync(importButton, owner!, card, canImport, async () =>
                    {
                        await FindChannelAsync(card, candidate => candidate.RemovalBinding == confirmedBinding &&
                            candidate.Supports("control_ports") && candidate.Supports("access_v1") == channel.Supports("access_v1"), channel.Initiator);
                    }), supportsAwg: channel.Supports("access_v1"), isCurrent: Current));
            }
            else if (section == "diagnostics" && !channel.Supports("management") && channel.Ssh != null)
            {
                await ShowAsync(new ServerDiagnosticsWindow(channel.Ssh.CardSshManager, channel.Host, viaMirror, VerifySshSectionAsync));
            }
            else
            {
                await ShowAsync(new ServerManagementWindow(request, channel.Host, card.DisplayName, ImportAsync,
                    section: section switch
                    {
                        "settings" => ServerManagementSection.Settings,
                        "sessions" => ServerManagementSection.Sessions,
                        _ => ServerManagementSection.Diagnostics
                    },
                    viaMirror: viaMirror,
                    sshDiagnostics: channel.Ssh == null ? null : async () =>
                    {
                        var verified = await FindChannelAsync(card, candidate => candidate.RemovalBinding == confirmedBinding, channel.Initiator);
                        return verified.Ssh!.CardSshManager;
                    },
                    canDisconnectClient: clientId => !activeChannel.IsOwnVpnClient(clientId),
                    disconnectSession: (id, sessionId, clientId) => RequestAsync(card, id, "session", "disconnect",
                        new Dictionary<string, object?> { ["id"] = sessionId }, channel.Initiator, ShowChannel, clientId,
                        confirmedBinding, Current)));
            }

            void ShowChannel(ServerAdminChannel selected)
            {
                activeChannel = selected;
                if (editor != null) editor.Title = $"{editorTitle} · {selected.Label}";
                if (editor is ServerClientsWindow clientsWindow) clientsWindow.ObserveChannel(selected);
            }

            async Task ShowAsync(Window window)
            {
                editor = window;
                editorTitle = window.Title;
                window.Title = $"{editorTitle} · {channel.Label}";
                if (legacy == null) ShowChannel(channel);
                await ShowTabAsync(window, channel.Label);
            }

            async Task ImportAsync(string invitation)
            {
                var parsed = ProtocolInvitation.Parse(invitation);
                if (card.Fingerprint is not { } fingerprint ||
                    (parsed.AccessProtocol == null ? parsed.ServerKeyFingerprint != fingerprint :
                        editor is not ServerClientsWindow source || !source.ConfirmsImport(fingerprint, invitation)))
                    throw new InvalidDataException("Ключ службы в приглашении изменился.");
                if (importNamedQuickProfile is { } import)
                {
                    if (!await import(invitation, card.DisplayName)) throw new OperationCanceledException();
                }
                else if (!await importInvitation(invitation)) throw new OperationCanceledException();
            }
        }
        async Task ShowUnavailableAsync(string explanation, string? label = null)
        {
            var pane = new StackPanel { Margin = new Thickness(24) };
            pane.Children.Add(AdminLayout.Caption(explanation));
            var editor = new Window { Content = pane };
            var retry = new Button { Content = "Повторить проверку", Style = (Style)FindResource("VpsButton") };
            retry.Click += (_, _) => { nextSection = section; editor.Close(); };
            pane.Children.Add(retry);
            await ShowTabAsync(editor, label ?? card.ChannelLabel);
        }

        async Task ShowTabAsync(Window window, string label)
        {
            if (selection != cardSelection || !ReferenceEquals(VpsDetails.Content, card)) return;
            AddSectionNavigation(window, card.DisplayName, section, label, target => nextSection = target);
            // Hiding the card shell advances its presentation generation.
            await HostSectionAsync(window, () => selection = cardSelection);
            if (nextSection != null && SectionHost.Content is DockPanel frame)
            {
                SectionHost.IsEnabled = false;
                frame.Children.RemoveAt(frame.Children.Count - 1);
                frame.Children.Add(new TextBlock { Text = "Проверяем возможности VPS…", Margin = new Thickness(16) });
            }
        }
    }

    private Window CreateLegacySettingsWindow(ServerAdministrationCard card, ManagedServerViewModel server, ServerAdminChannel channel)
    {
        var editor = new Window();
        var body = new StackPanel { Margin = new Thickness(24), DataContext = server };
        editor.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(AdminLayout.Caption("Настройки службы", true));
        var levels = new ComboBox { ItemsSource = server.LogLevels, MinWidth = 130 };
        levels.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, nameof(server.ServerLogLevel));
        var dns = new TextBox { MinWidth = 180 };
        dns.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding(nameof(server.DnsServer))
            { UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged });
        body.Children.Add(AdminLayout.Pair(AdminLayout.Field("Уровень журналирования", levels, ""), AdminLayout.Field("DNS-сервер", dns, "")));
        var apply = new Button { Content = "Применить настройки службы", Style = (Style)FindResource("VpsButton") };
        body.Children.Add(apply);
        var binding = channel.RemovalBinding;
        var legacyIdentity = server.LegacyAdministrationIdentity;
        bool Current() => ReferenceEquals(sectionEditor, editor) &&
            ReferenceEquals(VpsDetails.Content, card) && !card.BlockedByKeyChange && channel.RemovalBinding == binding &&
            (card.Fingerprint is { } fingerprint ? server.HasLiveCardBinding(fingerprint) :
                server.IsSshConnected && server.LegacyAdministrationIdentity == legacyIdentity);
        bool applying = false;
        editor.Closing += (_, args) => args.Cancel = applying;
        var limit = new TextBox { MinWidth = 90, MaxLength = 3, IsEnabled = false };
        var limitField = AdminLayout.Field("Максимум подключений сервера", limit, "От 1 до 512");
        var limitStatus = AdminLayout.Caption("Проверяем настройки сервера…");
        var saveLimit = new Button { Content = "Сохранить лимит сервера", Style = (Style)FindResource("VpsButton"), IsEnabled = false };
        body.Children.Add(limitField);
        body.Children.Add(limitStatus);
        body.Children.Add(saveLimit);
        ulong? revision = null;
        RoutedEventHandler? readLimit = null;
        readLimit = async (_, _) => { body.Loaded -= readLimit; await ReadLimitAsync(); };
        body.Loaded += readLimit;
        async Task ReadLimitAsync()
        {
            try
            {
                var value = await channel.Request(Guid.Empty, "settings", "get", null);
                if (!Current()) return;
                revision = value.TryGetProperty("revision", out var token) ? token.GetUInt64() : null;
                limit.Text = value.GetProperty("max_sessions").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
                limit.IsEnabled = saveLimit.IsEnabled = true;
                limitStatus.Text = "";
            }
            catch (Exception error) when (IsChannelUnavailable(error) || error is ServerAdminAccessException or SshCommandFailure)
            {
                limit.IsEnabled = saveLimit.IsEnabled = false;
                limitStatus.Text = "Лимит сервера не подтверждён. Повторно откройте настройки для проверки.";
            }
        }
        saveLimit.Click += async (_, _) =>
        {
            if (!Current() || applying) return;
            if (!int.TryParse(limit.Text, out var count) || count is < 1 or > 512)
            {
                limitStatus.Text = "Укажите число от 1 до 512.";
                return;
            }
            applying = true;
            body.IsEnabled = false;
            try
            {
                var fields = new Dictionary<string, object?> { ["max_sessions"] = count };
                if (revision.HasValue) fields["revision"] = revision.Value;
                await channel.Request(Guid.Empty, "settings", "set", fields);
                await ReadLimitAsync();
            }
            catch (Exception error) when (IsChannelUnavailable(error) || error is ServerAdminAccessException or SshCommandFailure)
            {
                limit.IsEnabled = saveLimit.IsEnabled = false;
                limitStatus.Text = "Сохранение лимита не подтверждено. Повторно откройте настройки и проверьте значение.";
            }
            finally { applying = false; body.IsEnabled = true; }
        };
        apply.Click += async (_, _) =>
        {
            if (!Current() || !server.CanManageInstalled || applying) return;
            applying = true;
            body.IsEnabled = false;
            try { await server.ApplyServerConfigIfConnectedAsync(Current); }
            finally { applying = false; body.IsEnabled = true; }
        };
        return editor;
    }

    internal static void AddSectionNavigation(Window window, string name, string section, ServerAdminChannel channel,
        Action<string> changeSection) => AddSectionNavigation(window, name, section, channel.Label, changeSection);

    private static void AddSectionNavigation(Window window, string name, string section, string label,
        Action<string> changeSection)
    {
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        var page = (UIElement)window.Content;
        window.Content = null;
        var frame = new DockPanel();
        TextBlock.SetFontSize(frame, 14);
        frame.SetResourceReference(Panel.BackgroundProperty, "VpsSurfaceBrush");
        var header = new StackPanel { Margin = new Thickness(24, 24, 24, 0) };
        DockPanel.SetDock(header, Dock.Top);
        frame.Children.Add(header);
        var title = new StackPanel();
        var back = new Button();
        back.Click += (_, _) => window.Close();
        AdminLayout.Header(title, back, "Приглашения и настройки", name + " · " + label);
        header.Children.Add(title);
        var sections = new WrapPanel();
        header.Children.Add(sections);
        foreach (var (key, caption) in new[] { ("clients", "Приглашения"), ("sessions", "Сеансы"),
            ("diagnostics", "Проверка"), ("settings", "Настройки"), ("ports", "Порты") })
        {
            var tab = new RadioButton { Content = caption, IsChecked = key == section, Margin = new Thickness(0, 0, 18, 6) };
            tab.SetResourceReference(StyleProperty, "MigaPageChoice");
            if (key == section) tab.SetResourceReference(Control.BackgroundProperty, "VpsTintBrush");
            tab.FontSize = 14;
            tab.FontWeight = FontWeights.SemiBold;
            tab.SetResourceReference(Control.ForegroundProperty, "VpsTabBrush");
            tab.Click += (_, _) =>
            {
                if (key == section) return;
                window.Close();
                if (closed) changeSection(key);
                else foreach (RadioButton choice in sections.Children) choice.IsChecked = (string)choice.Tag == section;
            };
            tab.Tag = key;
            sections.Children.Add(tab);
        }
        frame.Children.Add(page);
        window.Content = frame;
        window.Width = Math.Max(window.Width, 940);
        window.Height = Math.Min(SystemParameters.WorkArea.Height, Math.Max(window.Height, 680));
        window.KeyDown += (_, args) =>
        {
            if (args.Key != System.Windows.Input.Key.Escape) return;
            args.Handled = true;
            window.Close();
        };
    }

    internal static Task<bool> IsOnlinePortsAvailableAsync(ServerAdminChannel channel) =>
        channel.Ssh != null ? ManagedServerViewModel.OnlineControlPortsSupported(channel.Request, channel.Capabilities)
            : Task.FromResult(channel.Supports("control_ports"));

    private async Task<JsonElement> RequestAsync(ServerAdministrationCard card, Guid id, string scope, string operation,
        IReadOnlyDictionary<string, object?>? fields, string? initiator, Action<ServerAdminChannel> showChannel,
        string? sessionClientId = null, string? binding = null, Func<bool>? isCurrent = null, bool? requireAccessVersion = null)
    {
        if (isCurrent?.Invoke() == false) throw new OperationCanceledException();
        var channel = await FindChannelAsync(card, candidate =>
            (binding == null || candidate.RemovalBinding == binding) &&
            (!requireAccessVersion.HasValue || candidate.Supports("access_v1") == requireAccessVersion.Value) &&
            (scope == "client" || (scope == "control_ports" ? candidate.Supports("control_ports") :
                candidate.Supports("management") ||
                scope == "settings" && candidate.Ssh != null &&
                    (operation == "get" || fields?.Keys.All(key => key == "max_sessions") == true))), initiator,
            onlinePorts: scope == "control_ports");
        if (isCurrent?.Invoke() == false) throw new OperationCanceledException();
        showChannel(channel);
        if (sessionClientId != null && channel.IsOwnVpnClient(sessionClientId) &&
            (!channel.Supports("session_self") || !channel.Capabilities.TryGetProperty("current_session_id", out var current) ||
                current.GetString() == fields?.GetValueOrDefault("id") as string))
            throw new ServerAdminAccessException("Сеансы этого приглашения можно отключить по SSH или из другого административного VPN-профиля.");
        if (scope == "control_ports" && operation == "begin" && channel.CheckPortTarget is { } checkPortTarget)
            await checkPortTarget();
        if (isCurrent?.Invoke() == false) throw new OperationCanceledException();
        if (scope == "access")
        {
            if (!channel.Supports("access_v1")) throw new ServerAdminAccessException("Обновите MIGA на сервере.");
            return await channel.Request(id, scope, operation, fields);
        }
        return await card.Operations.ExecuteAsync(channel, id, scope, operation, fields);
    }

    private Task<ServerAdminCheckResult> CheckRestartAsync(ServerAdministrationCard card, Guid restart)
    {
        var selection = cardSelection;
        return card.Operations.CheckRestartAsync(restart, async () =>
        {
            if (accessCheck is { } check) await check;
            if (selection != cardSelection || !ReferenceEquals(VpsDetails.Content, card))
                throw new ServerAdminOutcomeUnknownException();
            return await FindChannelAsync(card, candidate => candidate.Supports("management"));
        }, TimeSpan.FromSeconds(20));
    }

    private async void CheckAdminOutcome_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card }) return;
        if (card.Operations.SelectedRestart is Guid restart)
        {
            var selection = cardSelection;
            bool ownsBusy = !card.Busy;
            if (ownsBusy) card.Busy = true;
            try
            {
                var result = await CheckRestartAsync(card, restart);
                if (selection == cardSelection)
                {
                    card.AccessNotice = result.Message;
                    dialogs.ShowInfo(result.Message);
                }
            }
            catch (Exception error)
            {
                if (selection == cardSelection)
                    dialogs.ShowWarning(SshCommandErrors.UserMessage(error, useSshFallback: card.HasSsh));
            }
            finally
            {
                if (ownsBusy) { card.Busy = false; card.Notify(); }
            }
            return;
        }
        await WithCardAsync(card, async () =>
        {
            var issued = card.Operations.SelectedInvitation;
            if (issued is null)
            {
                bool recover = card.Operations.CanRecoverIssuance;
                if (recover && !dialogs.ShowYesNo(
                    "Запросить результат выдачи в исходном канале с прежним идентификатором?", "Проверить исход")) return;
                var binding = card.Operations.RequiredCheckBinding;
                var channel = await FindChannelAsync(card, candidate => binding == null || candidate.RemovalBinding == binding,
                    card.Operations.RequiredCheckInitiator);
                var result = await card.Operations.CheckAsync(channel, recover);
                issued = result.Invitation;
                if (issued is null)
                {
                    if (result.ReviewedTimeSync is { } timeSync)
                    {
                        if (dialogs.ShowYesNo(result.Message + "\n\nРазрешить запуск новой синхронизации?",
                            "Проверить исход")) card.Operations.AcknowledgeReviewedTimeSync(timeSync);
                    }
                    else dialogs.ShowInfo(result.Message);
                    return;
                }
            }
            string value = ProtocolInvitation.ReadIssuedInvitation(issued.Result);
            var invitation = new InvitationWindow(async payload =>
            {
                if (!await importInvitation(payload)) throw new OperationCanceledException();
            }, true, value, true, issued.AdminRole) { Owner = Window.GetWindow(this) };
            invitation.ContentRendered += (_, _) => card.Operations.AcknowledgeInvitation(issued.Id);
            invitation.ShowDialog();
        });
    }

    private async Task WithCardAsync(ServerAdministrationCard card, Func<Task> action, bool viaMiga = false)
    {
        if (card.Busy) return;
        card.Busy = true;
        try
        {
            if (accessCheck is { } check) await check;
            if ((VpsDetails.IsVisible || SectionHost.IsVisible) && ReferenceEquals(VpsDetails.Content, card)) await action();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { dialogs.ShowWarning(SshCommandErrors.UserMessage(error, useSshFallback: !viaMiga && card.HasSsh)); }
        finally
        {
            card.Busy = false;
            card.Notify();
        }
    }
}
