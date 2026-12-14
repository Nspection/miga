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
            var plan = RulePlan.Create(candidate);
            if (plan.Warnings.Count > 0 &&
                !ResolveActivation(candidate, item, index, manual, plan.Warnings, servers))
            {
                RefreshLists();
                return;
            }
            RulePlan.Validate(candidate);
            RulePlan.Create(candidate).EnsureUnambiguous();
        }
        catch (InvalidDataException ex)
        {
            RefreshLists();
            ListStatus.Text = "Список не включён. " + ex.Message;
            return;
        }
        if (manual)
            _model.ApplyManualActivation(target, item with
            {
                Apps = [.. selected.RedirectProcesses], Domains = [.. selected.RedirectDomains], Ips = [.. selected.RedirectIps]
            });
        else
        {
            for (int i = 0; i < servers.Length; i++)
                if (candidate.Servers[i].Binding.Lists.TryGetValue(item.Id, out bool active))
                    servers[i].RuleBinding.Lists[item.Id] = active;
            int position = _model.RuleLists.IndexOf(item);
            _model.RuleLists[position] = candidate.RuleLists[position];
        }
        Changed();
    }

    private bool ResolveActivation(ClientConfig candidate, Rules item, int index, bool manual,
        List<string> warnings, ServerTabViewModel[] servers)
    {
        var selected = candidate.Servers[index];
        // Build effective peer routes without the new assignment. The final plan must
        // also include the other lists on the selected server after a possible move.
        if (!selected.Enabled) return false;
        selected.Enabled = false;
        var peers = RulePlan.Create(candidate).Routes;
        selected.Enabled = true;
        var owners = Enumerable.Range(0, peers.Count).Where(i => i != index &&
            RulePlan.Overlap(item, new Rules("", "", [.. peers[i].RedirectProcesses],
                [.. peers[i].RedirectDomains], [.. peers[i].RedirectIps])) != null).ToArray();
        var kept = RulePlan.WithoutOverlaps(item, peers);
        var removed = RuleLines(item).Except(RuleLines(kept)).ToArray();
        if (removed.Length == 0) return false;
        var fragments = RuleLines(kept).Except(RuleLines(item)).ToArray();
        string maskWarning = item.Domains.Except(kept.Domains).Any(d => d.StartsWith("*."))
            ? " Маски удаляются целиком, включая поддомены без пересечений." : "";
        string? destination = !manual && owners.Length == 1 ? _model!.RoutingServerLabel(servers[owners[0]]) : null;
        var dialog = Dialog("Конфликт маршрутов", out var panel, out var buttons);
        dialog.Width = Math.Min(760, SystemParameters.WorkArea.Width);
        var heading = LabelText($"«{item.Name}» · {_model!.RoutingServerLabel(servers[index])}", true);
        DockPanel.SetDock(heading, Dock.Top);
        panel.Children.Add(heading);
        var preview = new TextBox
        {
            IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            Text = string.Join(Environment.NewLine, warnings) + "\n\n" +
                (destination != null ? $"Можно направить оба списка на «{destination}». Прежние назначения останутся выключенными."
                 : manual ? "Ручной список закреплён за сервером. Перенос недоступен."
                 : "Правила пересекаются с несколькими серверами. Перенос на один сервер недоступен.") +
                $"\n\nИзменения только в «{item.Name}».{maskWarning}\n\n" +
                string.Join(Environment.NewLine, removed.Select(line => "− " + line)
                    .Concat(fragments.Select(line => "+ " + line)))
        };
        panel.Children.Add(preview);
        var move = ActionButton("На один сервер…", () =>
        {
            if (destination == null || !Dialogs.MessageDialog.Confirm(dialog,
                $"Направить «{item.Name}» на «{destination}» вместе с уже активными правилами? Остальные назначения этого списка сохранятся выключенными.",
                "Перенос активности", defaultYes: false)) return;
            foreach (var peer in candidate.Servers)
                if (peer.Binding.Lists.ContainsKey(item.Id)) peer.Binding.Lists[item.Id] = false;
            candidate.Servers[owners[0]].Binding.Lists[item.Id] = true;
            dialog.DialogResult = true;
        });
        move.IsEnabled = destination != null;
        buttons.Children.Add(move);
        buttons.Children.Add(ActionButton("Удалить пересечения…", () =>
        {
            if (!Dialogs.MessageDialog.Confirm(dialog,
                $"Удалить из «{item.Name}» показанные пересечения и включить список? Свободные части диапазонов сохранятся.{maskWarning}",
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
