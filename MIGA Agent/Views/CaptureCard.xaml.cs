using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent.Views;

public partial class CaptureCard : UserControl
{
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Func<bool, Task<CaptureSnapshot>> read;
    private readonly Func<long, string, bool, Task<CaptureSnapshot>> save;
    private CaptureSnapshot? current;
    private CaptureSnapshot? previous;
    private string feedback = "";
    private bool busy;
    private bool modal;
    private int generation;
    private bool polling;
    private bool Empty => DataContext is MainViewModel { HasSavedClientProfiles: false };

    public CaptureCard() : this(CaptureControl.ReadAsync, CaptureControl.SaveAsync) { }

    internal CaptureCard(Func<bool, Task<CaptureSnapshot>> read, Func<long, string, bool, Task<CaptureSnapshot>> save)
    {
        this.read = read;
        this.save = save;
        InitializeComponent();
        refresh.Tick += async (_, _) => await RefreshAsync();
        Render();
    }

    private async void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        refresh.IsEnabled = IsVisible;
        if (IsVisible) await RefreshAsync();
    }

    private static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void Render()
    {
        var view = current == null ? null : new CapturePresentation(current, Empty);
        Current.Text = view?.Current ?? "Статус неизвестен";
        NextMode.Text = view?.Next ?? "Нет данных";
        DefaultLabel.Text = current?.Preference == "default" ? " · По умолчанию" : "";
        SavedCaption.Visibility = SavedMode.Visibility = ShowWhen(current?.Held == true
            || current is { State: "legacy", Preference: "winpkfilter" });
        Warning.Text = view?.Warning ?? "";
        WarningBox.Visibility = ShowWhen(Warning.Text.Length > 0);
        Feedback.Text = feedback.Length > 0 ? feedback : view?.Hint ?? "";
        Feedback.Visibility = ShowWhen(Feedback.Text.Length > 0);
        Return.Visibility = ShowWhen(current is { Preference: "winpkfilter", State: not "legacy" });
        Undo.Visibility = ShowWhen(previous != null && current?.State is not ("service" or "legacy")
            && (previous.Preference != "winpkfilter" || previous.Held || view?.CanChooseFilter == true));
        Site.Visibility = ShowWhen(current?.Reason == "missing");
        Check.Content = current?.Held == true ? "Проверить WinpkFilter" : "Проверить снова";
        Check.Visibility = ShowWhen(current == null || current.Held || current.State is not ("service" or "legacy" or "pending")
            && (Warning.Text.Length > 0 || !current.Ready));
        Choose.IsEnabled = Details.IsEnabled = current != null && !busy;
        Undo.IsEnabled = Return.IsEnabled = Check.IsEnabled = !busy;
    }

    internal async Task RefreshAsync(bool check = false)
    {
        if (busy || modal || polling && !check) return;
        int request = ++generation;
        polling = true;
        if (check)
        {
            busy = true;
            feedback = "Проверяем WinpkFilter…";
            Render();
        }
        try
        {
            var latest = await read(check);
            if (request != generation) return;
            if (latest.Revision != current?.Revision || latest.State != current?.State || latest.Actual != current?.Actual)
            {
                previous = null;
                feedback = "";
            }
            if (latest.Ready != current?.Ready || latest.Reason != current?.Reason || latest.Held != current?.Held || Empty)
                feedback = "";
            current = latest;
            if (check)
            {
                feedback = new CapturePresentation(latest, Empty).CanChooseFilter
                    ? "Проверка завершена. WinpkFilter готов к работе."
                    : "Готовность WinpkFilter не подтверждена.";
            }
        }
        catch (Exception)
        {
            if (request != generation) return;
            current = previous = null;
            feedback = CapturePresentation.Unknown;
        }
        finally
        {
            if (request == generation)
            {
                polling = busy = false;
                Render();
            }
        }
    }

    // Ignore background responses predating an explicit user action.
    private void DiscardPoll()
    {
        generation++;
        polling = false;
    }

    private async Task StoreAsync(string preference, bool held = false, bool undo = false)
    {
        if (busy || modal || current == null) return;
        DiscardPoll();
        busy = true;
        feedback = "Сохраняем выбор…";
        Render();
        try
        {
            var result = await save(current.Revision, preference, held);
            previous = undo ? null : current;
            current = result;
            feedback = result.Reconciled ? "Ответ не получен. Сохранённый выбор подтверждён при повторном чтении."
                : (undo ? "Выбор отменён." : "Сохранено на этом ПК.") + (result.State switch
            {
                "active" => " Текущий сеанс продолжается.",
                "service" or "off" => " VPN не запускается.",
                _ => ""
            });
        }
        catch (Exception ex)
        {
            current = previous = null;
            feedback = ex switch
            {
                Win32Exception { NativeErrorCode: 1223 } => "Возврат отменён. Обновите статус.",
                InvalidOperationException => "Выбор не сохранён. Проверьте текущее состояние и повторите действие.",
                _ => CapturePresentation.Unknown
            };
        }
        finally
        {
            busy = false;
            Render();
        }
    }

    private async Task ShowDialogAsync(bool diagnostics, bool retry = false)
    {
        if (busy || modal || current == null || Window.GetWindow(this) is not { } owner) return;
        DiscardPoll();
        var dialog = new CaptureDialog(new(current, Empty), diagnostics, retry)
            { Owner = owner, Width = owner.ActualWidth, Height = owner.ActualHeight };
        modal = true;
        bool accepted;
        try { accepted = dialog.ShowDialog() == true; }
        finally { modal = false; }
        if (accepted) await StoreAsync(dialog.Selection);
    }

    private async void ChooseClick(object sender, RoutedEventArgs e) => await ShowDialogAsync(false);
    private async void DetailsClick(object sender, RoutedEventArgs e) => await ShowDialogAsync(true);
    private async void ReturnClick(object sender, RoutedEventArgs e) => await StoreAsync("windivert");

    private async void UndoClick(object sender, RoutedEventArgs e)
    {
        if (previous != null) await StoreAsync(previous.Preference, previous.Held, undo: true);
    }

    private async void CheckClick(object sender, RoutedEventArgs e)
    {
        bool retry = current?.Held == true;
        await RefreshAsync(check: true);
        if (retry && IsVisible && current is { Held: true } && new CapturePresentation(current, Empty).CanChooseFilter)
            await ShowDialogAsync(false, retry: true);
    }

    private void SiteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.ntkernel.com/windows-packet-filter/") { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception)
        {
            feedback = "Не удалось открыть сайт разработчика ntkernel.com в браузере.";
            Render();
        }
    }
}
