using MIGA_Agent.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace MIGA_Agent.Views.Dialogs;

public partial class CaptureDialog : Window
{
    private CapturePresentation view;
    private readonly Func<bool, Task<CaptureSnapshot>>? read;
    private CancellationTokenSource? operation;
    private bool canCancel;
    private bool backToChoice;
    private enum Step { Choice, Consent, Progress, Result }
    private Step step;
    internal bool Probed { get; private set; }
    internal CaptureSnapshot Latest => view.Snapshot;
    internal string Selection => Filter.IsChecked == true ? "winpkfilter" : "windivert";

    internal CaptureDialog(CapturePresentation view, bool diagnostics, bool retry = false, Func<bool, Task<CaptureSnapshot>>? read = null)
    {
        this.view = view;
        this.read = read;
        InitializeComponent();
        if (diagnostics)
        {
            Title = "Диагностика перехвата";
            Save.Visibility = Options.Visibility = ReturnHint.Visibility = Visibility.Collapsed;
            Cancel.Content = "Закрыть";
            foreach (var (label, value) in view.Diagnostics)
            {
                int row = Rows.RowDefinitions.Count;
                Rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var key = new TextBlock { Text = label, Margin = new Thickness(0, 0, 16, 5) };
                key.SetResourceReference(ForegroundProperty, "TextFillColorSecondaryBrush");
                var text = new TextBlock { Text = value, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
                Grid.SetRow(key, row);
                Grid.SetRow(text, row);
                Grid.SetColumn(text, 1);
                Rows.Children.Add(key);
                Rows.Children.Add(text);
            }
            Hint.Text = view.Warning.Length > 0 ? view.Warning :
                view.Actual.Length > 0 && view.Snapshot.Delivered ? "Доставку подтвердило тестовое приложение." :
                "Для подтверждения доставки нужен отдельный тест в приложении.";
            Loaded += (_, _) => Cancel.Focus();
            return;
        }

        Closing += (_, e) =>
        {
            if (operation == null) return;
            e.Cancel = true;
            if (canCancel) operation.Cancel();
        };
        ShowOptions(retry);
        Loaded += (_, _) => (Filter.IsChecked == true && Filter.IsEnabled ? Filter : Divert).Focus();
    }

    private void ShowOptions(bool retry)
    {
        step = Step.Choice;
        Title = "Перехват трафика";
        Options.Visibility = ReturnHint.Visibility = Visibility.Visible;
        Consent.Visibility = Visibility.Collapsed;
        Cancel.Content = "Отмена";
        Filter.IsEnabled = view.CanInstall || view.CanChooseFilter && (!Latest.Held || retry);
        (retry || view.Next == "WinpkFilter" ? Filter : Divert).IsChecked = true;
        UpdateChoice();
    }

    private void OptionChanged(object sender, RoutedEventArgs e) => UpdateChoice();

    private void UpdateChoice()
    {
        bool filter = Selection == "winpkfilter";
        bool offer = filter && view.CanInstall;
        Install.Content = "Установить драйвер";
        Install.Visibility = offer ? Visibility.Visible : Visibility.Collapsed;
        Save.Visibility = offer ? Visibility.Collapsed : Visibility.Visible;
        Save.IsEnabled = Latest.State != "legacy" && (!filter || Filter.IsEnabled && view.CanChooseFilter)
            && (Selection != Latest.Preference || Latest.Held);
        Hint.Text = offer ? view.Reason : view.CanChooseFilter && Filter.IsEnabled
            ? "WinpkFilter готов. При подключении MIGA ещё раз проверит совместимость."
            : view.Warning.Length > 0 ? view.Warning : "Текущий сеанс не изменится.";
    }

    private void OpenPage(string page)
    {
        try { Process.Start(new ProcessStartInfo("https://www.ntkernel.com/windows-packet-filter/" + page + "/")
            { UseShellExecute = true })?.Dispose(); }
        catch (Exception) { Hint.Text = "Не удалось открыть страницу NT KERNEL в браузере."; }
    }

    private void SourceClick(object sender, RoutedEventArgs e) => OpenPage("download");
    private void TermsClick(object sender, RoutedEventArgs e) => OpenPage("licensing");

    private void Status(string text, bool allowCancel)
    {
        canCancel = Cancel.IsEnabled = allowCancel;
        Hint.Text = text;
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || read == null) return;
        if (step == Step.Choice)
        {
            if (!view.CanInstall || Selection != "winpkfilter") return;
            step = Step.Consent;
            Options.Visibility = ReturnHint.Visibility = Visibility.Collapsed;
            Consent.Visibility = Visibility.Visible;
            Title = "Установить драйвер WinpkFilter?";
            Hint.Text = "";
            Install.Content = "Скачать и установить";
            Cancel.Focus();
            return;
        }
        if (step == Step.Result && backToChoice)
        {
            ShowOptions(true);
            Filter.Focus();
            return;
        }
        bool install = step == Step.Consent;
        step = Step.Progress;
        Consent.Visibility = Install.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        Title = "Проверка WinpkFilter";
        Cancel.Content = "Отмена";
        Status("Проверяем доступность драйвера…", true);
        using var cts = new CancellationTokenSource();
        operation = cts;
        string message = "";
        try
        {
            await ProbeAsync();
            if (install && view.CanInstall && !cts.IsCancellationRequested)
            {
                Title = "Установка WinpkFilter";
                Status("Загрузка пакета NT KERNEL…", true);
                message = await Task.Run(() => DriverInstall.Run(cts.Token,
                    (text, cancel) => Dispatcher.Invoke(() => Status(text, cancel))));
                Status("Проверяем доступность драйвера…", false);
                await ProbeAsync();
            }
            if (cts.IsCancellationRequested) message = DriverInstall.Cancelled;
            if (message.Length == 0) message = view.CanChooseFilter ? "WinpkFilter готов к работе. Текущий сеанс не изменён."
                : view.Reason.Length > 0 ? view.Reason : "Готовность не подтверждена. Повторите проверку.";
        }
        catch (Exception)
        {
            view = new(view.Snapshot with { Ready = false, Reason = "unknown" }, view.Empty);
            message = (message + " " + CapturePresentation.Unknown).Trim();
        }
        finally
        {
            operation = null;
            Progress.Visibility = Visibility.Collapsed;
            step = Step.Result;
            Title = "Результат проверки WinpkFilter";
            Cancel.IsEnabled = true;
            Cancel.Content = "Закрыть";
            Hint.Text = message;
            backToChoice = view.CanChooseFilter || !install && view.CanInstall;
            Install.Content = backToChoice ? "К выбору драйвера" : "Проверить снова";
            Install.Visibility = Visibility.Visible;
            Cancel.Focus();
        }
    }

    private async Task ProbeAsync()
    {
        Probed = true;
        view = new(await read!(true), view.Empty);
    }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (step == Step.Choice && Save.IsEnabled) DialogResult = true;
    }
}
