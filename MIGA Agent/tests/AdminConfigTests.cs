using System.Diagnostics;
using MIGA_Agent.Services;

internal static class AdminConfigTests
{
    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("miga-admin-editor-test-");
        var path = Path.Combine(folder.FullName, "admin-servers.json");
        try
        {
            var first = new AdminConfigService(path);
            var legacy = """
                [{"Name":"remote","Host":"vpn.example","User":"","AdminGrant":{"Host":"vpn.example","Port":42743,"Actor":"synthetic","Pin":"pin","Installation":"fixture"}},
                 {"Name":"owner","Host":"owner.example","User":"root","AdminGrant":{"Actor":"owner"}}]
                """;
            await File.WriteAllTextAsync(path, legacy);
            await first.SaveAsync([new("renamed", "owner.example", "root")]);
            var migrated = await first.LoadAsync();
            if (migrated.Count != 2 || migrated.Single(row => row.User == "").AdminGrant?.GetProperty("Actor").GetString() != "synthetic" ||
                migrated.Single(row => row.User == "root").AdminGrant?.GetProperty("Actor").GetString() != "owner" ||
                migrated.Any(row => row.AcceptedManagement != null || row.VerifiedManagement != null) ||
                await File.ReadAllTextAsync(path + ".pre-1.4.bak") != legacy)
                throw new Exception("HTTPS identity lost or promoted on SSH directory write");
            await first.SaveAsync(migrated.Where(row => row.User != ""));
            if ((await first.LoadAsync()).Count != 2) throw new Exception("non-idempotent HTTPS migration");
            File.Delete(path);

            using (first.AcquireEditorLock())
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                start.ArgumentList.Add("--admin-editor-lock");
                start.ArgumentList.Add(path);
                using var second = Process.Start(start) ?? throw new Exception("could not start a second editor");
                await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                if (second.ExitCode != 32) throw new Exception("another editor opened the same list");
                await first.SaveAsync([new("first", "first.example", "root")]);
            }

            var reopened = new AdminConfigService(path);
            using var editor = reopened.AcquireEditorLock();
            if ((await reopened.LoadAsync()).Single().Name != "first") throw new Exception("first editor lost its changes");
        }
        finally { folder.Delete(true); }
        Console.WriteLine("SSH directory: exclusive editor and explicit save passed");
    }
}
