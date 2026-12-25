using System.IO;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent;

public partial class AdminPanel
{
    private const string RemoveLabel = "Удалить из администрирования";
    internal Func<ServerAdministrationCard, HashSet<ManagedServerViewModel>, HashSet<AdminCardProfile>, bool>? ChooseRemoval { get; set; }

    private Window LocalDialog(string title, StackPanel content)
    {
        var owner = Window.GetWindow(this);
        return new Window
        {
            Title = title, Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height, Width = Math.Min(475, SystemParameters.WorkArea.Width),
            MaxHeight = Math.Min(owner?.ActualHeight ?? 600, SystemParameters.WorkArea.Height),
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = content
            }
        };
    }

    private Button LocalButton(string text) => new() { Content = text, Style = (Style)Resources["VpsButton"] };

    private bool ConfirmRemoval(ServerAdministrationCard card, HashSet<ManagedServerViewModel> records, HashSet<AdminCardProfile> profiles)
    {
        if (ChooseRemoval != null) return ChooseRemoval(card, records, profiles);
        var body = new StackPanel { Margin = new Thickness(20) };
        var dialog = LocalDialog(RemoveLabel, body);
        body.Children.Add(new TextBlock { Text = card.DisplayName, Style = (Style)Resources["VpsTitle"] });
        body.Children.Add(new TextBlock { Text = card.ServerIp, Style = (Style)Resources["VpsHint"] });
        body.Children.Add(new TextBlock { Text = "Удалить с этого устройства", FontWeight = FontWeights.SemiBold });
        var cancel = LocalButton("Отмена");
        cancel.IsCancel = true;
        var confirm = LocalButton("Удалить");
        confirm.SetResourceReference(ForegroundProperty, "SiteBadIcon");
        var checks = new List<CheckBox>();
        foreach (var server in records.ToArray())
        {
            var entry = savedEntries[server];
            Add($"SSH · {entry.User}@{entry.Host}:22" + (entry.SshCredentialId != null ? " и сохранённый пароль" : ""),
                records, server);
        }
        foreach (var grant in profiles.ToArray())
        {
            var choice = grant.Profile.HiddenFromRoutes && !grant.Profile.Enabled && grant.Profile.RedirectDomains.Count == 0 &&
                grant.Profile.RedirectIps.Count == 0 && grant.Profile.RedirectProcesses.Count == 0 ?
                "Приглашение администратора" : "Только запись администрирования";
            Add($"{choice} · {grant.Profile.DisplayName} · {grant.Host} · {grant.Id[^6..]}", profiles, grant);
        }
        body.Children.Add(new TextBlock { Text = "VPN-профили и маршруты сохранятся. Служба на VPS и доступ других устройств не изменятся.",
            Style = (Style)Resources["VpsHint"], Margin = new Thickness(0, 12, 0, 12) });
        body.Children.Add(new WrapPanel { Children = { cancel, confirm } });
        dialog.Loaded += (_, _) => cancel.Focus();
        confirm.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true && records.Count + profiles.Count > 0;

        void Add<T>(string text, HashSet<T> selection, T item)
        {
            var check = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                IsChecked = true, Margin = new Thickness(0, 7, 0, 0) };
            checks.Add(check);
            check.Checked += (_, _) => { selection.Add(item); confirm.IsEnabled = true; };
            check.Unchecked += (_, _) => { selection.Remove(item); confirm.IsEnabled = checks.Any(c => c.IsChecked == true); };
            body.Children.Add(check);
        }
    }

    private async void RenameCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerAdministrationCard card } && ReferenceEquals(card, VpsDetails.Content))
            await RenameCardAsync(card);
    }

    internal async Task RenameCardAsync(ServerAdministrationCard card)
    {
        if (!cards.Contains(card) || !card.IsAvailable) return;
        var server = card.Ssh;
        var profile = card.Profiles.FirstOrDefault();
        var name = dialogs.ShowInputDialog("Название", "Переименовать", card.DisplayName, "Сохранить")?.Trim();
        if (string.IsNullOrEmpty(name) || name == card.DisplayName || !cards.Contains(card) || !card.IsAvailable) return;
        if (name.Length > 40)
        {
            dialogs.ShowWarning("Введите от 1 до 40 символов.");
            return;
        }
        if (server != null && savedEntries.TryGetValue(server, out var entry))
        {
            await SaveLocalRecordAsync(server, entry with { Name = name }, null);
            return;
        }
        if (profile == null || !card.Profiles.Contains(profile) || AdminModel is not { } model) return;
        try
        {
            await model.RenameAdministrativeProfileAsync(profile, name);
            card.Notify();
        }
        catch (Exception error) when (IsChannelUnavailable(error) || error is InvalidOperationException)
        {
            dialogs.ShowError("Не удалось сохранить название. Проверьте несохранённые изменения профиля.");
        }
    }

    private async void EditOwner_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } || !card.IsAvailable ||
            !ReferenceEquals(card, VpsDetails.Content) || sectionEditor != null) return;
        var existing = card.SshActionServer ?? RowFor(card).SshActionServer;
        var user = new TextBox { Text = existing?.SavedLogin ?? "root", MinHeight = 35, Margin = new Thickness(0, 5, 0, 15) };
        var password = new PasswordBox { MinHeight = 35, Margin = new Thickness(0, 5, 0, 5) };
        var save = new CheckBox { Content = "Сохранять пароль", IsChecked = existing?.HasSavedSshPassword == true,
            Margin = new Thickness(0, 0, 0, 14) };
        var apply = LocalButton("Изменить");
        apply.SetResourceReference(BackgroundProperty, "SiteAccent");
        apply.SetResourceReference(ForegroundProperty, "SiteOnAccent");
        var cancel = LocalButton("Отмена");
        var page = new DockPanel { Margin = new Thickness(24, 24, 24, 16) };
        var editor = new Window { Content = page };
        var header = new WrapPanel { MinHeight = 44, Margin = new Thickness(0, 0, 0, 12) };
        var back = new Button { Style = (Style)FindResource("MigaBackButton") };
        back.Click += (_, _) => editor.Close();
        header.Children.Add(back);
        header.Children.Add(new TextBlock { Text = "Реквизиты SSH", FontSize = 23, FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(header, Dock.Top);
        page.Children.Add(header);
        var body = new StackPanel();
        page.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { Style = (Style)FindResource("VpsCard"), VerticalAlignment = VerticalAlignment.Top, Child = body }
        });
        cancel.Click += (_, _) => editor.Close();
        page.PreviewKeyDown += (_, key) =>
        {
            if (key.Key == System.Windows.Input.Key.Escape) { key.Handled = true; editor.Close(); }
        };
        var mask = new TextBlock { Text = "••••••••", Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
            Visibility = save.IsChecked == true ? Visibility.Visible : Visibility.Collapsed };
        password.PasswordChanged += (_, _) => mask.Visibility = Visibility.Collapsed;
        TextBox? ownerHost = null;
        Controls.MirrorPicker? ownerPath = null;
        if (existing == null && card.HasPinnedAccess)
        {
            ownerHost = new TextBox { MinHeight = 35, Margin = new Thickness(0,5,0,10) };
            body.Children.Add(new TextBlock { Text = "Адрес VPS для независимого SSH" });
            body.Children.Add(ownerHost);
            ownerPath = new Controls.MirrorPicker();
            ((Label)ownerPath.Children[0]).Content = "Через зеркало";
            ownerPath.Configure(EligibleMirrors("").Select(s => new Controls.MirrorOption(s.ProfileId!, s.DisplayName, s.ServerIp)), null);
            ownerPath.IsEligible = option => !ManagedServerEntry.SameHost(ownerHost.Text.Trim(), option.Host);
            body.Children.Add(ownerPath);
        }
        body.Children.Add(new TextBlock { Text = "Логин SSH" });
        body.Children.Add(user);
        body.Children.Add(new TextBlock { Text = "Пароль SSH" });
        body.Children.Add(new Grid { Children = { password, mask } });
        body.Children.Add(new TextBlock { Text = "Меняются данные на устройстве, пароль на сервере останется прежним.",
            Style = (Style)FindResource("VpsHint") });
        body.Children.Add(save);
        body.Children.Add(new WrapPanel { Margin = new Thickness(0, 0, 0, -8), Children = { apply, cancel } });
        editor.Closing += (_, args) => args.Cancel = !body.IsEnabled;
        apply.Click += async (_, _) =>
        {
            if (!body.IsEnabled) return;
            body.IsEnabled = false;
            bool success;
            try
            {
                if (ownerPath?.ValidateChoice() == false) return;
                success = await SaveOwnerAsync(card, existing, user.Text.Trim(), password.Password, save.IsChecked == true,
                    ownerHost?.Text.Trim(), ownerPath?.SelectedId);
            }
            finally { body.IsEnabled = true; }
            if (success) editor.Close();
        };
        try { await HostSectionAsync(editor); }
        finally
        {
            password.Clear();
            LeaveSection();
        }
    }

    internal async Task<bool> SaveOwnerAsync(ServerAdministrationCard card, ManagedServerViewModel? existing,
        string user, string password, bool save, string? ownerHost = null, string? ownerMirror = null)
    {
        if (!cards.Contains(card) || !card.IsAvailable || existing != (card.SshActionServer ?? RowFor(card).SshActionServer)) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(user, @"^[\w-]{1,32}$"))
        {
            dialogs.ShowWarning("Проверьте логин SSH.");
            return false;
        }
        if (existing == null && (!card.HasProfile || string.IsNullOrEmpty(password)))
        {
            dialogs.ShowWarning("Для первого подключения введите пароль SSH.");
            return false;
        }
        if (existing == null && card.HasPinnedAccess && (string.IsNullOrWhiteSpace(ownerHost) ||
            Uri.CheckHostName(ownerHost) is not (UriHostNameType.IPv4 or UriHostNameType.Dns)))
        {
            dialogs.ShowWarning("Укажите адрес VPS для входа по SSH.");
            return false;
        }
        var previous = existing == null ? new ManagedServerEntry(card.DisplayName, card.HasPinnedAccess ? ownerHost! : card.ServerIp, user)
            { AdminMirrorId = card.HasPinnedAccess ? ownerMirror : card.MirrorGrant?.Profile.AdminMirrorProfileId } : savedEntries[existing];
        if (savedEntries.Any(pair => pair.Key != existing && pair.Value.User == user && ManagedServerEntry.SameHost(pair.Value.Host, previous.Host)))
        {
            dialogs.ShowWarning("Сервер с таким адресом и пользователем SSH уже есть в списке.");
            return false;
        }
        var next = user == previous.User ? previous : new ManagedServerEntry(previous.Name, previous.Host, user)
            { ServerId = previous.ServerId, AdminMirrorId = previous.AdminMirrorId };
        SshPasswordStore.Credential? credential = null;
        if (existing == null || save && password.Length > 0)
        {
            var pin = SshManager.PinnedFingerprint(previous.Host, 22);
            if (existing == null || pin == null && !SshManager.RequiresVerification(previous.Host, 22))
            {
                if (!dialogs.ShowYesNo($"Для добавления реквизитов нужен успешный вход. Подключиться по SSH к {previous.Host}?", "Реквизиты SSH"))
                    return false;
                using var check = CreateSshManager();
                if (check is SshManager transport)
                    transport.ResolveMirror = () => existing != null ? ResolveMirror(existing) :
                        ResolveMirror(previous.Host, previous.AdminMirrorId);
                if (check is SshManager manager)
                    manager.ConfirmHostKey = (address, old, fingerprint) => old == null && Dispatcher.Invoke(() =>
                        dialogs.ShowYesNo($"Сверьте SHA-256 для {address} с данными консоли VPS.\n{fingerprint}\nОтпечаток совпадает?", "Проверка ключа SSH"));
                try
                {
                    await check.ConnectAsync(previous.Host, 22, user, password);
                    if (!check.IsConnected) return false;
                    pin = check.ConnectedHostFingerprint;
                }
                catch (Exception error) when (IsChannelUnavailable(error) || error is System.Net.Sockets.SocketException or InvalidOperationException)
                {
                    dialogs.ShowWarning("Не удалось проверить подключение по SSH. Реквизиты не изменены.");
                    return false;
                }
            }
            if (pin == null || SshManager.RequiresVerification(previous.Host, 22))
            {
                dialogs.ShowWarning("Для сохранения пароля сначала войдите по SSH и сверьте ключ сервера.");
                return false;
            }
            if (save)
            {
                credential = new(previous.Host, 22, user, pin, password);
                next = next with { SshCredentialId = Guid.NewGuid() };
            }
        }
        else if (!save) next = next with { SshCredentialId = null };
        else if (next.SshCredentialId == null || existing?.HasSavedSshPassword != true)
        {
            dialogs.ShowWarning("Введите пароль SSH.");
            return false;
        }
        if (!cards.Contains(card) || !card.IsAvailable || existing != (card.SshActionServer ?? RowFor(card).SshActionServer) ||
            existing != null && savedEntries.GetValueOrDefault(existing) != previous) return false;
        var server = existing ?? CreateServer();
        if (existing == null) server.IsDraft = true;
        return await SaveLocalRecordAsync(server, next, credential);
    }

    private async Task<bool> SaveLocalRecordAsync(ManagedServerViewModel server, ManagedServerEntry entry,
        SshPasswordStore.Credential? password)
    {
        var previous = savedEntries.GetValueOrDefault(server);
        pendingWrites++;
        IsEnabled = false;
        await saveLock.WaitAsync();
        Guid? created = null;
        try
        {
            if (previous != savedEntries.GetValueOrDefault(server) || !server.IsNotBusy) return false;
            if (entry.SshCredentialId is { } id && password != null)
            {
                sshPasswords.Save(id, password);
                created = id;
            }
            var entries = servers.Select(s => s == server ? entry : savedEntries[s]).ToList();
            if (previous == null) entries.Add(entry);
            await config.SaveAsync(entries, removedProfileIds);
            created = null;
            savedEntries[server] = entry;
            server.ServerId = entry.ServerId;
            server.AdminMirrorId = entry.AdminMirrorId;
            bool dirty = server.IsDirty;
            server.ConnectionName = entry.Name;
            if (previous == null) server.ServerIp = entry.Host;
            if (previous == null || previous.User != entry.User || previous.SshCredentialId != entry.SshCredentialId)
                server.AcceptLocalCredentials(entry);
            else
                server.CancelSshPasswordEdit();
            if (!dirty || previous == null) server.MarkClean();
            if (previous == null)
            {
                server.IsDraft = false;
                TrackServer(server);
            }
            if (previous?.SshCredentialId is { } old && old != entry.SshCredentialId) RemoveUnusedPassword(old);
            RefreshCards();
            return true;
        }
        catch (Exception error) when (IsChannelUnavailable(error) || error is System.Security.Cryptography.CryptographicException)
        {
            dialogs.ShowError("Не удалось сохранить список серверов.");
            return false;
        }
        finally
        {
            if (created is { } id) RemoveUnusedPassword(id);
            saveLock.Release();
            if (--pendingWrites == 0) IsEnabled = true;
        }
    }
}
