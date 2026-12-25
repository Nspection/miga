using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Windows.Controls;
using MIGA_Agent.Models;
using MIGA_Agent.Services;
using MIGA_Agent.Views.Dialogs;

internal static class InvitationRemovalTests
{
    internal static async Task RunAsync(string workspace)
    {
        var before = UserStateDirectory.BaseOverride;
        UserStateDirectory.BaseOverride = workspace;
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(ServerClientsWindow);
        const string Id = "AgAAAAAAAAAAAAAAAAAAAA";
        var identity = Guid.NewGuid().ToString("N");
        int mutations = 0;
        int checks = 0;
        bool removed = false;
        bool modern = true;
        bool confirm = false;
        Task<JsonElement> Request(Guid id, string scope, string operation, IReadOnlyDictionary<string, object?>? fields)
        {
            Check(scope == "client", "unexpected scope");
            object payload = operation switch
            {
                "list" => removed ? Array.Empty<object>() : new object[]
                {
                    new { id = Id, name = "Tablet", limit = 5, sessions = 0, revision = 0, expires_at = 1, role = "user" }
                },
                "capabilities" => new { management = 1, client_delete_v1 = modern },
                "delete_status" => new { state = removed ? "removed" : "existing", revision = 0 },
                "delete" => LoseResponse(id, fields),
                "revoke" => RejectLegacy(),
                _ => throw new InvalidOperationException(operation)
            };
            if (operation == "delete_status") checks++;
            return Task.FromResult(JsonSerializer.SerializeToElement(payload));
        }
        object LoseResponse(Guid id, IReadOnlyDictionary<string, object?>? fields)
        {
            Check(id != Guid.Empty && Equals(fields!["id"], Id) && Equals(fields["revision"], 0UL),
                "mutation changed the selected identity or revision");
            removed = true;
            mutations++;
            throw new TimeoutException();
        }
        object RejectLegacy()
        {
            mutations++;
            throw new SshCommandFailure("""{"error":"client_not_found"}""", 1);
        }
        ServerClientsWindow Open() => new(Request, _ => Task.CompletedTask, managedByCard: true)
        {
            TargetIdentity = identity,
            ConfirmRemoval = (message, title) =>
            {
                Check(message.Contains("Tablet") && title == "Удалить приглашение", "confirmation text changed");
                return confirm;
            }
        };
        Task Call(ServerClientsWindow view, string method, params object[] args) =>
            (Task)type.GetMethod(method, flags)!.Invoke(view, args)!;
        IDictionary Pending(ServerClientsWindow view) => (IDictionary)type.GetField("removals", flags)!.GetValue(view)!;
        async Task Queue(ServerClientsWindow view)
        {
            await Call(view, "RefreshClientsOnlyAsync");
            var rows = (ListBox)type.GetField("clients", flags)!.GetValue(view)!;
            await Call(view, "RemoveInvitationAsync", rows.Items[0]);
        }
        try
        {
            var first = Open();
            await Queue(first);
            Check(Pending(first).Count == 0 && mutations == 0, "cancel queued a removal");
            confirm = true;
            await Queue(first);
            Check(Pending(first).Count == 1, "confirmation was not saved");
            await Call(first, "AdvanceRemovalAsync", Pending(first).Values.Cast<object>().Single());
            Check(Pending(first).Count == 1 && mutations == 1 && checks == 1, "lost reply was treated as a success");
            first.Close();

            var resumed = Open();
            type.GetMethod("LoadRemovals", flags)!.Invoke(resumed, null);
            await Call(resumed, "AdvanceRemovalAsync", Pending(resumed).Values.Cast<object>().Single());
            Check(Pending(resumed).Count == 0 && mutations == 1 && checks == 2, "restart replayed instead of checking");
            resumed.Close();

            removed = false;
            modern = false;
            var legacy = Open();
            await Queue(legacy);
            object pending = Pending(legacy).Values.Cast<object>().Single();
            await Call(legacy, "AdvanceRemovalAsync", pending);
            await Call(legacy, "AdvanceRemovalAsync", pending);
            Check(Pending(legacy).Count == 1 && mutations == 2, "legacy rejection was cleared or retried as a mutation");
            Check((string)pending.GetType().GetProperty("Status")!.GetValue(pending)! ==
                "Для полного удаления обновите MIGA на сервере.", "legacy update requirement was hidden");
            await Call(legacy, "RefreshClientsOnlyAsync");
            Check(((ListBox)type.GetField("clients", flags)!.GetValue(legacy)!).Items.Count == 1,
                "the expired row disappeared after the old server's rejection");
            legacy.Close();

            await CheckMirrorAsync();
        }
        finally { UserStateDirectory.BaseOverride = before; }

        async Task CheckMirrorAsync()
        {
            const string route = "22222222222222222222222222222222";
            const string host = "192.0.2.2";
            string binding = new('a', 64);
            bool mirrorAvailable = false;
            var revoked = new HashSet<bool>();
            var cleaned = new HashSet<bool>();
            var option = new MIGA_Agent.Controls.MirrorOption("mirror-test", "Зеркало", host);
            Task<JsonElement> Side(bool peer, Guid operationId, string scope, string operation,
                IReadOnlyDictionary<string, object?>? fields)
            {
                if (peer && !mirrorAvailable) throw new TimeoutException();
                object payload = (scope, operation) switch
                {
                    ("client", "list") => Array.Empty<object>(),
                    ("access", "status") => new { route_delete_v1 = true, own = 1, transit = 0, max_sessions = 20 },
                    ("access", "list") => new { rows = new[] {
                        new { id = route, name = "Router", protocol = "awg31", disabled = 0, issued = true, pending = 0,
                            revoked = 0, mirror_ip = host, active = 1, role = "user", expires_at = 0, limit = 1,
                            revision = 0, binding } }, next = (string?)null },
                    ("access", "inspect") => new { id = route, found = true, mode = peer ? "mirror" : "target",
                        binding, issued = true, revision = 0, revoked = revoked.Contains(peer),
                        pending = revoked.Contains(peer) && !cleaned.Contains(peer), proof = peer ? "peer-proof" : "target-proof" },
                    ("access", "delete_status") => new { state = cleaned.Contains(peer) ? "removed" :
                        revoked.Contains(peer) ? "blocked" : "existing", revision = 0 },
                    ("access", "delete") => Mutate(),
                    ("access", "confirm") => Confirm(),
                    _ => throw new InvalidOperationException($"{scope}/{operation}")
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(payload));

                object Mutate()
                {
                    Check(operationId != Guid.Empty && Equals(fields!["id"], route) && Equals(fields["revision"], 0UL),
                        "mirror cleanup rewrote the expected identity");
                    revoked.Add(peer);
                    return new { state = "blocked", revision = 0 };
                }
                object Confirm()
                {
                    Check(Equals(fields!["proof"], peer ? "target-proof" : "peer-proof"), "wrong proof");
                    cleaned.Add(peer);
                    return new { ok = true };
                }
            }
            ServerAdminRequest other = (id, scope, operation, fields) => Side(true, id, scope, operation, fields);
            var mirrorWindow = new ServerClientsWindow((id, scope, operation, fields) => Side(false, id, scope, operation, fields),
                _ => Task.CompletedTask, managedByCard: true)
            {
                TargetIdentity = Guid.NewGuid().ToString("N"),
                Mirrors = [option],
                MirrorChannel = _ => Task.FromResult(other),
                ConfirmRemoval = (_, _) => true
            };
            type.GetField("supportsAccess", flags)!.SetValue(mirrorWindow, true);
            await Queue(mirrorWindow);
            var item = Pending(mirrorWindow).Values.Cast<object>().Single();
            await Call(mirrorWindow, "AdvanceRemovalAsync", item);
            Check(revoked.SetEquals([false]) && cleaned.Count == 0 && Pending(mirrorWindow).Count == 1,
                "a temporarily unreachable mirror blocked local revocation or was marked complete");
            mirrorAvailable = true;
            await Call(mirrorWindow, "AdvanceRemovalAsync", item);
            Check(cleaned.SetEquals([false, true]) && Pending(mirrorWindow).Count == 1,
                "both authenticated cleanup confirmations are required");
            await Call(mirrorWindow, "AdvanceRemovalAsync", item);
            Check(Pending(mirrorWindow).Count == 0, "confirmed mirror cleanup did not clear the journal");
            mirrorWindow.Close();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
