using System.Windows;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using MIGA_Agent.Views.Dialogs;

namespace MIGA_Agent.Views;

/// <summary>W12: replace the whole host composition; applications stay untouched.</summary>
public partial class RoutingListReplaceWindow : Window
{
    private readonly MainViewModel _model;
    private readonly RouteList _list;
    private bool _checked;
    private string? _previewSignature;

    internal RoutingListReplaceWindow(MainViewModel model, RouteList list)
    {
        _model = model;
        _list = list;
        InitializeComponent();
        Title = $"Редактировать список — «{list.Name}»";
        TitleText.Text = $"Редактировать список — «{list.Name}»";
        SummaryText.Text = $"Домены и адреса — по одному в строке. Приложения здесь не меняются: " +
            $"{list.Apps.Count} {Count(list.Apps.Count, "приложение", "приложения", "приложений")} останется.";
        HostsBox.Text = string.Join("\n", list.Ipv4.Concat(list.Ipv6).Concat(list.Domains));
    }

    private string[] Values() => HostsBox.Text
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void HostsBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (!_checked) return;
        _checked = false;
        _previewSignature = null;
        CheckButton.Content = "Проверить замену";
        PreviewText.Text = "Состав изменился — проверьте замену заново.";
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var normalized = RoutingListsViewModel.ParseHosts(Values());
            string signature = string.Join('\0', normalized.Ipv4) + "\u0001" +
                string.Join('\0', normalized.Ipv6) + "\u0001" + string.Join('\0', normalized.Domains);
            var current = _list.Ipv4.Concat(_list.Ipv6).Concat(_list.Domains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var next = normalized.Ipv4.Concat(normalized.Ipv6).Concat(normalized.Domains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_checked && signature != _previewSignature)
            {
                _checked = false;
                _previewSignature = null;
                CheckButton.Content = "Проверить замену";
                PreviewText.Text = "Состав изменился — проверьте замену заново.";
                return;
            }
            if (!_checked)
            {
                var added = next.Except(current, StringComparer.OrdinalIgnoreCase).ToArray();
                var removed = current.Except(next, StringComparer.OrdinalIgnoreCase).ToArray();
                PreviewText.Text = $"Было {current.Count} · станет {next.Count}. Удалить {removed.Length} · добавить {added.Length}." +
                    (added.Length > 0 ? "\n+ " + string.Join(" · ", added.Take(3)) : "") +
                    (removed.Length > 0 ? "\n− " + string.Join(" · ", removed.Take(3)) : "");
                CheckButton.Content = "Заменить состав";
                _previewSignature = signature;
                _checked = true;
                return;
            }
            if (next.Count == 0 && MessageBox.Show(this, "Удалить все адреса и домены из этого списка?",
                    "Очистить список", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            var values = normalized.Ipv4.Concat(normalized.Ipv6).Concat(normalized.Domains).ToArray();
            var rows = _model.SavedClientProfiles.Select(tab => tab.ToServerEntry()).ToArray();
            var conflicts = _model.Lists.ReplaceHosts(_list.Id, values, rows);
            if (conflicts.Count > 0)
            {
                PreviewText.Text = "Состав не сохранён.";
                ListsDialogs.ResolveConflict(this, _model, _list.Id, conflicts, "edit", rows,
                    onCompositionRetry: () => Retry(values, rows));
                _checked = false;
                _previewSignature = null;
                CheckButton.Content = "Проверить замену";
                return;
            }
            DialogResult = true;
            Close();
        }
        catch (Exception ex) { PreviewText.Text = ex.Message; }
    }

    private void Retry(string[] values, IReadOnlyList<ServerEntry> rows)
    {
        try
        {
            var remaining = _model.Lists.ReplaceHosts(_list.Id, values, rows, skipConflicting: true);
            if (remaining.Count == 0)
            {
                DialogResult = true;
                Close();
            }
            else
            {
                PreviewText.Text = "Состав не сохранён: остались пересечения.";
                _checked = false;
                CheckButton.Content = "Проверить замену";
            }
        }
        catch (Exception ex) { PreviewText.Text = ex.Message; }
    }

    private static string Count(int value, string one, string few, string many)
    {
        int mod100 = value % 100, mod10 = value % 10;
        string word = mod100 is >= 11 and <= 14 ? many : mod10 == 1 ? one : mod10 is >= 2 and <= 4 ? few : many;
        return $"{value} {word}";
    }
}
