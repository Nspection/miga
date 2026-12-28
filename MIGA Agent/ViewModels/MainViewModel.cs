using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Updater;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.IO;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Windows;

namespace MIGA_Agent.ViewModels
{
    /// <summary>
    /// Корневая модель главного окна: вкладки серверов, состояние локальной
    /// службы и запись конфига.
    /// </summary>
    public partial class MainViewModel : ObservableValidator
    {
        public Task Initialization { get; }

        private string _savedLogLevel = "none";
        private string _savedMaxProtocolVersion = "auto";

        [ObservableProperty]
        private string _maxProtocolVersion = "auto";

        private string _savedTunnelMaxMss = "1400";
        private bool _savedDnsResolverEnabled = true;
        private string _savedRoutingMode = "split";
        private string _savedFullRoutingProfileId = "";
        private ClientConfig? _appliedNetwork;

        public IReadOnlyList<string> LogLevels { get; } = new[] { "none", "error", "warning", "info", "debug" };

        [ObservableProperty]
        [NotifyDataErrorInfo]
        [Required(ErrorMessage = "Укажите MSS: целое число от 1 до 65535.")]
        [Range(1, 65535, ErrorMessage = "MSS: целое число от 1 до 65535.")]
        private string _tunnelMaxMss = "1400";

        [ObservableProperty]
        private bool _dnsResolverEnabled = true;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsFullRouting))]
        [NotifyPropertyChangedFor(nameof(CanEditRules))]
        private string _routingMode = "split";

        [ObservableProperty]
        private ServerTabViewModel? _fullRoutingServer;

        public bool IsFullRouting => RoutingMode == "full";
        public bool CanEditRules => HasSavedClientProfiles;
        private string FullRoutingProfileId => IsFullRouting ? FullRoutingServer?.ProfileId ?? "" : "";

        public bool IsDirty => MaxProtocolVersion != _savedMaxProtocolVersion || LogLevel != _savedLogLevel || TunnelMaxMss != _savedTunnelMaxMss ||
            DnsResolverEnabled != _savedDnsResolverEnabled || RoutingMode != _savedRoutingMode || FullRoutingProfileId != _savedFullRoutingProfileId || PrimaryProfileId != _savedPrimaryProfileId;

        partial void OnDnsResolverEnabledChanged(bool value) => NotifyPendingSettingsChanged();
        partial void OnRoutingModeChanged(string value) => NotifyClientSettingsChanged();
        partial void OnFullRoutingServerChanged(ServerTabViewModel? value) => NotifyClientSettingsChanged();

        partial void OnLogLevelChanged(string value)
        {
            NotifyPendingSettingsChanged();
            if (!_restoringEdits) LogLevelSaveTask = SaveLogLevelImmediatelyAsync(value);
        }
        partial void OnMaxProtocolVersionChanged(string value) => NotifyPendingSettingsChanged();
        partial void OnTunnelMaxMssChanged(string value) => NotifyPendingSettingsChanged();

        private void NotifyClientSettingsChanged()
        {
            HomeSelectionChanged();
            OnPropertyChanged(nameof(IsDirty));
            RaisePendingStateChanged();
        }

        private void NotifyPendingSettingsChanged()
        {
            UpdatePendingEdits();
            OnPropertyChanged(nameof(IsDirty));
        }

        private const string BaseWindowTitle = "MIGA";

        private readonly ILocalServiceManager _localService;
        private readonly IClientConfigService _configService;
        private readonly IDialogService _dialogService;

        private readonly UpdateOptions? _updateOptions;

        public MainViewModel(
            ILocalServiceManager localService,
            IClientConfigService configService,
            IDialogService dialogService, IClientProfileAccess? profileAccess = null, UpdateCoordinator? updates = null)
        {
            _updateOptions = updates?.Options;
            _localService = localService;
            _configService = configService;
            _dialogService = dialogService;
            _profileAccess = profileAccess ?? new ClientProfileAccess();

            Servers = new ObservableCollection<ServerTabViewModel>();

            Servers.CollectionChanged += OnServersCollectionChanged;

            Initialization = Application.Current.Dispatcher.InvokeAsync(LoadInitialDataAsync).Task.Unwrap();
            // Catalog receipts stay local until device identifier sharing is explicitly enabled.
        }

        // ========== Публичные свойства ==========

        /// <summary>Вкладки серверов (одна вкладка — один сервер).</summary>
        public ObservableCollection<ServerTabViewModel> Servers { get; }

        [ObservableProperty]
        private ServerTabViewModel? _selectedServer;

        /// <summary>Глобальный уровень логирования клиента.</summary>
        [ObservableProperty]
        private string _logLevel = "none";

        [ObservableProperty]
        private string _serviceStatus = "Неизвестно";

        [ObservableProperty]
        private string _windowsServiceText = "";

        /// <summary>Есть несохранённые изменения хотя бы на одной вкладке.</summary>
        public bool HasUnsavedChanges => HasPendingVpnChanges;

        /// <summary>Заголовок окна с индикатором несохранённых изменений.</summary>
        public string WindowTitle =>
            HasPendingVpnChanges ? BaseWindowTitle + " (изменено)" : BaseWindowTitle;

        // ========== Команды ==========

        [RelayCommand(CanExecute = nameof(CanRefreshServiceStatus))]
        private async Task RefreshServiceStatus() => await UpdateServiceStatusAsync();

        private bool _serviceTransitionInProgress;
        private bool _cleanupPending;
        private bool CanRefreshServiceStatus() => !_serviceTransitionInProgress;

        [RelayCommand(CanExecute = nameof(CanStartLocalService))]
        private async Task StartLocalService() => await StartLocalServiceAsync();
        private bool CanStartLocalService() => !_serviceTransitionInProgress && ServiceStatus == "Остановлена" && ServiceStartBlockReason == null;

        [RelayCommand(CanExecute = nameof(CanStopLocalService))]
        private async Task StopLocalService() => await StopLocalServiceAsync();
        private bool CanStopLocalService() => !_serviceTransitionInProgress && (ServiceStatus == "Работает" || _cleanupPending);

        [RelayCommand(CanExecute = nameof(CanApplyConfiguration))]
        private async Task ApplyConfiguration() => await ApplyConfigurationAsync();

        private bool CanApplyConfiguration() => CanInteractWithConfiguration && !_serviceTransitionInProgress &&
            (!(HasClientEdits || _exchangeNeedsReload || ReconnectRequired) || _windowsService.Matches(false) || _localState is ServiceControllerStatus.Running or ServiceControllerStatus.Stopped) &&
            Servers.All(server => !server.IsBusy) && HasPreparedChanges;

        [RelayCommand]
        private void AddServer()
        {
            var tab = CreateServerTab();
            Servers.Add(tab);
            SelectedServer = tab;

            // Новый сервер ещё не записан в конфигурационный файл
            tab.IsDirty = true;
        }

        // ========== Инициализация ==========

        private async Task LoadInitialDataAsync()
        {
            try
            {
                _appliedNetwork = NetworkAppliedState.Load(_configService.ConfigFilePath);
                var snapshot = await _configService.ReadSnapshotAsync();
                ShowClientConfig(LoadRoutingDraft(snapshot.Config) ?? snapshot.Config, snapshot.Config);
                _legacyAdministrationProfiles = LegacyAdministrationProfiles.Load(_configService.ConfigFilePath, snapshot);
                await RecoverAccessJournalAsync();
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("не установлена"))
            {
                _dialogService.ShowError(ex.Message);
                Application.Current.Shutdown();
                return;
            }
            catch (Exception ex)
            {
                _dialogService.ShowError($"Ошибка инициализации: {ex.Message}");
                Application.Current.Shutdown();
                return;
            }
            await UpdateServiceStatusAsync();
            if (_localState == ServiceControllerStatus.Running)
            {
                await RefreshAppliedNetworkFromReceiptAsync();
                _runningRoutingMode = await _localService.ReadAppliedRoutingModeAsync(_configService.ConfigFilePath);
                NotifyHomeStatus();
                await RefreshHomeSessionAsync();
            }
            RaisePendingStateChanged();
        }

        private async Task RefreshAppliedNetworkFromReceiptAsync()
        {
            try
            {
                var snapshot = await _configService.ReadSnapshotAsync();
                if (snapshot.Revision is { } revision &&
                    await _localService.HasAppliedConfigurationAsync(_configService.ConfigFilePath, revision))
                {
                    _confirmedRoutingSnapshot = snapshot;
                    // Even the first overlap needs the running routes as a baseline.
                    // Opening an unrelated profile must not create a pending-edits file.
                    if (snapshot.Config.Choices == null && _appliedNetwork?.Choices == null)
                        _confirmedRoutingAtOpen = snapshot.Config;
                    else
                        RecordAppliedNetwork(snapshot.Config);
                }
                else if ((await ReadDeferredRoutingBaselineAsync(snapshot)).Confirmed is { } baseline)
                {
                    _confirmedRoutingSnapshot = baseline;
                    _confirmedRoutingAtOpen = baseline.Config;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
            {
                System.Diagnostics.Trace.TraceWarning("Could not read the applied network receipt: {0}", error.Message);
            }
        }

        private void ShowClientConfig(ClientConfig config, ClientConfig? persisted = null, bool offerSplit = false)
        {
            _restoringEdits = true;
            ClearManualOverrides();
            _effectiveConfig = null;
            foreach (var tab in Servers) UnhookTabHandlers(tab);
            Servers.Clear();
            RestoreRoutingLibrary(config);

            CatalogImports.Discard();
            RuleLists = [.. config.RuleLists];
            _pendingPackageRouting = config.PendingPackageRouting;
            LogLevel = config.LogLevel;
            MaxProtocolVersion = config.MaxProtocolVersion;
            TunnelMaxMss = config.TunnelMaxMss.ToString();

            foreach (var entry in config.Servers)
            {
                var tab = CreateServerTab();
                tab.LoadFrom(entry);
                Servers.Add(tab);
            }

            // Минимум одна вкладка всегда должна существовать
            if (Servers.Count == 0)
                Servers.Add(CreateServerTab());

            SelectedServer = Servers.FirstOrDefault();
            DnsResolverEnabled = config.DnsResolverEnabled;
            RoutingMode = config.RoutingMode;
            FullRoutingServer = Servers.FirstOrDefault(tab => tab.CanUseForFullRouting && tab.ProfileId == config.FullRoutingProfileId);
            SplitPrimaryServer = Servers.FirstOrDefault(tab => tab.CanUseForFullRouting && tab.ProfileId == config.PrimaryProfileId);
            _restoringEdits = false;
            AcceptActiveConfig(persisted ?? config);
            RefreshEditedRouting(offerSplit);
            UpdatePendingEdits();

            // Подсветка пересечений, сохранённых в конфиге ранее
            RecalculateConflicts();
        }

        // ========== Фабрика вкладок ==========

        private ServerTabViewModel CreateServerTab()
        {
            var tab = new ServerTabViewModel(
                _localService,
                _dialogService,
                StageInvitationForTabAsync, RefreshControlPortsForImportAsync, ApplyControlPortUpdateAccessAsync);

            HookTabHandlers(tab);
            return tab;
        }

        private void HookTabHandlers(ServerTabViewModel tab)
        {
            tab.CheckEnable = CanEnableRoutes;
            tab.CheckDisable = CanDisableRoutes;
            tab.RemoveRequested += OnTabRemoveRequested;
            tab.PropertyChanged += OnTabPropertyChanged;
            tab.RedirectProcesses.CollectionChanged += OnTabItemsChanged;
            tab.RedirectIps.CollectionChanged += OnTabItemsChanged;
            tab.RedirectDomains.CollectionChanged += OnTabItemsChanged;
        }

        private void UnhookTabHandlers(ServerTabViewModel tab)
        {
            _ruleComparisons.Remove(tab);
            tab.CheckEnable = null;
            tab.CheckDisable = null;
            tab.RemoveRequested -= OnTabRemoveRequested;
            tab.PropertyChanged -= OnTabPropertyChanged;
            tab.RedirectProcesses.CollectionChanged -= OnTabItemsChanged;
            tab.RedirectIps.CollectionChanged -= OnTabItemsChanged;
            tab.RedirectDomains.CollectionChanged -= OnTabItemsChanged;
        }

        private void OnServersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _routingOverviewPlan = null;
            if (FullRoutingServer != null && !Servers.Contains(FullRoutingServer))
                FullRoutingServer = null;
            if (SplitPrimaryServer != null && !Servers.Contains(SplitPrimaryServer)) SplitPrimaryServer = HomeProfiles.FirstOrDefault();
            if (!_restoringEdits && !_editingRoutingBatch) RefreshEditedRouting(offerSplit: false);
            HomeProfilesChanged();
            RaisePendingStateChanged();
        }

        private void OnTabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (ServerTabViewModel.IsConfigurationProperty(e.PropertyName) || e.PropertyName == nameof(ServerTabViewModel.CanUseForFullRouting))
                _routingOverviewPlan = null;
            if (e.PropertyName == nameof(ServerTabViewModel.CanUseForFullRouting))
            {
                if (!_restoringEdits && !_editingRoutingBatch) RefreshEditedRouting(offerSplit: false);
                HomeProfilesChanged();
            }
            if (e.PropertyName == nameof(ServerTabViewModel.IsBusy)) NotifyHomeStatus();
            if (e.PropertyName == nameof(ServerTabViewModel.IsDirty) || ServerTabViewModel.IsConfigurationProperty(e.PropertyName))
            {
                RaisePendingStateChanged();
            }
            if (ServerTabViewModel.IsConfigurationProperty(e.PropertyName))
                NotifyHomeStatus();
            if (e.PropertyName == nameof(ServerTabViewModel.Enabled))
                RecalculateConflicts();
            if (ReferenceEquals(sender, FullRoutingServer) && e.PropertyName == nameof(ServerTabViewModel.ProfileId))
                NotifyClientSettingsChanged();
        }

        private bool _editingRoutingBatch;

        private void OnTabItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_editingRoutingBatch || _restoringEdits) return;
            RecalculateConflicts();
            RefreshEditedRouting(offerSplit: true);
            UpdatePendingEdits();
        }

        /// <summary>Кнопка "Удалить сервер" на вкладке.</summary>
        private void OnTabRemoveRequested(object? sender, EventArgs e)
        {
            if (sender is not ServerTabViewModel tab)
                return;

            if (Servers.Count <= 1)
            {
                _dialogService.ShowWarning("Должен остаться хотя бы один сервер.");
                return;
            }

            if (BlockMirrorRemoval(tab, CaptureClientConfig(validateMss: false))) return;
            if (!_dialogService.ShowYesNo(
                    $"Удалить сервер «{tab.DisplayName}»?\n\nНастройки будут удалены из конфигурации при следующем применении.",
                    "Удаление сервера"))
            {
                return;
            }

            DiscardProfileTab(tab);
            DropUnusedPendingInvitations();

            // Удаление сервера меняет состав конфигурации — помечаем как несохранённое
            foreach (var t in Servers.ToList())
                t.IsDirty = true;
            NotifyHomeStatus();
        }

        // ========== Конфигурация ==========

        private async Task StageInvitationForTabAsync(ServerTabViewModel tab, string value)
        {
            var invitation = ProtocolInvitation.Parse(value);
            invitation.EnsureTransferable();
            if (invitation.RequiresClaim)
            {
                if (!_dialogService.ShowYesNo($"Привязать одноразовое приглашение администратора {invitation.Host} к этому устройству? Прежний доступ в профиле будет заменён, маршруты сохранятся.", "Приглашение администратора"))
                    throw new OperationCanceledException("Импорт отменён.");
                value = await AdminInvitationClaim.BindAsync(value, _configService.ConfigFilePath);
                invitation = ProtocolInvitation.Parse(value);
            }
            if (!CanInteractWithConfiguration || ApplyConfigurationCommand.IsRunning || _serviceTransitionInProgress)
                throw new InvalidOperationException("Дождитесь завершения текущей операции и повторите импорт.");
            // Confirmation completes the access: the credential and its profile link are
            // written durably now; the network delta (address/ports/activity) stays in draft.
            await StageInvitationForTabDurablyAsync(tab, invitation, value);
            _pendingPortUpdates.Remove(tab.ProfileId ?? "");
            RefreshEditedRouting(offerSplit: false);
            UpdatePendingEdits();
        }

        private void EnsureProfilesCanBeSaved()
        {
            var unconfigured = Servers.FirstOrDefault(tab => !tab.CanShareProfile &&
                (!string.IsNullOrWhiteSpace(tab.ConnectionName) || tab.RedirectProcesses.Count > 0 ||
                    tab.RedirectIps.Count > 0 || tab.RedirectDomains.Count > 0));
            if (unconfigured == null) return;
            SelectedServer = unconfigured;
            throw new InvalidOperationException($"Для сохранения вкладки «{unconfigured.DisplayName}» добавьте приглашение.");
        }

        private ClientConfig CaptureClientConfig(bool validateMss = true, bool includeRules = true)
        {
            var config = new ClientConfig
            {
                LogLevel = LogLevel,
                MaxProtocolVersion = validateMss ? MaxProtocolVersion : _effectiveConfig?.MaxProtocolVersion ?? "auto",
                TunnelMaxMss = validateMss ? int.Parse(TunnelMaxMss) : _effectiveConfig?.TunnelMaxMss ?? 1400,
                DnsResolverEnabled = DnsResolverEnabled,
                RoutingMode = RoutingMode,
                FullRoutingProfileId = FullRoutingProfileId,
                PrimaryProfileId = PrimaryProfileId,
                RuleLists = includeRules ? [.. RuleLists] : [],
                Servers = SavedClientProfiles.Select(tab => tab.ToServerEntry(includeRules)).ToList()
            };
            if (_pendingPackageRouting is { } pending && config.Servers.Any(tab => tab.SharedId == pending.Primary))
                config.PendingPackageRouting = pending;
            CaptureRoutingLibrary(config, includeRules);
            return config;
        }

        /// <summary>
        /// Подтверждение закрытия окна при наличии несохранённых изменений.
        /// Возвращает true, если окно можно закрывать.
        /// </summary>
        public async Task<bool> ConfirmClosingAsync()
        {
            var decision = _dialogService.ShowUnsavedChangesDialog(
                "Есть неприменённые изменения работы VPN.\nСохранить их без перезапуска VPN перед закрытием?",
                "Закрыть MIGA?");

            switch (decision)
            {
                case UnsavedChangesDecision.Save:
                    _applyingConfiguration = true;
                    NotifyHomeStatus();
                    try
                    {
                        return await CommitSettingsAsync(saveOnly: true);
                    }
                    catch (Exception error)
                    {
                        _dialogService.ShowError($"Не удалось сохранить конфигурацию: {error.Message}");
                        return false;
                    }
                    finally
                    {
                        _applyingConfiguration = false;
                        NotifyHomeStatus();
                    }

                case UnsavedChangesDecision.Discard:
                    DiscardNetworkDraft();
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>
        /// Применение всей конфигурации: проверка пересечений, сохранение,
        /// перезапуск службы.
        /// </summary>
        private async Task ApplyConfigurationAsync() => await SaveAndApplyConfigurationAsync();

        internal async Task<bool> SaveAndApplyConfigurationAsync(bool reportRoutingErrors = true,
            IReadOnlyDictionary<string, List<RulePlan.Fallback>>? shownFallbacks = null)
        {
            if (!CanInteractWithConfiguration || _serviceTransitionInProgress || Servers.Any(server => server.IsBusy)) return false;
            _applyingConfiguration = true;
            ApplyPreparedError = "";
            NotifyHomeStatus();
        try { return await CommitSettingsAsync(reportRoutingErrors: reportRoutingErrors, shownFallbacks: shownFallbacks); }
            catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
            {
                ApplyPreparedError = error.Message;
                if (reportRoutingErrors) _dialogService.ShowError(error.Message, "Применение изменений");
                return false;
            }
            finally
            {
                _applyingConfiguration = false;
                NotifyHomeStatus();
                await RefreshHomeAsync();
            }
        }

        private bool ValidateClientSettings()
        {
            ValidateAllProperties();
            if (HasErrors)
            {
                _dialogService.ShowError("MSS должен быть целым числом от 1 до 65535.");
                return false;
            }
            var routingError = FullRoutingValidationError();
            if (routingError == null) return true;
            _dialogService.ShowError(routingError);
            return false;
        }

        private string? FullRoutingValidationError()
        {
            if (!IsFullRouting) return null;
            if (FullRoutingServer?.CanUseForFullRouting != true)
                return "Выберите включённое подключение с приглашением для полного перенаправления.";
            if (Servers.Any(server => server.Enabled && server.RequiresInvitation))
                return "Добавьте приглашения для включённых подключений, перенесённых из старой конфигурации, или отключите эти подключения.";
            if (Servers.Count(server => server.Enabled && server.ProfileId == FullRoutingProfileId) != 1)
                return "Выбранное приглашение используется в нескольких подключениях. Удалите дубликаты.";
            return null;
        }

        // ========== Проверка пересечений ==========

        private static string KindName(RedirectKind kind) => kind switch
        {
            RedirectKind.Process => "Процесс",
            RedirectKind.Ip => "IP",
            _ => "Домен"
        };

        private static ObservableCollection<RedirectItemViewModel> ItemsOf(ServerTabViewModel tab, RedirectKind kind) => kind switch
        {
            RedirectKind.Process => tab.RedirectProcesses,
            RedirectKind.Ip => tab.RedirectIps,
            _ => tab.RedirectDomains
        };

        /// <summary>
        /// Пересчитывает признак пересечения и подсказку для каждого элемента перенаправления.
        /// Пересечение — значение встречается минимум у двух серверов.
        /// </summary>
        private void RecalculateConflicts()
        {
            _routingOverviewPlan = null;
            var tabs = Servers.ToList();

            foreach (var tab in tabs)
            {
                foreach (var item in tab.RedirectProcesses.Concat(tab.RedirectIps).Concat(tab.RedirectDomains))
                {
                    item.IsConflicting = false;
                    item.ConflictTooltip = string.Empty;
                }
            }

            var enabledTabs = tabs.Where(tab => tab.Enabled && (!UsingRoutingLibrary || tab.RuleBinding.Manual)).ToList();
            RecalculateCategory(RedirectKind.Process, enabledTabs);
            RecalculateCategory(RedirectKind.Ip, enabledTabs);
            RecalculateCategory(RedirectKind.Domain, enabledTabs);
        }

        private void RecalculateCategory(RedirectKind kind, List<ServerTabViewModel> tabs)
        {
            var map = new Dictionary<string, List<(ServerTabViewModel Tab, RedirectItemViewModel Item)>>(StringComparer.OrdinalIgnoreCase);

            foreach (var tab in tabs)
            {
                foreach (var item in ItemsOf(tab, kind))
                {
                    if (!map.TryGetValue(item.Value, out var list))
                        map[item.Value] = list = new List<(ServerTabViewModel, RedirectItemViewModel)>();
                    list.Add((tab, item));
                }
            }

            foreach (var (value, owners) in map)
            {
                if (owners.Count < 2)
                    continue;

                foreach (var (tab, item) in owners)
                {
                    var others = owners
                        .Where(o => o.Tab != tab)
                        .Select(o => o.Tab.DisplayName)
                        .Distinct()
                        .ToList();
                    if (others.Count == 0)
                        continue;

                    item.IsConflicting = true;
                    item.ConflictTooltip =
                        $"Пересечение: {KindName(kind)} «{item.Value}» также используется на серверах: {string.Join(", ", others)}";
                }
            }
        }

        /// <summary>Список проблем пересечений для показа перед записью конфига.</summary>
        private List<string> GetConflictIssues()
        {
            var issues = new List<string>();
            if (IsFullRouting) return issues;
            issues.AddRange(GetCategoryIssues(RedirectKind.Process));
            issues.AddRange(GetCategoryIssues(RedirectKind.Ip));
            issues.AddRange(GetCategoryIssues(RedirectKind.Domain));
            return issues;
        }

        private IEnumerable<string> GetCategoryIssues(RedirectKind kind)
        {
            var map = new Dictionary<string, List<ServerTabViewModel>>(StringComparer.OrdinalIgnoreCase);

            foreach (var tab in Servers.Where(tab => tab.Enabled))
            {
                foreach (var item in ItemsOf(tab, kind))
                {
                    if (!map.TryGetValue(item.Value, out var list))
                        map[item.Value] = list = new List<ServerTabViewModel>();
                    if (!list.Contains(tab))
                        list.Add(tab);
                }
            }

            foreach (var (value, tabs) in map.Where(kv => kv.Value.Count > 1))
            {
                yield return $"{KindName(kind)} \"{value}\" назначен нескольким серверам: {string.Join(", ", tabs.Select(tab => tab.DisplayName))}";
            }
        }

        // ========== Локальная служба ==========

        private long _serviceStatusRequest;

        private async Task UpdateServiceStatusAsync(bool reportError = true)
        {
            var request = ++_serviceStatusRequest;
            bool windowsRead = false;
            try
            {
                if (_localService is LocalServiceManager manager)
                {
                    var windows = await Task.Run(() => WindowsServiceControl.Read(manager));
                    if (request != _serviceStatusRequest) return;
                    WindowsServiceText = windows.Status switch
                    {
                        ServiceControllerStatus.Running => "Служба MigaClient работает",
                        ServiceControllerStatus.Stopped => "Служба MigaClient остановлена",
                        ServiceControllerStatus.StartPending => "Служба MigaClient запускается",
                        ServiceControllerStatus.StopPending => "Служба MigaClient останавливается",
                        null => "Служба MigaClient не установлена",
                        _ => "Служба MigaClient недоступна"
                    };
                    PublishWindowsService(windows);
                    windowsRead = true;
                }
                var (status, cleanupPending) = _localService is LocalServiceManager && !_windowsService.Running
                    ? ((ServiceControllerStatus?)null, false) : await Task.Run(_localService.GetTunnelState);
                if (request != _serviceStatusRequest) return;
                _cleanupPending = cleanupPending;
                _localState = status;
                if (_localState != ServiceControllerStatus.Running) ResetHomeSessionStatus();
                ServiceStatus = _windowsService.Matches(false) ? "Служба отключена" : _cleanupPending ? "Ошибка" : status switch
                {
                    System.ServiceProcess.ServiceControllerStatus.Running => "Работает",
                    System.ServiceProcess.ServiceControllerStatus.Stopped => "Остановлена",
                    System.ServiceProcess.ServiceControllerStatus.StartPending => "Запускается…",
                    System.ServiceProcess.ServiceControllerStatus.StopPending => "Останавливается…",
                    System.ServiceProcess.ServiceControllerStatus.Paused => "Приостановлена",
                    System.ServiceProcess.ServiceControllerStatus.PausePending => "Приостановка…",
                    System.ServiceProcess.ServiceControllerStatus.ContinuePending => "Возобновляется…",
                    null => "Не найдена",
                    _ => "Неизвестно"
                };
            }
            catch (Exception ex)
            {
                if (request != _serviceStatusRequest) return;
                if (!windowsRead && _localService is LocalServiceManager)
                {
                    WindowsServiceText = "Состояние MigaClient неизвестно";
                    PublishWindowsService(default);
                }
                _localState = null;
                _cleanupPending = false;
                ResetHomeSessionStatus();
                ServiceStatus = "Ошибка";
                if (reportError) _dialogService.ShowError($"Не удалось получить статус локальной службы: {ex.Message}");
            }

            NotifyHomeStatus();
            // Обновляем состояние кнопок "Запустить"/"Остановить"
            (StartLocalServiceCommand as IAsyncRelayCommand)?.NotifyCanExecuteChanged();
            (StopLocalServiceCommand as IAsyncRelayCommand)?.NotifyCanExecuteChanged();
        }

        internal bool IsBusyForUpdate => !Initialization.IsCompletedSuccessfully || !CanInteractWithConfiguration ||
            _serviceTransitionInProgress || ApplyConfigurationCommand.IsRunning || Servers.Any(server => server.IsBusy);

        private string? ServiceStartBlockReason =>
            _updateOptions == null ? null : UpdateRecovery.ServiceStartBlockReason(_updateOptions);

        private Task<bool> StartLocalServiceAsync(string? revision = null)
        {
            if (ServiceStartBlockReason is { } reason)
            {
                _dialogService.ShowError(reason, "Подключение");
                return Task.FromResult(false);
            }
            return ChangeServiceStateAsync(_localService.Start, ServiceControllerStatus.Running,
                "Запускается…", "Туннель запущен", "Ошибка запуска туннеля", revision);
        }

        private Task<bool> StopLocalServiceAsync() => ChangeServiceStateAsync(
            _cleanupPending ? _localService.RetryCleanup : _localService.Stop, System.ServiceProcess.ServiceControllerStatus.Stopped,
            "Останавливается…", "Туннель остановлен", "Ошибка остановки туннеля");

        private async Task<bool> ChangeServiceStateAsync(Action operation,
            System.ServiceProcess.ServiceControllerStatus expectedState, string pending, string success, string failure,
            string? revision = null)
        {
            if (_serviceTransitionInProgress) return false;
            _serviceTransitionInProgress = true;
            ++_serviceStatusRequest;
            ResetHomeSessionStatus();
            ServiceStatus = pending;
            RefreshServiceStatusCommand.NotifyCanExecuteChanged();
            StartLocalServiceCommand.NotifyCanExecuteChanged();
            StopLocalServiceCommand.NotifyCanExecuteChanged();

            string? error = null;
            bool revisionUnconfirmed = false;
            try
            {
                await Task.Run(operation);
                if (revision != null && !await _localService.HasAppliedConfigurationAsync(_configService.ConfigFilePath, revision))
                {
                    revisionUnconfirmed = true;
                    throw new InvalidOperationException("Локальная служба не подтвердила загруженную конфигурацию.");
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                await UpdateServiceStatusAsync();
                if (revisionUnconfirmed && _localState == System.ServiceProcess.ServiceControllerStatus.Running)
                    _exchangeNeedsReload = true;
                _serviceTransitionInProgress = false;
                NotifyHomeStatus();
                RefreshServiceStatusCommand.NotifyCanExecuteChanged();
                StartLocalServiceCommand.NotifyCanExecuteChanged();
                StopLocalServiceCommand.NotifyCanExecuteChanged();
            }
            if (error == null && _localState != expectedState)
                error = "Туннель не остался в ожидаемом состоянии.";
            if (error == null && expectedState == ServiceControllerStatus.Running)
            {
                // F2: a successful Start/apply confirms the persisted config as the new applied
                // network (with names) and clears the applied-lag for the confirmed projection.
                try
                {
                    var loaded = await _configService.ReadSnapshotAsync();
                    if (loaded.Revision is { } loadedRevision && (loadedRevision == revision || revision == null &&
                        await _localService.HasAppliedConfigurationAsync(_configService.ConfigFilePath, loadedRevision)))
                    {
                        _confirmedRoutingSnapshot = loaded;
                        RecordAppliedNetwork(loaded.Config);
                    }
                    RaisePendingStateChanged();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _dialogService.ShowWarning("Туннель запущен, но не удалось сохранить сведения о применённой конфигурации: " + ex.Message,
                        "Применённая конфигурация");
                }
            }
            if (error == null) _dialogService.ShowInfo(success);
            else _dialogService.ShowError(error, failure);
            return error == null;
        }

        private void RecordAppliedNetwork(ClientConfig config)
        {
            _confirmedRoutingAtOpen = null;
            _appliedNetwork = CloneConfig(config);
            _appliedNetwork.WorkingRoutes = config.WorkingRoutes;
            _appliedNetwork.WorkingDomainBlocks = config.WorkingDomainBlocks;
            NetworkAppliedState.Save(_configService.ConfigFilePath, _appliedNetwork);
        }

        private async Task<bool> ReloadLocalServiceAsync(bool quietWhenStopped = false, string? expectedRevision = null, bool reportOutcome = true)
        {
            try
            {
                if (await Task.Run(() => _localService.GetStatus()) != System.ServiceProcess.ServiceControllerStatus.Running)
                {
                    if (!quietWhenStopped && reportOutcome) _dialogService.ShowInfo("Конфигурация сохранена и будет прочитана при запуске туннеля.");
                    return false;
                }

                if (expectedRevision != null)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await _localService.ReloadAndWaitForAppliedConfigurationAsync(_configService.ConfigFilePath, expectedRevision, timeout.Token);
                    if (reportOutcome) _dialogService.ShowInfo("Локальная служба применила конфигурацию.");
                }
                else
                {
                    await Task.Run(() => _localService.ReloadConfig());
                    if (reportOutcome) _dialogService.ShowInfo("Локальной службе отправлен запрос на применение конфигурации.");
                }
                return true;
            }
            catch (OperationCanceledException)
            {
                if (reportOutcome) _dialogService.ShowWarning("Настройки сохранены. Локальная служба пока не подтвердила их применение. Можно повторить применение.");
                return false;
            }
            catch (Exception ex)
            {
                if (reportOutcome) _dialogService.ShowError($"Не удалось применить конфигурацию: {ex.Message}");
                return false;
            }
        }
    }
}
