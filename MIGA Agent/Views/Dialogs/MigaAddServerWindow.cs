using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using MIGA_Agent.Controls;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

internal sealed class MigaAddServerWindow : Window
{
    internal enum Method { Import, Ssh }

    private (Method Method, string? Payload)? selection;
    internal string? MirrorId { get; private set; }

    internal static MirrorPicker CreatePicker(Window owner, ServerTabViewModel? target = null, bool administration = false)
    {
        var picker = new MirrorPicker { Width = 238, HorizontalAlignment = HorizontalAlignment.Left };
        var rows = (owner.DataContext as MainViewModel)?.Servers;
        var id = target?.ProfileId;
        var options = rows?.Where(s => s.CanUseAsMirror && s.MirrorProfileId == null &&
            s != target && s.ProfileId != id && !string.Equals(s.ServerIp, target?.ServerIp, StringComparison.OrdinalIgnoreCase) &&
            (administration || id == null || !rows.Any(other => other.MirrorProfileId == id || other.AdminMirrorProfileId == id)))
            .Select(s => new MirrorOption(s.ProfileId!, s.DisplayName, s.ServerIp));
        picker.Configure(options ?? [], administration ? target?.AdminMirrorProfileId : target?.MirrorProfileId);
        if (!administration && id != null && owner is MainWindow main)
        {
            picker.Loaded += async (_, _) =>
            {
                picker.IsEnabled = false;
                var warning = await main.SshMirrorWarningAsync(id);
                picker.IsEnabled = true;
                if (warning == null) return;
                picker.IsEligible = _ => false;
                if (picker.MirrorEnabled) picker.ShowError(warning);
                picker.ModeChanged += (_, _) => { if (picker.MirrorEnabled) picker.ShowError(warning); };
            };
        }
        return picker;
    }

    internal MigaAddServerWindow(Window owner, Func<Window, string?>? pickFile = null, bool administration = false,
        ServerTabViewModel? replacement = null)
    {
        Owner = owner;
        Title = administration ? "Импорт административного приглашения" : "Добавить сервер";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = new Thickness(18) };
        var actions = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
        body.Children.Add(actions);
        Button Add(string title, int spacing = 6)
        {
            var button = new Button
            {
                Content = title,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(20, 6, 20, 6),
                Margin = new Thickness(0, 0, 0, spacing)
            };
            actions.Children.Add(button);
            return button;
        }
        var vps = administration ? null : Add("Новый сервер");
        var file = Add("Из файла");
        var text = Add("Ввести текст");
        var qr = Add("Добавить по QR", 0);
        var input = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 144,
            Padding = new Thickness(8),
            IsUndoEnabled = false,
            SpellCheck = { IsEnabled = false }
        };
        var submit = new Button { Content = "Продолжить", Padding = new Thickness(14, 6, 14, 6), IsEnabled = false };
        var back = new Button { Style = (Style)FindResource("MigaBackButton"), Margin = new Thickness(8,0,0,0) };
        var editor = new StackPanel
        {
            Width = Math.Min(420, Math.Max(100, MaxWidth - 80)),
            Visibility = Visibility.Collapsed,
            Children =
            {
                new Label { Content = "Вставьте текст приглашения", Target = input },
                input,
                new WrapPanel { Margin = new Thickness(0,12,0,0), Children = { submit, back } }
            }
        };
        body.Children.Add(editor);
        var picker = CreatePicker(owner, replacement, administration);
        if (replacement?.FixedTransport == true)
            body.Children.Add(new TextBlock { Text = replacement.PinnedPort > 0 ? "Через зеркало · " + replacement.ServerIp : "Напрямую" });
        else body.Children.Add(picker);
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var notifications = NotificationHost.Attach(this);
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };

        void Finish(Method method, string? value = null)
        {
            bool fixedPath = value?.TrimStart().StartsWith("miga37:", StringComparison.Ordinal) == true;
            if (!fixedPath && !picker.ValidateChoice()) return;
            MirrorId = fixedPath ? null : picker.SelectedId;
            selection = (method, value);
            DialogResult = true;
        }

        text.Click += (_, _) =>
        {
            actions.Visibility = Visibility.Collapsed;
            editor.Visibility = Visibility.Visible;
            UpdateLayout();
            input.Focus();
        };
        back.Click += (_, _) =>
        {
            input.Clear();
            editor.Visibility = Visibility.Collapsed;
            actions.Visibility = Visibility.Visible;
            text.Focus();
        };
        Closed += (_, _) => input.Clear();
        input.TextChanged += (_, _) => submit.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        submit.Click += (_, _) =>
        {
            string payload;
            try { payload = ClientFileActivation.ReadInvitationText(input.Text); }
            catch (InvalidDataException)
            {
                notifications.Show("Приглашение", "Проверьте текст приглашения. Вставьте его целиком (до 1 МиБ).", NotificationKind.Error);
                input.Focus();
                return;
            }
            Finish(Method.Import, payload);
        };

        if (vps != null) vps.Click += (_, _) => Finish(Method.Ssh);
        file.Click += async (_, _) =>
        {
            string? path = (pickFile ?? PickMigaFile)(this);
            if (path == null) return;
            actions.IsEnabled = false;
            try
            {
                string value = await ClientFileActivation.ReadSelectedFileAsync(path);
                if (IsVisible) Finish(Method.Import, value);
            }
            catch (Exception error)
            {
                notifications.Show("Приглашение", error is InvalidDataException ? error.Message :
                    "Не удалось открыть данные MIGA или изображение QR-кода.", NotificationKind.Error);
            }
            finally { actions.IsEnabled = true; }
        };
        qr.Click += (_, _) =>
        {
            if (new MigaQrScanWindow(this).Read() is { } data) Finish(Method.Import, data);
        };
    }

    private static string? PickMigaFile(Window owner)
    {
        var picker = new OpenFileDialog
        {
            Title = "Открыть файл с данными MIGA или QR-кодом",
            Filter = "Данные MIGA и изображения (*.miga;*.png;*.jpg;*.jpeg;*.bmp)|*.miga;*.png;*.jpg;*.jpeg;*.bmp"
        };
        return picker.ShowDialog(owner) == true ? picker.FileName : null;
    }

    internal (Method Method, string? Payload)? Read()
    {
        try { return ShowDialog() == true ? selection : null; }
        finally { selection = null; }
    }
}
