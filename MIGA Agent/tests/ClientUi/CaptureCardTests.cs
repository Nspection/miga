using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MIGA_Agent.Services;
using MIGA_Agent.Views;
using MIGA_Agent.Views.Dialogs;

internal static class CaptureCardTests
{
    private static void Require(bool value, string scenario)
    {
        if (!value) throw new InvalidOperationException("Capture UI: " + scenario);
    }

    private static void Click(Button button)
    {
        Require(button.Visibility == Visibility.Visible && button.IsEnabled, "action unavailable: " + button.Content);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    internal static async Task RunAsync()
    {
        var active = new CaptureSnapshot(7, "default", "windivert", "active", "", false, true, true, false, true, false);
        await DriverInstallTests.RunAsync();
        await VerifyControlAsync(active);
        var snapshot = active;
        int saves = 0;
        var card = new CaptureCard(_ => Task.FromResult(snapshot), (revision, preference, held) =>
        {
            Require(revision == snapshot.Revision, "optimistic revision");
            saves++;
            snapshot = snapshot with { Revision = revision + 1, Preference = preference, Held = held };
            return Task.FromResult(snapshot);
        });
        await card.RefreshAsync();
        Require(card.Current.Text == "WinDivert" && card.DefaultLabel.Text.Contains("По умолчанию"), "default");
        var choice = new CaptureDialog(new(active, false), false);
        Require(choice.Divert.IsChecked == true && choice.Save.IsEnabled, "explicit WinDivert");
        choice.Filter.IsChecked = true;
        Require(choice.Selection == "winpkfilter" && choice.Save.IsEnabled, "ready");
        choice.Close();

        snapshot = active with { Preference = "winpkfilter", Revision = 8 };
        await card.RefreshAsync();
        Require(card.Current.Text == "WinDivert" && card.NextMode.Text == "WinpkFilter", "deferred");
        Click(card.Return);
        Require(snapshot.Preference == "windivert" && card.DefaultLabel.Text.Length == 0, "explicit return");
        Click(card.Undo);
        Require(snapshot.Preference == "winpkfilter" && saves == 2, "undo");
        snapshot = snapshot with { Held = true, Reason = "fallback", Revision = 11 };
        await card.RefreshAsync();
        Require(card.NextMode.Text == "WinDivert" && card.SavedMode.Visibility == Visibility.Visible, "held");
        var heldMissing = snapshot with { Reason = "missing", Ready = false };
        var failed = new CapturePresentation(heldMissing, false);
        Require(failed.Warning.Contains("не установлен") && failed.Warning.Contains("вернулась на WinDivert")
            && !failed.CanChooseFilter, "specific reason and fallback");
        var retry = new CaptureDialog(new(snapshot, false), false, retry: true);
        Require(retry.Selection == "winpkfilter" && retry.Save.IsEnabled, "explicit retry");
        retry.Close();
        Click(card.Return);
        Click(card.Undo);
        Require(snapshot.Held && snapshot.Preference == "winpkfilter", "undo preserves hold");
        Click(card.Return);
        snapshot = snapshot with { Revision = 15 };
        await card.RefreshAsync();
        Require(card.Undo.Visibility == Visibility.Collapsed, "other writer");

        foreach (var reason in new[] { "missing", "incompatible", "busy", "reboot", "isolation", "mtu" })
        {
            snapshot = active with { Ready = false, Reason = reason };
            await card.RefreshAsync();
            var dialog = new CaptureDialog(new(snapshot, false), false);
            if (reason == "missing")
            {
                Require(dialog.Filter.IsEnabled && card.Warning.Text.Length == 0 && card.Check.Visibility == Visibility.Collapsed, "quiet default");
                Require(dialog.Install.Visibility == Visibility.Collapsed, "no unsolicited install");
                dialog.Filter.IsChecked = true;
                Require(!dialog.Save.IsEnabled && dialog.Install.Visibility == Visibility.Visible, "install only");
                var consent = new CaptureDialog(new(snapshot, false), false, read: _ => Task.FromResult(snapshot));
                consent.Filter.IsChecked = true;
                Click(consent.Install);
                Require(consent.Consent.Visibility == Visibility.Visible && consent.Save.Visibility == Visibility.Collapsed, "consent before download");
                consent.Close();
                var changed = new CaptureDialog(new(snapshot, false), false, read: _ => Task.FromResult(active));
                changed.Filter.IsChecked = true;
                Click(changed.Install);
                Click(changed.Install);
                Require(changed.Probed && changed.Latest.Ready && changed.Install.Content.Equals("К выбору драйвера"), "driver now present");
                Click(changed.Install);
                Require(changed.Save.IsEnabled && changed.Selection == "winpkfilter", "explicit selection after probe");
                changed.Close();
            }
            else Require(!dialog.Filter.IsEnabled && card.Warning.Text.Length > 0, reason);
            dialog.Close();
        }

        foreach (var state in new[] { "service", "pending", "off", "network", "lost", "cleanup", "unknown", "legacy" })
        {
            snapshot = active with { State = state, Actual = "", Preference = "winpkfilter", Ready = false };
            await card.RefreshAsync();
            Require(card.Current.Text != "WinDivert" && !new CapturePresentation(snapshot, false).Connected, state);
            if (state == "service")
            {
                Click(card.Return);
                Require(snapshot.Preference == "windivert" && snapshot.State == "service", "offline");
            }
        }
        var noProfiles = new CapturePresentation(active with { State = "off", Actual = "" }, true);
        Require(!noProfiles.CanChooseFilter && noProfiles.Warning.Contains("Нет профилей"), "empty");
        Require(!new CapturePresentation(active with { Applied = false }, false).Connected, "rules pending");
        Require(!new CapturePresentation(active with { Captured = false }, false).Connected, "capture pending");
        var sent = active with { Actual = "winpkfilter", Sent = true };
        var rows = new CapturePresentation(sent, false).Diagnostics;
        Require(rows[1].Value == "WinpkFilter" && rows[3].Value == "Подтверждён" && rows[4].Value == "Нет данных", "sent only");
        var measured = new CapturePresentation(sent with { Delivered = true }, false);
        var details = new CaptureDialog(measured, true);
        Require(details.Rows.RowDefinitions.Count == 6 && measured.Diagnostics[4].Value == "Да", "delivery");
        details.Close();

        var delayed = new TaskCompletionSource<CaptureSnapshot>();
        var queued = active with { Preference = "winpkfilter" };
        int reads = 0;
        var race = new CaptureCard(_ => ++reads == 1 ? Task.FromResult(queued) : delayed.Task,
            (revision, preference, held) => Task.FromResult(active with { Revision = revision + 1, Preference = preference }));
        await race.RefreshAsync();
        var poll = race.RefreshAsync();
        Click(race.Return);
        delayed.SetResult(queued);
        await poll;
        Require(race.NextMode.Text == "WinDivert", "delayed poll cannot restore stale choice");
        var conflict = new CaptureCard(_ => Task.FromResult(queued),
            (_, _, _) => Task.FromException<CaptureSnapshot>(new InvalidOperationException()));
        await conflict.RefreshAsync();
        Click(conflict.Return);
        Require(conflict.Feedback.Text.Contains("не сохранён") && !conflict.Choose.IsEnabled, "no false success");
        Click(conflict.Check);
        Require(conflict.NextMode.Text == "WinpkFilter", "reconcile");
    }

    private static async Task VerifyControlAsync(CaptureSnapshot active)
    {
        const string operation = "301:123456789:8";
        var evidence = new CaptureControl.Evidence(301, "301:123456789", operation, "301:14:4:0");
        var hash = new string('a', 64);
        JsonElement Reply(ulong generation = 8, string? policy = null, string operationId = operation) =>
            JsonSerializer.SerializeToElement(new { pid = 301, boot = 123456789, generation, policy = policy ?? hash, operationId, snapshot = active });
        Require(CaptureControl.ValidateResponse(Reply(), evidence) == active, "current operation");
        void Reject(JsonElement reply, CaptureControl.Evidence observed)
        {
            try { CaptureControl.ValidateResponse(reply, observed); }
            catch (Exception error) when (error is IOException or InvalidOperationException) { return; }
            throw new InvalidOperationException("Stale capture confirmation accepted.");
        }
        Reject(Reply(), evidence with { Pid = 302 });
        Reject(Reply(), evidence with { Boot = "301:123456788" });
        Reject(Reply(), evidence with { Operation = "301:123456789:9" });
        Reject(Reply(), evidence with { Status = "301:14:3:0" });
        Reject(Reply(), evidence with { Status = "301:14:4:1" });
        Reject(Reply(), evidence with { Status = "302:14:4:0" });
        Reject(Reply(generation: 0), evidence);
        Reject(Reply(generation: 9), evidence);
        Reject(Reply(operationId: ""), evidence);
        Reject(Reply(policy: ""), evidence);
        Reject(Reply(policy: new string('z', 64)), evidence);
        Require(CaptureControl.Offline("1:2:windivert:1", "service").Revision == 0, "invalid hold");
        int writes = 0, reads = 0;
        Task<CaptureSnapshot> Timeout()
        {
            writes++;
            return Task.FromException<CaptureSnapshot>(new OperationCanceledException());
        }
        var committed = active with { Revision = active.Revision + 1, Preference = "windivert" };
        var reconciled = await CaptureControl.SaveOnceAsync(Timeout, () => { reads++; return Task.FromResult(committed); },
            active.Revision, "windivert", false);
        Require(writes == 1 && reads == 1 && reconciled.Reconciled, "timeout followed by read only");
        try
        {
            await CaptureControl.SaveOnceAsync(Timeout, () => Task.FromResult(active), active.Revision, "windivert", false);
            throw new InvalidOperationException("Unconfirmed choice reported as saved.");
        }
        catch (IOException) { Require(writes == 2, "timeout never replays save"); }
    }
}
