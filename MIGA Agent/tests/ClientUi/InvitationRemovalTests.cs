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
        async Task Queue(ServerClientsWindow view, string? invitation = null)
        {
            await Call(view, "RefreshClientsOnlyAsync");
            var rows = (ListBox)type.GetField("clients", flags)!.GetValue(view)!;
            var chosen = invitation == null ? rows.Items[0] : rows.Items.Cast<object>().Single(row =>
                Equals(row.GetType().GetProperty("Name")!.GetValue(row), invitation));
            await Call(view, "RemoveInvitationAsync", chosen);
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
            await CheckHeldMirrorAsync(bFirst: false);
            await CheckHeldMirrorAsync(bFirst: true);
            foreach (bool transit in new[] { false, true })
            {
                await CheckReturningPeerAsync(transit, primaryDenied: false);
                await CheckReturningPeerAsync(transit, primaryDenied: true);
            }
        }
        finally { UserStateDirectory.BaseOverride = before; }

        async Task CheckReturningPeerAsync(bool transit, bool primaryDenied)
        {
            const string route = "44444444444444444444444444444444";
            const string host = "192.0.2.4";
            string binding = new('a', 64), publishedBinding = new('b', 64);
            var server = Guid.NewGuid().ToString("N");
            var original = new MIGA_Agent.Controls.MirrorOption("original", "Зеркало", host);
            var replacement = new MIGA_Agent.Controls.MirrorOption("replacement", "Подмена", host);
            MIGA_Agent.Controls.MirrorOption[] available = [];
            var denied = primaryDenied;
            var written = new Dictionary<bool, Guid>();
            var cleaned = new HashSet<bool>();
            int replacementConnections = 0;
            Task<JsonElement> Reply(bool peer, Guid id, string scope, string operation,
                IReadOnlyDictionary<string, object?>? fields, bool substitute = false)
            {
                if (!peer && denied && operation is "inspect" or "delete_status" or "delete")
                    throw new SshCommandFailure("""{"error":"permission_denied"}""", 1);
                object reply = (scope, operation) switch
                {
                    ("client", "list") => Array.Empty<object>(),
                    ("access", "status") => new { route_delete_v1 = true, max_sessions = 20 },
                    ("access", "list") => new { rows = new[] {
                        new { id = route, name = "A", protocol = "awg31", disabled = 0, issued = true, pending = 0,
                            revoked = 0, mirror_ip = transit ? null : host, target_ip = transit ? host : null,
                            active = 1, role = "user", expires_at = 0, limit = 1, revision = 0, binding } },
                        next = (string?)null },
                    ("access", "inspect") => new { found = true, id = route, mode = peer == transit ? "target" : "mirror",
                        binding = substitute ? publishedBinding : binding, issued = true, revision = 0,
                        pending = written.ContainsKey(peer) && !cleaned.Contains(peer), revoked = written.ContainsKey(peer),
                        proof = peer ? "other" : "primary" },
                    ("access", "delete_status") => new { state = cleaned.Contains(peer) ? "removed" :
                        written.ContainsKey(peer) ? "blocked" : "existing", revision = 0 },
                    ("access", "delete") => Delete(),
                    ("access", "confirm") => Confirm(),
                    _ => throw new InvalidOperationException($"{scope}/{operation}")
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(reply));

                object Delete()
                {
                    Check(!substitute && id != Guid.Empty && Equals(fields!["id"], route),
                        "a replacement or different route was mutated");
                    Check(written.TryAdd(peer, id), "a route mutation was repeated");
                    return new { state = "blocked" };
                }
                object Confirm()
                {
                    Check(Equals(fields!["proof"], peer ? "primary" : "other"), "wrong cleanup proof");
                    cleaned.Add(peer);
                    return new { ok = true };
                }
            }
            ServerClientsWindow Open()
            {
                var window = new ServerClientsWindow((id, scope, operation, fields) =>
                    Reply(false, id, scope, operation, fields), _ => Task.CompletedTask, managedByCard: true)
                {
                    TargetIdentity = server,
                    RemovalMirrors = () => available,
                    ConfirmRemoval = (_, _) => true,
                    MirrorChannel = option =>
                    {
                        bool substitute = option == replacement;
                        if (substitute) replacementConnections++;
                        ServerAdminRequest request = (id, scope, operation, fields) =>
                            Reply(true, id, scope, operation, fields, substitute);
                        return Task.FromResult(request);
                    }
                };
                type.GetField("supportsAccess", flags)!.SetValue(window, true);
                return window;
            }
            object Item(ServerClientsWindow v) => Pending(v)[route]!;
            async Task Advance(ServerClientsWindow v) => await Call(v, "AdvanceRemovalAsync", Item(v));
            var first = Open();
            await Queue(first);
            await Advance(first);
            checkInitialSide();
            object initial = Item(first);
            Guid peerOperation = (Guid)initial.GetType().GetProperty("PeerOperation")!.GetValue(initial)!;
            first.Close();

            var restarted = Open();
            type.GetMethod("LoadRemovals", flags)!.Invoke(restarted, null);
            available = [replacement];
            await Advance(restarted);
            Check(!written.ContainsKey(true) && replacementConnections == 1, "a wrong binding allowed a write");
            available = [original];
            await Advance(restarted);
            Check(written.TryGetValue(true, out var sent) && sent == peerOperation, "returning mirror did not resume its saved operation");
            if (primaryDenied)
            {
                Check(!written.ContainsKey(false), "a denied primary accepted a mutation");
                var summary = (TextBlock)type.GetField("removalSummary", flags)!.GetValue(restarted)!;
                Check(summary.Text.Contains("Доступ закрыт на втором сервере. Нет подтверждённых прав на основном сервере."),
                    "partial closure with missing primary rights was not visible");
            }
            available = [replacement];
            publishedBinding = binding;
            await Advance(restarted);
            Check(replacementConnections == 1, "the established mirror fingerprint was replaced");
            available = [original];
            denied = false;
            await Advance(restarted);
            if (Pending(restarted).Count > 0) await Advance(restarted);
            Check(written.Count == 2 && cleaned.Count == 2 && Pending(restarted).Count == 0,
                "both sides did not finish when rights returned");
            restarted.Close();

            void checkInitialSide() =>
                Check(written.ContainsKey(false) == !primaryDenied && !written.ContainsKey(true),
                    "a missing mirror or denied primary changed the wrong side");
        }

        async Task CheckHeldMirrorAsync(bool bFirst)
        {
            const string route = "33333333333333333333333333333333";
            const string host = "192.0.2.3";
            var binding = new string('d', 64);
            var server = Guid.NewGuid().ToString("N");
            var option = new MIGA_Agent.Controls.MirrorOption("held-mirror", "Зеркало", host);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<ServerAdminRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int localWrites = 0, ordinaryWrites = 0, peerConnections = 0;
            bool restoredConnection = false;
            Task<JsonElement> Peer(Guid _, string __, string operation, IReadOnlyDictionary<string, object?>? ___)
            {
                object reply = operation switch
                {
                    "inspect" => new { found = true, id = route, mode = "mirror", binding, revision = 0, revoked = true, pending = 0 },
                    "status" => new { route_delete_v1 = true },
                    "delete_status" => new { state = "removed", revision = 0 },
                    _ => throw new InvalidOperationException(operation)
                };
                return Task.FromResult(JsonSerializer.SerializeToElement(reply));
            }
            async Task<JsonElement> Local(Guid id, string scope, string operation, IReadOnlyDictionary<string, object?>? fields)
            {
                object reply;
                switch ((scope, operation))
                {
                    case ("client", "list"):
                        // Model a list refresh whose snapshot predates both mutations.
                        reply = new[] { new { id = Id, name = "B", limit = 5, sessions = 0, revision = 0, role = "user" } };
                        break;
                    case ("client", "capabilities"):
                        reply = new { management = 1, client_delete_v1 = true };
                        break;
                    case ("client", "delete_status"):
                        reply = new { state = "existing", revision = 0 };
                        break;
                    case ("client", "delete"):
                        Check(id != Guid.Empty && Equals(fields!["id"], Id), "wrong invitation B");
                        ordinaryWrites++;
                        await allowB.Task;
                        reply = new { state = "removed", revision = 0 };
                        break;
                    case ("access", "status"):
                        reply = new { route_delete_v1 = true, own = 1, transit = 0, max_sessions = 20 };
                        break;
                    case ("access", "list"):
                        reply = new { rows = new[] {
                            new { id = route, name = "A", protocol = "awg31", disabled = 0, issued = true, pending = 0,
                                revoked = 0, mirror_ip = host, active = 1, role = "user", expires_at = 0, limit = 1,
                                revision = 0, binding } }, next = (string?)null };
                        break;
                    case ("access", "inspect"):
                        reply = new { found = true, id = route, mode = "target", binding, revision = 0, revoked = localWrites > 0, pending = 1 };
                        break;
                    case ("access", "delete_status"):
                        reply = new { state = restoredConnection ? "removed" : localWrites == 0 ? "existing" : "blocked", revision = 0 };
                        break;
                    case ("access", "delete"):
                        Check(id != Guid.Empty && Equals(fields!["id"], route), "wrong invitation A");
                        localWrites++;
                        reply = new { state = "blocked", revision = 0 };
                        break;
                    default: throw new InvalidOperationException($"{scope}/{operation}");
                }
                return JsonSerializer.SerializeToElement(reply);
            }
            ServerClientsWindow Open()
            {
                var view = new ServerClientsWindow(Local, _ => Task.CompletedTask, managedByCard: true)
                {
                    TargetIdentity = server, Mirrors = [option], ConfirmRemoval = (_, _) => true,
                    MirrorChannel = _ =>
                    {
                        peerConnections++;
                        waiting.TrySetResult();
                        return release.Task;
                    }
                };
                type.GetField("supportsAccess", flags)!.SetValue(view, true);
                return view;
            }
            object Item(ServerClientsWindow view, string id) => Pending(view)[id]!;
            string[] Rows(ServerClientsWindow view) => ((ListBox)type.GetField("clients", flags)!.GetValue(view)!)
                .Items.Cast<object>().Select(row => (string)row.GetType().GetProperty("Name")!.GetValue(row)!).ToArray();

            var first = Open();
            Task? b = null;
            if (bFirst)
            {
                await Queue(first, "B");
                b = Call(first, "RunRemovalAsync", Item(first, Id));
            }
            await Queue(first, "A");
            var a = Call(first, "RunRemovalAsync", Item(first, route));
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var summary = (TextBlock)type.GetField("removalSummary", flags)!.GetValue(first)!;
            Check(Rows(first).SequenceEqual(["B"]) && summary.Text.Contains("Доступ закрыт на этом сервере"),
                "local closure was not visible before the mirror replied");
            await Call(first, "RunRemovalAsync", Item(first, route)).WaitAsync(TimeSpan.FromSeconds(5));
            Check(peerConnections == 1 && localWrites == 1, "the same invitation was scheduled twice");
            if (b == null)
            {
                await Queue(first, "B");
                b = Call(first, "RunRemovalAsync", Item(first, Id));
            }
            allowB.SetResult();
            await b.WaitAsync(TimeSpan.FromSeconds(5));
            Check(Rows(first).Length == 0 && !Pending(first).Contains(Id) && Pending(first).Contains(route) && !a.IsCompleted,
                "another invitation could not finish while the mirror was held");
            await Call(first, "RefreshClientsOnlyAsync");
            Check(Rows(first).Length == 0, "an older list snapshot restored a closed invitation");
            first.Close();

            var resumed = Open();
            type.GetMethod("LoadRemovals", flags)!.Invoke(resumed, null);
            var restored = Call(resumed, "RunRemovalAsync", Item(resumed, route));
            Check(peerConnections == 1, "reopening the queue duplicated the in-flight request");
            restoredConnection = true;
            release.SetResult(Peer);
            await a.WaitAsync(TimeSpan.FromSeconds(5));
            await restored.WaitAsync(TimeSpan.FromSeconds(7));
            Check(Pending(resumed).Count == 0 && localWrites == 1 && ordinaryWrites == 1 && peerConnections == 2,
                "restart lost the local checkpoint or repeated a completed mutation");
            resumed.Close();
        }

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
