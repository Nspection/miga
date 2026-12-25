using System.Windows;
using System.Windows.Input;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

internal partial class MessageDialog : Window
{
    private MessageDialog(Window? owner, string message, string title, bool confirmation, bool defaultYes)
    {
        InitializeComponent();
        Title = title;
        MessageTextBlock.Text = message;
        if (owner is null)
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        else
            Owner = owner;

        AcceptButton.Content = confirmation ? "Да" : "ОК";
        AcceptButton.IsDefault = defaultYes;
        AcceptButton.IsCancel = !confirmation;
        DeclineButton.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
        DeclineButton.IsCancel = confirmation;
        DeclineButton.IsDefault = !defaultYes;
        FocusManager.SetFocusedElement(this, defaultYes ? AcceptButton : DeclineButton);
    }

    internal static bool Confirm(Window? owner, string message, string title, bool defaultYes = true) =>
        new MessageDialog(owner, message, title, confirmation: true, defaultYes).ShowDialog() == true;

    private Controls.MirrorPicker? deviceMirror;

    internal static bool ConfirmAction(Window? owner, string message, string title, string accept, string decline,
        Controls.MirrorPicker? mirror = null)
    {
        var dialog = new MessageDialog(owner, message, title, confirmation: true, defaultYes: false);
        dialog.AcceptButton.Content = accept;
        dialog.DeclineButton.Content = decline;
        if (mirror != null)
        {
            dialog.deviceMirror = mirror;
            ((System.Windows.Controls.StackPanel)dialog.MessageTextBlock.Parent).Children.Add(mirror);
        }
        return dialog.ShowDialog() == true;
    }

    internal static void ShowMessage(Window? owner, string message, string title) =>
        new MessageDialog(owner, message, title, confirmation: false, defaultYes: true).ShowDialog();

    internal static (string Choice, InvitationImportPlan Plan)? ConfirmInvitationChoice(Window owner,
        InvitationImportPlan original, string? selectedChoice, Func<string, Task<InvitationImportPlan>> preview)
    {
        var dialog = new MessageDialog(owner, $"{original.ServerLabel}\n\n{original.Conflict}",
            "Импорт приглашения", confirmation: true, defaultYes: false) { Width = 480 };
        dialog.AcceptButton.Content = "Импортировать";
        dialog.AcceptButton.IsDefault = true;
        dialog.AcceptButton.IsEnabled = false;
        dialog.DeclineButton.Content = "Отмена";
        dialog.DeclineButton.IsDefault = false;
        dialog.Choices.Visibility = Visibility.Visible;
        dialog.Choices.ItemsSource = original.Choices;
        dialog.Consequences.Visibility = Visibility.Visible;
        InvitationImportPlan? selectedPlan = null;
        dialog.Choices.SelectionChanged += async (_, _) =>
        {
            if (dialog.Choices.SelectedItem is not InvitationImportChoice choice) return;
            dialog.AcceptButton.IsEnabled = false;
            selectedPlan = null;
            dialog.Consequences.Text = "Проверяем выбранный профиль…";
            try
            {
                var plan = await preview(choice.Key);
                if (!dialog.IsVisible || !ReferenceEquals(dialog.Choices.SelectedItem, choice)) return;
                dialog.Consequences.Text = plan.IsEmpty ? "Доступ уже добавлен." : plan.Consequences;
                selectedPlan = plan;
                dialog.AcceptButton.IsEnabled = true;
            }
            catch (Exception error)
            {
                if (dialog.IsVisible && ReferenceEquals(dialog.Choices.SelectedItem, choice))
                    dialog.Consequences.Text = error is System.IO.IOException or InvalidOperationException
                        ? error.Message : "Не удалось проверить выбранный профиль.";
            }
        };
        dialog.Loaded += (_, _) =>
        {
            dialog.Choices.Focus();
            dialog.Choices.SelectedItem = original.Choices.FirstOrDefault(option => option.Key == selectedChoice);
        };
        return dialog.ShowDialog() == true && selectedPlan != null && dialog.Choices.SelectedItem is InvitationImportChoice selected
            ? (selected.Key, selectedPlan) : null;
    }

    private void AcceptButton_Click(object sender, RoutedEventArgs e)
    {
        if (AcceptButton.IsEnabled && (deviceMirror?.ValidateChoice() ?? true)) DialogResult = true;
    }
}
