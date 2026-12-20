using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Controls;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent;

public partial class AdminPanel
{
    internal Func<IEnumerable<MirrorOption>>? MirrorOptionsOverride { get; set; }

    private IEnumerable<ServerTabViewModel> EligibleMirrors(string target) =>
        AdminModel?.Servers.Where(s => s.CanUseAsMirror && s.MirrorProfileId == null &&
            !ManagedServerEntry.SameHost(s.ServerIp, target)) ?? Enumerable.Empty<ServerTabViewModel>();

    internal Task<bool> AddVpsThroughProfileAsync(string profileId)
    {
        if (!ready || !IsEnabled || !EligibleMirrors("").Any(s => s.ProfileId == profileId))
            return Task.FromResult(false);
        AddVpsServer(profileId);
        return Task.FromResult(true);
    }

    private SshManager.Mirror? ResolveMirror(ManagedServerViewModel server)
    {
        if (server.MirrorChoiceRequired) throw new SshMirrorException("Выберите зеркало.");
        return ResolveMirror(Entry(server).Host, server.AdminMirrorId);
    }

    private SshManager.Mirror? ResolveMirror(string host, string? mirrorId)
    {
        if (mirrorId is not { } id) return null;
        var profile = EligibleMirrors(host).SingleOrDefault(s => s.ProfileId == id);
        if (profile?.StoredCredentialId is not { } credential || AdminModel is not { } model)
            throw new SshMirrorException("Зеркало удалено или недоступно. Выберите подключение VPN.");
        return new SshManager.Mirror(profile.DisplayName, credential, model.InvitationConfigPath, model.MaxProtocolVersion);
    }

    private void Mirror_ServerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is ManagedServerViewModel { IsDraft: true } server && e.PropertyName == nameof(server.SshRowStatus)
            && draftPicker?.DataContext == server && server.LastMirrorError is { } error)
            draftPicker.ShowError(error);
    }

    private MirrorPicker? draftPicker;
    private void Mirror_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender == draftPicker && draftPicker.DataContext is ManagedServerViewModel server)
        {
            server.PropertyChanged -= Mirror_ServerChanged;
            draftPicker = null;
        }
    }

    private void Mirror_Loaded(object sender, RoutedEventArgs e) => ConfigureMirror((MirrorPicker)sender);
    private void Mirror_VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) ConfigureMirror((MirrorPicker)sender);
    }
    private void Mirror_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        ConfigureMirror((MirrorPicker)sender);

    private void ConfigureMirror(MirrorPicker picker)
    {
        ((Label)picker.Children[0]).Content = "Через зеркало";
        picker.Visibility = picker.DataContext is ManagedServerViewModel or AdminCardProfile ? Visibility.Visible : Visibility.Collapsed;
        if (!picker.IsVisible) return;
        picker.ConfirmChange = text => MessageDialog.ConfirmAction(Window.GetWindow(this), text,
            "Переподключиться?", "Переподключиться", "Отмена");
        if (picker.DataContext is AdminCardProfile grant)
        {
            picker.IsEligible = m => m.Id != grant.Id && !ManagedServerEntry.SameHost(m.Host, grant.Host);
            picker.Configure(MirrorOptionsOverride?.Invoke() ?? EligibleMirrors(grant.Host)
                .Select(s => new MirrorOption(s.ProfileId!, s.DisplayName, s.ServerIp)),
                grant.Profile.AdminMirrorProfileId, administration: true);
            return;
        }
        if (picker.DataContext is not ManagedServerViewModel server) return;
        if (server.IsDraft)
        {
            draftPicker = picker;
            server.PropertyChanged -= Mirror_ServerChanged;
            server.PropertyChanged += Mirror_ServerChanged;
        }
        var rows = MirrorOptionsOverride?.Invoke() ?? EligibleMirrors(Entry(server).Host)
            .Select(s => new MirrorOption(s.ProfileId!, s.DisplayName, s.ServerIp));
        picker.IsEligible = m => !ManagedServerEntry.SameHost(m.Host, Entry(server).Host);
        picker.Configure(rows, server.AdminMirrorId, !server.IsDraft);
        server.MirrorChoiceRequired = false;
        if (server.AdminMirrorId != null && !server.IsSshConnected && server.LastMirrorError != null)
            picker.ShowError(server.LastMirrorError);
    }

    private void Mirror_ModeChanged(object? sender, EventArgs e)
    {
        if (sender is MirrorPicker { DataContext: ManagedServerViewModel server } picker)
        {
            server.MirrorChoiceRequired = picker.MirrorEnabled;
            if (server.IsDraft && picker.SelectedId == null)
            {
                server.AdminMirrorId = null;
                server.LastMirrorError = null;
            }
        }
    }

    private async void Mirror_Applied(object? sender, EventArgs e)
    {
        if (sender is MirrorPicker { DataContext: AdminCardProfile grant } invitation)
        {
            if (invitation.SelectedId != grant.Profile.AdminMirrorProfileId)
                await ApplyInvitationMirrorAsync(invitation, grant);
            return;
        }
        if (sender is not MirrorPicker { DataContext: ManagedServerViewModel server } picker) return;
        if (VpsDetails.Content is not ServerAdministrationCard { IsAvailable: true } card || card.SshActionServer != server)
        {
            ConfigureMirror(picker);
            return;
        }
        var id = picker.SelectedId;
        server.MirrorChoiceRequired = false;
        if (server.IsDraft)
        {
            server.AdminMirrorId = id;
            server.LastMirrorError = null;
            return;
        }
        if (server.AdminMirrorId == id) return;
        var grants = card.HasPinnedAccess ? Array.Empty<AdminCardProfile>() :
            card.Profiles.Where(p => !p.Profile.FixedTransport && p.Profile.AdminMirrorProfileId != id).ToArray();
        var changed = new List<(AdminCardProfile Profile, string? Previous)>();
        async Task<bool> SaveChoiceAsync()
        {
            if (!savedEntries.TryGetValue(server, out var row)) return false;
            try
            {
                foreach (var grant in grants)
                {
                    var old = grant.Profile.AdminMirrorProfileId;
                    await AdminModel!.SaveAdministrativeMirrorAsync(grant, id);
                    changed.Add((grant, old));
                }
                if (await SaveLocalRecordAsync(server, row with { AdminMirrorId = id }, null)) return true;
            }
            catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
            {
                dialogs.ShowWarning("Не удалось сохранить зеркало для управления VPS.");
            }
            foreach (var (grant, previous) in changed)
            {
                try { await AdminModel!.SaveAdministrativeMirrorAsync(grant, previous); }
                catch (Exception) { dialogs.ShowWarning("Не удалось восстановить зеркало приглашения. Проверьте настройки управления."); }
            }
            return false;
        }
        if (!await SaveChoiceAsync())
        {
            ConfigureMirror(picker);
            return;
        }
        server.LastMirrorError = null;
        if (changed.Count != 0) card.SetDirectSession(null);
        if (server.IsSshConnected) server.DisconnectSsh();
        await ReconnectMirrorAsync(card, server);
    }

    private async void Mirror_Retry(object? sender, EventArgs e)
    {
        if (sender is MirrorPicker { DataContext: AdminCardProfile grant } invitation && invitation.ValidateChoice())
        {
            await ApplyInvitationMirrorAsync(invitation, grant);
            return;
        }
        if (sender is MirrorPicker { DataContext: ManagedServerViewModel server } picker &&
            VpsDetails.Content is ServerAdministrationCard card && picker.ValidateChoice())
            await ReconnectMirrorAsync(card, server);
    }

    private async Task ApplyInvitationMirrorAsync(MirrorPicker picker, AdminCardProfile grant)
    {
        if (AdminModel is not { } model || VpsDetails.Content is not ServerAdministrationCard { IsAvailable: true } card ||
            !Equals(card.MirrorTarget, grant) || card.BlockedByKeyChange)
        {
            ConfigureMirror(picker);
            return;
        }
        long selection = cardSelection;
        bool Current() => selection == cardSelection && ReferenceEquals(VpsDetails.Content, card) &&
            !directSessionsDisposed && card.Profiles.Contains(grant) && card.HasNoSsh;
        var id = picker.SelectedId;
        if (id != grant.Profile.AdminMirrorProfileId)
        {
            card.Busy = true;
            try
            {
                await model.SaveAdministrativeMirrorAsync(grant, id);
                card.SetDirectSession(null);
                card.ObserveVpnAccess(card.BeginVpnCheck(), null, "Проверяем подключение…");
            }
            catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
            {
                if (Current())
                {
                    ConfigureMirror(picker);
                    picker.ShowError("Не удалось сохранить зеркало. Проверьте настройки и повторите выбор.");
                }
                return;
            }
            finally { card.Busy = false; }
        }
        if (!Current()) return;
        if (ServerAdministrationCard.NeedsSeparateSession(grant))
            await ConnectInvitationAsync(card, model, grant, selection);
        else
            await RefreshCardStatusAsync(card);
        if (Current() && !card.ShowOperations && Equals(picker.DataContext, grant))
            picker.ShowError("Не удалось подключиться к серверу. Проверьте зеркало или повторите попытку.");
    }

    private async Task ReconnectMirrorAsync(ServerAdministrationCard card, ManagedServerViewModel server)
    {
        if (VpsDetails.Content != card || !card.IsAvailable || card.SshActionServer != server || server.IsSshConnected) return;
        if (server.IsDraft)
        {
            await ToggleCardSshAsync(server);
            return;
        }
        card.EditingOwner = true;
        card.Notify();
        if (!server.CanAutoConnect && string.IsNullOrEmpty(server.ServerSshPassword))
        {
            FocusOwnerPassword(card);
            return;
        }
        await ToggleCardSshAsync(server);
    }
}
