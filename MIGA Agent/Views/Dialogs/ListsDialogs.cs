using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;

namespace MIGA_Agent.Views.Dialogs;

/// <summary>W1, W7, W11 dialogs. All texts follow NAMED_LISTS_DESIGN.md §3.2/§4.4.</summary>
internal static class ListsDialogs
{
    internal static bool ConfirmMode(Window? owner, bool enable, string? warning)
    {
        var window = new Window
        {
            Title = enable ? "Включить маршруты по спискам?" : "Выключить маршруты по спискам?",
            Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var body = new StackPanel { Margin = new Thickness(18), Width = 460 };
        body.Children.Add(new TextBlock
        {
            Text = enable
                ? "Текущие правила станут списками — по одному на сервер. Обычные правила сохранятся и вернутся при выключении режима."
                : "Вернутся правила по серверам. Списки сохранятся.",
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrEmpty(warning))
            body.Children.Add(new TextBlock
            {
                Text = warning, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0), Foreground = System.Windows.Media.Brushes.DarkGoldenrod,
            });
        body.Children.Add(Buttons(window, enable ? "Включить" : "Выключить", "Отмена"));
        window.Content = body;
        return window.ShowDialog() == true;
    }

    /// <summary>
    /// v1 settings export drops the named list library. Warn before the save dialog: cancel must not
    /// create a file or open the export at all.
    /// </summary>
    internal static bool ConfirmV1ExportWithoutLists(Window? owner)
    {
        var window = new Window
        {
            Title = "Экспорт без именованных списков", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        var body = new StackPanel { Margin = new Thickness(18), Width = 470 };
        body.Children.Add(new TextBlock
        {
            Text = "Файл перенесёт обычные настройки и правила маршрутизации. Именованные списки " +
                   "в него не войдут и останутся на этом устройстве.",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = "Перенос списков между устройствами появится в следующей версии.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Foreground = System.Windows.Media.Brushes.DarkGoldenrod,
        });
        body.Children.Add(Buttons(window, "Продолжить", "Отмена"));
        window.Content = body;
        return window.ShowDialog() == true;
    }

    internal static bool ConfirmDelete(Window? owner, MainViewModel model, RouteList list)
    {
        var profiles = model.SavedClientProfiles.ToArray();
        var server = ListServerKey.Find(model, list.Server);
        string serverLabel = list.Server == null ? "не выбран" : server?.DisplayName ?? "недоступен";
        bool only = list.Server != null && model.Lists.Lists.Count(other =>
            other.Id != list.Id && other.Server == list.Server) == 0;
        var window = new Window
        {
            Title = "Удаление списка", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        var body = new StackPanel { Margin = new Thickness(18), Width = 470 };
        body.Children.Add(new TextBlock
        {
            Text = $"Удалить список «{list.Name}»?", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8),
        });
        body.Children.Add(new TextBlock
        {
            Text = $"В нём {Count(list.Domains.Count, "домен", "домена", "доменов")}, " +
                   $"{Count(list.Ipv4.Count + list.Ipv6.Count, "адрес", "адреса", "адресов")} и " +
                   $"{Count(list.Apps.Count, "приложение", "приложения", "приложений")}. Правила исчезнут, сервер «{serverLabel}» останется.",
            TextWrapping = TextWrapping.Wrap,
        });
        if (list.Enabled)
            body.Children.Add(new TextBlock
            {
                Text = list.Server == null ? "Список действует: его правила перестанут действовать."
                    : $"Список действует: его адреса перестанут идти через «{serverLabel}».",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            });
        if (only)
            body.Children.Add(new TextBlock
            {
                Text = $"Это единственный список на сервере «{serverLabel}» — сервер останется без правил.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            });
        body.Children.Add(new TextBlock
        {
            Text = "Отменить будет нечего — резервной копии нет", TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0), Foreground = System.Windows.Media.Brushes.DarkGoldenrod,
        });
        body.Children.Add(Buttons(window, "Удалить", "Отмена"));
        window.Content = body;
        return window.ShowDialog() == true;
    }

    internal static bool ConfirmClear(Window? owner, RouteList list)
    {
        var window = new Window
        {
            Title = "Очистить список", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        var body = new StackPanel { Margin = new Thickness(18), Width = 470 };
        body.Children.Add(new TextBlock
        {
            Text = $"Очистить список «{list.Name}»?", FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        });
        body.Children.Add(new TextBlock
        {
            Text = $"В нём {Count(list.Domains.Count, "домен", "домена", "доменов")}, " +
                   $"{Count(list.Ipv4.Count + list.Ipv6.Count, "адрес", "адреса", "адресов")} и " +
                   $"{Count(list.Apps.Count, "приложение", "приложения", "приложений")}.",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = "Правила исчезнут, список и сервер останутся. Нажмите «Применить», чтобы изменения вступили в силу.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
        });
        body.Children.Add(Buttons(window, "Очистить", "Отмена"));
        window.Content = body;
        return window.ShowDialog() == true;
    }

    internal static bool ResolveConflict(Window? owner, MainViewModel model, string listId,
        IReadOnlyList<ListConflict> conflicts, string operation, IReadOnlyList<ServerEntry> rows,
        Action? onCompositionRetry = null, string? pendingServerKey = null,
        Func<RoutingListsViewModel.ServerFix, IReadOnlyList<ListConflict>>? onServerFix = null)
    {
        if (conflicts.Count == 0) return true;
        var first = conflicts[0];
        bool composition = operation == "edit";
        var window = new Window
        {
            Title = composition ? "Состав не сохранён" : operation == "server" ? "Список нельзя переключить" : "Список нельзя включить",
            Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var body = new StackPanel { Margin = new Thickness(18), Width = 500 };
        string Server(string? key) => key == null ? "без сервера" : ListServerKey.Find(model, key)?.DisplayName ?? "без сервера";
        if (composition)
        {
            body.Children.Add(new TextBlock
            {
                Text = $"В списке «{first.ListName}» есть элементы, которые уже идут через «{Server(first.Server)}» " +
                       $"в списке «{first.OtherName}»: {first.Examples()}. Один элемент не может идти сразу на два сервера.",
                TextWrapping = TextWrapping.Wrap,
            });
            if (first.Exact)
            {
                body.Children.Add(Action("Убрать совпадающие элементы", onCompositionRetry ?? (() =>
                    model.Lists.RemoveCommon(listId, first.OtherListId, rows))));
            }
            else
                body.Children.Add(new TextBlock
                {
                    Text = "Пересекающиеся диапазоны нельзя разделить автоматически — измените состав вручную.",
                    TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.DarkGoldenrod,
                    Margin = new Thickness(0, 8, 0, 0),
                });
        }
        else
        {
            body.Children.Add(new TextBlock
            {
                Text = first.Describe(Server(first.Server), Server(first.OtherServer)),
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(new TextBlock
            {
                Text = first.Examples(), TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(0, 6, 0, 10),
            });
            if (first.OtherServer != null)
                body.Children.Add(Action($"Сменить сервер на «{Server(first.OtherServer)}» — списки идут на один сервер", () =>
                {
                    if (onServerFix != null)
                        onServerFix(new RoutingListsViewModel.ServerFix(RoutingListsViewModel.ServerFixKind.MoveServer,
                            first.OtherListId));
                    else model.Lists.MoveToServer(listId, first.OtherListId, rows);
                }));
            body.Children.Add(Action($"Выключить «{first.OtherName}» — останется, но перестанет действовать", () =>
            {
                if (onServerFix != null)
                    onServerFix(new RoutingListsViewModel.ServerFix(RoutingListsViewModel.ServerFixKind.DisableOther,
                        first.OtherListId));
                else
                {
                    model.Lists.DisableOther(listId, first.OtherListId, rows);
                    if (pendingServerKey != null) model.Lists.SetListServer(listId, pendingServerKey, rows);
                }
            }));
            if (first.Exact)
                body.Children.Add(Action($"Убрать {first.Count} общих элемента из этого списка — останутся в «{first.OtherName}»", () =>
                {
                    if (onServerFix != null)
                        onServerFix(new RoutingListsViewModel.ServerFix(RoutingListsViewModel.ServerFixKind.RemoveCommon,
                            first.OtherListId));
                    else
                    {
                        model.Lists.RemoveCommon(listId, first.OtherListId, rows);
                        if (pendingServerKey != null) model.Lists.SetListServer(listId, pendingServerKey, rows);
                    }
                }));
            else
                body.Children.Add(new TextBlock
                {
                    Text = "Пересекающиеся диапазоны нельзя разделить автоматически — измените состав вручную.",
                    TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.DarkGoldenrod,
                    Margin = new Thickness(0, 8, 0, 0),
                });
        }
        body.Children.Add(Buttons(window, null, "Отмена"));
        window.Content = body;
        window.ShowDialog();
        return true;
    }

    private static Button Action(string text, Action action)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(8, 5, 8, 5),
        };
        button.Click += (_, _) =>
        {
            try { action(); button.Dispatcher.Invoke(() => Window.GetWindow(button)?.Close()); }
            catch (Exception ex) { MessageBox.Show(Window.GetWindow(button), ex.Message, "Список", MessageBoxButton.OK, MessageBoxImage.Error); }
        };
        return button;
    }

    private static StackPanel Buttons(Window window, string? accept, string cancel)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        if (accept != null)
        {
            var ok = new Button { Content = accept, MinWidth = 85, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            ok.Click += (_, _) => { window.DialogResult = true; window.Close(); };
            panel.Children.Add(ok);
        }
        var no = new Button { Content = cancel, MinWidth = 85, IsCancel = true };
        no.Click += (_, _) => { window.DialogResult = false; window.Close(); };
        panel.Children.Add(no);
        return panel;
    }

    private static string Count(int value, string one, string few, string many)
    {
        int mod100 = value % 100, mod10 = value % 10;
        string word = mod100 is >= 11 and <= 14 ? many : mod10 == 1 ? one : mod10 is >= 2 and <= 4 ? few : many;
        return $"{value} {word}";
    }
}
