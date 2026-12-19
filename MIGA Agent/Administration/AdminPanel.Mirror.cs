using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Controls;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent;

public partial class AdminPanel
{
    internal async Task<bool> AddVpsThroughProfileAsync(string profileId)
    {
        if (AdminModel is not { } model || !ready || !IsEnabled) return false;
        var candidates = savedEntries.Values.Where(x => x.AdminMirrorId == null && !string.IsNullOrWhiteSpace(x.User)).ToList();
        Guid? found = null;
        foreach (var entry in candidates)
        {
            var matches = await model.FindVpsProfilesAsync(entry, SshManager.MatchesPinnedIdentity);
            if (matches?.Any(m => m.Profile.ProfileId == profileId && m.Profile.MirrorProfileId == null) != true) continue;
            if (found != null) return false;
            found = entry.ServerId;
        }
        if (found == null || !ready || !IsEnabled || !savedEntries.Values.Any(e => e.ServerId == found)) return false;
        AddVpsServer(found);
        return true;
    }

    private SshManager.Mirror? ResolveMirror(ManagedServerViewModel server)
    {
        if (server.MirrorChoiceRequired) throw new SshMirrorException("Выберите зеркало.");
        if (server.AdminMirrorId is not { } id) return null;
        var entry = savedEntries.Values.SingleOrDefault(row => row.ServerId == id);
        if (entry == null) throw new SshMirrorException("Зеркало удалено. Выберите другое.");
        if (!entry.CanMirrorFor(Entry(server)))
            throw new SshMirrorException("Зеркало не подходит. Выберите другой сервер без своего зеркала.");
        var pin = SshManager.PinnedFingerprint(entry.Host, 22);
        if (pin == null || SshManager.RequiresVerification(entry.Host, 22))
            throw new SshMirrorException($"Сначала проверьте ключ SSH зеркала {entry.Host}.");
        var saved = sshPasswords.Read(entry.SshCredentialId, entry.Host, 22, entry.User);
        var password = saved?.Password ?? RequestMirrorPassword(entry);
        if (string.IsNullOrEmpty(password))
            throw new SshMirrorException($"Для подключения нужен пароль SSH зеркала {entry.Host}.");
        return new SshManager.Mirror(entry.Host, 22, entry.User, password, saved?.Fingerprint ?? pin);
    }

    private string? RequestMirrorPassword(ManagedServerEntry entry)
    {
        var field = new PasswordBox { MinHeight = 35, Margin = new Thickness(0, 10, 0, 12) };
        var submit = new Button { Content = "Подключиться", IsDefault = true };
        var cancel = new Button { Content = "Отмена", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Title = "Пароль SSH зеркала",
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height,
            Width = 380, ResizeMode = ResizeMode.NoResize,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    new TextBlock { Text = $"Пароль SSH зеркала {entry.User}@{entry.Host}", TextWrapping = TextWrapping.Wrap },
                    field,
                    new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, submit } }
                }
            }
        };
        submit.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => field.Focus();
        return dialog.ShowDialog() == true ? field.Password : null;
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
        var rows = savedEntries.Values.ToDictionary(row => row.ServerId.ToString("N"));
        picker.IsEligible = item => rows[item.Id].CanMirrorFor(Entry(server));
        picker.ConfirmChange = text => MessageDialog.ConfirmAction(Window.GetWindow(this), text,
            "Переподключиться?", "Переподключиться", "Отмена");
        picker.Configure(rows.Values
            .Select(row => new MirrorOption(row.ServerId.ToString("N"), row.Name, row.Host)),
            server.AdminMirrorId?.ToString("N"), !server.IsDraft);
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
        Guid? id = picker.SelectedId == null ? null : Guid.ParseExact(picker.SelectedId, "N");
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
