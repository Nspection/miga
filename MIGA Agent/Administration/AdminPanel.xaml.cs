using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent;

public sealed record VpsQuickProfile(string Label, string? ClientId, Action Open);

public partial class AdminPanel : UserControl, IDisposable
{
    private readonly IDialogService dialogs;
    private readonly AdminConfigService config;
    private readonly ObservableCollection<ManagedServerViewModel> servers = new();
    private IReadOnlyList<ServerAdministrationCard> cards = [];
    private readonly ObservableCollection<ServerAdministrationCard> serverRows = new();
    private readonly Dictionary<string, ServerAdministrationCard> identityCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ManagedServerViewModel, ServerAdministrationCard> sshCards = new();
    private IReadOnlyList<AdminCardProfile> cardProfiles = [];
    private HashSet<string> removedProfileIds = new(StringComparer.OrdinalIgnoreCase);
    private Task? profileRefresh;
    private bool profileRefreshPending;
    private readonly Dictionary<ManagedServerViewModel, ManagedServerEntry> savedEntries = new();
    private readonly SemaphoreSlim saveLock = new(1);
    private int pendingWrites;
    private readonly SshPasswordStore sshPasswords;
    private readonly Func<string, Task<bool>> importInvitation;
    private readonly Func<string, string, Task<bool>>? importNamedQuickProfile;
    private readonly Func<ManagedServerEntry, Task<IReadOnlyList<VpsQuickProfile>?>>? findProfiles;
    private readonly Func<ManagedServerEntry, IReadOnlySet<string>, Task>? syncLocalInvitations;
    private FileStream? editorLock;
    private bool ready;
    private bool loading;
    private Task? activation;

    internal event Action<bool>? DetailsVisibleChanged;
    internal Func<ISshManager> CreateSshManager { get; set; } = static () => new SshManager();
    internal Func<Window, string?>? PickAdministrativeInvitationFile { get; set; }

    internal bool IsBusy => loading || pendingWrites != 0 ||
        VpsDetails.Content is ServerAdministrationCard { Ssh: { IsDraft: true, IsNotBusy: false } } || servers.Any(server => !server.IsNotBusy) || cards.Any(card => card.Busy);
    internal bool BlocksUpdate => DiagnoseUpdateBlocker() != null;

    internal UpdateBlockInfo? DiagnoseUpdateBlocker(string? targetVersion = null)
    {
        var action = UpdateBlockInfo.UpdateActionText(targetVersion);
        if (loading || pendingWrites != 0)
        {
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsBusy,
                "Обновление временно заблокировано",
                "В разделе «Серверы → Администрирование» сейчас выполняется загрузка или сохранение списка серверов.",
                $"Дождитесь завершения операции и нажмите «{action}» снова.",
                NavLabel: "Открыть Серверы → Администрирование",
                NavigateToVps: true);
        }

        if (VpsDetails.Content is ServerAdministrationCard { Ssh: { IsDraft: true, IsNotBusy: false } } busyDraftCard &&
            busyDraftCard.Ssh is { } busyDraft)
        {
            var draftName = string.IsNullOrWhiteSpace(busyDraft.DisplayName) ? "Новый сервер" : busyDraft.DisplayName;
            var label = UpdateBlockInfo.ServerLabel(draftName, busyDraft.ServerIp);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsBusy,
                "Обновление временно заблокировано",
                $"На сервере {label} сейчас выполняется операция управления VPS.",
                $"Дождитесь завершения операции в разделе «Серверы → Администрирование» и нажмите «{action}» снова.",
                TargetCardKey: "draft",
                TargetDisplayName: draftName,
                TargetHost: busyDraft.ServerIp,
                NavLabel: "Перейти к черновику сервера",
                NavigateToVps: true);
        }

        var busyCard = cards.FirstOrDefault(card => card.Busy || card.SshRecords.Any(s => !s.IsNotBusy));
        var busyServer = busyCard?.SshActionServer ?? busyCard?.Ssh ?? servers.FirstOrDefault(server => !server.IsNotBusy);
        if (busyCard != null || busyServer != null)
        {
            var card = busyCard ?? CardForServer(busyServer!);
            var name = card?.DisplayName ?? busyServer?.DisplayName;
            var host = card?.ServerIp ?? busyServer?.ServerIp;
            var label = UpdateBlockInfo.ServerLabel(name, host);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsBusy,
                "Обновление временно заблокировано",
                $"На сервере {label} сейчас выполняется операция управления VPS.",
                $"Дождитесь завершения операции в разделе «Серверы → Администрирование» и нажмите «{action}» снова.",
                TargetCardKey: CardKey(card, busyServer),
                TargetDisplayName: name,
                TargetHost: host,
                NavLabel: !string.IsNullOrWhiteSpace(name) ? $"Открыть сервер {name}" : "Открыть Серверы → Администрирование",
                NavigateToVps: true);
        }

        if (sectionEditor != null)
        {
            var openCard = VpsDetails.Content as ServerAdministrationCard;
            var name = openCard?.DisplayName;
            var host = openCard?.ServerIp;
            var label = UpdateBlockInfo.ServerLabel(name, host);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsDirty,
                "Обновление временно заблокировано",
                $"В карточке сервера {label} открыт подраздел управления.",
                $"Закройте или сохраните открытый подраздел в разделе «Серверы → Администрирование», затем нажмите «{action}» снова.",
                TargetCardKey: CardKey(openCard, openCard?.Ssh),
                TargetDisplayName: name,
                TargetHost: host,
                NavLabel: !string.IsNullOrWhiteSpace(name) ? $"Открыть сервер {name}" : "Открыть Серверы → Администрирование",
                NavigateToVps: true);
        }

        var sshPwServer = (VpsDetails.Content as ServerAdministrationCard)?.Ssh is { IsDraft: true } openDraft &&
                          (openDraft.IsEditingSshPassword || openDraft.PendingSshPassword != null)
            ? openDraft
            : servers.FirstOrDefault(server => server.IsEditingSshPassword || server.PendingSshPassword != null);
        if (sshPwServer != null)
        {
            var card = sshPwServer.IsDraft ? VpsDetails.Content as ServerAdministrationCard : CardForServer(sshPwServer);
            var name = sshPwServer.IsDraft && string.IsNullOrWhiteSpace(sshPwServer.DisplayName)
                ? "Новый сервер"
                : card?.DisplayName ?? sshPwServer.DisplayName;
            var host = card?.ServerIp ?? sshPwServer.ServerIp;
            var label = UpdateBlockInfo.ServerLabel(name, host);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsSshPassword,
                "Обновление временно заблокировано",
                $"Для сервера {label} не завершена замена пароля SSH.",
                $"Сохраните или отмените замену пароля SSH в карточке сервера, затем нажмите «{action}» снова. Правки не потеряются.",
                TargetCardKey: CardKey(card, sshPwServer),
                TargetDisplayName: name,
                TargetHost: host,
                NavLabel: sshPwServer.IsDraft ? "Перейти к черновику сервера" : $"Открыть сервер {name}",
                NavigateToVps: true);
        }

        if (VpsDetails.Content is ServerAdministrationCard { Ssh: { IsDraft: true, HasUnsavedDraftChanges: true } draft })
        {
            var name = string.IsNullOrWhiteSpace(draft.DisplayName) ? "Новый сервер" : draft.DisplayName;
            var label = UpdateBlockInfo.ServerLabel(name, draft.ServerIp);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsDirty,
                "Обновление временно заблокировано",
                $"В разделе «Серверы → Администрирование» открыт несохранённый черновик сервера {label}.",
                $"Сохраните сервер или нажмите «‹ Назад», чтобы отменить черновик, затем нажмите «{action}» снова.",
                TargetCardKey: "draft",
                TargetDisplayName: name,
                TargetHost: draft.ServerIp,
                NavLabel: "Перейти к черновику сервера",
                NavigateToVps: true);
        }

        var dirtyServer = servers.FirstOrDefault(server => server.IsDirty || server.HasUnsavedLegacySettings);
        if (dirtyServer != null)
        {
            var card = CardForServer(dirtyServer);
            var name = card?.DisplayName ?? dirtyServer.DisplayName;
            var host = card?.ServerIp ?? dirtyServer.ServerIp;
            var label = UpdateBlockInfo.ServerLabel(name, host);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsDirty,
                "Обновление временно заблокировано",
                $"В карточке сервера {label} есть несохранённые изменения.",
                $"Сохраните или отмените изменения в карточке сервера, затем нажмите «{action}» снова. Правки сохранятся.",
                TargetCardKey: CardKey(card, dirtyServer),
                TargetDisplayName: name,
                TargetHost: host,
                NavLabel: !string.IsNullOrWhiteSpace(name) ? $"Открыть сервер {name}" : "Открыть Серверы → Администрирование",
                NavigateToVps: true);
        }

        var pendingCard = cards.FirstOrDefault(card => card.HasPending);
        if (pendingCard != null)
        {
            var label = UpdateBlockInfo.ServerLabel(pendingCard.DisplayName, pendingCard.ServerIp);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsPending,
                "Обновление временно заблокировано",
                $"На сервере {label} есть операция с неподтверждённым исходом.",
                "Откройте карточку сервера в разделе «Серверы → Администрирование» и проверьте исход операции, затем повторите обновление.",
                TargetCardKey: CardKey(pendingCard, pendingCard.Ssh),
                TargetDisplayName: pendingCard.DisplayName,
                TargetHost: pendingCard.ServerIp,
                NavLabel: !string.IsNullOrWhiteSpace(pendingCard.DisplayName) ? $"Открыть сервер {pendingCard.DisplayName}" : "Открыть Серверы → Администрирование",
                NavigateToVps: true);
        }

        var fallbackServer = servers.FirstOrDefault(server => server.BlocksUpdate);
        if (fallbackServer != null)
        {
            var card = CardForServer(fallbackServer);
            var name = card?.DisplayName ?? fallbackServer.DisplayName;
            var host = card?.ServerIp ?? fallbackServer.ServerIp;
            var label = UpdateBlockInfo.ServerLabel(name, host);
            return new UpdateBlockInfo(
                UpdateBlockCode.VpsBusy,
                "Обновление временно заблокировано",
                $"На сервере {label} сейчас выполняется операция управления VPS.",
                $"Дождитесь завершения операции в разделе «Серверы → Администрирование» и нажмите «{action}» снова.",
                TargetCardKey: CardKey(card, fallbackServer),
                TargetDisplayName: name,
                TargetHost: host,
                NavLabel: !string.IsNullOrWhiteSpace(name) ? $"Открыть сервер {name}" : "Открыть Серверы → Администрирование",
                NavigateToVps: true);
        }

        return null;
    }

    private ServerAdministrationCard? CardForServer(ManagedServerViewModel server) =>
        cards.FirstOrDefault(card => ReferenceEquals(card.Ssh, server) || card.SshRecords.Contains(server));

    private static string CardKey(ServerAdministrationCard? card, ManagedServerViewModel? server)
    {
        if (server?.IsDraft == true) return "draft";
        if (card?.Fingerprint is { Length: > 0 } fingerprint) return "fp:" + fingerprint;
        if (card?.Ssh is { } cardSsh) return "ssh:" + cardSsh.ServerId.ToString("N");
        if (server != null) return "ssh:" + server.ServerId.ToString("N");
        return "";
    }

    internal void FocusBlocker(UpdateBlockInfo blocker)
    {
        if (blocker.TargetCardKey == "draft")
        {
            if (VpsDetails.Content is ServerAdministrationCard { Ssh.IsDraft: true })
            {
                VpsDetails.Visibility = BackToVpsHost.Visibility = Visibility.Visible;
                AddVps.Visibility = VpsTable.Visibility = Visibility.Collapsed;
            }
            return;
        }
        if (string.IsNullOrEmpty(blocker.TargetCardKey)) return;

        ServerAdministrationCard? match = null;
        if (blocker.TargetCardKey.StartsWith("fp:", StringComparison.Ordinal))
        {
            var fp = blocker.TargetCardKey["fp:".Length..];
            match = cards.FirstOrDefault(card => string.Equals(card.Fingerprint, fp, StringComparison.OrdinalIgnoreCase));
        }
        else if (blocker.TargetCardKey.StartsWith("ssh:", StringComparison.Ordinal))
        {
            var idText = blocker.TargetCardKey["ssh:".Length..];
            if (Guid.TryParseExact(idText, "N", out var serverId))
                match = cards.FirstOrDefault(card => card.Ssh?.ServerId == serverId ||
                                                     card.SshRecords.Any(s => s.ServerId == serverId));
        }
        if (match == null) return;

        if (!ReferenceEquals(VpsDetails.Content, match) || VpsDetails.Visibility != Visibility.Visible)
        {
            ShowDetails(match, autoConnect: false);
        }
        if (blocker.Code == UpdateBlockCode.VpsSshPassword && match.ShowHeader && !match.EditingOwner)
        {
            match.EditingOwner = true;
            match.Notify();
        }
    }
    internal bool ConfirmClosing() => !servers.Any(server => server.IsDirty) ||
        dialogs.ShowYesNo("Закрыть приложение без сохранения правок в карточках SSH-серверов?", "Настройки SSH-серверов");
    internal bool RecordsLoaded => ready;

    internal async Task<bool> UsesSshMirrorAsync(string? profileId)
    {
        var records = await config.ReadExistingAsync();
        return !string.IsNullOrEmpty(profileId) &&
            (records?.Any(record => record.AdminMirrorId == profileId) == true ||
             servers.Any(server => server.AdminMirrorId == profileId));
    }
    internal async Task<bool> HasVerifiedManagementAsync(string endpoint, Func<Task<string?>> readVpnFingerprint)
    {
        await config.ReadExistingAsync();
        return await AdminConfigService.MatchesManagementAsync(savedEntries.Values, endpoint, readVpnFingerprint, SshManager.MatchesPinnedIdentity);
    }
    private static ManagedServerEntry Entry(ManagedServerViewModel server) =>
        (server.SavedLogin == server.ServerSshUser
            ? new ManagedServerEntry(server.ConnectionName, server.ServerIp, server.ServerSshUser, server.VerifiedManagement, server.SshCredentialId, server.AcceptedManagement, server.ManagementInspectionOnly)
            : new ManagedServerEntry(server.ConnectionName, server.ServerIp, server.SavedLogin, SshCredentialId: server.SshCredentialId))
            with { ServerId = server.ServerId, AdminMirrorId = server.AdminMirrorId };

    public AdminPanel(IDialogService dialogs, Func<string, Task<bool>> importInvitation,
        AdminConfigService? config = null,
        Func<ManagedServerEntry, Task<IReadOnlyList<VpsQuickProfile>?>>? findProfiles = null,
        Func<string, string, Task<bool>>? importNamedQuickProfile = null,
        bool showProjectLink = true,
        Func<ManagedServerEntry, IReadOnlySet<string>, Task>? syncLocalInvitations = null)
    {
        InitializeComponent();
        PreviewMouseDown += (_, _) => TouchManagement();
        PreviewMouseWheel += (_, _) => TouchManagement();
        PreviewKeyDown += (_, _) => TouchManagement();
        managementIdle.Tick += (_, _) => CheckManagementIdle();
        Loaded += (_, _) => managementIdle.Start();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) TouchManagement();
            else
            {
                bool wasAutoConnecting = accessCts != null && VpsDetails.Tag != null;
                CancelAutoAccess();
                if (!directSessionsDisposed && VpsDetails.Content is ServerAdministrationCard card &&
                    (wasAutoConnecting || card.DirectSession != null || card.SshRecords.Any(s => s.AdminMirrorId != null && s.IsSshConnected)))
                {
                    sleeping = card;
                    ReleaseWhenUnused(card);
                }
            }
        };
        Unloaded += (_, _) => managementIdle.Stop();
        VpsDetails.IsVisibleChanged += (_, _) =>
        {
            cardSelection++;
            DetailsVisibleChanged?.Invoke(VpsDetails.IsVisible || sectionEditor != null);
            if (VpsDetails.IsVisible && IsVisible) TouchManagement();
        };
        if (!showProjectLink)
            ProjectLinkFooter.Visibility = Visibility.Collapsed;
        this.dialogs = dialogs;
        this.importInvitation = importInvitation;
        this.findProfiles = findProfiles;
        this.importNamedQuickProfile = importNamedQuickProfile;
        this.syncLocalInvitations = syncLocalInvitations;
        this.config = config ?? new AdminConfigService();
        sshPasswords = new SshPasswordStore(Path.GetFullPath(this.config.FilePath) + ".ssh-passwords",
            (host, port, pin) => (CardPinCheck ?? SshManager.MatchesPinnedIdentity)(host, port, pin));
        VpsTable.ItemsSource = serverRows;
    }

    internal async Task ActivateAsync(bool waitForProfiles = true)
    {
        if (!ready) await (activation ??= LoadPanelAsync());
        if (!ready) return;
        var refresh = RefreshQuickProfilesAsync();
        if (waitForProfiles) await refresh;
    }

    private async Task LoadPanelAsync()
    {
        loading = true;
        IsEnabled = false;
        await Task.Yield();
        try
        {
            editorLock = config.AcquireEditorLock();
            await LoadAsync();
            IsEnabled = true;
            RefreshCards();
        }
        catch (IOException error) when ((error.HResult & 0xffff) == 32 && editorLock is null)
        {
            dialogs.ShowWarning("Список серверов открыт в другом окне. Закройте другое окно и снова откройте администрирование серверов.");
        }
        catch
        {
            editorLock?.Dispose();
            editorLock = null;
            dialogs.ShowError("Список серверов повреждён или недоступен. Файл сохранён без изменений.");
        }
        finally
        {
            activation = null;
            loading = false;
        }
    }

    private async Task LoadAsync()
    {
        string legacy = Path.Combine(AppContext.BaseDirectory, "config.json");
        var existing = await config.ReadDirectoryAsync();
        if (existing != null) removedProfileIds.UnionWith(existing.RemovedProfileIds);
        foreach (var entry in existing?.Servers ?? await config.LoadAsync(legacy))
        {
            if (entry.AdminGrant != null && string.IsNullOrWhiteSpace(entry.User)) continue;
            var server = CreateServer(entry.SshCredentialId);
            server.ServerId = entry.ServerId;
            server.AdminMirrorId = entry.AdminMirrorId;
            server.ConnectionName = entry.Name;
            server.ServerIp = entry.Host;
            server.ServerSshUser = entry.User;
            server.LoadManagementBinding(entry);
            server.MarkClean();
            TrackServer(server);
            savedEntries.Add(server, entry);
        }
        ready = true;
    }

    private ManagedServerViewModel CreateServer(Guid? credentialId = null)
    {
        var server = new ManagedServerViewModel(dialogs, CreateSshManager(), importInvitation);
        if (server.CardSshManager is SshManager manager)
            manager.ResolveMirror = () => Dispatcher.Invoke(() => ResolveMirror(server));
        server.IsCardCurrent = () => VpsDetails.Content is ServerAdministrationCard card && ReferenceEquals(card.Ssh, server) && VpsDetails.IsVisible;
        if (CardPinCheck != null) server.VerifyCardPin = CardPinCheck;
        server.ConfigureSshPasswords(sshPasswords, credentialId);
        server.InstallationRemoved = ClearRemovedInstallationAsync;
        server.SaveHiddenAdminInvitation = (invitation, name, replaceObsolete) =>
            AdminModel?.SaveHiddenAdminInvitationAsync(invitation, name, replaceObsolete, bootstrap: true) ?? Task.FromResult(false);
        server.ConfigureQuickDevice(config.FilePath, findProfiles is null ? null : () => findProfiles(Entry(server)), importNamedQuickProfile);
        if (AdminModel != null)
            server.PrepareDevice = (host, target) => PrepareSshDeviceAsync(server, host, target);
        if (syncLocalInvitations is { } sync)
            server.SyncLocalInvitations = active => sync(Entry(server), active);
        return server;
    }

    private void TrackServer(ManagedServerViewModel server)
    {
        server.PropertyChanged += ServerChanged;
        servers.Add(server);
    }

    private async void ServerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ready || sender is not ManagedServerViewModel server) return;
        if (e.PropertyName is nameof(ManagedServerViewModel.VerifiedManagement) or nameof(ManagedServerViewModel.AcceptedManagement) or
            nameof(ManagedServerViewModel.ManagementInspectionOnly) or nameof(ManagedServerViewModel.ServerIp) or nameof(ManagedServerViewModel.ServerSshUser))
            RefreshCards();
        if (e.PropertyName == nameof(ManagedServerViewModel.VerifiedManagement))
            _ = server.RefreshQuickProfilesAsync();
        foreach (var card in cards.Where(card => ReferenceEquals(card.Ssh, server) || card.SshRecords.Contains(server)))
            card.Notify();
        if ((e.PropertyName is nameof(ManagedServerViewModel.IsNotBusy) or nameof(ManagedServerViewModel.PendingSshPassword)) &&
            server.IsNotBusy && !server.IsDirty &&
            savedEntries.TryGetValue(server, out var previous) &&
            (previous != (Entry(server) with { AdminGrant = previous.AdminGrant }) || server.PendingSshPassword != null))
        {
            if (!await SaveRecordAsync(server)) server.IsDirty = true;
        }
    }

    internal Task RefreshQuickProfilesAsync()
    {
        if (!ready) return Task.CompletedTask;
        profileRefreshPending = true;
        return profileRefresh is { IsCompleted: false } ? profileRefresh : profileRefresh = RefreshProfilesAsync();
    }

    private async Task RefreshProfilesAsync()
    {
        await Task.Yield();
        while (profileRefreshPending)
        {
            profileRefreshPending = false;
            var profiles = AdminModel is { } model && model.Initialization.IsCompletedSuccessfully
                ? await model.ReadAdminCardProfilesAsync() : [];
            await DiscoverAdministrativeProfilesAsync(profiles);
            if (profileRefreshPending) continue;
            cardProfiles = profiles;
            RefreshCards();
            if (VpsDetails.Content is ServerAdministrationCard card && VpsDetails.IsVisible && !card.Busy)
            {
                if (card.HasIdentity) await RefreshCardStatusAsync(card);
                else if (card.Ssh is { } server) await server.RefreshQuickProfilesAsync();
            }
        }
    }

    private void ProjectLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception)
        {
            dialogs.ShowError("Не удалось открыть ссылку в браузере.", "GitHub");
        }
    }

    private void ShowDetails(ServerAdministrationCard card, bool autoConnect = true)
    {
        if (!CloseSection()) return;
        ResetAccessView();
        var row = RowFor(card);
        if (VpsTable.Items.Contains(row)) VpsTable.SelectedItem = row;
        card.EditingOwner = false;
        SetDetailsCard(card);
        VpsDetails.Visibility = BackToVpsHost.Visibility = Visibility.Visible;
        AddVps.Visibility = VpsTable.Visibility = Visibility.Collapsed;
        BackToVps.Focus();
        if (autoConnect && card.Ssh?.IsDraft != true) _ = RunAccessAsync(card);
        else if (card.HasIdentity) _ = RefreshCardStatusAsync(card);
        else if (card.Ssh is { IsDraft: false } server) _ = server.RefreshQuickProfilesAsync();
    }

    private readonly System.Windows.Threading.DispatcherTimer managementIdle = new() { Interval = TimeSpan.FromSeconds(5) };
    private long lastInput = Environment.TickCount64;
    private ServerAdministrationCard? sleeping;
    private Task released = Task.CompletedTask;

    private void TouchManagement()
    {
        lastInput = Environment.TickCount64;
        if (sleeping is { } card && ReferenceEquals(card, VpsDetails.Content) && VpsDetails.IsVisible &&
            VpsDetails.Tag == null && card.IsAvailable)
        {
            sleeping = null;
            _ = RunAccessAsync(card);
        }
    }

    private void CheckManagementIdle()
    {
        if (directSessionsDisposed || sleeping != null || VpsDetails.Tag != null || sectionEditor != null ||
            Environment.TickCount64 - lastInput < 120000 || accessCheck != null ||
            VpsDetails.Content is not ServerAdministrationCard { IsAvailable: true } card ||
            card.EditingOwner || card.HasPending || card.DirectSession == null &&
            !card.SshRecords.Any(s => s.AdminMirrorId != null && s.IsSshConnected)) return;
        sleeping = card;
        ReleaseWhenUnused(card);
    }

    private async void ReleaseWhenUnused(ServerAdministrationCard card)
    {
        while (!directSessionsDisposed && (!card.IsAvailable || accessCheck != null || VpsDetails.Tag != null && ReferenceEquals(card, VpsDetails.Content)))
            await Task.Delay(250);
        if (directSessionsDisposed || ReferenceEquals(card, VpsDetails.Content) && card != sleeping) return;
        var next = VpsDetails.Content as ServerAdministrationCard;
        if (card.DirectSession is { } session)
        {
            card.SetDirectSession(null);
            released = released.IsCompleted ? session.Closed : Task.WhenAll(released, session.Closed);
        }
        foreach (var ssh in card.SshRecords.ToArray())
            if (ssh.AdminMirrorId != null && ssh.IsSshConnected && ssh.IsNotBusy &&
                (next == sleeping || next?.SshRecords.Contains(ssh) != true)) ssh.DisconnectSsh();
    }

    private long accessAttempt;
    private long loadingAttempt;
    private CancellationTokenSource? accessCts;
    internal TimeSpan AccessTimeout { get; set; } = TimeSpan.FromSeconds(45);

    private void CancelAutoAccess()
    {
        bool hadAuto = accessCts != null;
        long cancelledAttempt = accessAttempt;
        accessAttempt++;
        accessCts?.Cancel();
        accessCts?.Dispose();
        accessCts = null;
        if (hadAuto && VpsDetails.Tag != null && loadingAttempt == cancelledAttempt)
        {
            VpsDetails.ContentTemplate = (DataTemplate)Resources["VpsContent"];
            VpsDetails.Tag = null;
        }
    }

    private void ResetAccessView()
    {
        sleeping = null;
        CancelAutoAccess();
        cardSelection++;
        accessCheck = null;
        VpsDetails.ContentTemplate = (DataTemplate)Resources["VpsContent"];
        VpsDetails.Tag = null;
    }

    private async Task RunAccessAsync(ServerAdministrationCard card, bool trySsh = true, Func<Task>? action = null,
        string progress = "Подключение…", bool awaitReadiness = false, bool retryTransport = false)
    {
        if (!ReferenceEquals(VpsDetails.Content, card) || directSessionsDisposed) return;
        if (VpsDetails.Tag != null) return;
        var elapsed = Stopwatch.StartNew();
        long attempt = ++accessAttempt;
        CancellationTokenSource? ownedCts = null;
        var cancelToken = CancellationToken.None;
        if (action == null)
        {
            accessCts?.Cancel();
            accessCts?.Dispose();
            ownedCts = accessCts = new CancellationTokenSource();
            cancelToken = ownedCts.Token;
        }
        TimeSpan Remaining() => TimeSpan.FromTicks(Math.Max(0, AccessTimeout.Ticks - elapsed.Elapsed.Ticks));
        string result = "ok";
        bool Current() => attempt == accessAttempt && !directSessionsDisposed && !cancelToken.IsCancellationRequested;
        card.TimedOut = false;
        loadingAttempt = attempt;
        VpsDetails.Tag = progress;
        VpsDetails.ContentTemplate = (DataTemplate)Resources["VpsLoading"];
        card.AccessNotice = "";
        try
        {
            // Allow WPF to render the first frame before reading saved credentials.
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (!Current()) return;
            await released.WaitAsync(Remaining(), cancelToken);
            if (!Current()) return;
            if (retryTransport && card.SshActionServer is { } ssh)
            {
                await ssh.CheckTransportAsync(Current, cancelToken).WaitAsync(Remaining(), cancelToken);
                if (!Current() || card.BlockedByKeyChange) return;
                if (!ssh.IsSshConnected && ssh.AdminMirrorId != null)
                {
                    // Allow the mirror to observe the old transport closing before reserving a new slot.
                    await Task.Delay(750, cancelToken).WaitAsync(Remaining(), cancelToken);
                    if (!Current()) return;
                }
                if (!ssh.IsSshConnected && !ssh.CanAutoConnect)
                {
                    card.AccessNotice = "SSH не отвечает. Проверьте сохранённые реквизиты и маршрут.";
                    return;
                }
            }
            if (action != null) await action();
            if (!Current() || VpsDetails.Content is not ServerAdministrationCard active) return;
            VpsDetails.Tag = awaitReadiness ? "Проверяем готовность службы…" : "Подключение…";
            await CheckAccessAsync(active, trySsh, awaitReadiness, cancelToken).WaitAsync(Remaining(), cancelToken);
            if (Current() && VpsDetails.Content is ServerAdministrationCard replacement && !ReferenceEquals(active, replacement) &&
                replacement.SshActionServer?.IsSshConnected == true)
                await CheckAccessAsync(replacement, false, false, cancelToken).WaitAsync(Remaining(), cancelToken);
        }
        catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
        {
            result = "cancelled";
        }
        catch (Exception error)
        {
            result = error is TimeoutException ? "timeout" : "failure";
            if (Current() && VpsDetails.Content is ServerAdministrationCard current)
            {
                cardSelection++;
                accessCheck = null;
                current.TimedOut = error is TimeoutException;
                current.AccessNotice = error is TimeoutException ? "Сервер не ответил вовремя. Повторите подключение." :
                    SshCommandErrors.UserMessage(error, useSshFallback: current.HasSsh);
            }
        }
        finally
        {
            if (ownedCts != null && ReferenceEquals(accessCts, ownedCts))
            {
                accessCts = null;
                ownedCts.Dispose();
            }
            if (Current() && result == "ok" && VpsDetails.Content is ServerAdministrationCard { ShowDashboard: false }) result = "unconfirmed";
            Trace.WriteLine($"Management attempt={attempt} ms={elapsed.ElapsedMilliseconds} result={(Current() ? result : "stale")}");
            if (Current() || (cancelToken.IsCancellationRequested && loadingAttempt == attempt && ReferenceEquals(VpsDetails.Content, card)))
            {
                VpsDetails.ContentTemplate = (DataTemplate)Resources["VpsContent"];
                VpsDetails.Tag = null;
            }
        }
    }

    private async Task CheckAccessAsync(ServerAdministrationCard card, bool trySsh, bool awaitReadiness, CancellationToken cancellationToken = default)
    {
        long selection = cardSelection;
        bool Current() => selection == cardSelection && ReferenceEquals(VpsDetails.Content, card) &&
            !directSessionsDisposed && VpsDetails.IsVisible && card.IsAvailable && !card.BlockedByKeyChange &&
            !cancellationToken.IsCancellationRequested;
        if (!Current()) return;
        card.AccessNotice = "";
        try
        {
            var server = card.SshActionServer;
            if (trySsh && !card.HasPinnedAccess && server?.CanAutoConnect == true && !card.IsDirectConnected && card.ChosenGrant == null)
            {
                if (card.DirectSession is { } old)
                {
                    card.SetDirectSession(null);
                    await old.Closed.WaitAsync(cancellationToken);
                    if (!Current()) return;
                }
                await server.ToggleSshAsync(cancellationToken);
                if (!Current()) return;
                if (server.AdminMirrorId != null && !server.IsSshConnected)
                {
                    if (server.LastMirrorError == null) card.AccessNotice = server.SshRowStatus;
                    return;
                }
                if (!server.IsSshConnected)
                    card.AccessNotice = server.SshRowStatus + (card.Profiles.Count > 0 ? " Проверяем приглашение." : "");
            }
            if (!card.HasIdentity)
            {
                if (server != null) await server.RefreshQuickProfilesAsync().WaitAsync(cancellationToken);
                return;
            }
            await RefreshCardStatusAsync(card).WaitAsync(cancellationToken);
            for (int retry = 0; awaitReadiness && retry < 6 && Current() && !card.ShowDashboard &&
                server?.IsSshConnected == true && !card.ShowOperations && !server.RequiresStart && !server.RightsDenied; retry++)
            {
                await Task.Delay(1000, cancellationToken);
                if (Current()) await RefreshCardStatusAsync(card).WaitAsync(cancellationToken);
            }
            if (Current() && card.ShowDashboard) await ReadServiceStatusAsync(card).WaitAsync(cancellationToken);
            if (!card.HasPinnedAccess && server?.AdminMirrorId != null || !Current() || card.ShowOperations || !card.CanStartDirectSession || AdminModel is not { } model) return;
            var candidates = card.Profiles.Where(ServerAdministrationCard.NeedsSeparateSession).ToArray();
            if (card.ChosenGrant is { } chosen && candidates.Contains(chosen))
                await ConnectInvitationAsync(card, model, chosen, selection).WaitAsync(cancellationToken);
            else if (candidates.Length == 1)
                await ConnectInvitationAsync(card, model, candidates[0], selection).WaitAsync(cancellationToken);
            else card.AccessNotice = "Выберите приглашение через «Подключиться по MIGA».";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            if (Current()) card.AccessNotice = SshCommandErrors.UserMessage(error, useSshFallback: card.HasSsh);
        }
    }

    internal bool NavigateBack()
    {
        if (sectionEditor != null)
        {
            sectionEditor.Close();
            return true;
        }
        if (VpsDetails.Content is not ServerAdministrationCard card) return false;
        if (card.EditingOwner && VpsDetails.Tag == null)
        {
            card.EditingOwner = false;
            foreach (var s in card.SshRecords) s.DiscardUnsavedCardEdits();
            card.Notify();
            return true;
        }
        ShowVpsList();
        return true;
    }

    private void BackToVps_Click(object sender, RoutedEventArgs e) => NavigateBack();

    private void ShowVpsList()
    {
        var server = VpsTable.SelectedItem;
        var openCard = VpsDetails.Content as ServerAdministrationCard;
        ResetAccessView();
        if (openCard != null)
        {
            foreach (var s in openCard.SshRecords) s.DiscardUnsavedCardEdits();
            if (openCard.Ssh is { IsDraft: true } draft)
            {
                draft.DiscardUnsavedCardEdits();
                sshCards.Remove(draft);
            }
        }
        SetDetailsCard(null);
        VpsDetails.Visibility = BackToVpsHost.Visibility = Visibility.Collapsed;
        AddVps.Visibility = VpsTable.Visibility = Visibility.Visible;
        if (server is null)
        {
            AddVps.Focus();
            return;
        }
        VpsTable.ScrollIntoView(server);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (VpsTable.IsVisible && ReferenceEquals(VpsTable.SelectedItem, server) &&
                VpsTable.ItemContainerGenerator.ContainerFromItem(server) is ListViewItem row)
                row.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void VpsTable_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        for (var hit = e.OriginalSource as DependencyObject; hit != null && !ReferenceEquals(hit, VpsTable);
            hit = hit is Visual ? VisualTreeHelper.GetParent(hit) : (hit as FrameworkContentElement)?.Parent)
        {
            if (hit is ButtonBase or System.Windows.Documents.Hyperlink) return;
            if (hit is ListViewItem { Content: ServerAdministrationCard card })
            {
                e.Handled = true;
                ShowDetails(card);
                return;
            }
        }
    }

    private void OpenSeparateVpn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkContentElement { DataContext: ServerAdministrationCard { VpnAtSameHost: { } vpn } } &&
            cards.Contains(vpn)) ShowDetails(vpn);
    }

    private void VpsRowSsh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerAdministrationCard card }) ShowDetails(card);
    }

    private void FocusOwnerPassword(ServerAdministrationCard card)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (VpsDetails.IsVisible && ReferenceEquals(VpsDetails.Content, card))
                FindPasswordBox(VpsDetails)?.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static PasswordBox? FindPasswordBox(DependencyObject parent)
    {
        for (int index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, index);
            if (child is PasswordBox { Name: "VpsSshPassword" } password) return password;
            if (FindPasswordBox(child) is { } descendant) return descendant;
        }
        return null;
    }

    private async void VpsRowMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard card } row) return;
        var server = card.Ssh;
        if (server != null) await server.RefreshQuickProfilesAsync();
        if (!cards.Contains(card) || !row.IsVisible) return;
        var menu = new ContextMenu { PlacementTarget = row, Placement = PlacementMode.Bottom };
        var vpn = card.VpnAtSameHost;
        var edit = new MenuItem { Header = vpn == null ? "Открыть управление" : "Открыть управление по SSH" };
        edit.Click += (_, _) => ShowDetails(card);
        menu.Items.Add(edit);
        if (vpn != null)
        {
            var openVpn = new MenuItem { Header = "Открыть управление по MIGA" };
            openVpn.Click += (_, _) => { if (card.VpnAtSameHost == vpn) ShowDetails(vpn); };
            menu.Items.Add(openVpn);
        }
        var rename = new MenuItem { Header = "Переименовать", IsEnabled = card.IsAvailable };
        rename.Click += async (_, _) => await RenameCardAsync(card);
        menu.Items.Add(rename);
        var remove = new MenuItem { Header = RemoveLabel, IsEnabled = CanRemoveCard(card) };
        remove.Click += async (_, _) =>
        {
            if (card.VpnAtSameHost == vpn) await RemoveCardAsync(card);
        };
        menu.Items.Add(remove);
        row.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void ForgetCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerAdministrationCard card } && ReferenceEquals(VpsDetails.Content, card))
            await RemoveCardAsync(card);
    }

    private void AddOwner_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard { HasNoSsh: true } card } ||
            !ReferenceEquals(VpsDetails.Content, card)) return;
        AddVpsServer(card.MirrorGrant?.Profile.AdminMirrorProfileId);
        if (VpsDetails.Content is ServerAdministrationCard { Ssh: { IsDraft: true } draft })
        {
            draft.ConnectionName = card.DisplayName;
            draft.ServerIp = card.HasPinnedAccess ? "" : card.ServerIp;
            draft.MarkClean();
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e) => AddVpsServer();

    internal void AddVpsServer() => AddVpsServer(null);

    private void AddVpsServer(string? mirrorId)
    {
        if (!ready || !IsEnabled || VpsDetails.Content is ServerAdministrationCard { Ssh.IsDraft: true }) return;
        var server = CreateServer();
        server.IsDraft = true;
        server.AdminMirrorId = mirrorId;
        server.MarkClean();
        ShowDetails(GetSshCard(server));
    }

    private async void SaveServer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ManagedServerViewModel server }) await ConfirmServerAsync(server);
    }

    private async void InstallMiga_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ServerAdministrationCard { ShowInstallation: true, IsAvailable: true,
            SshActionServer: { CanInstallFromSsh: true } server } card } || !ReferenceEquals(VpsDetails.Content, card)) return;
        await server.DynamicDemoCommand.ExecuteAsync(null);
        await RefreshInstalledCardAsync(server);
    }

    internal async Task RefreshInstalledCardAsync(ManagedServerViewModel server)
    {
        // Installation replaces the temporary SSH card with the verified server identity.
        if (VpsDetails.Content is not ServerAdministrationCard { Fingerprint: { } key } current ||
            !ReferenceEquals(current.SshActionServer, server) || !server.HasLiveCardBinding(key)) return;
        await RefreshCardStatusAsync(current);
        if (ReferenceEquals(VpsDetails.Content, current) && current.IsAvailable && current.ShowDashboard &&
            server.HasLiveCardBinding(key)) await ReadServiceStatusAsync(current);
    }

    private async void CardSsh_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServerAdministrationCard { SshActionServer: { } server } })
            await ToggleCardSshAsync(server);
    }

    private async Task ToggleCardSshAsync(ManagedServerViewModel server)
    {
        bool CanToggle() => GetSshCard(server) is { IsAvailable: true, ShowSshSession: true } card &&
            ReferenceEquals(card.SshActionServer, server);
        if (!CanToggle()) return;
        if (!server.IsSshConnected && server.MirrorChoiceRequired)
        {
            dialogs.ShowWarning("Выберите зеркало.");
            return;
        }
        if (!server.IsSshConnected && (server.IsDraft || server.IsDirty))
        {
            if (server.IsDraft && string.IsNullOrEmpty(server.ServerSshPassword))
            {
                dialogs.ShowWarning("Введите пароль SSH.");
                return;
            }
            if (server.IsDraft)
            {
                if (!ValidateServer(server)) return;
            }
            else if (!await ConfirmServerAsync(server) || !CanToggle()) return;
        }
        var opened = VpsDetails.Content;
        long selection = cardSelection;
        if (opened is ServerAdministrationCard active && active.DirectSession is { } old)
        {
            active.SetDirectSession(null);
            await old.Closed;
            if (!CanToggle() || selection != cardSelection) return;
        }
        await server.ToggleSshCommand.ExecuteAsync(null);
        if (server.IsDraft)
        {
            if (!server.IsSshConnected) return;
            if (directSessionsDisposed || !ReferenceEquals(opened, VpsDetails.Content) ||
                opened is not ServerAdministrationCard draft || !ReferenceEquals(draft.Ssh, server) ||
                !await ConfirmServerAsync(server))
            {
                server.DisconnectSsh();
                return;
            }
        }
        if (VpsDetails.Content is ServerAdministrationCard connected && ReferenceEquals(connected.SshActionServer, server) && server.IsSshConnected)
        {
            connected.EditingOwner = false;
            connected.Notify();
        }
        if (selection == cardSelection && opened is ServerAdministrationCard card && !server.IsSshConnected)
        {
            card.Notify();
            await RunAccessAsync(card, trySsh: false);
        }
        else if (VpsDetails.Content is ServerAdministrationCard current && ReferenceEquals(current.SshActionServer, server))
            await RunAccessAsync(current, trySsh: false);
    }

    private bool ValidateServer(ManagedServerViewModel server)
    {
        if (string.IsNullOrWhiteSpace(server.ServerIp) || string.IsNullOrWhiteSpace(server.ServerSshUser))
        {
            dialogs.ShowWarning("Укажите адрес сервера и пользователя SSH.");
            return false;
        }
        var previous = savedEntries.GetValueOrDefault(server);
        bool endpointChanged = previous == null || !ManagedServerEntry.SameHost(previous.Host, server.ServerIp) ||
            previous.User != server.ServerSshUser;
        if (endpointChanged && savedEntries.Any(row => !ReferenceEquals(row.Key, server) &&
            row.Value.User == server.ServerSshUser && ManagedServerEntry.SameHost(row.Value.Host, server.ServerIp)))
        {
            dialogs.ShowWarning("Сервер с таким адресом и пользователем SSH уже есть в списке.");
            return false;
        }
        return true;
    }

    internal async Task<bool> ConfirmServerAsync(ManagedServerViewModel server)
    {
        if (server.IsDraft && !server.HasAuthenticatedEndpoint) return false;
        if (!ValidateServer(server) || !await SaveRecordAsync(server)) return false;
        if (server.IsDraft)
        {
            TrackServer(server);
            server.IsDraft = false;
            RefreshCards();
            var saved = GetSshCard(server);
            VpsTable.SelectedItem = saved;
        }
        return true;
    }

    private async Task<bool> SaveRecordAsync(ManagedServerViewModel server)
    {
        pendingWrites++;
        IsEnabled = false;
        await saveLock.WaitAsync();
        Guid? createdPassword = null;
        try
        {
            var previous = savedEntries.GetValueOrDefault(server);
            if (previous is null && (!server.IsDraft || !server.HasAuthenticatedEndpoint)) return false;
            var entry = Entry(server);
            if (previous != null && entry.Host == previous.Host && entry.User == previous.User)
                entry = entry with { AdminGrant = previous.AdminGrant };
            if (previous != entry)
            {
                var next = servers.Select(row => row == server ? entry : savedEntries[row]).ToList();
                if (previous is null) next.Add(entry);
                if (entry.SshCredentialId is { } id && server.PendingSshPassword is { } password)
                {
                    sshPasswords.Save(id, password);
                    createdPassword = id;
                }
                await config.SaveAsync(next, removedProfileIds);
                createdPassword = null;
                savedEntries[server] = entry;
                if (previous?.SshCredentialId is { } oldId && oldId != entry.SshCredentialId)
                    RemoveUnusedPassword(oldId);
            }
            server.CancelSshPasswordEdit();
            server.AcceptSavedSshPassword();
            server.MarkClean();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            dialogs.ShowError("Не удалось сохранить список серверов.");
            return false;
        }
        finally
        {
            if (createdPassword is { } id) RemoveUnusedPassword(id);
            saveLock.Release();
            if (--pendingWrites == 0) IsEnabled = true;
        }
    }

    private void RemoveUnusedPassword(Guid id)
    {
        try { sshPasswords.Remove(id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            dialogs.ShowWarning("Не удалось удалить старый пароль SSH из локального хранилища.");
        }
    }

    private bool CanRemoveCard(ServerAdministrationCard card) => ready && cards.Contains(card) &&
        !card.Busy && !card.HasPending && card.SshRecords.All(server => server.IsNotBusy);

    internal async Task RemoveCardAsync(ServerAdministrationCard card)
    {
        if (!CanRemoveCard(card)) return;
        var row = RowFor(card);
        var related = row.VpnAtSameHost;
        if (!CanRemoveCard(row) || related != null && !CanRemoveCard(related)) return;
        var targets = related == null ? new[] { row } : new[] { row, related };
        var records = row.SshRecords.ToHashSet();
        var profiles = targets.SelectMany(item => item.Profiles).ToHashSet();
        if (!ConfirmRemoval(card, records, profiles)) return;
        pendingWrites++;
        IsEnabled = false;
        await saveLock.WaitAsync();
        try
        {
            if (targets.Any(item => !CanRemoveCard(item)) || row.VpnAtSameHost != related ||
                !records.IsSubsetOf(row.SshRecords) || !profiles.IsSubsetOf(targets.SelectMany(item => item.Profiles)) ||
                profiles.Any(p => p.Profile.ProfileId != p.Id)) return;
            var remaining = servers.Where(server => !records.Contains(server)).Select(server => savedEntries[server]);
            var removed = new HashSet<string>(removedProfileIds, StringComparer.OrdinalIgnoreCase);
            removed.UnionWith(profiles.Select(profile => profile.Id));
            if (AdminModel is { } model)
            {
                var deleted = await model.RemoveAdministrationInvitationsAsync(profiles.ToArray());
                removed.ExceptWith(deleted);
                cardProfiles = cardProfiles.Where(profile => !deleted.Contains(profile.Id)).ToArray();
            }
            await config.SaveAsync(remaining, removed);
            removedProfileIds = removed;
            if (VpsDetails.Content is ServerAdministrationCard open && targets.Contains(open)) ShowVpsList();
            foreach (var server in records)
            {
                server.PropertyChanged -= ServerChanged;
                server.DisconnectSsh();
                servers.Remove(server);
                sshCards.Remove(server);
                if (savedEntries.Remove(server, out var entry) && entry.SshCredentialId is { } id)
                    RemoveUnusedPassword(id);
            }
            await RefreshQuickProfilesAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            dialogs.ShowError("Не удалось сохранить список серверов.");
        }
        finally
        {
            saveLock.Release();
            if (--pendingWrites == 0) IsEnabled = true;
        }
    }

    internal void CloseDirectSessions()
    {
        foreach (var card in identityCards.Values)
            if (card.DirectSession is not null) card.SetDirectSession(null);
    }

    public void Dispose()
    {
        managementIdle.Stop();
        directSessionsDisposed = true;
        CancelAutoAccess();
        CloseDirectSessions();
        foreach (var server in servers) server.DisconnectSsh();
        editorLock?.Dispose();
        editorLock = null;
    }
}
