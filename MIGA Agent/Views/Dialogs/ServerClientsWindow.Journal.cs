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
    private sealed record RouteDraft(string Name, string Limit, string Days, bool Admin, string Protocol, string? MirrorId, string? Host,
        string? TransportMode = null);
    private sealed record Attempt(RouteDraft Draft, Guid Create, Guid Reserve, Guid Commit, Dictionary<string, object?> Options,
        MirrorTransport.IssuancePlan? Transport = null);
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
        UpdateTransitIssuanceLock();
    }

    private void ForgetAttempt()
    {
        if (TargetIdentity != null && attempt != null) File.Delete(JournalPath);
        attempt = null;
        UpdateTransitIssuanceLock();
    }

    private readonly Dictionary<Guid, Attempt> pendingMirrorChecks = new();

    private void QueueMirrorCheck(Attempt cancelled)
    {
        if (TargetIdentity != null)
            File.Move(JournalPath, JournalPath + ".cancel-" + cancelled.Create.ToString("N"));
        pendingMirrorChecks[cancelled.Create] = cancelled;
        attempt = null;
        UpdateTransitIssuanceLock();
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
            if (await FinishMirrorCheckAsync(saved))
                notifications.Show("Приглашения", "Проверка завершена. На зеркале нет активного резерва.", NotificationKind.Information);
        if (pendingMirrorChecks.Count != 0) ScheduleRefresh();
    }

    private async Task<bool> FinishMirrorCheckAsync(Attempt saved)
    {
        var mirror = Mirrors.SingleOrDefault(option => option.Id == saved.Draft.MirrorId && option.Host == saved.Draft.Host);
        if (mirror == null || MirrorChannel == null) return false;
        string id = saved.Create.ToString("N");
        var key = new Dictionary<string, object?> { ["id"] = id };
        try
        {
            var target = await request(Guid.Empty, "access", "inspect", key);
            if (!Flag(target, "found") || !Flag(target, "revoked") || target.GetProperty("issued").GetBoolean() ||
                target.GetProperty("binding").GetString() is not { Length:64 } binding ||
                target.GetProperty("target_ip").GetString() is not { Length: > 0 } address) return false;

            bool Matches(JsonElement state, bool transit) =>
                MatchesPeer(state, id, binding, transit) && !state.GetProperty("issued").GetBoolean() &&
                state.GetProperty("target_ip").GetString() == address && state.GetProperty("mirror_ip").GetString() == mirror.Host;
            static bool Complete(JsonElement state) => Flag(state, "revoked") &&
                state.GetProperty("pending").ToString() is "False" or "0";

            if (!Matches(target, false)) return false;
            var relay = await MirrorChannel(mirror);
            var peer = await relay(Guid.Empty, "access", "inspect", key);
            if (!peer.GetProperty("found").GetBoolean())
            {
                if (!Complete(target)) return false;
            }
            else
            {
                if (!Matches(peer, true)) return false;
                if (!Flag(peer, "revoked"))
                {
                    var cancel = new Dictionary<string, object?>(key) { ["revision"] = peer.GetProperty("revision").GetUInt64() };
                    try { await relay(Guid.NewGuid(), "access", "cancel", cancel); }
                    catch (SshCommandFailure ex) when (ex.ServerErrorCode == "mirror_cleanup_pending") { }
                    peer = await relay(Guid.Empty, "access", "inspect", key);
                }
                if (!Matches(peer, true) || !Flag(peer, "revoked")) return false;
                if (!await ConfirmProofAsync(relay, id, peer, target) || !await ConfirmProofAsync(request, id, target, peer)) return false;

                // A successful confirm response alone cannot release this journal entry.
                target = await request(Guid.Empty, "access", "inspect", key);
                peer = await relay(Guid.Empty, "access", "inspect", key);
                if (!Matches(target, false) || !Matches(peer, true) || !Complete(target) || !Complete(peer)) return false;
            }
            if (TargetIdentity != null) File.Delete(JournalPath + ".cancel-" + id);
            pendingMirrorChecks.Remove(saved.Create);
            return true;
        }
        catch (Exception ex) when (Recoverable(ex)) { return false; }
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
        create.Content = previous.Transport == null ? "Продолжить" : "Проверить результат";
    }

    private void FillDraft(RouteDraft draft)
    {
        name.Text = draft.Name;
        limit.Text = draft.Limit;
        timed.IsChecked = draft.Days.Length != 0;
        days.Text = draft.Days;
        protocol.SelectedIndex = draft.Protocol switch { "awg2" => 1, "awg31" => 2, _ => 0 };
        via.Configure(Mirrors, draft.MirrorId);
        SelectTransitMode(draft.TransportMode ?? (draft.MirrorId != null ? "tls" : "auto"));
        UpdateTransitPicker();
        role.IsChecked = draft.Admin;
        extra.IsExpanded = draft.MirrorId != null || draft.Admin || protocol.SelectedIndex != 0 || draft.Days.Length > 0;
    }
}
