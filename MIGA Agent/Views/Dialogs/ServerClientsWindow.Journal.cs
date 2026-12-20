using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MIGA_Agent.Models;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    internal string? TargetIdentity { get; init; }
    private sealed record RouteDraft(string Name, string Limit, string Days, bool Admin, string Protocol, string? MirrorId, string? Host);
    private sealed record Attempt(RouteDraft Draft, Guid Create, Guid Reserve, Guid Commit, Dictionary<string, object?> Options);
    private Attempt? attempt;
    private byte[] Purpose => SHA256.HashData(Encoding.UTF8.GetBytes("MIGA issue v1/" + TargetIdentity));
    private string JournalPath => Path.Combine(UserStateDirectory.BaseDirectory, "pending-issue", Convert.ToHexString(Purpose));

    private void Remember(Attempt current)
    {
        if (TargetIdentity != null)
        {
            var path = JournalPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(current), Purpose, DataProtectionScope.CurrentUser);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data);
                    stream.Flush(true);
                }
                File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
        attempt = current;
    }

    private void ForgetAttempt()
    {
        if (TargetIdentity != null && attempt != null) File.Delete(JournalPath);
        attempt = null;
    }

    private readonly Dictionary<Guid, Attempt> pendingMirrorChecks = new();

    private void QueueMirrorCheck(Attempt cancelled)
    {
        if (TargetIdentity != null)
            File.Move(JournalPath, JournalPath + ".cancel-" + cancelled.Create.ToString("N"));
        pendingMirrorChecks[cancelled.Create] = cancelled;
        attempt = null;
        ScheduleRefresh();
    }

    private async Task CheckCancelledMirrorsAsync()
    {
        if (TargetIdentity != null && Directory.Exists(Path.GetDirectoryName(JournalPath)))
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(JournalPath)!, Path.GetFileName(JournalPath) + ".cancel-*"))
            {
                if (!Guid.TryParseExact(path[^32..], "N", out var id) || pendingMirrorChecks.ContainsKey(id)) continue;
                try
                {
                    var saved = JsonSerializer.Deserialize<Attempt>(ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose,
                        DataProtectionScope.CurrentUser));
                    if (saved?.Create == id) pendingMirrorChecks[id] = saved;
                }
                catch (Exception ex) when (ex is CryptographicException or IOException or JsonException or UnauthorizedAccessException)
                {
                    notifications.Show("Приглашения", "Не удалось прочитать отложенную проверку зеркала.", NotificationKind.Warning);
                }
            }
        }
        foreach (var saved in pendingMirrorChecks.Values.ToArray())
        {
            try
            {
                var id = saved.Create.ToString("N");
                var state = await request(Guid.Empty, "access", "inspect", new Dictionary<string,object?> { ["id"] = id });
                if (!Flag(state, "found") || !Flag(state, "revoked") || state.GetProperty("issued").GetBoolean() ||
                    state.GetProperty("mode").GetString() != "target" || state.GetProperty("id").GetString() != id ||
                    state.GetProperty("binding").GetString() is not { Length:64 } binding) continue;
                var route = new Route(id, saved.Draft.Protocol, saved.Draft.Host, false, false, true, true,
                    saved.Draft.Host, false, Binding: binding);
                if (!await SyncRouteAsync(route, saved.Draft.MirrorId)) continue;
                if (TargetIdentity != null) File.Delete(JournalPath + ".cancel-" + id);
                pendingMirrorChecks.Remove(saved.Create);
                notifications.Show("Приглашения", "Проверка завершена. На зеркале нет активного резерва.", NotificationKind.Information);
            }
            catch (Exception ex) when (Recoverable(ex)) { }
        }
        if (pendingMirrorChecks.Count != 0) ScheduleRefresh();
    }

    private async Task RestoreAttemptAsync()
    {
        if (TargetIdentity == null || !File.Exists(JournalPath)) return;
        attempt = JsonSerializer.Deserialize<Attempt>(ProtectedData.Unprotect(File.ReadAllBytes(JournalPath), Purpose,
            DataProtectionScope.CurrentUser)) ?? throw new InvalidDataException();
        if (!supportsAccess) return;
        var previous = attempt;
        bool issued = false;
        try
        {
            var state = await request(Guid.Empty, "access", "inspect", new Dictionary<string,object?>
                { ["id"] = previous.Create.ToString("N") });
            issued = Flag(state, "found") && Flag(state, "issued");
            if (Flag(state, "found") && Flag(state, "revoked"))
            {
                if (!issued && previous.Draft.MirrorId != null) QueueMirrorCheck(previous);
                else ForgetAttempt();
                notifications.Show("Приглашения", "Предыдущая выдача отменена на целевом сервере.", NotificationKind.Information);
                return;
            }
        }
        catch (Exception ex) when (Recoverable(ex)) { }
        showNew?.Invoke();
        clientIdentity.Text = issued ? "Приглашение уже выдано. Восстановим его без повторной выдачи." :
            "Восстановили параметры предыдущей выдачи. Продолжим с той же попытки.";
        create.Content = "Продолжить";
    }

    private void FillDraft(RouteDraft draft)
    {
        name.Text = draft.Name;
        limit.Text = draft.Limit;
        timed.IsChecked = draft.Days.Length != 0;
        days.Text = draft.Days;
        protocol.SelectedIndex = draft.Protocol switch { "awg2" => 1, "awg31" => 2, _ => 0 };
        via.Configure(Mirrors, draft.MirrorId);
        role.IsChecked = draft.Admin;
        extra.IsExpanded = draft.MirrorId != null || draft.Admin || protocol.SelectedIndex != 0 || draft.Days.Length > 0;
    }
}
