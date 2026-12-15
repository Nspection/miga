using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Services;

namespace MIGA_Agent;

internal sealed class RemoveMigaWindow : Window
{
    internal string? Token { get; private set; }

    internal RemoveMigaWindow(string sshHost, ServerLifecycle.Result preview) : this(sshHost, preview, null) { }

    internal RemoveMigaWindow(string address, RemovalPlan plan) : this(address, null, plan) { }

    private RemoveMigaWindow(string sshHost, ServerLifecycle.Result? preview, RemovalPlan? plan)
    {
        Title = "Полностью удалить MIGA с VPS";
        Width = 610;
        Height = 525;
        MinWidth = 430;
        MinHeight = 375;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var pane = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
        Content = pane;
        var header = new TextBlock
        {
            Text = (plan == null ? $"SSH: {sshHost} · VPN: {preview!.Host}\n" : $"MIGA · {sshHost}\n") +
                   "Подключения оборвутся. Приглашения, состояние клиентов и ключи сервера будут удалены.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(header, Dock.Top);
        pane.Children.Add(header);

        var confirmation = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(confirmation, Dock.Bottom);
        pane.Children.Add(confirmation);
        var full = new CheckBox { Content = "Я понимаю, что данные и резервные копии MIGA будут удалены", Margin = new Thickness(0, 0, 0, 4) };
        confirmation.Children.Add(full);
        var fullInfo = new TextBlock
        {
            Text = "Также удаляются данные и резервные копии MIGA на сервере.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        confirmation.Children.Add(fullInfo);
        confirmation.Children.Add(new TextBlock
        {
            Text = $"Для подтверждения введите адрес сервера «{sshHost}»",
            TextWrapping = TextWrapping.Wrap
        });
        var entered = new TextBox { Margin = new Thickness(0, 5, 0, 10) };
        confirmation.Children.Add(entered);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        confirmation.Children.Add(actions);
        var cancel = new Button { Content = "Отмена", IsCancel = true, Padding = new Thickness(12, 6, 12, 6) };
        var remove = new Button
        {
            Content = "Полностью удалить MIGA", IsEnabled = false,
            Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0)
        };
        actions.Children.Add(cancel);
        actions.Children.Add(remove);

        var components = new TextBlock { TextWrapping = TextWrapping.Wrap };
        pane.Children.Add(new ScrollViewer { Content = components, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        void UpdateConfirmation() =>
            remove.IsEnabled = full.IsChecked == true && (plan != null || preview != null && ServerLifecycle.CanConfirmRemoval(preview)) &&
                string.Equals(entered.Text, sshHost, StringComparison.Ordinal);

        void ShowPreview(ServerLifecycle.Result selected)
        {
            components.Text = (string.IsNullOrEmpty(selected.Site) ? "" :
                $"Сайт {selected.Site} будет отключён. Данные сохранятся в архиве на VPS.\n\n") +
                "Остановить службы и отключить автозапуск\n" + Lines(selected.Units) +
                "\n\nУдалить файлы и состояние\n" + Lines(selected.Files) +
                (selected.Directories is { Length: > 0 } ? "\n\nУдалить каталоги MIGA и их содержимое\n" + Lines(selected.Directories) : "") +
                "\n\nУдалить цепочки вместе с внутренними правилами MIGA\n" + Lines(selected.Chains) +
                "\n\nУдалить переходы в эти цепочки\n" + Lines(selected.Hooks);
        }

        entered.TextChanged += (_, _) => UpdateConfirmation();
        remove.Click += (_, _) =>
        {
            if (!remove.IsEnabled || full.IsChecked != true || entered.Text != sshHost) return;
            Token = plan?.Token ?? preview?.Token;
            DialogResult = true;
        };
        full.Checked += (_, _) => UpdateConfirmation();
        full.Unchecked += (_, _) => UpdateConfirmation();
        if (plan != null) components.Text = plan.Summary;
        else ShowPreview(preview!);
    }

    private static string Lines(string[]? values) => values is { Length: > 0 } ? string.Join("\n", values) : "Нет";
}
