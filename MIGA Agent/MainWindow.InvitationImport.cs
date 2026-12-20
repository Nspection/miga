using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using MIGA_Agent.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent.Views;

public partial class MainWindow
{
    private bool _invitationImportOpen;

    internal void RefreshInvitationRecovery()
    {
        if (DataContext is not MainViewModel model) return;
        try { RecoverInvitationButton.Visibility = model.InvitationImports.Pending().Any() ? Visibility.Visible : Visibility.Collapsed; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            _dialogService.ShowWarning("Не удалось прочитать журнал импорта приглашений.");
        }
    }

    private async void RecoverInvitation_Click(object sender, RoutedEventArgs e)
    {
        if (_invitationImportOpen || DataContext is not MainViewModel model) return;
        try
        {
            foreach (var pending in model.InvitationImports.Pending().ToArray())
            {
                if (MessageDialog.ConfirmAction(this, $"Импорт «{pending.Name}» не завершён. Продолжить сохранение доступа?",
                    "Незавершённый импорт", "Продолжить", "Позже"))
                    await OpenInvitationImportAsync(pending.Value, pending.Name, pending.Source, pending.ReplacementId, pending);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            _dialogService.ShowWarning("Не удалось прочитать журнал импорта приглашений.");
        }
    }

    internal async Task<string?> SshMirrorWarningAsync(string? profileId)
    {
        if (string.IsNullOrEmpty(profileId)) return null;
        try
        {
            return await EnsureAdminPanel().UsesSshMirrorAsync(profileId)
                ? "Этот сервер используется как зеркало SSH. Сначала смените или отключите зеркало в управлении VPS."
                : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return "Не удалось проверить список серверов SSH. Повторите выбор зеркала позже.";
        }
    }

    private Task<string?> SshMirrorWarningAsync(InvitationImportPlan plan) =>
        SshMirrorWarningAsync(plan.AddVpn && plan.RowIndex is int index
            ? plan.Snapshot.Config.Servers[index].ProfileId : null);

    internal static IEnumerable<ServerTabViewModel> InvitationMirrors(InvitationImportPlan plan,
        IEnumerable<ServerTabViewModel> servers, string? sshWarning)
    {
        var rows = plan.Snapshot.Config.Servers;
        var target = plan.RowIndex is int index ? rows[index].ProfileId : null;
        if (plan.AddVpn && target != null &&
            (sshWarning != null || rows.Any(s => s.MirrorProfileId == target || s.AdminMirrorProfileId == target) ||
             servers.Any(s => s.MirrorProfileId == target || s.AdminMirrorProfileId == target)))
            return [];

        return servers.Where(s => s.CanUseAsMirror && s.MirrorProfileId == null && s.ProfileId != target &&
            !ManagedServerEntry.SameHost(s.ServerIp, plan.Invitation.Host) &&
            rows.Any(row => row.ProfileId == s.ProfileId && row.StoredCredentialId == s.StoredCredentialId &&
                !row.RequiresInvitation && !row.HiddenFromRoutes && row.MirrorProfileId == null &&
                !ManagedServerEntry.SameHost(row.ServerIp, plan.Invitation.Host)));
    }

    internal static (bool Explicit, string? Id)? RetryInvitation(Window owner, InvitationImportPlan plan,
        IEnumerable<ServerTabViewModel> servers, PendingInvitation pending, Exception error, string? sshWarning)
    {
        var picker = new MirrorPicker { Width = 238, HorizontalAlignment = HorizontalAlignment.Left };
        picker.Configure(InvitationMirrors(plan, servers, sshWarning)
            .Select(s => new MirrorOption(s.ProfileId!, s.DisplayName, s.ServerIp)), pending.MirrorId);
        if (sshWarning != null && error.Message != sshWarning) picker.ShowError(sshWarning);
        bool unknown = error is UnconfirmedInvitationClaimException;
        string reason = error is IOException or InvalidDataException or InvalidOperationException
            ? error.Message : "Не удалось сохранить доступ.";
        if (plan.Invitation.FixedTransport) picker.Visibility = Visibility.Collapsed;
        if (!MessageDialog.ConfirmAction(owner, $"Импорт не завершён.\n\n{reason}",
            unknown ? "Исход активации неизвестен" : "Незавершённый импорт",
            unknown ? "Проверить доступ" : "Повторить", unknown ? "Другие действия" : "Позже", picker))
            return null;
        if (plan.Invitation.FixedTransport) return (true, null);
        return (pending.SetMirror || picker.SelectedId != pending.MirrorId, picker.SelectedId);
    }
    internal async Task<bool> OpenInvitationImportAsync(string value, string name, InvitationImportSource source,
        string? replacementId = null, PendingInvitation? continuing = null, (bool Explicit, string? Id) mirror = default)
    {
        if (DataContext is not MainViewModel model || !model.Initialization.IsCompletedSuccessfully || _invitationImportOpen)
            return false;
        _invitationImportOpen = true;
        string? choice = continuing?.Choice;
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this;
        try
        {
            if (continuing != null) mirror = (continuing.SetMirror, continuing.MirrorId);
            var identity = ProtocolInvitation.Parse(value);
            if (identity.FixedTransport) mirror = (true, null);
            string importId = InvitationImportJournal.Id(identity);
            var old = model.InvitationImports.Read(importId);
            var adminConfig = _adminConfig ?? new AdminConfigService();
            async Task<InvitationImportPlan> PlanAsync(string? targetChoice)
            {
                bool administrative = identity.RequiresClaim || identity.DeviceBound;
                AdminDirectory? directory;
                bool directoryReadable = true;
                try { directory = await adminConfig.ReadDirectoryAsync(); }
                catch (Exception error) when (!administrative &&
                    error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                {
                    directory = null;
                    directoryReadable = false;
                }
                var removed = directory?.RemovedProfileIds ?? [];
                return await model.PlanInvitationAsync(value, name, source, targetChoice, replacementId, (row, access) =>
                    !removed.Contains(row.ProfileId, StringComparer.OrdinalIgnoreCase) &&
                    (row.LocalAdminOnly || access.DeviceBound ||
                        directoryReadable && AdminPanel.HasRememberedAdministrator(adminConfig, row.ProfileId,
                            row.StoredCredentialId, access.ServerKeyFingerprint, access.ClientId,
                            model.CanDiscoverLegacyAdministration(row.ProfileId, row.StoredCredentialId))));
            }
            var plan = await PlanAsync(choice);
            string? approved = continuing?.Effects;
            while (true)
            {
                if (plan.IsEmpty)
                {
                    if (old is { Completed: false })
                        model.InvitationImports.Save(old with { Completed = true, Value = "" });
                    MessageDialog.ShowMessage(owner, "Доступ уже добавлен.", "Импорт приглашения");
                    return true;
                }
                if (approved != plan.Effects || plan.Choices.Count != 0 && !plan.Choices.Any(item => item.Key == choice))
                {
                    if (plan.Choices.Count != 0)
                    {
                        var selected = MessageDialog.ConfirmInvitationChoice(owner, plan, choice, PlanAsync);
                        if (selected == null) return false;
                        choice = selected.Value.Choice;
                        approved = selected.Value.Plan.Effects;
                    }
                    else
                    {
                        if (!MessageDialog.ConfirmAction(owner, plan.Notice, "Импорт приглашения", "Импортировать", "Отмена"))
                            return false;
                        approved = plan.Effects;
                    }
                }
                plan = await PlanAsync(choice);
                if (plan.IsEmpty || plan.Effects != approved) continue;
                var pending = new PendingInvitation(importId, value, name, source, choice, replacementId, plan.Effects,
                    CredentialId: old is { Completed: false, CredentialId: not null } &&
                        InvitationImportJournal.SameVpnInvitation(value, old.Value) ? old.CredentialId : null, SetMirror: mirror.Explicit, MirrorId: mirror.Id);
                try
                {
                    model.InvitationImports.Save(pending);
                    var sshWarning = mirror.Id == null && !identity.FixedTransport ? null : await SshMirrorWarningAsync(plan);
                    if (identity.FixedTransport && plan.RowIndex is int target && plan.Snapshot.Config.Servers[target].ProfileId is string profileId)
                    {
                        var rows = plan.Snapshot.Config.Servers;
                        if (rows.Any(s => s.MirrorProfileId == profileId || s.AdminMirrorProfileId == profileId) ||
                            model.Servers.Any(s => s.MirrorProfileId == profileId || s.AdminMirrorProfileId == profileId))
                            throw new InvalidDataException("Профиль используется как зеркало VPN или управления VPS. Добавьте приглашение отдельно.");
                        if (sshWarning != null) sshWarning += " Добавьте приглашение отдельно.";
                    }
                    if (sshWarning != null) throw new InvalidDataException(sshWarning);
                    string? mirrorCredential = mirror.Id == null ? null : InvitationMirrors(plan, model.Servers, sshWarning)
                        .SingleOrDefault(s => s.ProfileId == mirror.Id)?.StoredCredentialId
                        ?? throw new InvalidDataException("Зеркало недоступно. Выберите другое.");
                    string access = identity.RequiresClaim
                        ? plan.HasInstalledAccess && !plan.AddAdministration
                            ? AdminInvitationClaim.TryDerive(value) ?? throw new InvalidDataException("Не найден ключ привязки этого устройства.")
                            : await AdminInvitationClaim.BindAsync(value, model.InvitationConfigPath, mirrorCredential, model.MaxProtocolVersion)
                        : value;
                    if (identity.DeviceBound && plan.AddAdministration)
                        await AdminInvitationClaim.VerifyBoundAsync(access, model.InvitationConfigPath, mirrorCredential, model.MaxProtocolVersion);
                    if (mirror.Id != null && await SshMirrorWarningAsync(plan) is { } warning)
                        throw new InvalidDataException(warning);
                    string? profile = await model.CommitInvitationAsync(plan, pending, access);
                    if (plan.AddAdministration && profile != null)
                    {
                        var removed = (await adminConfig.ReadDirectoryAsync())?.RemovedProfileIds ?? [];
                        if (plan.ReplaceAdministrationId != null || removed.Contains(profile, StringComparer.OrdinalIgnoreCase))
                        {
                            var panel = EnsureAdminPanel();
                            await panel.ActivateAsync(waitForProfiles: false);
                            await panel.RestoreAdministrativeProfileAsync(profile, plan.ReplaceAdministrationId);
                        }
                        else if (_adminPanel != null) await _adminPanel.RefreshQuickProfilesAsync();
                    }
                    model.InvitationImports.Save(pending with { Completed = true, Value = "" });
                    _notificationCenter.Show("Импорт приглашения", plan.DeferredVpnReplacement
                        ? "Замена VPN ожидает применения." : "Доступ сохранён.", NotificationKind.Information);
                    return true;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
                    UnauthorizedAccessException or CryptographicException or JsonException or NotSupportedException or
                    System.ComponentModel.Win32Exception)
                {
                    var retry = RetryInvitation(owner, plan, model.Servers, pending, error, await SshMirrorWarningAsync(plan));
                    if (retry == null)
                    {
                        if (error is UnconfirmedInvitationClaimException &&
                            MessageDialog.ConfirmAction(owner, "Завершить импорт без подтверждения доступа? Приглашение может быть уже использовано.",
                                "Исход активации неизвестен", "Закрыть импорт", "Позже"))
                            model.InvitationImports.Save(pending with { Completed = true, Value = "" });
                        return false;
                    }
                    mirror = retry.Value;
                    old = model.InvitationImports.Read(importId);
                    plan = await PlanAsync(choice);
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
            UnauthorizedAccessException or CryptographicException or JsonException)
        {
            MessageDialog.ShowMessage(owner, error is IOException or InvalidDataException or InvalidOperationException
                ? error.Message : "Не удалось проверить приглашение.", "Импорт приглашения");
            return false;
        }
        finally
        {
            _invitationImportOpen = false;
            RefreshInvitationRecovery();
        }
    }

}
