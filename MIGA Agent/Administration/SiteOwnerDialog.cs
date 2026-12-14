using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace MIGA_Agent.Views.Dialogs;

/// <summary>
/// MIGA-11 §2.2: the first-owner dialog for a new full portal. The login and password are
/// generated and editable; the login format is validated locally and checked with the
/// read-only <c>site-owner-check</c> command (the password is never sent there). The password
/// is sent to the server only later, through the stdin JSON path of site-mode.
/// </summary>
internal sealed class SiteOwnerDialog : Window
{
    private readonly Func<string, CancellationToken, Task<OwnerLoginState>> _checkLogin;
    private readonly TextBox _login = new()
    {
        MaxLength = 64,
        MinWidth = 240,
        FontFamily = new FontFamily("Consolas"),
    };
    private readonly PasswordBox _password = new()
    {
        MaxLength = 72,
        MinWidth = 200,
        FontFamily = new FontFamily("Consolas"),
    };
    private readonly TextBox _passwordShown = new()
    {
        MaxLength = 72,
        MinWidth = 200,
        FontFamily = new FontFamily("Consolas"),
        Visibility = Visibility.Collapsed,
    };
    private readonly Button _show = new() { Content = "Показать", MinWidth = 86, Padding = new Thickness(10, 4, 10, 4) };
    private readonly Button _copyLogin = new() { Content = "Копировать логин", Padding = new Thickness(10, 4, 10, 4) };
    private readonly Button _copyPassword = new() { Content = "Копировать пароль", Padding = new Thickness(10, 4, 10, 4) };
    private readonly TextBlock _loginError = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock _passwordError = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button _submit;
    private readonly Button _cancel = new() { Content = "Отмена", MinWidth = 100, Padding = new Thickness(12, 5, 12, 5), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
    private CancellationTokenSource? _checking;
    private bool _busy;
    private bool _closed;
    private bool _accepted;
    private bool _showPassword;

    internal string? ResultLogin { get; private set; }
    internal string? ResultPassword { get; private set; }
    internal string Login => _login.Text.Trim();
    internal string CurrentPassword => _showPassword ? _passwordShown.Text : _password.Password;

    internal SiteOwnerDialog(string origin, string submitLabel,
        Func<string, CancellationToken, Task<OwnerLoginState>> checkLogin)
    {
        _checkLogin = checkLogin;
        _submit = new Button
        {
            Content = submitLabel,
            MinWidth = 130,
            Padding = new Thickness(12, 5, 12, 5),
            IsDefault = true,
            FontWeight = FontWeights.SemiBold,
        };
        Title = "Первый владелец сайта";
        Width = 560;
        MaxWidth = SystemParameters.WorkArea.Width;
        SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 30;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
        SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
        _loginError.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        _passwordError.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        _login.TextChanged += (_, _) => _loginError.Text = "";
        _password.PasswordChanged += (_, _) => _passwordError.Text = "";
        _passwordShown.TextChanged += (_, _) => _passwordError.Text = "";
        _login.Text = SiteOwnerRules.GenerateLogin();
        SetPassword(SiteOwnerRules.GeneratePassword());
        _show.Click += (_, _) => TogglePassword();
        _copyLogin.Click += (_, _) => Copy(Login, "Логин скопирован.");
        _copyPassword.Click += (_, _) => Copy(CurrentPassword, "Пароль скопирован.");
        _submit.Click += async (_, _) => await SubmitAsync();
        _cancel.Click += (_, _) => Close();
        AutomationProperties.SetName(_login, "Логин владельца");
        AutomationProperties.SetName(_password, "Пароль владельца");
        AutomationProperties.SetName(_passwordShown, "Пароль владельца");
        AutomationProperties.SetName(_submit, submitLabel);
        Content = BuildLayout(origin);
        Loaded += (_, _) =>
        {
            _login.Focus();
            _login.SelectAll();
        };
        Closing += (_, _) =>
        {
            _closed = true;
            _checking?.Cancel();
        };
        Closed += (_, _) =>
        {
            _password.Password = "";
            _passwordShown.Text = "";
        };
    }

    private FrameworkElement BuildLayout(string origin)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock
        {
            Text = "Первый владелец сайта",
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
        var site = string.IsNullOrWhiteSpace(origin) ? "" : origin.TrimEnd('/') + "/";
        panel.Children.Add(new TextBlock
        {
            Text = $"Создаём полный портал на {site}. Логин и пароль сгенерированы — их можно изменить до создания сайта.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        panel.Children.Add(new Label { Content = "_Логин", Target = _login, Padding = new Thickness(0, 0, 0, 2) });
        var loginRow = new WrapPanel();
        loginRow.Children.Add(_login);
        loginRow.Children.Add(_copyLogin);
        panel.Children.Add(loginRow);
        panel.Children.Add(Hint(SiteOwnerRules.LoginHint));
        panel.Children.Add(_loginError);
        panel.Children.Add(new Label { Content = "_Пароль", Target = _password, Padding = new Thickness(0, 8, 0, 2) });
        var passwordRow = new Grid();
        passwordRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        passwordRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        passwordRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        passwordRow.Children.Add(_password);
        passwordRow.Children.Add(_passwordShown);
        Grid.SetColumn(_show, 1);
        _show.Margin = new Thickness(8, 0, 0, 0);
        passwordRow.Children.Add(_show);
        Grid.SetColumn(_copyPassword, 2);
        _copyPassword.Margin = new Thickness(8, 0, 0, 0);
        passwordRow.Children.Add(_copyPassword);
        panel.Children.Add(passwordRow);
        panel.Children.Add(Hint(SiteOwnerRules.PasswordHint));
        panel.Children.Add(_passwordError);
        panel.Children.Add(_status);
        panel.Children.Add(new TextBlock
        {
            Text = "Enter — создать, Esc — отмена. Фокус остаётся в диалоге.",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(20, 0, 20, 16),
        };
        buttons.Children.Add(_cancel);
        buttons.Children.Add(_submit);
        var layout = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        });
        return layout;
    }

    private static TextBlock Hint(string text)
    {
        var hint = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return hint;
    }

    private void SetPassword(string value)
    {
        if (_showPassword) _passwordShown.Text = value;
        else _password.Password = value;
    }

    private void TogglePassword()
    {
        _showPassword = !_showPassword;
        if (_showPassword)
        {
            _passwordShown.Text = _password.Password;
            _passwordShown.Visibility = Visibility.Visible;
            _password.Visibility = Visibility.Collapsed;
            _show.Content = "Скрыть";
            _passwordShown.Focus();
            _passwordShown.CaretIndex = _passwordShown.Text.Length;
        }
        else
        {
            _password.Password = _passwordShown.Text;
            _passwordShown.Text = "";
            _password.Visibility = Visibility.Visible;
            _passwordShown.Visibility = Visibility.Collapsed;
            _show.Content = "Показать";
            _password.Focus();
        }
    }

    private void Copy(string value, string message)
    {
        if (string.IsNullOrEmpty(value)) return;
        try
        {
            Clipboard.SetText(value);
            _status.Text = message;
        }
        catch (Exception error)
        {
            _status.Text = "Не удалось скопировать: " + error.Message;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _login.IsEnabled = !busy;
        _password.IsEnabled = !busy;
        _passwordShown.IsEnabled = !busy;
        _show.IsEnabled = !busy;
        _copyLogin.IsEnabled = !busy;
        _copyPassword.IsEnabled = !busy;
        _submit.IsEnabled = !busy;
    }

    private async Task SubmitAsync()
    {
        if (_busy || _closed) return;
        var login = Login;
        var password = CurrentPassword;
        _loginError.Text = SiteOwnerRules.LoginError(login) ?? "";
        _passwordError.Text = SiteOwnerRules.PasswordError(password) ?? "";
        if (_loginError.Text.Length > 0 || _passwordError.Text.Length > 0)
        {
            if (_loginError.Text.Length > 0) _login.Focus(); else FocusPassword();
            return;
        }
        SetBusy(true);
        _status.Text = "Проверяем логин…";
        _checking = new CancellationTokenSource();
        try
        {
            var state = await _checkLogin(login, _checking.Token).ConfigureAwait(true);
            if (_closed) return;
            if (state == OwnerLoginState.Available)
            {
                ResultLogin = login;
                ResultPassword = CurrentPassword;
                _accepted = true;
            }
            else if (state is OwnerLoginState.Invalid or OwnerLoginState.Taken)
            {
                var message = state == OwnerLoginState.Taken
                    ? "Этот логин уже занят. Выберите другой."
                    : SiteOwnerRules.AvailabilityError(state);
                _loginError.Text = message;
                _login.Focus();
                _login.SelectAll();
                _status.Text = "";
            }
            else
            {
                _status.Text = "Не удалось проверить логин. Проверьте подключение и повторите.";
            }
        }
        catch (OperationCanceledException)
        {
            if (!_closed) _status.Text = "Проверка отменена.";
        }
        catch (Exception error)
        {
            if (!_closed) _status.Text = "Не удалось проверить логин: " + error.Message;
        }
        finally
        {
            _checking?.Dispose();
            _checking = null;
            if (!_closed) SetBusy(false);
        }
        if (_accepted && !_closed)
        {
            DialogResult = true;
            Close();
        }
    }

    private void FocusPassword()
    {
        if (_showPassword) _passwordShown.Focus();
        else _password.Focus();
    }
}
