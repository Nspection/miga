using MIGA_Agent.Services;
using Renci.SshNet;
using System.Security.Cryptography;
using System.Text;

internal static class LiveProbe
{
    // Run only against the explicitly selected QA pair. Never store the target password.
    internal static async Task Run(string[] args)
    {
        if (args.Length != 7 || Console.IsInputRedirected)
            throw new ArgumentException("--live <mirror> <mirror-ed25519-pub-base64> <key-file> <target> <target-ed25519-pub-base64> <expected-hostname>");
        var dir = Directory.CreateTempSubdirectory("miga-live-");
        try
        {
            string PathFor(string host, int port) => Path.Combine(dir.FullName,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{host}:{port}"))));
            string Pin(string host, string publicKey)
            {
                var bytes = Convert.FromBase64String(publicKey);
                File.WriteAllBytes(PathFor(host, 22), bytes);
                return Convert.ToHexString(SHA256.HashData(bytes));
            }
            if (args[1] == args[4]) throw new ArgumentException("Use distinct hosts");
            var outer = Pin(args[1], args[2]);
            var inner = Pin(args[4], args[5]);
            using var key = new PrivateKeyFile(args[3]);
            using var ssh = new SshManager { HostKeyPath = PathFor };
            ssh.ResolveMirror = () => new(args[1], 22, "root", "", outer,
                () => new SshClient(args[1], 22, "root", key));
            Console.Write("Target password: ");
            var password = new StringBuilder();
            while (true)
            {
                var input = Console.ReadKey(true);
                if (input.Key == ConsoleKey.Enter) break;
                if (input.Key == ConsoleKey.Backspace && password.Length > 0) password.Length--;
                else if (!char.IsControl(input.KeyChar)) password.Append(input.KeyChar);
            }
            Console.WriteLine();
            async Task Connect()
            {
                await ssh.ConnectAsync(args[4], 22, "root", password.ToString(), inner);
                if ((await ssh.ExecuteCheckedAsync("hostname")).Trim() != args[6])
                    throw new InvalidOperationException("Target mismatch");
            }
            await Connect();
            Console.WriteLine("PASS mirror + target identity and command");
            var tmp = (await ssh.ExecuteCheckedAsync("umask 077 && mktemp /tmp/miga33.XXXXXXXXXXXX")).Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(tmp, @"\A/tmp/miga33\.[a-zA-Z0-9]{12}\z"))
                throw new InvalidOperationException("Unexpected temporary path");
            try
            {
                var bytes = RandomNumberGenerator.GetBytes(131072);
                using var source = new MemoryStream(bytes);
                using var result = new MemoryStream();
                await ssh.UploadFileAsync(source, tmp);
                await ssh.DownloadFileAsync(tmp, result);
                if (!bytes.SequenceEqual(result.ToArray())) throw new IOException("Roundtrip mismatch");
                Console.WriteLine("PASS 128 KiB SFTP roundtrip");
            }
            finally { await ssh.ExecuteCheckedAsync($"rm -- '{tmp}'"); }
            ssh.Disconnect();
            await Connect();
            password.Clear();
            Console.WriteLine("PASS new session");
        }
        finally { dir.Delete(true); }
    }
}
