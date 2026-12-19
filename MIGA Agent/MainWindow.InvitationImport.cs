using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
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
            if (mirror.Id != null && !model.Servers.Any(s => s.ProfileId == mirror.Id && s.CanUseAsMirror &&
                s.MirrorProfileId == null && !string.Equals(s.ServerIp, identity.Host, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Проверьте доступность зеркала. Нельзя выбрать сам сервер.");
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
                    string? mirrorCredential = mirror.Id == null ? null : model.Servers.SingleOrDefault(s =>
                        s.ProfileId == mirror.Id && s.CanUseAsMirror && s.MirrorProfileId == null &&
                        !ManagedServerEntry.SameHost(s.ServerIp,identity.Host))?.StoredCredentialId
                        ?? throw new InvalidDataException("Зеркало недоступно. Выберите другое.");
                    model.InvitationImports.Save(pending);
                    string access = identity.RequiresClaim
                        ? plan.HasInstalledAccess && !plan.AddAdministration
                            ? AdminInvitationClaim.TryDerive(value) ?? throw new InvalidDataException("Не найден ключ привязки этого устройства.")
                            : await AdminInvitationClaim.BindAsync(value, model.InvitationConfigPath, mirrorCredential, model.MaxProtocolVersion)
                        : value;
                    if (identity.DeviceBound && plan.AddAdministration)
                        await AdminInvitationClaim.VerifyBoundAsync(access, model.InvitationConfigPath, mirrorCredential, model.MaxProtocolVersion);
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
                catch (UnconfirmedInvitationClaimException error)
                {
                    if (MessageDialog.ConfirmAction(owner, error.Message, "Исход активации неизвестен", "Закрыть импорт", "Позже"))
                        model.InvitationImports.Save(pending with { Completed = true, Value = "" });
                    return false;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
                    UnauthorizedAccessException or CryptographicException or JsonException or NotSupportedException or
                    System.ComponentModel.Win32Exception)
                {
                    if (!MessageDialog.ConfirmAction(owner,
                        $"Импорт не завершён.\n\n{(error is IOException or InvalidDataException or InvalidOperationException ? error.Message : "Не удалось сохранить доступ.")}",
                        "Незавершённый импорт", "Повторить", "Позже")) return false;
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
