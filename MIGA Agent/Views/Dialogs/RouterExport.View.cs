using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

internal sealed partial class RouterExport
{
    private Window window = null!;
    private readonly StackPanel panel = new() { Margin = new Thickness(16) };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ContentControl view = new();
    private bool open = true, selected, busy, saved, closing;
    private int generation, started;
    private bool Active => open && selected && started == generation;
    private const string Offline = "Нет связи с сервером. Актуальность конфигурации не проверена";

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    internal void Attach(Window owner)
    {
        window = owner;
        var styles = new ResourceDictionary
        {
            Source = new Uri("/MIGA;component/Views/Dialogs/RouterExportStyles.xaml", UriKind.Relative)
        };
        panel.Resources.MergedDictionaries.Add(styles);
        panel.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (window.Content is UIElement original)
        {
            window.Content = null;
            var tabs = new TabControl
            {
                Template = (ControlTemplate)styles["RouterTabs"],
                ItemContainerStyle = (Style)styles["RouterTab"]
            };
            tabs.Resources.MergedDictionaries.Add(styles);
            tabs.Items.Add(new TabItem { Header = "MIGA", Content = original });
            var router = new TabItem { Header = "AmneziaWG", Content = scroll };
            tabs.Items.Add(router);
            tabs.SelectedIndex = 0;
            tabs.SelectionChanged += (_, e) =>
            {
                if (e.OriginalSource != tabs) return;
                selected = tabs.SelectedItem == router;
                generation++;
                view.Content = null;
                Render();
            };
            window.Content = tabs;
        }
        else
        {
            selected = true;
            window.Content = scroll;
        }
        window.MinWidth = 320;
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (!SetWindowDisplayAffinity(handle, 0x11)) SetWindowDisplayAffinity(handle, 1);
        };
        window.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape) { args.Handled = true; window.Close(); }
        };
        window.Closing += (_, args) =>
        {
            if (busy) { args.Cancel = true; return; }
            if (config == null || saved) return;
            args.Cancel = true;
            if (window.Content is TabControl tabs) tabs.SelectedIndex = 1;
            closing = true;
            view.Content = null;
            Render();
        };
        window.Closed += (_, _) => { open = false; config = null; view.Content = null; };
        try { ReadPending(); }
        catch (Exception) { blocked = true; Notice("Не удалось прочитать журнал выдачи. Проверьте прежнюю операцию."); }
        Render();
    }

    private void Notice(string value) => message.Text = value;
    private void Render()
    {
        panel.Children.Clear();
        void Label(string value) => panel.Children.Add(new TextBlock
        {
            Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        void Add(string caption, Func<Task> action)
        {
            var button = new Button
            {
                Content = caption, Margin = new Thickness(0, 4, 0, 4), MinHeight = 36,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(10, 7, 10, 7),
                ContentTemplate = (DataTemplate)panel.FindResource("RouterCaption")
            };
            if (caption is "Сохранить .conf" or "Проверить результат" or "Копировать")
            {
                button.SetResourceReference(Control.TemplateProperty, "PrimaryActionTemplate");
                button.SetResourceReference(Control.BackgroundProperty, "AccentFillColorDefaultBrush");
                button.SetResourceReference(Control.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
                button.FontWeight = FontWeights.SemiBold;
            }
            button.Click += async (_, _) =>
            {
                if (busy || !selected || !open) return;
                busy = true;
                started = generation;
                view.Content = null;
                Notice("");
                Render();
                try { await action(); }
                catch (Exception) { Notice("Не удалось выполнить действие. Проверьте связь, состояние устройства и права доступа."); }
                finally { busy = false; if (open) Render(); }
            };
            panel.Children.Add(button);
        }
        Label(target.Description);
        if (previousLabel != null && device == null) Label("Перевыпуск · " + previousLabel);
        panel.Children.Add(new TextBlock
        {
            Text = $"{name} · для роутера или клиента AmneziaWG", FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 12)
        });
        var warning = new Border
        {
            Padding = new Thickness(12), CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 0, 8),
            Child = new TextBlock
            {
                Text = "Профиль содержит закрытый ключ. Все форматы дают один доступ. Подключив MIGA и роутер одновременно, вы займёте два места.",
                TextWrapping = TextWrapping.Wrap
            }
        };
        warning.SetResourceReference(Border.BackgroundProperty, "RouterTint");
        panel.Children.Add(warning);
        if (device != null) Label($"Роутер · {address} · ID {device}");
        if (offline) Label(Offline);
        if (message.Text.Length > 0) panel.Children.Add(message);
        if (busy) { Label("Проверяем и готовим конфигурацию…"); return; }
        if (blocked) return;
        if (pending != null)
        {
            Label($"Результат неизвестен. Проверьте операцию № {pending.Request:N} перед повтором.");
            Add("Проверить результат", RecoverAsync);
            if (manualReview != null)
            {
                Label(manualReview);
                Add("Завершить ручную сверку", FinishManualReviewAsync);
            }
            return;
        }
        if (revokePending)
        {
            Label("Отзыв не подтверждён. Проверьте состояние устройства.");
            Add("Проверить результат", async () => { await VerifyAsync(); });
            Add("Закрыть без сохранения", Finish);
            return;
        }
        if (closing)
        {
            Label("После закрытия копия ключа будет недоступна. Устройство останется активным. Показ QR и копирование не подтверждают импорт.");
            Add("Сохранить .conf", () => FormatAsync("file"));
            Add("Вернуться", () => { closing = false; return Task.CompletedTask; });
            Add("Копия уже получена", Finish);
            Add("Закрыть без сохранения", Finish);
            Add("Отозвать устройство", async () =>
            {
                if (!MessageDialog.Confirm(window, $"Отозвать роутер {name} · {address} · ID {device}?", window.Title)) return;
                revokePending = true;
                await request(Guid.NewGuid(), "access", "revoke_device", new Dictionary<string, object?>
                    { ["id"] = target.Id, ["device_id"] = device });
                config = null;
                await Finish();
            });
            return;
        }
        if (config != null) Add("Обновить состояние", async () =>
        {
            if (await VerifyAsync() && !offline) Notice("Устройство действует.");
        });
        Add("Сохранить .conf", () => FormatAsync("file"));
        Add("Показать и скопировать текст", () => FormatAsync("text"));
        Add("Показать QR-код", () => FormatAsync("qr"));
        if (view.Content is TextBlock) Add("Копировать", () => FormatAsync("copy"));
        panel.Children.Add(view);
        if (config != null)
            Label("Перед импортом .conf в Keenetic проверьте, поддерживает ли прошивка выбранную версию AmneziaWG. Правила MIGA не переносятся.");
    }

    private Task Finish()
    {
        saved = true;
        window.Dispatcher.InvokeAsync(window.Close);
        return Task.CompletedTask;
    }

    private async Task FormatAsync(string format)
    {
        if (blocked || !Active || revokePending) return;
        if (config == null) await IssueAsync();
        if (!Active || config == null || !await VerifyAsync()) return;
        if (offline && !Confirm(Offline + "\nИспользовать полученную копию?")) return;
        switch (format)
        {
            case "file":
                var save = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = "MIGA.conf", Filter = "AmneziaWG|*.conf", DefaultExt = ".conf", OverwritePrompt = true
                };
                if (save.ShowDialog(window) != true || !Active) return;
                if (!await VerifyAsync() || offline && !MessageDialog.Confirm(window, Offline + "\nСохранить копию?", window.Title)) return;
                try { RouterProfile.Save(save.FileName, config!); }
                catch (Exception) { Notice("Не удалось сохранить файл. Выберите другое имя или папку."); return; }
                saved = true;
                Notice("Файл сохранён.");
                if (closing) await Finish();
                break;
            case "qr":
                try { view.Content = new Image { Source = InvitationWindow.CreateTextQr(config!), MaxWidth = 440 }; }
                catch (Exception) { Notice("Конфигурация не помещается в QR. Сохраните файл или скопируйте текст."); }
                break;
            case "text":
                view.Content = new TextBlock { Text = config, TextWrapping = TextWrapping.Wrap };
                break;
            case "copy":
                try
                {
                    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) &&
                        !MessageDialog.Confirm(window, "Буфер может сохранить копию в истории или облаке. Копировать?", window.Title)) return;
                    var data = new DataObject();
                    data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
                    data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
                    data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
                    data.SetText(config!, TextDataFormat.UnicodeText);
                    Clipboard.SetDataObject(data, true);
                    Notice("Скопировано. Очистите буфер обмена после импорта.");
                }
                catch (Exception) { Notice("Буфер недоступен. Сохраните файл или покажите QR-код."); }
                break;
        }
    }
}
