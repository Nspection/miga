using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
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
        string? replacementId = null, PendingInvitation? continuing = null)
    {
        if (DataContext is not MainViewModel model || !model.Initialization.IsCompletedSuccessfully || _invitationImportOpen)
            return false;
        _invitationImportOpen = true;
        string? choice = continuing?.Choice;
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this;
        try
        {
            var identity = ProtocolInvitation.Parse(value);
            string importId = InvitationImportJournal.Id(identity);
            var old = model.InvitationImports.Read(importId);
            var adminConfig = _adminConfig ?? new AdminConfigService();
            async Task<InvitationImportPlan> PlanAsync()
            {
                var removed = identity.RequiresClaim || identity.DeviceBound
                    ? (await adminConfig.ReadDirectoryAsync())?.RemovedProfileIds ?? [] : [];
                return await model.PlanInvitationAsync(value, name, source, choice, replacementId, (row, access) =>
                    !removed.Contains(row.ProfileId, StringComparer.OrdinalIgnoreCase) &&
                    (row.LocalAdminOnly || access.DeviceBound || AdminPanel.HasRememberedAdministrator(adminConfig, access)));
            }
            var plan = await PlanAsync();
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
                if (identity.DeviceBound && plan.RowIndex == null)
                    throw new InvalidDataException("Доступ привязан к другому устройству. Запросите новое приглашение.");
                if (plan.Choices.Count != 0 && !plan.Choices.Any(item => item.Key == choice))
                {
                    choice = ChooseInvitationTarget(owner, plan);
                    if (choice == null) return false;
                    plan = await PlanAsync();
                    continue;
                }
                if (approved != plan.Effects)
                {
                    if (!MessageDialog.ConfirmAction(owner, plan.Notice, "Импорт приглашения", "Импортировать", "Отмена"))
                        return false;
                    approved = plan.Effects;
                }
                plan = await PlanAsync();
                if (plan.Effects != approved) continue;
                var pending = new PendingInvitation(importId, value, name, source, choice, replacementId, plan.Effects,
                    CredentialId: old is { Completed: false } ? old.CredentialId : null);
                try
                {
                    model.InvitationImports.Save(pending);
                    string access = identity.RequiresClaim
                        ? plan.HasInstalledAccess && !plan.AddAdministration
                            ? AdminInvitationClaim.TryDerive(value) ?? throw new InvalidDataException("Не найден ключ привязки этого устройства.")
                            : await AdminInvitationClaim.BindAsync(value, model.InvitationConfigPath)
                        : value;
                    if (identity.DeviceBound && plan.AddAdministration)
                        await AdminInvitationClaim.VerifyBoundAsync(access, model.InvitationConfigPath);
                    string? profile = await model.CommitInvitationAsync(plan, pending, access);
                    if (plan.AddAdministration && profile != null)
                    {
                        var removed = (await adminConfig.ReadDirectoryAsync())?.RemovedProfileIds ?? [];
                        if (removed.Contains(profile, StringComparer.OrdinalIgnoreCase))
                        {
                            var panel = EnsureAdminPanel();
                            await panel.ActivateAsync(waitForProfiles: false);
                            await panel.RestoreAdministrativeProfileAsync(profile);
                        }
                        else if (_adminPanel != null) await _adminPanel.RefreshQuickProfilesAsync();
                    }
                    model.InvitationImports.Save(pending with { Completed = true, Value = "" });
                    _notificationCenter.Show("Импорт приглашения", "Доступ сохранён.", NotificationKind.Information);
                    return true;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or
                    UnauthorizedAccessException or CryptographicException or JsonException or NotSupportedException or
                    System.ComponentModel.Win32Exception)
                {
                    if (!MessageDialog.ConfirmAction(owner,
                        $"Импорт не завершён.\n\n{(error is IOException or InvalidDataException or InvalidOperationException ? error.Message : "Не удалось сохранить доступ.")}",
                        "Незавершённый импорт", "Повторить", "Позже")) return false;
                    old = model.InvitationImports.Read(importId);
                    plan = await PlanAsync();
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

    private static string? ChooseInvitationTarget(Window owner, InvitationImportPlan plan)
    {
        var options = new ComboBox { ItemsSource = plan.Choices, DisplayMemberPath = nameof(InvitationImportChoice.Caption),
            Margin = new Thickness(0, 12, 0, 12) };
        System.Windows.Automation.AutomationProperties.SetName(options, "Куда добавить доступ");
        var next = new Button { Content = "Продолжить", IsDefault = true, IsEnabled = false, MinWidth = 95 };
        var cancel = new Button { Content = "Отмена", IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0) };
        var dialog = new Window
        {
            Owner = owner, Title = "Выберите профиль", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(480, SystemParameters.WorkArea.Width), SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Content = new StackPanel { Margin = new Thickness(20), Children = {
                new TextBlock { Text = $"{plan.Name} · {plan.Invitation.Host}\n{plan.Conflict}", TextWrapping = TextWrapping.Wrap },
                options, new WrapPanel { Children = { next, cancel } }
            } }
        };
        options.SelectionChanged += (_, _) => next.IsEnabled = options.SelectedItem != null;
        next.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => options.Focus();
        return dialog.ShowDialog() == true ? ((InvitationImportChoice)options.SelectedItem).Key : null;
    }
}
