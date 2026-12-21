using System.IO;
using System.Text.Json;
using MIGA_Agent.Services;

namespace MIGA_Agent.ViewModels;

public partial class ManagedServerViewModel
{
    internal Func<string, int, string, bool> VerifyCardPin { get; set; } = SshManager.MatchesPinnedIdentity;

    internal string? CardFingerprint => IsCardBinding(AcceptedManagement ?? VerifiedManagement)
        ? (AcceptedManagement ?? VerifiedManagement)!.VpnFingerprint.ToUpperInvariant()
        : null;

    internal bool HasLiveCardBinding(string fingerprint) =>
        AcceptedManagement is { } binding && IsCardBinding(binding) &&
        string.Equals(binding.VpnFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) &&
        _sshManager.IsConnected && IsSshConnected && connectedHost == binding.SshHost && connectedUser == binding.SshUser &&
        string.Equals(_sshManager.ConnectedHostFingerprint, binding.SshFingerprint, StringComparison.OrdinalIgnoreCase);

    private bool IsCardBinding(VerifiedVpsManagement? binding) =>
        !ManagementInspectionOnly && binding is not null && binding.SshHost == ServerIp && binding.SshUser == ServerSshUser &&
        binding.SshPort == DefaultSshPort && binding.VpnFingerprint is { Length: 64 } && binding.VpnFingerprint.All(char.IsAsciiHexDigit) &&
        binding.SshFingerprint is { Length: 64 } && binding.SshFingerprint.All(char.IsAsciiHexDigit) &&
        VerifyCardPin(binding.SshHost, binding.SshPort, binding.SshFingerprint);

    internal async Task<ServerAdminChannel?> ReadLiveCardChannelAsync(string fingerprint, bool requireRouterAccess = false)
    {
        if (!HasLiveCardBinding(fingerprint)) return null;
        var inspection = await ServerLifecycle.ExecuteAsync(_sshManager, "inspect");
        return await ReadInspectedChannelAsync(fingerprint, inspection, requireRouterAccess);
    }

    private async Task<ServerAdminChannel?> ReadInspectedChannelAsync(string fingerprint, ServerLifecycle.Result inspection, bool requireRouterAccess = false)
    {
        if (inspection.Status != "installed" ||
            !string.Equals(inspection.ServerFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            if (requireRouterAccess) throw new ServerAdminAccessException("Сервер не подтвердил привязку службы.");
            return null;
        }
        if (!HasLiveCardBinding(fingerprint)) return null;
        var bindingHost = ConnectedHost();
        var request = ServerAdministration.ViaSsh(_sshManager, () => HasLiveCardBinding(fingerprint));
        JsonElement features;
        try { features = await request(Guid.Empty, "client", "capabilities", null); }
        catch (SshCommandFailure error) when (error.ServerErrorCode is "unknown_scope" or "unknown_operation" ||
            (error.ExitStatus == 1 && error.ServerErrorCode == null))
        {
            features = error.ServerErrorCode is "unknown_scope" or "unknown_operation"
                ? JsonSerializer.SerializeToElement(new { management = 0 })
                : JsonSerializer.SerializeToElement(new { });
        }
        // Never downgrade an explicit denial received before disconnect to a transport outage.
        if (features.ValueKind != JsonValueKind.Object)
        {
            if (requireRouterAccess) throw new ServerAdminAccessException("Не удалось проверить права управления.");
            return null;
        }
        var channel = new ServerAdminChannel("SSH", "ssh", bindingHost, features, request, this, SshServiceActive: inspection.Active);
        if (requireRouterAccess && (!channel.Supports("management") || !channel.Supports("access_v1")))
            throw new ServerAdminAccessException("Сервер не подтвердил права управления.");
        return HasLiveCardBinding(fingerprint) ? channel : null;
    }

    internal ISshManager CardSshManager => _sshManager;

    private async Task RunCardActionAsync(string key, Func<Task> execute)
    {
        if (!ShowVpsActions) return;
        if (!_sshManager.IsConnected)
        {
            DisconnectSsh();
            return;
        }
        try
        {
            if (AcceptedManagement == null)
            {
                if (CanManageInstalled && CheckConnectedIdentity()) await execute();
                return;
            }
            var result = await RunAcceptedManagementAsync(key,
                () => IsSshConnected && _sshManager.IsConnected && IsCardCurrent?.Invoke() != false,
                static () => Task.FromResult<VpsPasswordInput?>(null), _ => execute());
            if (result is BoundVpsSsh.Result.Completed or BoundVpsSsh.Result.Cancelled || IsCardCurrent?.Invoke() == false)
                return;
            _dialogService.ShowWarning(result switch
            {
                BoundVpsSsh.Result.BindingChanged => "Не удалось подтвердить прежний SSH-ключ или ключ установки службы.",
                BoundVpsSsh.Result.AuthenticationFailed => "Не удалось войти по SSH. Проверьте пароль.",
                BoundVpsSsh.Result.RightsDenied => "Недостаточно прав для управления службой на этом сервере.",
                _ => "Не удалось проверить состояние сервера."
            });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _dialogService.ShowError(error is InvalidOperationException ? error.Message : "Действие на сервере не подтверждено.");
        }
    }

    internal string OutgoingLabel => string.IsNullOrWhiteSpace(installation?.Outgoing)
        ? "Автоматически" : installation.Outgoing;

    internal Task UpgradeForManagementAsync() => RunCardActionAsync("vpn-maintenance", async () =>
    {
        if (IsBusy || !HasUpdate || CardFingerprint is not { } fingerprint ||
            ManagementUpgradeVersion(InstalledVersion) is not { } target) return;
        if (!_dialogService.ShowYesNo(
            $"Обновить службу до {target} на «{DisplayName}»? Ключи, настройки, клиенты и приглашения сохранятся. Сеансы VPN прервутся.",
            "Обновить службу")) return;

        async Task VerifyUpgradeAsync()
        {
            var current = await ServerLifecycle.ExecuteAsync(_sshManager, "inspect");
            if (!current.Active || ManagementUpgradeVersion(current.Version) != target ||
                await ReadInspectedChannelAsync(fingerprint, current) is not { } channel ||
                !ServerAdministrationCard.ConfirmsMissingManagement(channel.Capabilities) ||
                !HasLiveCardBinding(fingerprint) || IsCardCurrent?.Invoke() == false)
                throw new InvalidOperationException("Состояние службы изменилось или не подтверждено. Обновление отменено. Проверьте доступ ещё раз.");
        }

        if (await IsBundledServerInstalledAsync()) return;
        await VerifyUpgradeAsync();
        if (!IsBusy) await UpdateServerInternalAsync(verifyUpgrade: VerifyUpgradeAsync, targetVersion: target);
    });

    // The MSI ships ServerVersion.inc alongside the Linux binary and the verified archive.
    // Treat missing metadata, ambiguous releases and equal builds as ineligible.
    internal static Version? ManagementUpgradeVersion(string? installed)
    {
        static Version? Parse(string? text) =>
            text != null && text.All(c => char.IsAsciiDigit(c) || c == '.') &&
            Version.TryParse(text, out var value) && value.Build >= 0 ? value : null;
        static Version Normalize(Version value) =>
            new(value.Major, value.Minor, value.Build, Math.Max(0, value.Revision));

        if (Parse(installed) is not { } current) return null;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "ServerVersion.inc");
            if (new FileInfo(path).Length > 64) return null;
            var metadata = File.ReadAllText(path).Trim();
            if (metadata.Length < 3 || metadata[0] != '"' || metadata[^1] != '"' ||
                Parse(metadata[1..^1]) is not { } target || target < new Version(1, 4, 0)) return null;
            return Normalize(target) > Normalize(current) ? target : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal Task MaintainPackageAsync(bool reinstall) => RunCardActionAsync("vpn-maintenance", async () =>
    {
        if (IsBusy || !CanManageInstalled || !CheckConnectedIdentity() || CardFingerprint is not { } fingerprint) return;
        var title = reinstall ? "Переустановить с сохранением данных" : "Обновить MIGA";
        var message = reinstall ? "Переустановить MIGA из комплекта приложения?" : "Установить обновление MIGA из комплекта приложения?";
        if (!_dialogService.ShowYesNo($"{message} Сервер «{DisplayName}». Ключи и настройки сохранятся. Сеансы VPN прервутся.", title)) return;
        var current = await ServerLifecycle.ExecuteAsync(_sshManager, "inspect");
        if (current.Status != "installed" || !HasLiveCardBinding(fingerprint) ||
            !string.Equals(current.ServerFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            _dialogService.ShowWarning("Не удалось подтвердить установку. Проверьте состояние сервера.");
            return;
        }
        if (!reinstall && System.IO.File.Exists(BundledServerBinary) && await IsBundledServerInstalledAsync())
        {
            _dialogService.ShowInfo("На сервере уже установлена сборка из комплекта приложения.");
            return;
        }
        if (HasLiveCardBinding(fingerprint) && !IsBusy) await UpdateServerInternalAsync();
    });

    internal string? InstalledVersion => IsSshConnected ? installation?.Version : null;
    internal bool RequiresRecovery => IsSshConnected && serverState == ServerState.Recoverable;
    internal bool NeedsRecoveryConfirmation => !CanConfirmLegacyManagement;
    internal bool RightsDenied => IsSshConnected && serverState == ServerState.InsufficientRights;
    internal bool RequiresStart => CanManageInstalled && !InstalledServiceActive &&
        serverState is ServerState.Stopped or ServerState.DifferentBuild or ServerState.BuildCheckFailed;
    internal bool HasUpdate => CanManageInstalled && serverState == ServerState.DifferentBuild &&
        InstalledServiceActive && ManagementUpgradeVersion(InstalledVersion) != null && File.Exists(BundledServerBinary) &&
        (ServerBundle.HasArchive || ServerBundle.UpdateFiles.All(file =>
            System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, file))));

    internal Task StartStoppedServiceAsync() => RunCardActionAsync("service-state", async () =>
    {
        if (RequiresStart && IsNotBusy) await StartServerDemoInternalAsync();
    });

    public bool CanReinstallFound => IsSshConnected && serverState == ServerState.Recoverable;

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task ReinstallFound()
    {
        if (!CanReinstallFound || !CheckConnectedIdentity() || installation?.ServerFingerprint is not { } expected) return;
        if (!_dialogService.ShowYesNo(
                $"Переустановить службу на сервере «{DisplayName}»? Ключи, VPN-доступы, лимиты и настройки сохранятся. Работающая служба перезапустится, текущие VPN-сеансы будут прерваны.",
                "Переустановить службу")) return;
        try
        {
            var state = await ServerLifecycle.ExecuteAsync(_sshManager, "inspect");
            if (!CheckConnectedIdentity() || state.Status != "installed" ||
                !string.Equals(expected, state.ServerFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                _dialogService.ShowWarning("Не удалось подтвердить прежнюю установку и права. Переустановка отменена.");
                return;
            }
            await UpdateServerInternalAsync(adoptAfterUpdate: true);
        }
        catch { _dialogService.ShowError("Не удалось подтвердить состояние сервера. Переустановка отменена."); }
    }
}
