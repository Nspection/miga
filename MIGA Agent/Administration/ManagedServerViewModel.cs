using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using MIGA_Agent.Helpers;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Windows;
using System.Threading.Tasks;

namespace MIGA_Agent.ViewModels
{
    public partial class ManagedServerViewModel : ObservableObject
    {
        public bool ShowVpsActions => IsSshConnected && (CanManageInstalled || AcceptedManagement != null);
        internal Func<bool>? IsCardCurrent { get; set; }

        private readonly IDialogService _dialogService;
        private readonly ISshManager _sshManager;
        internal Guid ServerId { get; set; } = Guid.NewGuid();
        internal string? AdminMirrorId { get; set; }
        internal bool MirrorChoiceRequired { get; set; }
        internal string? LastMirrorError { get; set; }
        private readonly Func<string, Task<bool>> _importInvitation;
        private string? connectedHost;
        private string? connectedUser;
        private ServerState serverState;
        private Task<ServerState>? serverStatusCheck;
        internal Func<IReadOnlySet<string>, Task>? SyncLocalInvitations { get; set; }

        private enum ServerState
        {
            Unknown,
            Disconnected,
            NotInstalled,
            InsufficientRights,
            Recoverable,
            InstallationCheckFailed,
            DifferentBuild,
            BuildCheckFailed,
            ServiceCheckFailed,
            Stopped,
            Running
        }

        internal Task OpenDownloadSiteAsync(Func<DownloadSiteWindow, Task> host) =>
            RunCardActionAsync("download-site", () =>
            {
                var address = ConnectedHost();
                var user = connectedUser;
                var fingerprint = _sshManager.ConnectedHostFingerprint;
                var site = new DownloadSiteWindow(_sshManager, DisplayName, address, null);
                site.ConnectionCurrent = () => IsSshConnected && _sshManager.IsConnected &&
                    connectedHost == address && ServerIp == address && connectedUser == user && ServerSshUser == user &&
                    string.Equals(fingerprint, _sshManager.ConnectedHostFingerprint, StringComparison.OrdinalIgnoreCase);
                return host(site);
            });

        internal bool HasUnsavedLegacySettings => pendingServerSettings != null ||
            (editingDnsBaseline != null && DnsServer != editingDnsBaseline) ||
            (editingLogBaseline != null && ServerLogLevel != editingLogBaseline);

        internal bool HasUnsavedDraftChanges => IsDraft && (IsDirty || !string.IsNullOrEmpty(ServerSshPassword) ||
            SaveSshPassword || IsSshConnected || !IsNotBusy || AdminMirrorId != savedAdminMirrorId || MirrorChoiceRequired);

        internal bool BlocksUpdate => IsDirty || PendingSshPassword != null || IsEditingSshPassword ||
            HasUnsavedLegacySettings || hasActiveBoundOperation > 0;

        [RelayCommand]
        private Task ManageClients() => RunCardActionAsync("clients", async () =>
        {
            var (request, identity) = BoundInvitationAdministration();
            new ServerClientsWindow(request, ImportClientInvitationAsync, server: DisplayName,
                syncLocalInvitations: SyncLocalInvitations, ssh: _sshManager)
                { Owner = Application.Current.MainWindow, TargetIdentity = identity }.ShowDialog();
            await RefreshQuickProfilesAsync();
        });

        private (ServerAdminRequest Request, string? Identity) BoundInvitationAdministration()
        {
            var fingerprint = _sshManager.ConnectedHostFingerprint;
            var user = connectedUser;
            var host = connectedHost;
            var vpn = CardFingerprint;
            var mirror = AdminMirrorId;
            bool Current() => IsSshConnected && connectedHost == host && connectedUser == user &&
                ServerIp == host && ServerSshUser == user && AdminMirrorId == mirror &&
                _sshManager.ConnectedHostFingerprint == fingerprint && (vpn == null || HasLiveCardBinding(vpn));
            var key = fingerprint == null ? null : $"ssh/{ServerId}/{fingerprint}/{host}/{user}/{vpn}/{mirror}";
            return (ServerAdministration.ViaSsh(_sshManager, Current), key);
        }

        [RelayCommand]
        private async Task CheckCardStatus()
        {
            if (!IsSshConnected || !IsNotBusy) return;
            const string title = "Проверка состояния службы";
            var notification = _dialogService.ShowPersistent(title);
            try { await UpdateServerDemoStatusAsync(); }
            finally { _dialogService.ClosePersistent(notification, title, ManagementCheckStatus,
                serverState is ServerState.Disconnected or ServerState.InstallationCheckFailed or ServerState.ServiceCheckFailed or ServerState.BuildCheckFailed); }
        }

        [RelayCommand]
        private Task OpenDiagnostics()
        {
            if (AcceptedManagement != null)
                return RunCardActionAsync("diagnostics", ShowAsync);
            return IsSshConnected && CheckConnectedIdentity() ? ShowAsync() : Task.CompletedTask;

            async Task ShowAsync()
            {
                var (request, identity) = BoundInvitationAdministration();
                if (await SupportsUnifiedManagementAsync(request))
                {
                    new ServerManagementWindow(request, ConnectedHost(), DisplayName, ImportClientInvitationAsync,
                        sshDiagnostics: () => Task.FromResult(_sshManager), viaMirror: AdminMirrorId != null,
                        clientRemovalIdentity: identity)
                    {
                        Owner = Application.Current.MainWindow
                    }.ShowDialog();
                    await UpdateServerDemoStatusAsync();
                    return;
                }
                new ServerDiagnosticsWindow(_sshManager, ConnectedHost(), AdminMirrorId != null) { Owner = Application.Current.MainWindow }.ShowDialog();
            }
        }

        private static async Task<bool> SupportsUnifiedManagementAsync(ServerAdminRequest request)
        {
            try
            {
                var capabilities = await request(Guid.Empty, "client", "capabilities", null);
                return capabilities.TryGetProperty("management", out var feature) && feature.GetInt32() == 1;
            }
            catch (SshCommandFailure error) when (error.ServerErrorCode is "unknown_scope" or "unknown_operation" ||
                (error.ExitStatus == 1 && error.ServerErrorCode == null))
            {
                return false;
            }
        }

        [RelayCommand]
        private Task OpenControlPorts() => RunCardActionAsync("ports", async () =>
        {
            var request = ServerAdministration.ViaSsh(_sshManager);
            if (AdminMirrorId != null)
            {
                _dialogService.ShowWarning(ServerAdministration.MirrorProbeWarning);
                return;
            }
            if (await OnlineControlPortsSupported(request))
            {
                new OnlineControlPortsWindow(request, ConnectedHost(), null)
                {
                    Owner = Application.Current.MainWindow
                }.ShowDialog();
                if (_sshManager.IsConnected) await UpdateServerDemoStatusAsync();
                return;
            }
            var window = new ServerControlPortsWindow(_sshManager, $"{DisplayName} · {ConnectedHost()}")
            {
                Owner = Application.Current.MainWindow
            };
            window.ShowDialog();
            if (window.ApplyAttempted && _sshManager.IsConnected) await UpdateServerDemoStatusAsync();
        });

        internal static async Task<bool> OnlineControlPortsSupported(ServerAdminRequest request, JsonElement? knownCapabilities = null)
        {
            try
            {
                var capabilities = knownCapabilities ?? await request(Guid.Empty, "client", "capabilities", null);
                if (!capabilities.TryGetProperty("control_ports", out var feature) || feature.GetInt32() != 1)
                    return false;
                var status = await request(Guid.Empty, "server", "status", null);
                return status.GetProperty("running").GetBoolean();
            }
            catch (SshCommandFailure error) when (error.ServerErrorCode is "unknown_scope" or "unknown_operation" ||
                (error.ExitStatus == 1 && error.ServerErrorCode == null))
            {
                return false;
            }
        }

        internal ServerAdminChannel LegacyAdministrationChannel() => new("SSH · Владелец", "ssh", ConnectedHost(),
            JsonSerializer.SerializeToElement(new { }), BoundInvitationAdministration().Request, this,
            SshServiceActive: InstalledServiceActive);

        internal string? LegacyAdministrationIdentity => BoundInvitationAdministration().Identity;

        internal async Task ImportClientInvitationAsync(string invitation)
        {
            if (!await _importInvitation(invitation)) throw new OperationCanceledException("Импорт приглашения отменён.");
        }

        private const string InstalledServerBinary = "/usr/local/miga_server";
        private static string BundledServerBinary => Path.Combine(AppContext.BaseDirectory, "miga_server");

        private static readonly HashSet<string> ConfigProperties = new()
        {
            nameof(ServerIp),
            nameof(ConnectionName),
            nameof(ServerSshUser),

        };

        public ManagedServerViewModel(IDialogService dialogService, ISshManager sshManager, Func<string, Task<bool>> importInvitation)
        {
            _dialogService = dialogService;
            _sshManager = sshManager;
            _importInvitation = importInvitation;
            LogLevels = new List<string> { "none", "error", "warning", "info", "debug" };

            PropertyChanged += OnSelfPropertyChanged;
        }

        [ObservableProperty]
        private string _connectionName = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CardSshButtonText), nameof(ShowSaveServer))]
        private bool _isDraft;


        partial void OnConnectionNameChanged(string value) => OnPropertyChanged(nameof(DisplayName));

        [ObservableProperty]
        private string _serverIp = string.Empty;

        [ObservableProperty]
        private string _serverSshUser = "root";

        [ObservableProperty]
        private string _serverSshPassword = string.Empty;

        [ObservableProperty]
        private VerifiedVpsManagement? _verifiedManagement;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowVpsActions))]
        private VerifiedVpsManagement? _acceptedManagement;

        partial void OnAcceptedManagementChanged(VerifiedVpsManagement? value)
        {
            if (value != null && !IsSshConnected) ServerDemoStatus = "Не проверен";
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEditSavedSshPassword), nameof(ShowVpsActions), nameof(CardSshButtonText))]
        private bool _isSshConnected = false;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CardSshButtonText))]
        private string _sshButtonText = "Подключиться по SSH";
        public string CardSshButtonText => IsDraft ? "Добавить" :
            IsDirty && !IsSshConnected ? "Сохранить и подключиться по SSH" : SshButtonText;
        public bool ShowSaveServer => !IsDraft && IsDirty;
        [ObservableProperty]
        private string _sshRowStatus = "SSH отключён";
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CardStatus))]
        private string _managementCheckStatus = "Права на управление не проверены";
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CardStatus))]
        private string _serverDemoStatus = "Неизвестно";

        public string CardStatus => serverStatusCheck is not null ? ManagementCheckStatus : serverState switch
        {
            ServerState.Unknown or ServerState.Disconnected or ServerState.NotInstalled => ManagementCheckStatus,
            ServerState.InstallationCheckFailed or ServerState.ServiceCheckFailed => ServerDemoStatus,
            _ => $"{ManagementCheckStatus}\n{ServerDemoStatus}"
        };

        [ObservableProperty]
        private string _dynamicDemoButtonText = "Загрузить и установить";
        [ObservableProperty]
        private string _serverLogLevel = "none";

        [ObservableProperty]
        private string _dnsServer = "8.8.8.8";
        private string? editingDnsBaseline;
        private string? editingLogBaseline;
        private PendingServerSettings? pendingServerSettings;

        private sealed record PendingServerSettings(Guid RequestId, VerifiedVpsManagement Binding, ulong Revision,
            string? Dns, string? LogLevel);

        private void ObserveServerSettings(string? dns, string? log)
        {
            if (editingDnsBaseline == null || DnsServer == editingDnsBaseline)
                DnsServer = editingDnsBaseline = dns ?? "";
            if (editingLogBaseline == null || ServerLogLevel == editingLogBaseline)
                ServerLogLevel = editingLogBaseline = LogLevels.Contains(log ?? "") ? log! : "none";
        }

        [ObservableProperty]
        private bool _isBusy = false;

        public bool IsNotBusy => !IsBusy && serverStatusCheck is null;
        public bool ShowServerLifecycleAction => IsSshConnected && serverState != ServerState.InsufficientRights;
        public bool CanInstallFromSsh => IsSshConnected && serverState == ServerState.NotInstalled;

        partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsNotBusy));
        private string savedConnectionName = string.Empty;
        private string savedServerIp = string.Empty;
        private string savedServerSshUser = "root";
        private string? savedAdminMirrorId;
        private bool forceDirty;
        private bool updatingDirtyFromConfig;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowSaveServer), nameof(CardSshButtonText))]
        private bool _isDirty;

        partial void OnIsDirtyChanged(bool value)
        {
            if (!value) forceDirty = false;
            else if (!updatingDirtyFromConfig && !HasConfigEdits) forceDirty = true;
        }

        private bool HasConfigEdits =>
            ConnectionName != savedConnectionName ||
            ServerIp != savedServerIp ||
            ServerSshUser != savedServerSshUser;

        partial void OnServerIpChanged(string value)
        {
            ClearMismatchedPendingSshPassword();
            CancelSshPasswordEdit();
            InvalidateManagementBinding();
            ResetRowStatus();
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(SshEndpointLabel));
        }

        partial void OnServerSshUserChanged(string value)
        {
            ClearMismatchedPendingSshPassword();
            CancelSshPasswordEdit();
            InvalidateManagementBinding();
            ResetRowStatus();
        }

        private void ResetRowStatus()
        {
            if (IsSshConnected) return;
            SshRowStatus = "SSH отключён";
            ManagementCheckStatus = "Права на управление не проверены";
        }

        private void OnSelfPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != null && ConfigProperties.Contains(e.PropertyName))
                RecomputeDirty();
        }

        private void RecomputeDirty()
        {
            updatingDirtyFromConfig = true;
            try
            {
                IsDirty = forceDirty || HasConfigEdits;
            }
            finally
            {
                updatingDirtyFromConfig = false;
            }
        }

        public void MarkClean()
        {
            savedConnectionName = ConnectionName;
            savedServerIp = ServerIp;
            savedServerSshUser = ServerSshUser;
            savedAdminMirrorId = AdminMirrorId;
            forceDirty = false;
            IsDirty = false;
        }

        internal void DiscardUnsavedCardEdits()
        {
            CancelSshPasswordEdit();
            if (!IsNotBusy) return;
            if (!IsSshConnected)
            {
                ServerIp = savedServerIp;
                ServerSshUser = savedServerSshUser;
            }
            ConnectionName = savedConnectionName;
            if (IsDraft) AdminMirrorId = savedAdminMirrorId;
            if (pendingServerSettings == null)
            {
                if (editingDnsBaseline != null)
                {
                    DnsServer = editingDnsBaseline;
                    editingDnsBaseline = null;
                }
                if (editingLogBaseline != null)
                {
                    ServerLogLevel = editingLogBaseline;
                    editingLogBaseline = null;
                }
            }
            RecomputeDirty();
        }
        public string DisplayName =>
            string.IsNullOrWhiteSpace(ConnectionName) ? (string.IsNullOrWhiteSpace(ServerIp) ? "Новый сервер" : ServerIp) : ConnectionName;

        private const int DefaultSshPort = 22;

        public string SshEndpointLabel => string.IsNullOrWhiteSpace(ServerIp) ? string.Empty :
            ServerIp.Contains(':') ? $"[{ServerIp.Trim('[', ']')}]:{DefaultSshPort}" : $"{ServerIp}:{DefaultSshPort}";

        public List<string> LogLevels { get; }

        [RelayCommand]
        private async Task ToggleSsh() => await ToggleSshAsync();

        [RelayCommand]
        private async Task DynamicDemo() => await DynamicDemoAsync();

        internal bool NeedsSshVerification => _sshManager is SshManager &&
            SshManager.RequiresVerification(ServerIp, DefaultSshPort);

        internal bool CanAutoConnect => !IsDraft && !IsDirty && !IsSshConnected && IsNotBusy &&
            !IsEditingSshPassword && PendingSshPassword == null && !NeedsSshVerification &&
            ReadSavedSshPassword() != null;

        internal async Task CheckTransportAsync(Func<bool> current, CancellationToken cancellationToken = default)
        {
            if (!IsNotBusy || !IsSshConnected || !current()) return;
            var mirror = AdminMirrorId;
            var host = ServerIp;
            var login = ServerSshUser;
            bool Same() => current() && IsNotBusy && mirror == AdminMirrorId && host == ServerIp && login == ServerSshUser;
            bool alive = false;
            try
            {
                if (_sshManager.IsConnected)
                {
                    await _sshManager.ExecuteCheckedAsync("true", TimeSpan.FromSeconds(5)).WaitAsync(TimeSpan.FromSeconds(6), cancellationToken);
                    alive = true;
                }
            }
            catch (SshCommandFailure) { alive = true; } // SSH replied even if the shell denied the command.
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is IOException or Renci.SshNet.Common.SshException or
                TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException or InvalidOperationException) { }
            if (!Same()) return;
            if (alive) await UpdateServerDemoStatusAsync(cancellationToken: cancellationToken);
            else DisconnectSsh();
        }

        internal Task ToggleSshAsync(CancellationToken cancellationToken = default) => ToggleSshCoreAsync(cancellationToken);

        private int sshConnectEpoch;

        private async Task ToggleSshCoreAsync(CancellationToken cancellationToken)
        {
            if (!IsNotBusy) return;
            if (!IsSshConnected)
            {
                if (string.IsNullOrWhiteSpace(ServerIp))
                {
                    SshRowStatus = "Укажите адрес сервера";
                    return;
                }
                if (string.IsNullOrWhiteSpace(ServerSshUser))
                {
                    SshRowStatus = "Введите пользователя SSH";
                    return;
                }
                if (NeedsSshVerification && ShowSavedSshPassword)
                {
                    EditSshPassword();
                    SshRowStatus = "Ключ SSH изменился. Введите пароль заново и сверьте отпечаток.";
                    return;
                }
                var stored = IsEditingSshPassword ? null : ReadSavedSshPassword();
                if (!IsEditingSshPassword) HasSavedSshPassword = stored != null;
                var password = stored?.Password ?? ServerSshPassword;
                var shouldSave = stored == null && (SaveSshPassword || IsEditingSshPassword);
                if (string.IsNullOrEmpty(password))
                {
                    SshRowStatus = "Введите пароль SSH";
                    return;
                }
                IsBusy = true;
                LastMirrorError = null;
                SshRowStatus = "Подключаемся по SSH…";
                ManagementCheckStatus = "Права на управление не проверены";
                var notification = _dialogService.ShowPersistent("Подключение по SSH");
                try
                {
                    string host = ServerIp;
                    string user = ServerSshUser;
                    if (_sshManager is SshManager manager)
                    {
                        var ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                        manager.ConfirmHostKey = (address, previous, current) => ui.Invoke(() =>
                            ServerIp == address && ServerSshUser == user &&
                            _dialogService.ShowYesNo($"Сверьте SHA-256 для {address} с данными консоли VPS.\n" +
                                (previous == null ? "" : $"Прежний ключ\n{previous}\n") +
                                $"Ключ сервера\n{current}\n\nОтпечаток совпадает?", "Проверка ключа SSH"));
                    }
                    int attempt = Interlocked.Increment(ref sshConnectEpoch);
                    var connectTask = _sshManager.ConnectAsync(host, DefaultSshPort, user, password, stored?.Fingerprint);
                    try
                    {
                        await connectTask.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        _ = connectTask.ContinueWith(
                            t =>
                            {
                                _ = t.Exception;
                                if (Volatile.Read(ref sshConnectEpoch) == attempt && t.IsCompletedSuccessfully)
                                {
                                    try { _sshManager.Disconnect(); } catch { }
                                }
                            },
                            TaskScheduler.Default);
                        throw;
                    }
                    if (host != ServerIp || user != ServerSshUser)
                        throw new InvalidOperationException("Реквизиты SSH изменились во время входа.");
                    if (shouldSave) StageAuthenticatedSshPassword(host, user, password);
                    CancelSshPasswordEdit();
                    connectedHost = host;
                    connectedUser = user;
                    ResetLifecycle();
                    IsSshConnected = true;
                    SshButtonText = "Отключить SSH";
                    SshRowStatus = "SSH подключён";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    DisconnectSsh();
                    IsBusy = false;
                    _dialogService.ClosePersistent(notification, "Подключение по SSH", SshRowStatus, true);
                    throw;
                }
                catch (Exception error)
                {
                    for (Exception? cause = error; cause != null && cause is not SshMirrorException; cause = cause.InnerException)
                        if (cause is SshHostIdentityChangedException)
                        {
                            InvalidateManagementBinding();
                            break;
                        }
                        else if (cause is Renci.SshNet.Common.SshAuthenticationException && legacyManagement == null)
                            VerifiedManagement = null;
                    var entered = ServerSshPassword;
                    bool editing = IsEditingSshPassword, save = SaveSshPassword;
                    DisconnectSsh();
                    if (error is SshMirrorException) LastMirrorError = error.Message;
                    // Preserve input only for transport failures. An authentication rejection
                    // must discard the failed replacement and restore the previous saved entry.
                    if (!NeedsSshVerification && error is (SshMirrorException or System.Net.Sockets.SocketException
                        or Renci.SshNet.Common.SshConnectionException or Renci.SshNet.Common.SshOperationTimeoutException or TimeoutException))
                    {
                        ServerSshPassword = entered;
                        IsEditingSshPassword = editing;
                        SaveSshPassword = save;
                    }
                    SshRowStatus = error is SshMirrorException ? error.Message : NeedsSshVerification
                        ? "Ключ SSH изменился. Автовход заблокирован. Введите пароль заново и сверьте отпечаток."
                        : "Не удалось подключиться по SSH";
                }
                try
                {
                    if (IsSshConnected)
                    {
                        await UpdateServerDemoStatusAsync(cancellationToken: cancellationToken);
                        if (!cancellationToken.IsCancellationRequested)
                            await ResumeInstallAdminAsync();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    DisconnectSsh();
                    throw;
                }
                finally
                {
                    IsBusy = false;
                    _dialogService.ClosePersistent(notification, "Подключение по SSH", SshRowStatus, !IsSshConnected);
                }
            }
            else
            {
                try
                {
                    DisconnectSsh();
                    SetServerState(ServerState.Unknown);
                }
                catch
                {
                    SshRowStatus = "Не удалось завершить SSH-сессию";
                }
            }
        }

        private async Task UpdateServerDemoStatusAsync(VerifiedVpsManagement? confirmedLegacy = null, CancellationToken cancellationToken = default)
        {
            if (!_sshManager.IsConnected)
            {
                if (IsSshConnected) DisconnectSsh();
                else SetServerState(ServerState.Disconnected);
                return;
            }

            if (!CheckConnectedIdentity()) return;

            ManagementCheckStatus = "Проверяем права на управление…";
            var check = ReadServerStateAsync(confirmedLegacy);
            serverStatusCheck = check;
            OnPropertyChanged(nameof(IsNotBusy));
            OnPropertyChanged(nameof(CardStatus));
            try
            {
                ServerState state = await check.WaitAsync(cancellationToken);
                if (serverStatusCheck == check && IsSshConnected)
                {
                    if (_sshManager.IsConnected) SetServerState(state);
                    else DisconnectSsh();
                }
            }
            finally
            {
                if (serverStatusCheck == check)
                {
                    serverStatusCheck = null;
                    OnPropertyChanged(nameof(IsNotBusy));
                    OnPropertyChanged(nameof(CardStatus));
                }
            }
        }

        private async Task<ServerState> ReadServerStateAsync(VerifiedVpsManagement? confirmedLegacy)
        {
            ServerLifecycle.Result inspected;
            try { inspected = await ServerLifecycle.ExecuteAsync(_sshManager, "inspect"); }
            catch { ResetLifecycle(); return ServerState.ServiceCheckFailed; }
            if (!IsSshConnected || !_sshManager.IsConnected) return ServerState.Disconnected;
            installation = inspected;

            if (inspected.Reason == "root_required" || inspected.Status == "clean")
                InvalidateManagementBinding();
            if (inspected.Reason == "root_required") return ServerState.InsufficientRights;
            if (inspected.Status == "installed")
            {
                var observed = ObserveManagementIdentity(inspected);
                var previous = AcceptedManagement ?? legacyManagement;
                if (observed != null && previous != null && !SameManagementIdentity(previous, observed))
                    InvalidateManagementBinding();

                if (SameManagementIdentity(AcceptedManagement, observed) ||
                    confirmedLegacy != null && confirmedLegacy == legacyManagement && SameManagementIdentity(confirmedLegacy, observed))
                {
                    if (!managementRestored) AdoptInstallation(inspected);
                    else ObserveServerSettings(inspected.Dns, inspected.Log);
                }
                else
                {
                    managementRestored = false;
                    if (legacyManagement == null) ManagementInspectionOnly = true;
                    VerifiedManagement = observed ?? legacyManagement;
                }
            }
            if (inspected.Status != "installed")
            {
                managementRestored = false;
                return installation.Status == "clean" ? ServerState.NotInstalled : ServerState.InstallationCheckFailed;
            }
            if (!managementRestored) return ServerState.Recoverable;

            return await ReadInstalledBuildStateAsync(inspected);
        }

        private async Task<ServerState> ReadInstalledBuildStateAsync(ServerLifecycle.Result inspected)
        {
            try
            {
                if (File.Exists(BundledServerBinary) && !await IsBundledServerInstalledAsync()) return ServerState.DifferentBuild;
            }
            catch
            {
                return ServerState.BuildCheckFailed;
            }

            return inspected.Active ? ServerState.Running : ServerState.Stopped;
        }

        private async Task<bool> IsBundledServerInstalledAsync()
        {
            using var stream = File.OpenRead(BundledServerBinary);
            string bundledHash = Convert.ToHexString(await SHA256.HashDataAsync(stream));
            string output = (await _sshManager.ExecuteCheckedAsync(
                $"test -f {InstalledServerBinary} && sha256sum -- {InstalledServerBinary}", TimeSpan.FromSeconds(15))).TrimEnd();
            string expectedSuffix = "  " + InstalledServerBinary;
            if (output.Length != bundledHash.Length + expectedSuffix.Length ||
                !output.EndsWith(expectedSuffix, StringComparison.Ordinal))
                throw new InvalidDataException("Некорректный ответ sha256sum.");

            string installedHash = output[..bundledHash.Length];
            if (!installedHash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Некорректный ответ sha256sum.");

            return string.Equals(bundledHash, installedHash, StringComparison.OrdinalIgnoreCase);
        }

        private void SetServerState(ServerState state)
        {
            serverState = state;
            ManagementCheckStatus = state switch
            {
                ServerState.Disconnected or ServerState.Unknown => "Права на управление не проверены",
                ServerState.InsufficientRights => "Недостаточно прав",
                ServerState.NotInstalled => "Служба не установлена · Есть права на установку",
                ServerState.Recoverable => "Требуется подтверждение привязки",
                ServerState.DifferentBuild or ServerState.BuildCheckFailed or
                    ServerState.Running or ServerState.Stopped => "Привязка подтверждена",
                _ => "Не удалось проверить права на управление"
            };
            OnPropertyChanged(nameof(ShowServerLifecycleAction));
            OnPropertyChanged(nameof(CanReinstallFound));
            OnPropertyChanged(nameof(CanInstallFromSsh));
            (ServerDemoStatus, DynamicDemoButtonText) = state switch
            {
                ServerState.Disconnected => (AcceptedManagement != null ? "Не проверен" : "Нет подключения", "Загрузить и установить"),
                ServerState.NotInstalled => ("Служба не установлена", "Установить службу"),
                ServerState.InsufficientRights => (ServerLifecycle.Failure(installation?.Reason), ""),
                ServerState.Recoverable => ($"Обнаружена служба {installation?.Version} · {(installation?.Active == true ? "работает" : "остановлена")}", CanConfirmLegacyManagement ? "Подтвердить привязку" : "Восстановить управление"),
                ServerState.InstallationCheckFailed => (ServerLifecycle.Failure(installation?.Reason), "Повторить проверку"),
                ServerState.DifferentBuild => ($"Версия службы {installation?.Version}. В комплекте другая сборка.", "Обновить службу"),
                ServerState.BuildCheckFailed => ("Не удалось проверить сборку", "Повторить проверку"),
                ServerState.ServiceCheckFailed => ("Не удалось проверить службу", "Повторить проверку"),
                ServerState.Stopped => ($"Служба {installation?.Version} остановлена", "Запустить службу"),
                ServerState.Running => ($"Служба {installation?.Version} работает", "Остановить службу"),
                _ => ("Состояние установки неизвестно", "Повторить проверку")
            };
            NotifyLifecycle();
        }

        private async Task DynamicDemoAsync()
        {
            if (!IsNotBusy) return;
            if (!_sshManager.IsConnected)
            {
                _dialogService.ShowWarning("Сначала установите SSH подключение");
                return;
            }

            if (!CheckConnectedIdentity()) return;

            switch (serverState)
            {
                case ServerState.InsufficientRights:
                    break;
                case ServerState.NotInstalled:
                    await UploadAndInstallServerAsync();
                    break;
                case ServerState.Recoverable:
                    if (CanConfirmLegacyManagement) await ConfirmLegacyManagementAsync();
                    else await RestoreManagementAsync();
                    break;
                case ServerState.DifferentBuild:
                    if (_dialogService.ShowYesNo("Обновить установленную службу? Во время обновления подключения будут прерваны.", "Обновить службу"))
                        await UpdateServerInternalAsync();
                    break;
                case ServerState.Stopped:
                    await StartServerDemoInternalAsync();
                    break;
                case ServerState.Running:
                    await StopServerDemoInternalAsync();
                    break;
                default:
                    await UpdateServerDemoStatusAsync();
                    break;
            }
        }

        internal bool HasAuthenticatedEndpoint => IsSshConnected && _sshManager.IsConnected &&
            connectedHost == ServerIp && connectedUser == ServerSshUser;

        private bool CheckConnectedIdentity()
        {
            if (_sshManager.IsConnected && connectedHost == ServerIp && connectedUser == ServerSshUser) return true;
            _dialogService.ShowWarning("Переподключите SSH к выбранному серверу и пользователю.");
            return false;
        }

        private string ConnectedHost()
        {
            if (!_sshManager.IsConnected || connectedHost != ServerIp || connectedUser != ServerSshUser)
                throw new InvalidOperationException("Переподключите SSH к выбранному серверу.");
            return connectedHost;
        }

        private async Task UploadServerBinaryAsync(string binary, string target, NotificationEntry notification, string title)
        {
            _dialogService.UpdatePersistent(notification, title, "Проверка локального файла miga_server…");
            using var stream = new FileStream(binary, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream)).ToLowerInvariant();
            stream.Position = 0;
            _dialogService.UpdatePersistent(notification, title, "Передача miga_server по SFTP…");
            await _sshManager.UploadFileAsync(stream, target);
            _dialogService.UpdatePersistent(notification, title, "Проверка miga_server на VPS…");
            await _sshManager.ExecuteCheckedAsync(
                $"{{ echo '{hash}  {target}' | sha256sum -c -; }} || {{ echo server_binary_checksum_failed >&2; exit 1; }}; " +
                $"chmod 755 {target} && " +
                $"{{ timeout 15 {target} --version >/dev/null 2>&1 || {{ echo server_binary_execution_failed >&2; exit 1; }}; }}");
        }

        private async Task UpdateServerInternalAsync(bool adoptAfterUpdate = false, Func<Task>? verifyUpgrade = null, Version? targetVersion = null)
        {
            IsBusy = true;

            const string title = "Обновление службы";
            var notification = _dialogService.ShowPersistent(title);

            try
            {
                string host = ConnectedHost();
                string appDirectory = AppContext.BaseDirectory;
                bool fullPackage = ServerBundle.HasArchive;
                string staging = ServerBundle.NewStaging();
                var updateFiles = ServerBundle.UpdateFiles;
                foreach (string script in updateFiles)
                    if (!fullPackage && !File.Exists(Path.Combine(appDirectory, script)))
                        throw new FileNotFoundException(script + " отсутствует в установке Agent.");
                _dialogService.UpdatePersistent(notification, title, "Подготовка временной папки на VPS…");
                await _sshManager.ExecuteCheckedAsync($"mkdir -m 700 {staging}");
                string result;
                try
                {
                    if (fullPackage)
                    {
                        _dialogService.UpdatePersistent(notification, title, "Передача и проверка комплекта Linux…");
                        await ServerBundle.UploadPackageAsync(_sshManager, staging);
                    }
                    else
                    {
                        // Older Agent layouts contain the standalone VPN files only.
                        await UploadServerBinaryAsync(BundledServerBinary, staging + "/miga_server", notification, title);
                        foreach (string script in updateFiles)
                        {
                            _dialogService.UpdatePersistent(notification, title, $"Передача {script} по SFTP…");
                            using var stream = new MemoryStream(Encoding.UTF8.GetBytes((await File.ReadAllTextAsync(Path.Combine(appDirectory, script))).Replace("\r\n", "\n")));
                            await _sshManager.UploadFileAsync(stream, staging + "/" + script);
                        }
                    }
                    _dialogService.UpdatePersistent(notification, title, "Резервное копирование и обновление службы на VPS…");
                    if (verifyUpgrade != null)
                    {
                        // The upload can outlive the confirmed state. Check the staged binary and the live VPS again.
                        await _sshManager.ExecuteCheckedAsync($"cd {staging} && chmod 755 miga_server && " +
                            $"test \"$(timeout 15 ./miga_server --version)\" = '{targetVersion}'");
                        await verifyUpgrade();
                    }
                    result = await _sshManager.ExecuteCheckedAsync($"cd {staging} && bash prepare-dependencies.sh && bash install.sh --update {QuoteShell(host)}", TimeSpan.FromMinutes(15));
                }
                finally
                {
                    try
                    {
                        await _sshManager.ExecuteCheckedAsync(fullPackage ? ServerBundle.CleanupPackage(staging) : ServerBundle.Cleanup(staging, updateFiles));
                    }
                    catch (Exception cleanupError)
                    {
                        _dialogService.ShowError("Не удалось удалить временные файлы обновления: " + cleanupError.Message);
                    }
                }
                if (result.Contains("migration=1", StringComparison.Ordinal))
                    _dialogService.ShowInfo("Служба переведена на новую версию протокола. Старые клиенты несовместимы: создайте новые приглашения через управление клиентами и импортируйте их на клиентах.\n" + result.Trim());
                else
                    _dialogService.ShowInfo("Резервная копия обновления сохранена.\n" + result.Trim());
                await UpdateServerDemoStatusAsync();

                if (adoptAfterUpdate)
                {
                    var updated = await ServerLifecycle.ExecuteAsync(_sshManager, "recover");
                    if (updated.Status != "installed") throw new InvalidDataException("Установку не удалось повторно проверить.");
                    AdoptInstallation(updated);
                    await UpdateServerDemoStatusAsync();
                }
                _dialogService.ClosePersistent(notification, "Обновление службы", "Служба успешно обновлена");
            }
            catch (Exception ex)
            {
                _dialogService.ClosePersistent(notification, "Ошибка обновления", ex.Message, isError: true);
                await UpdateServerDemoStatusAsync();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private static string QuoteShell(string value)
        {
            if (value.Contains('\0')) throw new InvalidDataException();
            return "'" + value.Replace("'", "'\"'\"'") + "'";
        }

        private async Task UploadAndInstallServerAsync()
        {
            IsBusy = true;
            try
            {
                var interfaces = await ReadOutgoingInterfacesAsync();
                if (IsCardCurrent?.Invoke() == false || !CheckConnectedIdentity()) return;

                var dialog = new ServerInterfaceWindow(interfaces);
                if (dialog.ShowDialog() == true && IsCardCurrent?.Invoke() != false && CheckConnectedIdentity())
                    await InstallServerAsync(dialog.SelectedInterface);
            }
            finally { IsBusy = false; }
        }

        private async Task<string[]> ReadOutgoingInterfacesAsync()
        {
            try
            {
                string output = await _sshManager.ExecuteCheckedAsync("LC_ALL=C ls -1 /sys/class/net", TimeSpan.FromSeconds(8));
                return output.Split('\n').Select(line => line.TrimEnd('\r'))
                    .Where(name => name is not "lo" && name.Length is > 0 and <= 15 &&
                        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':'))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException
                or OperationCanceledException or Renci.SshNet.Common.SshException)
            {
                return [];
            }
        }

        private async Task InstallServerAsync(string outgoingInterface)
        {
            const string title = "Установка службы";
            var notification = _dialogService.ShowPersistent(title);

            try
            {
                string appDirectory = AppContext.BaseDirectory;
                bool fullPackage = ServerBundle.HasArchive;
                var scripts = ServerBundle.InstallFiles;
                foreach (var name in scripts)
                    if (!fullPackage && !File.Exists(Path.Combine(appDirectory, name)))
                        throw new FileNotFoundException(name + " отсутствует в установке Agent.");
                if (!File.Exists(BundledServerBinary))
                    throw new FileNotFoundException($"miga_server не найден в {appDirectory}");

                _dialogService.UpdatePersistent(notification, title, "Подготовка временной папки на VPS…");
                string host = ConnectedHost();
                string staging = fullPackage ? ServerBundle.NewStaging() : "/usr/local/.miga-install-" + Guid.NewGuid().ToString("N");
                await _sshManager.ExecuteCheckedAsync($"mkdir -m 700 {staging}");
                string cleanup = fullPackage ? ServerBundle.CleanupPackage(staging) : ServerBundle.Cleanup(staging, scripts);
                bool trackedInstall = false;
                ServerLifecycle.InstallResult? result = null;
                try
                {
                    if (fullPackage)
                    {
                        _dialogService.UpdatePersistent(notification, title, "Передача и проверка комплекта Linux…");
                        await ServerBundle.UploadPackageAsync(_sshManager, staging);
                    }
                    else
                    {
                        await UploadServerBinaryAsync(BundledServerBinary, staging + "/miga_server", notification, title);
                        foreach (var script in scripts)
                        {
                            var path = Path.Combine(appDirectory, script);
                            _dialogService.UpdatePersistent(notification, title, $"Передача {script} по SFTP…");
                            using var stream = new MemoryStream(Encoding.UTF8.GetBytes((await File.ReadAllTextAsync(path)).Replace("\r\n", "\n")));
                            await _sshManager.UploadFileAsync(stream, staging + "/" + script);
                        }
                    }
                    _dialogService.UpdatePersistent(notification, title, "Установка и запуск службы на VPS…");
                    string install = $"cd {staging} && bash install.sh --install {QuoteShell(host)} {QuoteShell(outgoingInterface)}";
                    if (SaveHiddenAdminInvitation != null)
                    {
                        string request = BeginInstallAdminIssue(host);
                        trackedInstall = true;
                        result = await ServerLifecycle.ExecuteInstallAsync(_sshManager, request, install + " --install-receipt", cleanup);
                    }
                    else await _sshManager.ExecuteCheckedAsync(install, TimeSpan.FromMinutes(15));
                }
                finally
                {
                    if (!trackedInstall)
                    {
                        try { await _sshManager.ExecuteCheckedAsync(cleanup); }
                        catch (Exception cleanupError)
                        {
                            _dialogService.ShowError("Не удалось удалить временные файлы установки: " + cleanupError.Message);
                        }
                    }
                }
                _dialogService.UpdatePersistent(notification, title, "Проверка службы и приглашения администратора…");
                bool savedAdmin = trackedInstall && await ResumeInstallAdminAsync(result);
                if (trackedInstall && result?.Receipt != "succeeded")
                    throw new IOException("Установка не подтверждена. Проверьте её исход по SSH.");
                if (!trackedInstall)
                {
                    var installed = await ServerLifecycle.ExecuteAsync(_sshManager, "recover");
                    if (installed.Status == "installed") AdoptInstallation(installed);
                }
                await UpdateServerDemoStatusAsync();
                _dialogService.ClosePersistent(notification, title, savedAdmin
                    ? "Служба установлена. Приглашение администратора сохранено."
                    : "Служба установлена. Проверьте выдачу приглашения для этого устройства.");
            }
            catch (Exception ex)
            {
                _dialogService.ClosePersistent(notification, "Ошибка установки", ex.Message, isError: true);
                await UpdateServerDemoStatusAsync();
            }
        }

        private async Task StartServerDemoInternalAsync()
        {
            if (!CheckConnectedIdentity()) return;
            const string title = "Запуск службы";
            var notification = _dialogService.ShowPersistent(title);
            try
            {
                _dialogService.UpdatePersistent(notification, title, "Ожидаем ответа VPS…");
                await _sshManager.ExecuteCheckedAsync("set -eu; exec 9>>/run/miga-update.lock; flock -n 9; " +
                    "test ! -e /etc/miga/.miga-control-ports.journal && test ! -L /etc/miga/.miga-control-ports.journal; " +
                    "systemctl start miga_server");
                await UpdateServerDemoStatusAsync();
                _dialogService.ClosePersistent(notification, title, ManagementCheckStatus, !InstalledServiceActive);
            }
            catch (Exception ex)
            {
                _dialogService.ClosePersistent(notification, title, SshCommandErrors.UserMessage(ex), isError: true);
            }
        }

        private bool CanStopInstalledService => serverState == ServerState.Running ||
            (serverState == ServerState.DifferentBuild && installation?.Active == true && CanManageInstalled);

        internal bool InstalledServiceActive => installation?.Active == true;

        internal Task ToggleDifferentBuildAsync(bool expectedActive) => RunCardActionAsync("service-state", async () =>
        {
            if (IsBusy || serverState != ServerState.DifferentBuild || !CheckConnectedIdentity() ||
                installation?.Active != expectedActive || !CanManageInstalled) return;
            if (expectedActive) await StopServerDemoInternalAsync();
            else await StartServerDemoInternalAsync();
        });

        private async Task StopServerDemoInternalAsync()
        {
            if (!CheckConnectedIdentity()) return;
            if (!_dialogService.ConfirmServiceStop(
                "Все VPN-сеансы прервутся. Управление по приглашению станет недоступно. Чтобы снова запустить службу, потребуется вход по SSH.",
                $"Остановить службу MIGA на сервере „{ConnectionName}“?")) return;
            if (!CanStopInstalledService || !CheckConnectedIdentity()) return;
            const string title = "Остановка службы";
            var notification = _dialogService.ShowPersistent(title);
            try
            {
                _dialogService.UpdatePersistent(notification, title, "Ожидаем ответа VPS…");
                await _sshManager.ExecuteCheckedAsync("set -eu; exec 9>>/run/miga-update.lock; flock -n 9; systemctl stop miga_server");
                await UpdateServerDemoStatusAsync();
                _dialogService.ClosePersistent(notification, title, ManagementCheckStatus, serverState != ServerState.Stopped);
            }
            catch (Exception ex)
            {
                _dialogService.ClosePersistent(notification, title, SshCommandErrors.UserMessage(ex), isError: true);
            }
        }

        [RelayCommand]
        private async Task ApplyServerSettings()
        {
            if (!CanManageInstalled) return;
            await ApplyServerConfigIfConnectedAsync();
        }

        public async Task ApplyServerConfigIfConnectedAsync(Func<bool>? isCurrent = null)
        {
            if (isCurrent?.Invoke() == false || !_sshManager.IsConnected || !CheckConnectedIdentity() ||
                editingDnsBaseline is not { } previousDns || editingLogBaseline is not { } previousLog)
                return;

            try
            {
                var request = ServerAdministration.ViaSsh(_sshManager, isCurrent);
                if (pendingServerSettings is { } pending)
                {
                    if (SameManagementIdentity(pending.Binding, AcceptedManagement))
                    {
                        await SendServerSettingsAsync(request, pending);
                        return;
                    }
                    pendingServerSettings = null;
                }

                var serverConfig = new ServerConfig
                {
                    LogLevel = ServerLogLevel,
                    DnsServer = DnsServer
                };
                bool editDns = serverConfig.DnsServer != previousDns;
                bool editLog = serverConfig.LogLevel != previousLog;
                if (!editDns && !editLog) return;

                ServerConfigUpdate.Validate(serverConfig);

                if (await SupportsUnifiedManagementAsync(request))
                {
                    if (AcceptedManagement is not { } binding) return;
                    var current = await request(Guid.Empty, "settings", "get", null);
                    if (!SameManagementIdentity(binding, AcceptedManagement) || !CheckConnectedIdentity()) return;
                    if ((editDns && current.GetProperty("dns_server").GetString() != previousDns) ||
                        (editLog && current.GetProperty("log_level").GetString() != previousLog))
                        throw new SshCommandFailure("{\"error\":\"revision_conflict\"}", 1);
                    pendingServerSettings = new(Guid.NewGuid(), binding, current.GetProperty("revision").GetUInt64(),
                        editDns ? serverConfig.DnsServer : null, editLog ? serverConfig.LogLevel : null);
                    await SendServerSettingsAsync(request, pendingServerSettings);
                    return;
                }
                if (!_dialogService.ShowYesNo("Применить настройки и перезапустить службу?", "MIGA")) return;
                if (isCurrent?.Invoke() == false || !CanManageInstalled || !CheckConnectedIdentity()) return;
                string currentJson = await ExecuteConfigCommandAsync("if test -f /etc/miga/config.json; then cat /etc/miga/config.json; else printf '{}'; fi");
                using var currentConfig = JsonDocument.Parse(currentJson);
                var currentRoot = currentConfig.RootElement;
                if ((editDns && ReadSetting(currentRoot, "dns_server", "") != previousDns) ||
                    (editLog && ReadSetting(currentRoot, "log_level", "none") != previousLog))
                    throw new SshCommandFailure("{\"error\":\"revision_conflict\"}", 1);
                string? json = ServerConfigUpdate.Prepare(currentJson, serverConfig, editDns, editLog);
                if (json == null)
                    return;
                if (isCurrent?.Invoke() == false || !CanManageInstalled || !CheckConnectedIdentity()) return;
                string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(currentJson))).ToLowerInvariant();
                await _sshManager.ExecuteCheckedAsync("set -eu; umask 077; " +
                    "exec 9>>/run/miga-update.lock; flock -n 9; " +
                    "test ! -e /etc/miga/.miga-control-ports.journal && test ! -L /etc/miga/.miga-control-ports.journal; " +
                    $"test \"$(sha256sum /etc/miga/config.json | cut -d ' ' -f 1)\" = '{digest}'; " +
                    "tmp=$(mktemp /etc/miga/config.json.XXXXXX); trap 'rm -f -- \"$tmp\"' EXIT; " +
                    $"printf '%s' {QuoteShell(json)} > \"$tmp\"; mv -f -- \"$tmp\" /etc/miga/config.json; " +
                    "systemctl restart miga_server", TimeSpan.FromSeconds(60));
                RecordAppliedSettings();
                await UpdateServerDemoStatusAsync();
                _dialogService.ShowInfo($"Конфигурация применена на сервере «{DisplayName}». Служба перезапущена.");

                void RecordAppliedSettings()
                {
                    if (editDns) editingDnsBaseline = serverConfig.DnsServer;
                    if (editLog) editingLogBaseline = serverConfig.LogLevel;
                }

                static string ReadSetting(JsonElement root, string name, string fallback) =>
                    root.TryGetProperty(name, out var value) ? value.GetString() ?? fallback : fallback;
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"Ошибка применения серверной конфигурации ({DisplayName}): {ex.Message}");
            }
        }

        private async Task SendServerSettingsAsync(ServerAdminRequest request, PendingServerSettings pending)
        {
            var fields = new Dictionary<string, object?> { ["revision"] = pending.Revision };
            if (pending.Dns != null) fields["dns_server"] = pending.Dns;
            if (pending.LogLevel != null) fields["log_level"] = pending.LogLevel;
            try
            {
                await request(pending.RequestId, "settings", "set", fields);
            }
            catch (SshCommandFailure error) when (ServerAdministration.IsDefiniteMutationRejection(error))
            {
                if (ReferenceEquals(pending, pendingServerSettings)) pendingServerSettings = null;
                throw;
            }
            if (!ReferenceEquals(pending, pendingServerSettings)) return;
            pendingServerSettings = null;
            if (pending.Dns != null) editingDnsBaseline = pending.Dns;
            if (pending.LogLevel != null) editingLogBaseline = pending.LogLevel;
            await UpdateServerDemoStatusAsync();
            _dialogService.ShowInfo($"Конфигурация применена на сервере «{DisplayName}».");
        }

        private async Task<string> ExecuteConfigCommandAsync(string command)
        {
            const string marker = "\nMIGA_CONFIG_EXIT=";
            string output = await _sshManager.ExecuteCommandAsync(command + "; result=$?; printf '\\nMIGA_CONFIG_EXIT=%s\\n' \"$result\"");
            int index = output.LastIndexOf(marker, StringComparison.Ordinal);
            if (index < 0 || output[(index + marker.Length)..].Trim() != "0")
                throw new InvalidOperationException("Команда применения серверной конфигурации завершилась с ошибкой.");
            return output[..index];
        }
        public void DisconnectSsh()
        {
            CancelSshPasswordEdit();
            try
            {
                _sshManager.Disconnect();
            }
            catch
            {
            }
            IsSshConnected = false;
            ApplyNextLogin();
            SshButtonText = "Подключиться по SSH";
            ResetRowStatus();
            ResetLifecycle();
            SetServerState(ServerState.Disconnected);
        }
    }
}
