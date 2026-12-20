using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views.Dialogs;

internal sealed class InvitationSourceWindow : Window
{
    private ICommand? _selected;

    internal InvitationSourceWindow(Window owner, ServerTabViewModel server)
    {
        Owner = owner;
        DataContext = server;
        Title = server.InvitationMenuTitle;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var sources = new StackPanel { Margin = new Thickness(16) };
        var picker = MigaAddServerWindow.CreatePicker(owner, server);
        foreach (var (label, command) in new (string, ICommand)[]
        {
            ("Открыть файл…", server.ImportInvitationCommand),
            ("Вставить текст…", server.PasteInvitationCommand),
            ("Изображение QR…", server.ImportQrCommand)
        })
        {
            var button = new Button
            {
                Content = label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(16, 5, 16, 5),
                Margin = new Thickness(0, 2, 0, 2),
                IsEnabled = command.CanExecute(null)
            };
            button.Click += (_, _) =>
            {
                if (!picker.ValidateChoice()) return;
                _selected = command;
                server.PendingMirrorSelection = (true, picker.SelectedId);
                DialogResult = true;
            };
            sources.Children.Add(button);
        }
        if (server.FixedTransport)
            sources.Children.Add(new TextBlock { Text = server.PinnedPort != 0 ? "Через зеркало · " + server.ServerIp : "Напрямую" });
        else sources.Children.Add(picker);
        var save = new Button { Content = "Сохранить", HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(12, 5, 12, 5), Visibility = Visibility.Collapsed };
        picker.SelectionApplied += (_, _) => save.Visibility =
            !server.RequiresInvitation && server.MirrorProfileId != picker.SelectedId ? Visibility.Visible : Visibility.Collapsed;
        save.Click += async (_, _) =>
        {
            if (!picker.ValidateChoice()) return;
            if (picker.SelectedId != null && owner is MainWindow main)
            {
                sources.IsEnabled = false;
                var warning = await main.SshMirrorWarningAsync(server.ProfileId);
                sources.IsEnabled = true;
                if (!IsVisible) return;
                if (warning != null)
                {
                    picker.ShowError(warning);
                    return;
                }
            }
            server.MirrorProfileId = picker.SelectedId;
            DialogResult = true;
        };
        sources.Children.Add(save);
        Content = sources;
        KeyDown += (_, eventArgs) =>
        {
            if (eventArgs.Key != Key.Escape) return;
            eventArgs.Handled = true;
            DialogResult = false;
        };
    }

    internal async void Open()
    {
        if (ShowDialog() == true && _selected?.CanExecute(null) == true)
        {
            try
            {
                if (_selected is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand asyncCommand)
                    await asyncCommand.ExecuteAsync(null);
                else _selected.Execute(null);
            }
            finally { if (DataContext is ServerTabViewModel tab) tab.PendingMirrorSelection = default; }
        }
    }
}
