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
        if (server.AdminMirrorId is not { } id) return null;
        var target = Entry(server);
        var profile = EligibleMirrors(target.Host).SingleOrDefault(s => s.ProfileId == id);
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
        picker.Visibility = picker.DataContext is ManagedServerViewModel ? Visibility.Visible : Visibility.Collapsed;
        if (picker.DataContext is not ManagedServerViewModel server || !picker.IsVisible) return;
        if (server.IsDraft)
        {
            draftPicker = picker;
            server.PropertyChanged -= Mirror_ServerChanged;
            server.PropertyChanged += Mirror_ServerChanged;
        }
        var rows = MirrorOptionsOverride?.Invoke() ?? EligibleMirrors(Entry(server).Host)
            .Select(s => new MirrorOption(s.ProfileId!, s.DisplayName, s.ServerIp));
        picker.IsEligible = m => !ManagedServerEntry.SameHost(m.Host, Entry(server).Host);
        picker.ConfirmChange = text => MessageDialog.ConfirmAction(Window.GetWindow(this), text,
            "Переподключиться?", "Переподключиться", "Отмена");
        picker.Configure(rows, server.AdminMirrorId, !server.IsDraft);
        server.MirrorChoiceRequired = false;
        if (server.AdminMirrorId != null && !server.IsSshConnected && server.LastMirrorError != null)
            picker.ShowError(server.LastMirrorError);
    }

    private void Mirror_ModeChanged(object? sender, EventArgs e)
    {
        if (sender is MirrorPicker { DataContext: ManagedServerViewModel server } picker)
            server.MirrorChoiceRequired = picker.MirrorEnabled;
    }

    private async void Mirror_Applied(object? sender, EventArgs e)
    {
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
        if (!savedEntries.TryGetValue(server, out var row) ||
            !await SaveLocalRecordAsync(server, row with { AdminMirrorId = id }, null))
        {
            ConfigureMirror(picker);
            return;
        }
        server.LastMirrorError = null;
        if (server.IsSshConnected) server.DisconnectSsh();
        await ReconnectMirrorAsync(card, server);
    }

    private async void Mirror_Retry(object? sender, EventArgs e)
    {
        if (sender is MirrorPicker { DataContext: ManagedServerViewModel server } picker &&
            VpsDetails.Content is ServerAdministrationCard card && picker.ValidateChoice())
            await ReconnectMirrorAsync(card, server);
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
