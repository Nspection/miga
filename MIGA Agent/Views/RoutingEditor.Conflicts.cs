using System.IO;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.ViewModels;
using Rules = MIGA_Agent.Models.RuleList;

namespace MIGA_Agent.Views;

public partial class RoutingEditor
{
    private void Activate(Rules item, ServerTabViewModel target, ServerTabViewModel[] transfers, bool manual)
    {
        var servers = _model!.SavedClientProfiles.ToArray();
        var candidate = _model.RoutingSnapshot();
        int index = Array.IndexOf(servers, target);
        if (index < 0) { RefreshLists(); return; }
        var selected = candidate.Servers[index];
        if (manual) selected.Binding = selected.Binding with { Manual = true };
        else
        {
            foreach (var prior in transfers)
            {
                int oldIndex = Array.IndexOf(servers, prior);
                if (oldIndex >= 0) candidate.Servers[oldIndex].Binding.Lists[item.Id] = false;
            }
            selected.Binding.Lists[item.Id] = true;
        }
        try
        {
            RulePlan.Validate(candidate);
        }
        catch (InvalidDataException ex)
        {
            RefreshLists();
            ListStatus.Text = "Список не включён. " + ex.Message;
            return;
        }
        ApplyBindings(candidate, servers);
        if (manual)
            _model.ApplyManualActivation(target, item with
            {
                Apps = [.. selected.RedirectProcesses], Domains = [.. selected.RedirectDomains], Ips = [.. selected.RedirectIps]
            });
        else
        {
            int position = _model.RuleLists.IndexOf(item);
            _model.RuleLists[position] = candidate.RuleLists[position];
        }
        Changed();
    }

    private void EditOverlappingSources(Rules item, ServerTabViewModel target, bool manual)
    {
        var servers = _model!.SavedClientProfiles.ToArray();
        var candidate = _model.RoutingSnapshot();
        int index = Array.IndexOf(servers, target);
        if (index < 0) return;
        var plan = RulePlan.Create(candidate, checkPaused: true);
        if (!ResolveActivation(candidate, item, index, manual, plan.Warnings, servers)) return;
        try { RulePlan.Validate(candidate); }
        catch (InvalidDataException error) { ListStatus.Text = error.Message; return; }
        ApplyBindings(candidate, servers);
        var row = candidate.Servers[index];
        if (manual)
            _model.ApplyManualActivation(target, item with
            {
                Apps = [.. row.RedirectProcesses], Domains = [.. row.RedirectDomains], Ips = [.. row.RedirectIps]
            });
        else
            _model.RuleLists[_model.RuleLists.IndexOf(item)] = candidate.RuleLists[_model.RuleLists.IndexOf(item)];
        Changed();
    }

    private static bool Eligible(ServerEntry server) =>
        server.Enabled && !server.HiddenFromRoutes && !server.RequiresInvitation;

    private static Rules ManualRules(ServerEntry server, string label) => new("", $"Ручной список · {label}",
        [.. server.RedirectProcesses], [.. server.RedirectDomains], [.. server.RedirectIps]);

    private sealed record Affected(Rules List, int Owner);

    private static List<Affected> FindAffected(ClientConfig candidate, Rules current, int index, string[] labels)
    {
        var affected = new List<Affected> { new(current, index) };
        var lists = candidate.RuleLists.ToDictionary(l => l.Id);
        for (int i = 0; i < candidate.Servers.Count; i++)
        {
            var server = candidate.Servers[i];
            if (i == index || !Eligible(server)) continue;
            if (server.Binding.Manual) Check(ManualRules(server, labels[i]));
            foreach (var (id, active) in server.Binding.Lists)
                if (active && lists.TryGetValue(id, out var list)) Check(list);

            void Check(Rules list)
            {
                if (RulePlan.Overlap(current, list) != null) affected.Add(new(list, i));
            }
        }
        return affected;
    }

    private bool ResolveNamedEdits(ClientConfig candidate, IEnumerable<Rules> edited, Window owner, bool applyBindings = true)
    {
        var servers = _model!.SavedClientProfiles.ToArray();
        RulePlan.Validate(candidate);
        if (applyBindings) ApplyBindings(candidate, servers);
        return true;
    }

    private static void ApplyBindings(ClientConfig candidate, ServerTabViewModel[] servers)
    {
        for (int i = 0; i < servers.Length; i++)
            foreach (var (id, active) in candidate.Servers[i].Binding.Lists)
                servers[i].RuleBinding.Lists[id] = active;
    }

    private bool ResolveActivation(ClientConfig candidate, Rules item, int index, bool manual,
        List<string> warnings, ServerTabViewModel[] servers, Window? owner = null)
    {
        var selected = candidate.Servers[index];
        if (!Eligible(selected)) return false;
        var labels = servers.Select(_model!.RoutingServerLabel).ToArray();
        var affected = FindAffected(candidate, item, index, labels);
        if (affected.Count == 1) return true;
        var peers = affected.Skip(1).Select(a => new ServerEntry
        {
            RedirectProcesses = [.. a.List.Apps], RedirectDomains = [.. a.List.Domains], RedirectIps = [.. a.List.Ips]
        }).ToArray();
        var kept = RulePlan.WithoutOverlaps(item, peers);
        var removed = RuleLines(item).Except(RuleLines(kept)).ToArray();
        var fragments = RuleLines(kept).Except(RuleLines(item)).ToArray();
        string maskWarning = item.Domains.Except(kept.Domains).Any(d => d.StartsWith("*."))
            ? " Маски удаляются целиком, включая поддомены без пересечений." : "";
        var pins = affected.Where(a => a.List.Id.Length == 0).Select(a => a.Owner).Distinct().ToArray();
        var destinations = Enumerable.Range(0, servers.Length)
            .Where(i => Eligible(candidate.Servers[i]) && pins.All(p => p == i))
            .Select(i => new Choice(labels[i], servers[i])).ToArray();
        var dialog = Dialog("Конфликт маршрутов", out var panel, out var buttons);
        if (owner != null) dialog.Owner = owner;
        dialog.Width = Math.Min(780, SystemParameters.WorkArea.Width);
        dialog.Height = Math.Min(600, SystemParameters.WorkArea.Height);
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        header.Children.Add(LabelText($"«{item.Name}» · {labels[index]}", true));
        header.Children.Add(LabelText(pins.Length switch
        {
            0 => "Выберите общий сервер для всех затронутых списков или удалите пересечения только из текущего.",
            1 => $"Ручной список закреплён. Общим сервером может быть только «{labels[pins[0]]}».",
            _ => "Ручные списки закреплены за разными серверами. Перенос на общий сервер невозможен."
        }));
        var preview = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 0, 0)
        };
        var move = ActionButton("На один сервер…");
        move.IsEnabled = false;
        int destination = -1;
        string Summary() => string.Join(Environment.NewLine, affected.Select(a =>
            $"«{a.List.Name}» · {labels[a.Owner]}" +
            (a.List.Id.Length == 0 ? " (закреплён)" : destination >= 0 && a.Owner != destination ? $" → {labels[destination]}" : "")));
        void ShowPreview()
        {
            preview.Text = "Затронутые списки\n" + Summary() +
                "\n\nПересечения\n" + string.Join(Environment.NewLine, warnings) +
                $"\n\nПри удалении пересечений изменится только «{item.Name}».{maskWarning}\n\n" +
                string.Join(Environment.NewLine, removed.Select(line => "− " + line)
                    .Concat(fragments.Select(line => "+ " + line)));
        }
        if (destinations.Length > 0)
        {
            var prompt = new Choice("Выберите общий сервер");
            var picker = Picker("Общий сервер", [prompt, .. destinations], prompt, _ => { });
            picker.SelectionChanged += (_, _) =>
            {
                destination = Array.IndexOf(servers, (picker.SelectedItem as Choice)?.Server);
                move.IsEnabled = destination >= 0;
                ShowPreview();
            };
            header.Children.Add(picker);
        }
        ShowPreview();
        panel.Children.Add(preview);
        move.Click += (_, _) =>
        {
            if (destination < 0 || !Dialogs.MessageDialog.Confirm(dialog,
                $"Направить все показанные списки ({affected.Count}) на «{labels[destination]}»? Прежние назначения сохранятся выключенными. Состав правил сохранится.",
                "Перенос активности", defaultYes: false)) return;
            foreach (var (list, from) in affected)
            {
                if (list.Id.Length == 0) continue;
                candidate.Servers[from].Binding.Lists[list.Id] = false;
                candidate.Servers[destination].Binding.Lists[list.Id] = true;
            }
            dialog.DialogResult = true;
        };
        buttons.Children.Add(move);
        buttons.Children.Add(ActionButton("Удалить пересечения…", () =>
        {
            if (!Dialogs.MessageDialog.Confirm(dialog,
                $"Удалить из «{item.Name}» показанные пересечения? Свободные части диапазонов сохранятся.{maskWarning}",
                "Удаление правил", defaultYes: false)) return;
            if (manual)
            {
                selected.RedirectProcesses = [.. kept.Apps];
                selected.RedirectDomains = [.. kept.Domains];
                selected.RedirectIps = [.. kept.Ips];
            }
            else candidate.RuleLists[candidate.RuleLists.IndexOf(item)] = kept;
            dialog.DialogResult = true;
        }));
        return dialog.ShowDialog() == true;
    }
}
