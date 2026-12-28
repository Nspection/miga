using CommunityToolkit.Mvvm.ComponentModel;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent;

internal sealed record AdminCardProfile(ServerTabViewModel Profile, string Id, string Fingerprint, string ClientId, string Host);

internal sealed class ServerAdministrationCard : ObservableObject
{
    private ManagedServerViewModel? ssh;
    private IReadOnlyList<ManagedServerViewModel> sshRecords = [];
    private IReadOnlyList<AdminCardProfile> profiles = [];
    private const string NoProfiles = "Сохранённых VPN-профилей нет.";
    private string vpnStatus = NoProfiles;
    private ServerAdministrationCard? vpnAtSameHost;
    private AdminCardProfile? confirmedVpn;
    private ServerAdminChannel? confirmedSsh;
    private ServerAdminChannel? vpnFeatures;
    private ServerAdminChannel? directFeatures;
    private ServerAdminChannel? ActiveFeatures => HasConfirmedSsh ? confirmedSsh :
        IsDirectConnected ? directFeatures : HasConfirmedVpn ? vpnFeatures : null;
    public bool ShowSiteStatus => !HasConfirmedSsh && ActiveFeatures?.Supports("site_status") == true;
    public bool CanRemoveByInvitation => !HasConfirmedSsh && ActiveFeatures?.Supports("removal_preview") == true &&
        ActiveFeatures.Supports("removal_receipt");
    public bool ShowRemovalPlan => !HasConfirmedSsh && !CanRemoveByInvitation && ActiveFeatures?.Supports("removal_preview") == true;
    public bool ShowRestart => ActiveFeatures?.Supports("server_restart") == true;
    private bool editingOwner;
    public bool EditingOwner
    {
        get => editingOwner;
        internal set { if (SetProperty(ref editingOwner, value)) NotifyFeatures(); }
    }
    private bool timedOut;
    internal bool TimedOut
    {
        get => timedOut;
        set { if (SetProperty(ref timedOut, value)) NotifyFeatures(); }
    }
    public bool ShowDashboard => !TimedOut && !EditingOwner && ShowOperations && ActiveFeatures?.Supports("management") == true;
    public bool ShowDisconnected => SavedCard && !EditingOwner && !ShowDashboard &&
        SshActionServer?.IsSshConnected != true && !ShowOperations;
    public bool ShowInstallation => !TimedOut && SavedCard && !EditingOwner && !ShowDashboard && SshActionServer?.CanInstallFromSsh == true;
    public bool ShowHeader => SavedCard && !EditingOwner;
    public bool ShowFallbackSite => !ShowDashboard && SshActionServer?.ShowVpsActions == true;
    public bool ShowFallbackTools => !TimedOut && !ShowDashboard && ShowOperations;
    public bool OfferRemoval => CanRemoveViaSsh || CanRemoveByInvitation || ShowRemovalPlan;

    internal string UnavailableCommand(string? feature)
    {
        if (BlockedByKeyChange) return ConnectionHint;
        if (SshActionServer?.RightsDenied == true)
            return "Не хватает прав управления. Проверьте реквизиты SSH владельца.";
        if (TimedOut) return "VPS временно недоступен. Повторите проверку.";
        if (feature != null && ActiveFeatures is { } channel && !channel.Supports(feature) &&
            (feature == "management" ? ConfirmsMissingManagement(channel.Capabilities) : channel.Supports("management")))
            return "Эта команда не поддерживается сервером.";
        if (ShowDisconnected)
            return HasProfile ? VpnStatus + " Проверьте состояние доступа в карточке VPS." :
                "Для управления подключитесь по SSH или импортируйте приглашение.";
        return "Проверяем возможности VPS. Если команда недоступна, повторите проверку.";
    }

    internal enum ActionKind { Retry, Recover, Start, Credentials, Update }

    internal ActionKind Action => TimedOut ? ActionKind.Retry : BlockedByKeyChange ? ActionKind.Credentials :
        SshActionServer switch
        {
            { RightsDenied: true } => ActionKind.Credentials,
            { RequiresRecovery: true } => ActionKind.Recover,
            { RequiresStart: true } => ActionKind.Start,
            { HasUpdate: true } when HasConfirmedSsh && confirmedSsh!.SshServiceActive == true &&
                ReferenceEquals(confirmedSsh.Ssh, SshActionServer) &&
                ConfirmsMissingManagement(confirmedSsh.Capabilities) => ActionKind.Update,
            _ => ActionKind.Retry
        };

    // Empty fallback replies from old command wrappers and transport failures are inconclusive.
    internal static bool ConfirmsMissingManagement(System.Text.Json.JsonElement capabilities)
    {
        if (capabilities.TryGetProperty("management", out var management))
            return management.ValueKind == System.Text.Json.JsonValueKind.False ||
                management.ValueKind == System.Text.Json.JsonValueKind.Number && management.TryGetInt32(out int value) && value == 0;
        return capabilities.TryGetProperty("add_request_id", out var add) && add.ValueKind == System.Text.Json.JsonValueKind.True;
    }

    public bool OfferNextAction => !ShowDashboard && !ShowInstallation && Action is not (ActionKind.Start or ActionKind.Update);
    public string NextAction => Action switch
    {
        ActionKind.Recover => "Восстановить управление",
        ActionKind.Start => "Запустить службу",
        ActionKind.Update => "Обновить службу",
        ActionKind.Credentials => "Изменить реквизиты SSH",
        _ => "Повторить"
    };
    public string Situation => TimedOut ? "" : ShowDashboard ? ServiceStatus : ShowInstallation ? "" : Action switch
    {
        ActionKind.Recover => $"{SshActionServer?.ServerDemoStatus}. Подтвердите привязку владельца через SSH.",
        ActionKind.Start => "Служба остановлена.",
        ActionKind.Update => "Эта служба не поддерживает управление. Доступно обновление из комплекта MIGA.",
        ActionKind.Credentials => BlockedByKeyChange ? ConnectionHint : "Недостаточно прав. Проверьте реквизиты владельца.",
        _ when HasConfirmedSsh && ConfirmsMissingManagement(confirmedSsh!.Capabilities) =>
            "Расширенные команды управления недоступны. Проверьте доступные действия в разделах карточки.",
        _ => HasProfile && !HasConfirmedSsh ? VpnStatus :
            SshActionServer?.IsSshConnected == true ? "Не удалось подтвердить доступ к службе. Повторите проверку." :
            "Для входа укажите реквизиты SSH или импортируйте приглашение."
    };
    public bool OfferImport => ShowDisconnected && !HasProfile && !BlockedByKeyChange;
    public string ConnectionHint => BlockedByKeyChange ? "Сверьте отпечаток в разделе «SSH владельца»." :
        HasProfile ? VpnStatus : string.Empty;
    public bool CanShareHidden => profiles.Any(row => row.Profile.HiddenFromRoutes && !row.Profile.LocalAdminOnly);
    public bool CanShareVpn => profiles.Any(row => !row.Profile.LocalAdminOnly);
    public bool ShowEditor => !ShowHeader;
    public bool HasProfile => Profiles.Count != 0;
    public bool HasRouteProfile => Profiles.Any(row => !row.Profile.HiddenFromRoutes);
    internal bool OtherVpnAccess { get; set; }
    internal bool ProfileLookupFailed { get; set; }
    public bool ShowLookupFailure => !BlockedByKeyChange && (ShowDashboard || HasConfirmedSsh) &&
        (ProfileLookupFailed || Ssh?.QuickLookupFailed == true && !HasProfile);
    public bool CanConnectDevice => !BlockedByKeyChange && !ProfileLookupFailed && !OtherVpnAccess && !HasRouteProfile &&
        (HasProfile ? (ShowDashboard || HasConfirmedSsh) && HasHiddenRouteProfiles : Ssh?.ShowConnectThisDevice == true);
    public bool CanUnlinkInvitation => HasIdentity && HasProfile && SshRecords.Any(server => !server.IsDraft && server.CardFingerprint == Fingerprint) && !BlockedByKeyChange;
    public bool CanRemoveViaSsh => HasConfirmedSsh && SshActionServer is { ShowVpsActions: true };
    internal ServerUpdateJob VpnUpdate { get; } = new();
    internal ServerUpdateJob SiteUpdate { get; } = new();
    public bool CanUpdateViaInvitation => !HasConfirmedSsh && ActiveFeatures?.Supports("vpn_update") == true;
    public bool CanTransferSite => !HasConfirmedSsh && ActiveFeatures?.Supports("site_transfer") == true;
    internal ManagedServerViewModel? SiteSsh => SshActionServer is { RightsDenied: false, ShowVpsActions: true } server ? server : null;
    public bool SiteAvailable => !TimedOut && !BlockedByKeyChange && (SiteSsh != null || CanTransferSite || ShowSiteStatus);
    public string SiteUnavailableReason => SiteAvailable ? "" :
        !TimedOut && CanStartDirectSession && Profiles.All(profile => profile.Profile.HiddenFromRoutes && !profile.Profile.Enabled)
            ? "Откройте сеанс управления по MIGA или подключитесь по SSH."
            : UnavailableCommand("site_status");
    public string RemovalHint => CanRemoveViaSsh || CanRemoveByInvitation ? "Требуется подтверждение плана удаления" :
        ShowRemovalPlan ? "Можно проверить план. Для удаления требуется SSH владельца." :
        "Для удаления требуется SSH владельца.";
    public string OwnerSummary => SshActionServer is { } server
        ? $"{server.ServerSshUser}@{server.SshEndpointLabel} · {(server.IsSshConnected ? "подключён" : "нет сеанса")}"
        : $"{ServerIp}:22 · нет сеанса";
    public string OwnerAction => SshActionServer?.IsSshConnected == true ? "Отключить SSH" : "Подключиться по SSH";
    public string ChannelLabel => TimedOut ? "Доступ не подтверждён" :
        ShowInstallation ? "SSH подключён · MIGA не установлена · Есть права на установку" :
        ShowDisconnected ? "Управление не подключено" :
        HasConfirmedSsh ? "SSH · Ключ проверен" + (SshActionServer?.InstalledVersion is { Length: > 0 } version ? $" · {version}" : "") :
        ShowDashboard ? "По приглашению · Администратор" :
        SshActionServer?.IsSshConnected == true ? "SSH подключён" : VpnStatus;
    private string serviceStatus = "Состояние VPN не проверено";
    public string ServiceStatus
    {
        get => serviceStatus;
        internal set { if (SetProperty(ref serviceStatus, value)) OnPropertyChanged(nameof(Situation)); }
    }

    private void NotifyFeatures()
    {
        OnPropertyChanged(nameof(MirrorTarget));
        OnPropertyChanged(nameof(HasPinnedAccess));
        OnPropertyChanged(nameof(PinnedStatus));
        OnPropertyChanged(nameof(ShowMirrorChoice));
        OnPropertyChanged(nameof(ShowOwnerMirror));
        OnPropertyChanged(nameof(ShowDashboard));
        OnPropertyChanged(nameof(ShowHeader));
        OnPropertyChanged(nameof(Situation));
        OnPropertyChanged(nameof(NextAction));
        OnPropertyChanged(nameof(OfferNextAction));
        OnPropertyChanged(nameof(ShowFallbackTools));
        OnPropertyChanged(nameof(ShowFallbackSite));
        OnPropertyChanged(nameof(OfferRemoval));
        OnPropertyChanged(nameof(ShowDisconnected));
        OnPropertyChanged(nameof(ShowInstallation));
        OnPropertyChanged(nameof(OfferImport));
        OnPropertyChanged(nameof(ConnectionHint));
        OnPropertyChanged(nameof(CanShareVpn));
        OnPropertyChanged(nameof(CanShareHidden));
        OnPropertyChanged(nameof(ShowEditor));
        OnPropertyChanged(nameof(HasProfile));
        OnPropertyChanged(nameof(HasRouteProfile));
        OnPropertyChanged(nameof(CanConnectDevice));
        OnPropertyChanged(nameof(CanUnlinkInvitation));
        OnPropertyChanged(nameof(ShowLookupFailure));
        OnPropertyChanged(nameof(CanRemoveViaSsh));
        OnPropertyChanged(nameof(SiteAvailable));
        OnPropertyChanged(nameof(SiteUnavailableReason));
        OnPropertyChanged(nameof(RemovalHint));
        OnPropertyChanged(nameof(OwnerSummary));
        OnPropertyChanged(nameof(OwnerAction));
        OnPropertyChanged(nameof(RowSummary));
        OnPropertyChanged(nameof(ChannelLabel));
        OnPropertyChanged(nameof(ShowSiteStatus));
        OnPropertyChanged(nameof(CanRemoveByInvitation));
        OnPropertyChanged(nameof(ShowRemovalPlan));
        OnPropertyChanged(nameof(ShowRestart));
    }
    private long vpnCheck;
    private bool busy;
    internal DirectServerAdminSession? DirectSession { get; private set; }
    internal AdminCardProfile? DirectProfile { get; private set; }
    private string? directCredential;

    internal ServerAdministrationCard(string? fingerprint)
    {
        Fingerprint = fingerprint;
        Operations = new(fingerprint);
        Operations.Changed += () =>
        {
            OnPropertyChanged(nameof(PendingStatus));
            OnPropertyChanged(nameof(HasPending));
            OnPropertyChanged(nameof(HasSeveralPending));
            OnPropertyChanged(nameof(PendingAction));
        };
    }

    internal string? Fingerprint { get; }
    internal ServerAdminOperations Operations { get; }
    internal IReadOnlyList<AdminCardProfile> Profiles => profiles;
    internal ServerAdministrationCard? VpnAtSameHost
    {
        get => vpnAtSameHost;
        set
        {
            if (SetProperty(ref vpnAtSameHost, value)) OnPropertyChanged(nameof(HasSeparateVpn));
        }
    }
    public bool HasSeparateVpn => VpnAtSameHost is not null;
    public IReadOnlyList<ManagedServerViewModel> SshRecords => sshRecords;
    public ManagedServerViewModel? Ssh
    {
        get => ssh;
        set
        {
            if (SetProperty(ref ssh, value)) Notify();
        }
    }
    public string DisplayName => Ssh?.DisplayName ?? profiles.FirstOrDefault()?.Profile.DisplayName ?? "";
    public string ServerIp => Ssh?.ServerIp ?? profiles.FirstOrDefault()?.Profile.ServerIp ?? "";
    public string Initial => DisplayName.Length == 0 ? "·" : System.Globalization.StringInfo.GetNextTextElement(DisplayName);
    public string RowSummary
    {
        get
        {
            string status = BlockedByKeyChange ? "Ключ SSH изменился" :
                HasConfirmedSsh ? "SSH владельца" :
                IsDirectConnected || HasConfirmedVpn ? "Администратор" :
                SshActionServer is { } server && (server.IsSshConnected || server.SshRowStatus != "SSH отключён")
                    ? $"{server.SshRowStatus} · {server.ManagementCheckStatus}" : "Нет подключения";
            return DisplayName == ServerIp ? status : $"{ServerIp} · {status}";
        }
    }

    public bool HasSeveralSshRecords => sshRecords.Count > 1;
    public bool HasIdentity => Fingerprint != null;
    public bool LegacyActions => !HasIdentity;
    internal bool RelatedKeyChanged { get; set; }
    public bool BlockedByKeyChange => RelatedKeyChanged || SshRecords.Any(record => record.NeedsSshVerification);
    private string accessNotice = "";
    public string AccessNotice
    {
        get => BlockedByKeyChange ? "Ключ SSH изменился. Автовход заблокирован. Введите пароль заново и сверьте отпечаток через консоль VPS." : accessNotice;
        internal set => SetProperty(ref accessNotice, value);
    }
    public bool ShowOperations => !BlockedByKeyChange && HasIdentity && (HasConfirmedSsh || IsDirectConnected || HasConfirmedVpn);
    private bool HasConfirmedVpn => confirmedVpn is { } profile && profiles.Contains(profile) &&
        profile.Profile.Enabled && profile.Profile.ProfileId == profile.Id;
    public ManagedServerViewModel? SshActionServer => OrderedSshRecords.FirstOrDefault(record => record.IsSshConnected) ?? Ssh;
    private string? chosenGrantId;
    internal AdminCardProfile? ChosenGrant => profiles.FirstOrDefault(p => p.Id == chosenGrantId);
    internal AdminCardProfile? MirrorGrant => DirectProfile ?? ChosenGrant ?? confirmedVpn ?? profiles.FirstOrDefault();
    internal void SelectGrant(AdminCardProfile grant)
    {
        if (!profiles.Contains(grant)) return;
        chosenGrantId = grant.Id;
        Notify();
    }
    public bool HasPinnedAccess => MirrorGrant?.Profile.PinnedPort > 0;
    public string PinnedStatus => HasPinnedAccess ? "Через зеркало · " + MirrorGrant!.Host : "";
    public bool ShowMirrorChoice => !HasPinnedAccess;
    public bool ShowOwnerMirror => HasPinnedAccess && SshActionServer != null;
    public object? MirrorTarget => (object?)SshActionServer ?? MirrorGrant;
    internal static bool NeedsSeparateSession(AdminCardProfile grant) => grant.Profile.HiddenFromRoutes || grant.Profile.PinnedPort > 0 ||
        grant.Profile.AdminMirrorProfileId != null || grant.Profile.MirrorProfileId != null;
    public bool ShowSshSession => SshActionServer is { } server &&
        (EditingOwner || BlockedByKeyChange || server.IsSshConnected || !IsDirectConnected && !HasConfirmedVpn);
    public bool IsDirectConnected => DirectSession?.IsAlive == true && DirectProfile is { } profile &&
        profiles.Contains(profile) && NeedsSeparateSession(profile) && profile.Profile.ProfileId == profile.Id &&
        profile.Profile.StoredCredentialId == directCredential;
    internal bool CanStartDirectSession => !BlockedByKeyChange && HasIdentity && profiles.Any(NeedsSeparateSession) &&
        SshActionServer?.IsSshConnected != true && !HasConfirmedVpn && !IsDirectConnected;
    public bool ShowDirectSession => IsDirectConnected || CanStartDirectSession;
    public string DirectSessionAction => IsDirectConnected ? "Отключить MIGA" : HasPinnedAccess ? "Повторить" : "Подключиться по MIGA";

    internal void SetDirectSession(DirectServerAdminSession? session, AdminCardProfile? profile = null, ServerAdminChannel? features = null)
    {
        directFeatures = features;
        DirectSession?.Dispose();
        DirectSession = session;
        DirectProfile = profile;
        directCredential = profile?.Profile.StoredCredentialId;
        Notify();
    }
    public bool ShowLegacySshSettings => LegacyActions ||
        HasConfirmedSsh && ReferenceEquals(confirmedSsh?.Ssh, Ssh) && confirmedSsh?.Supports("management") == false;
    public bool ShowModernSettings => !ShowLegacySshSettings;

    private bool HasConfirmedSsh => Fingerprint is { } fingerprint && confirmedSsh?.Ssh is { } server &&
        sshRecords.Contains(server) && server.HasLiveCardBinding(fingerprint);
    public bool HasHiddenRouteProfiles => profiles.Any(row => row.Profile.HiddenFromRoutes);
    public bool SavedCard => Ssh?.IsDraft != true;
    public bool HasSsh => Ssh is not null;
    public bool HasNoSsh => Ssh is null;
    public string SshStatus => SshActionServer?.SshRowStatus ?? "SSH не настроен";
    public string VpnStatus
    {
        get => vpnStatus;
        internal set
        {
            if (SetProperty(ref vpnStatus, value))
            {
                OnPropertyChanged(nameof(ListStatus));
                OnPropertyChanged(nameof(ConnectionHint));
                OnPropertyChanged(nameof(SiteUnavailableReason));
                OnPropertyChanged(nameof(Situation));
                OnPropertyChanged(nameof(ChannelLabel));
            }
        }
    }
    public string ListStatus => HasConfirmedSsh ? "SSH · права подтверждены" : profiles.Count > 0 ? VpnStatus :
        Ssh?.ManagementCheckStatus ?? "";
    public string AccessStatus => HasConfirmedSsh
        ? "SSH подключён · права на управление подтверждены · повторная проверка перед командой."
        : SshActionServer is { IsSshConnected: true } active ? "SSH подключён · " + active.ManagementCheckStatus
        : HasSsh ? "SSH: требуется действующее подключение и подтверждённая привязка." : "SSH не настроен.";
    public string PendingStatus => Operations.PendingLabel;
    public string PendingAction => Operations.SelectedInvitation is null ? "Проверить исход" : "Открыть приглашение";
    public bool HasPending => Operations.HasPending;
    public bool HasSeveralPending => Operations.HasSeveralPending;
    public bool IsAvailable => !busy && sshRecords.All(record => record.IsNotBusy);
    internal bool Busy
    {
        get => busy;
        set
        {
            if (SetProperty(ref busy, value)) OnPropertyChanged(nameof(IsAvailable));
        }
    }

    internal IEnumerable<ManagedServerViewModel> OrderedSshRecords =>
        sshRecords.OrderByDescending(row => ReferenceEquals(row, Ssh));

    internal long BeginVpnCheck() => ++vpnCheck;

    internal void ObserveVpnAccess(long check, AdminCardProfile? profile, string status, ServerAdminChannel? features = null)
    {
        if (check != vpnCheck) return;
        confirmedVpn = profile != null && profiles.Contains(profile) ? profile : null;
        vpnFeatures = features;
        NotifyFeatures();
        VpnStatus = status;
        OnPropertyChanged(nameof(ShowOperations));
        OnPropertyChanged(nameof(ShowSshSession));
        OnPropertyChanged(nameof(ShowDirectSession));
    }

    internal void ObserveSshAccess(ServerAdminChannel? channel)
    {
        confirmedSsh = channel;
        Notify();
    }

    internal void Update(IReadOnlyList<ManagedServerViewModel> records, IReadOnlyList<AdminCardProfile> matchingProfiles)
    {
        sshRecords = records;
        if (!profiles.SequenceEqual(matchingProfiles))
        {
            BeginVpnCheck();
            confirmedVpn = null;
            VpnStatus = matchingProfiles.Count switch
            {
                0 => NoProfiles,
                1 => "VPN-профиль сохранён. Права не проверены.",
                _ => "VPN-профили сохранены. Права не проверены."
            };
        }
        profiles = matchingProfiles;
        if (ChosenGrant == null) chosenGrantId = null;
        if (DirectSession is not null && !IsDirectConnected) SetDirectSession(null);
        if (ssh is null || !records.Contains(ssh)) ssh = records.FirstOrDefault();
        OnPropertyChanged(nameof(Ssh));
        OnPropertyChanged(nameof(SshRecords));
        Notify();
    }

    internal void Notify()
    {
        NotifyFeatures();
        OnPropertyChanged(nameof(AccessNotice));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(RowSummary));
        OnPropertyChanged(nameof(HasHiddenRouteProfiles));
        OnPropertyChanged(nameof(IsDirectConnected));
        OnPropertyChanged(nameof(SshActionServer));
        OnPropertyChanged(nameof(ShowSshSession));
        OnPropertyChanged(nameof(ShowDirectSession));
        OnPropertyChanged(nameof(DirectSessionAction));
        OnPropertyChanged(nameof(ServerIp));
        OnPropertyChanged(nameof(HasSeveralSshRecords));
        OnPropertyChanged(nameof(ShowOperations));
        OnPropertyChanged(nameof(ShowLegacySshSettings));
        OnPropertyChanged(nameof(ShowModernSettings));
        OnPropertyChanged(nameof(SavedCard));
        OnPropertyChanged(nameof(HasSsh));
        OnPropertyChanged(nameof(HasNoSsh));
        OnPropertyChanged(nameof(SshStatus));
        OnPropertyChanged(nameof(ListStatus));
        OnPropertyChanged(nameof(IsAvailable));
    }
}
