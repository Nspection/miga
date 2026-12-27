using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using MIGA_Agent.Services;

namespace MIGA_Agent.Views.Dialogs;

public sealed partial class ServerClientsWindow
{
    private sealed record TransitChange(string Mode, ulong Revision, Guid Operation, bool Upgrade, string? Actor, Guid? Cancel = null);
    private readonly Dictionary<string, TransitChange> transitChanges = new();

    private string TransitJournal(string routeId) => JournalPath + ".transport-" + Guid.ParseExact(routeId, "N").ToString("N");

    private TransitChange? PeekTransitChange(string routeId) => transitChanges.GetValueOrDefault(routeId);

    private TransitChange? GetTransitChange(string routeId)
    {
        if (PeekTransitChange(routeId) is { } current) return current;
        if (TargetIdentity == null || !File.Exists(TransitJournal(routeId))) return null;
        var value = JsonSerializer.Deserialize<TransitChange>(ProtectedData.Unprotect(File.ReadAllBytes(TransitJournal(routeId)),
            Purpose, DataProtectionScope.CurrentUser)) ?? throw new InvalidDataException();
        transitChanges.Add(routeId, value);
        return value;
    }

    private void RememberTransitChange(string routeId, TransitChange change)
    {
        if (TargetIdentity != null)
        {
            string path = TransitJournal(routeId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(change), Purpose, DataProtectionScope.CurrentUser);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data);
                    stream.Flush(true);
                }
                File.Move(temp, path, overwrite: transitChanges.ContainsKey(routeId));
            }
            finally { File.Delete(temp); }
        }
        transitChanges[routeId] = change;
    }

    private void ForgetTransitChange(string routeId)
    {
        if (TargetIdentity != null) File.Delete(TransitJournal(routeId));
        transitChanges.Remove(routeId);
    }

    private async Task RetryTransitChangeAsync()
    {
        if (transitRouteId is not { } id) return;
        if (transitConflict || PeekTransitChange(id) == null && transitSnapshot?.Pending == true)
        {
            var requested = ChosenTransitMode != transitSnapshot?.Mode ? ChosenTransitMode : null;
            transitConflict = false;
            SetTransitNotice("");
            await LoadTransitEditorAsync(id, transitView, force: true);
            if (!transitConflict && requested != null && transitSnapshot is { } latest && PeekTransitChange(id) == null)
            {
                SelectTransitMode(requested);
                SetTransitNotice($"Серверы сверены. Текущий режим — {MirrorTransport.Label(latest.Mode)}. Проверьте выбор и сохраните ещё раз.");
            }
            return;
        }
        if (PeekTransitChange(id)?.Cancel != null) await CancelTransitChangeAsync();
        else await UpdateAsync();
    }

    private async Task CancelTransitChangeAsync()
    {
        if (transitRouteId is not { } id || GetTransitChange(id) is not { } change) return;
        if (change.Actor != observedChannel?.Initiator)
        {
            SetTransitNotice("Для отмены войдите тем же администратором, который начал изменение.");
            return;
        }
        try
        {
            var result = await MirrorTransport.ReadAsync(request, "status", id, change.Operation);
            VerifyTransitReceipt(result, id, change);
            if (MirrorTransport.ReadString(result, "phase") is "selecting" or "prepared" or "barrier" or "cancel_pending")
            {
                if (change.Cancel == null) RememberTransitChange(id, change = change with { Cancel = Guid.NewGuid() });
                result = await MirrorTransport.CallAsync(request, change.Cancel!.Value, "cancel",
                    new() { ["id"] = id, ["request"] = change.Operation.ToString("N") });
                VerifyTransitReceipt(result, id, change);
            }
            transitChangePhase = MirrorTransport.ReadString(result, "phase");
            if (transitChangePhase == "cancelled")
            {
                CompleteTransitEdit(id, await ReadTransitDetailAsync(id));
                SetTransitNotice("Изменение отменено. Прежний режим действует.");
                return;
            }
            if (transitChangePhase is "managed" or "peer_committed" or "legacy_committed")
            {
                CompleteTransitEdit(id, await ReadTransitDetailAsync(id));
                SetTransitNotice("Серверы уже подтвердили изменение. При необходимости выберите другой режим.");
                return;
            }
            SetTransitNotice(transitChangePhase is "committed" or "decided" or "starting_managed"
                ? MirrorTransport.PartialResult : "Запрос отмены отправлен. Проверьте результат.");
        }
        catch (Exception error) when (Recoverable(error))
        {
            SetTransitNotice(MirrorTransport.CheckResult);
        }
        finally { UpdateTransitPicker(); }
    }

    private async Task<bool> SaveTransitChangeAsync(ClientRow row)
    {
        if (row.Route is not { EntryIp: not null, Target: null, Issued: true, Revoked: false, Pending: false } route)
            return true;
        var change = GetTransitChange(route.Id);
        if (change == null && !HasTransitDraft) return true;
        if (transitConflict || transitSnapshot is not { } current) return false;
        bool recovering = change != null;
        if (change?.Cancel != null)
        {
            await CancelTransitChangeAsync();
            return false;
        }
        if (change == null)
        {
            string mode = SelectedTransitMode;
            bool upgrade = CanUpgradeTransitMode(current, mode);
            if (!current.Managed && !upgrade && mode is "miga" or "https")
            {
                SetTransitNotice("Обновите оба сервера и подтвердите готовность маршрута к смене протокола.");
                return false;
            }
            RememberTransitChange(route.Id, change = new(mode, current.Revision, Guid.NewGuid(), upgrade, observedChannel?.Initiator));
        }
        if (change.Actor != observedChannel?.Initiator)
        {
            SetTransitNotice("Для сверки войдите тем же администратором, который начал изменение.");
            return false;
        }
        SetTransitNotice("Проверяем связь и настройки обоих серверов…");
        UpdateTransitPicker();
        try
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                JsonElement result = default;
                if (recovering)
                {
                    try { result = await MirrorTransport.ReadAsync(request, "status", route.Id, change.Operation); }
                    catch (SshCommandFailure error) when (error.ServerErrorCode == "permission_denied")
                    {
                        // An absent change receipt falls back to the original issuer's status.
                        // Replay the exact mutation so the server checks the administrator and CAS again.
                    }
                }
                if (MirrorTransport.ReadString(result, "phase") is null or "unknown")
                {
                    var fields = new Dictionary<string, object?> { ["id"] = route.Id, ["revision"] = change.Revision };
                    if (!change.Upgrade) fields["mode"] = change.Mode;
                    try
                    {
                        result = await MirrorTransport.CallAsync(request, change.Operation, change.Upgrade ? "upgrade" : "set_mode", fields);
                    }
                    catch (SshCommandFailure error) when (MirrorTransport.MutationRejected(error.ServerErrorCode))
                    {
                        if (error.ServerErrorCode == "permission_denied") throw;
                        if (error.ServerErrorCode == "request_conflict")
                        {
                            SetTransitNotice(MirrorTransport.CheckResult);
                            return false;
                        }
                        ForgetTransitChange(route.Id);
                        transitConflict = error.ServerErrorCode is "transport_revision_conflict" or "revision_conflict" or "transport_change_pending";
                        SetTransitNotice(transitConflict
                            ? "Настройка изменилась на другом устройстве. Сверьте данные серверов перед повтором."
                            : (MirrorTransport.Reason(error.ServerErrorCode) ?? "Изменение недоступно для этого маршрута.") +
                                " Прежняя настройка сохранена.");
                        return false;
                    }
                }
                for (int delay = 350; IsTransitPending(result) && clock.Elapsed < TimeSpan.FromSeconds(15);
                    delay = Math.Min(2000, delay * 2))
                {
                    VerifyTransitReceipt(result, route.Id, change);
                    await Task.Delay(delay);
                    result = await MirrorTransport.ReadAsync(request, "status", route.Id, change.Operation);
                }

                VerifyTransitReceipt(result, route.Id, change);
                string? phase = transitChangePhase = MirrorTransport.ReadString(result, "phase");
                if (phase == "cancelled")
                {
                    ForgetTransitChange(route.Id);
                    transitConflict = true;
                    SetTransitNotice("Серверы отменили изменение. Обновите данные маршрута.");
                    return false;
                }
                if (change.Upgrade && phase == "managed")
                {
                    var migrated = await ReadTransitDetailAsync(route.Id);
                    if (!migrated.Managed || migrated.Revision != change.Revision)
                    {
                        transitConflict = true;
                        ForgetTransitChange(route.Id);
                        SetTransitNotice("Настройка изменилась. Обновите данные маршрута.");
                        return false;
                    }
                    if (migrated.Mode == change.Mode)
                    {
                        CompleteTransitEdit(route.Id, migrated);
                        return true;
                    }
                    RememberTransitChange(route.Id, change = change with { Operation = Guid.NewGuid(), Upgrade = false });
                    recovering = false;
                    continue;
                }
                if (!change.Upgrade && phase is "peer_committed" or "legacy_committed")
                {
                    var detail = await ReadTransitDetailAsync(route.Id);
                    if (detail.Mode != change.Mode || detail.Revision != result.GetProperty("revision").GetUInt64())
                    {
                        ForgetTransitChange(route.Id);
                        transitConflict = true;
                        SetTransitNotice("Результат получен, но режим уже изменился. Обновите данные маршрута.");
                        return false;
                    }
                    CompleteTransitEdit(route.Id, detail);
                    return true;
                }
                SetTransitNotice(phase is "committed" or "decided" or "starting_managed"
                    ? MirrorTransport.PartialResult
                    : MirrorTransport.Reason(MirrorTransport.ReadString(result, "reason")) is { } reason
                        ? reason + " " + MirrorTransport.CheckResult
                        : MirrorTransport.CheckResult);
                return false;
            }
        }
        catch (SshCommandFailure error) when (error.ServerErrorCode == "permission_denied")
        {
            SetTransitNotice("Сервер отказал в доступе к изменению маршрута. Проверьте права администратора.");
            return false;
        }
        catch (Exception error) when (Recoverable(error))
        {
            SetTransitNotice(MirrorTransport.CheckResult);
            return false;
        }
        finally { UpdateTransitPicker(); }
    }

    private void CompleteTransitEdit(string routeId, MirrorTransport.Detail detail)
    {
        ForgetTransitChange(routeId);
        transitAutoConfirmed = false;
        transitChangePhase = null;
        transitSnapshot = detail;
        transitDetails.Tag = detail;
        SelectTransitMode(detail.Mode);
        SetTransitNotice($"Протокол между серверами: {MirrorTransport.Label(detail.Mode)}.");
        TryRenderTransitDetails();
    }

    private static bool IsTransitPending(JsonElement result) => MirrorTransport.ReadString(result, "phase") is
        "selecting" or "prepared" or "barrier" or "committed" or "decided" or "starting_managed" or "cancel_pending";

    private static void VerifyTransitReceipt(JsonElement result, string routeId, TransitChange change)
    {
        if (MirrorTransport.ReadString(result, "id") != routeId ||
            MirrorTransport.ReadString(result, "request_id") != change.Operation.ToString("N") ||
            !change.Upgrade && MirrorTransport.ReadString(result, "mode") != change.Mode)
            throw new InvalidDataException();
    }
}
