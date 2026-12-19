using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace MIGA_Agent.Services
{
    internal sealed class SshHostIdentityChangedException : IOException { }

    internal sealed class SshMirrorException(string message, Exception? cause = null) : IOException(message, cause) { }

    public class SshManager : ISshManager
    {
        private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan TransferTimeout = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan TransferIdleTimeout = TimeSpan.FromSeconds(30);
        private SshClient? _client;
        private System.Diagnostics.Process? _vpn;
        internal sealed record Mirror(string Host, string Credential, string ConfigPath, string Mode);
        internal Func<Mirror?>? ResolveMirror { get; set; }
        internal Func<string, int, string> HostKeyPath { get; init; } = PinPath;

        private int OpenMirror(Mirror mirror, string host, int port)
        {
            if (!System.Net.IPAddress.TryParse(host, out var address) ||
                address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                throw new SshMirrorException("Для SSH через зеркало укажите публичный IPv4-адрес цели.");
            var folder = Path.GetDirectoryName(Path.GetFullPath(mirror.ConfigPath))!;
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(folder, "miga_client.exe"))
            {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new System.Text.UTF8Encoding(false)
            };
            foreach (var arg in new[] { "--mirror-ssh", address.ToString(), port.ToString(),
                Environment.ProcessId.ToString(), mirror.Mode }) start.ArgumentList.Add(arg);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(32));
            var invitation = new ProfileService().ExportAsync(mirror.Credential, timeout.Token).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(invitation) || invitation.IndexOfAny(['\r','\n']) >= 0)
                throw new SshMirrorException("Не удалось прочитать приглашение зеркала.");
            _vpn = System.Diagnostics.Process.Start(start) ?? throw new SshMirrorException("Не удалось запустить MIGA.");
            _vpn.StandardInput.WriteLine(invitation);
            _vpn.StandardInput.Flush();
            var reply = _vpn.StandardOutput.ReadLineAsync(timeout.Token).GetAwaiter().GetResult();
            if (int.TryParse(reply, out var local) && local is > 0 and <= 65535) return local;
            throw new SshMirrorException(reply switch
            {
                "invitation_busy" => $"У приглашения {mirror.Host} нет свободных подключений. Для своего VPN и зеркала одновременно нужны два.",
                "server_busy" => $"На сервере {mirror.Host} достигнут общий лимит подключений.",
                _ => $"Не удалось открыть VPN через {mirror.Host}. Проверьте приглашение и доступность зеркала."
            });
        }
        private byte[]? _hostKey;

        public bool IsConnected => _client?.IsConnected == true;
        public string? ConnectedHostFingerprint => IsConnected && _hostKey != null ? Fingerprint(_hostKey) : null;

        private static string Fingerprint(byte[] key) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key));

        private static string PinPath(string host, int port)
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIGA", "SshHosts");
            return Path.Combine(folder, Fingerprint(System.Text.Encoding.UTF8.GetBytes($"{host}:{port}")));
        }

        internal static string? PinnedFingerprint(string host, int port)
        {
            try { return Fingerprint(File.ReadAllBytes(PinPath(host, port))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }

        internal static bool MatchesPinnedIdentity(string host, int port, string expected)
        {
            try { return string.Equals(Fingerprint(File.ReadAllBytes(PinPath(host, port))), expected, StringComparison.OrdinalIgnoreCase); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }

        internal Func<string, string?, string, bool>? ConfirmHostKey { get; set; }

        internal static bool RequiresVerification(string host, int port) =>
            File.Exists(PinPath(host, port) + ".changed");

        internal void VerifyHostKey(string path, string host, byte[] hostKey, string? expectedHostFingerprint)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var marker = path + ".changed";
            var previous = File.Exists(path) ? File.ReadAllBytes(path) : null;
            var current = Fingerprint(hostKey);
            bool changed = previous != null && !previous.AsSpan().SequenceEqual(hostKey);
            if (changed || expectedHostFingerprint != null &&
                (previous == null || !string.Equals(current, expectedHostFingerprint, StringComparison.OrdinalIgnoreCase)))
                File.WriteAllText(marker, current);
            if (previous == null || File.Exists(marker))
            {
                // Never hand a stored password to a replacement host.
                if (expectedHostFingerprint != null || ConfirmHostKey?.Invoke(host,
                        previous == null ? null : Fingerprint(previous), current) != true)
                    throw new SshHostIdentityChangedException();
                var temporary = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(temporary, hostKey);
                    if (previous != null && !File.ReadAllBytes(path).AsSpan().SequenceEqual(previous))
                        throw new SshHostIdentityChangedException();
                    File.Move(temporary, path, overwrite: previous != null);
                    File.Delete(marker);
                }
                finally { File.Delete(temporary); }
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(hostKey)) throw new SshHostIdentityChangedException();
        }

        public async Task ConnectAsync(string host, int port, string username, string password, string? expectedHostFingerprint = null)
        {
            var mirror = ResolveMirror?.Invoke();
            await Task.Run(() =>
            {
                Disconnect();
                try
                {
                    _client = mirror == null
                        ? new SshClient(host, port, username, password)
                        : new SshClient("127.0.0.1", OpenMirror(mirror, host, port), username, password);
                    _client.ConnectionInfo.Timeout = ConnectionTimeout;
                    _client.KeepAliveInterval = ConnectionTimeout;
                    _client.HostKeyReceived += (_, e) =>
                    {
                        e.CanTrust = false;
                        VerifyHostKey(HostKeyPath(host, port), host, e.HostKey, expectedHostFingerprint);
                        e.CanTrust = true;
                        _hostKey = e.HostKey.ToArray();
                    };
                    _client.Connect();
                }
                catch (Exception error)
                {
                    Disconnect();
                    if (mirror != null && error is not (SshMirrorException or Renci.SshNet.Common.SshAuthenticationException or SshHostIdentityChangedException))
                        throw new SshMirrorException($"Не удалось открыть SSH к {host} через {mirror.Host}. Проверьте доступность цели и зеркала.", error);
                    throw;
                }
            });
        }

        public void Disconnect()
        {
            try { _client?.Dispose(); }
            finally
            {
                _client = null;
                _hostKey = null;
                if (Interlocked.Exchange(ref _vpn, null) is { } vpn)
                {
                    using (vpn)
                    {
                        try { vpn.StandardInput.Close(); if (!vpn.WaitForExit(1500)) vpn.Kill(); }
                        catch (InvalidOperationException) { }
                    }
                }
            }
        }
        public async Task<string> ExecuteCommandAsync(string command)
        {
            var connection = _client;
            if (connection?.IsConnected != true)
                throw new InvalidOperationException("SSH not connected");

            return await Task.Run(() =>
            {
                using var cmd = connection.CreateCommand(command);
                cmd.CommandTimeout = CommandTimeout;
                string result = cmd.Execute();
                return result;
            });
        }

        public async Task UploadFileAsync(Stream localStream, string remotePath)
        {
            if (!IsConnected)
                throw new InvalidOperationException("SSH not connected");

            await TransferAsync((sftp, transferred, token) =>
                sftp.UploadFileAsync(localStream, remotePath, new TransferProgress<UploadFileProgressReport>(transferred), token));
        }

        public async Task UploadFileAsync(string localPath, string remotePath)
        {
            using var stream = File.OpenRead(localPath);
            await UploadFileAsync(stream, remotePath);
        }

        public async Task DownloadFileAsync(string remotePath, Stream localStream)
        {
            if (!IsConnected)
                throw new InvalidOperationException("SSH not connected");

            await TransferAsync((sftp, transferred, token) =>
                sftp.DownloadFileAsync(remotePath, localStream, new TransferProgress<DownloadFileProgressReport>(transferred), token));
        }

        public async Task DownloadFileAsync(string remotePath, string localPath)
        {
            using var stream = File.Create(localPath);
            await DownloadFileAsync(remotePath, stream);
        }

        public void Dispose()
        {
            Disconnect();
        }

        private sealed class TransferProgress<T>(Action transferred) : IProgress<T>
        {
            public void Report(T _) => transferred();
        }

        private Task TransferAsync(Func<SftpClient, Action, CancellationToken, Task> transfer)
        {
            var connection = _client ?? throw new InvalidOperationException("SSH отключён.");
            var key = _hostKey ?? throw new InvalidOperationException("Нет ключа SSH-соединения.");
            return Task.Run(async () =>
            {
                using var deadline = new CancellationTokenSource(TransferTimeout);
                using var idle = new CancellationTokenSource(TransferIdleTimeout);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, idle.Token);
                using var sftp = new SftpClient(connection.ConnectionInfo) { OperationTimeout = TransferIdleTimeout };
                sftp.HostKeyReceived += (_, e) => e.CanTrust = key.AsSpan().SequenceEqual(e.HostKey);
                try
                {
                    await sftp.ConnectAsync(stop.Token);
                    idle.CancelAfter(TransferIdleTimeout);
                    await transfer(sftp, () => idle.CancelAfter(TransferIdleTimeout), stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    throw new TimeoutException("Истекло время передачи файла по SFTP.");
                }
            });
        }

        public async Task<string> ExecuteCheckedAsync(string command, TimeSpan? timeout = null)
        {
            var connection = _client;
            if (connection?.IsConnected != true) throw new Renci.SshNet.Common.SshConnectionException("SSH отключён.");
            return await Task.Run(async () =>
            {
                using var cmd = connection.CreateCommand(command);
                cmd.CommandTimeout = timeout ?? CommandTimeout;
                await cmd.ExecuteAsync();
                if (cmd.ExitStatus != 0)
                    throw new SshCommandFailure(cmd.Result, cmd.ExitStatus, cmd.Error);
                return cmd.Result;
            });
        }

        public async Task<string> ExecuteWithInputAsync(string command, byte[] data, TimeSpan timeout, CancellationToken token)
        {
            var connection = _client;
            if (connection?.IsConnected != true) throw new InvalidOperationException("SSH отключён.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            using var cmd = connection.CreateCommand(command);
            var execution = cmd.ExecuteAsync(deadline.Token);
            try
            {
                using (var input = cmd.CreateInputStream())
                    await input.WriteAsync(data.AsMemory(), deadline.Token);
                await execution;
                if (cmd.ExitStatus != 0) throw new SshCommandFailure(cmd.Result, cmd.ExitStatus, cmd.Error);
                return cmd.Result;
            }
            finally
            {
                if (!execution.IsCompleted) deadline.Cancel();
                try { await execution; } catch (Exception) { }
            }
        }

        public Task<string> ExecuteCheckedAsync(string command, TimeSpan timeout,
            Func<string, CancellationToken, Task> onFirstLine, CancellationToken cancellationToken) => Task.Run(async () =>
        {
            var connection = _client;
            if (connection?.IsConnected != true) throw new Renci.SshNet.Common.SshConnectionException("SSH отключён.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            using var cmd = connection.CreateCommand(command);
            var execution = cmd.ExecuteAsync(deadline.Token);
            using var reader = new StreamReader(cmd.OutputStream, leaveOpen: true);
            try
            {
                string? firstLine = await reader.ReadLineAsync(deadline.Token);
                if (firstLine != null) await onFirstLine(firstLine, deadline.Token);
                await execution;
                var remaining = await reader.ReadToEndAsync(deadline.Token);
                if (cmd.ExitStatus != 0)
                    throw new SshCommandFailure(firstLine + "\n" + remaining, cmd.ExitStatus, cmd.Error);
                return remaining;
            }
            finally
            {
                if (!execution.IsCompleted) deadline.Cancel();
                try { await execution; }
                catch (Exception) { }
            }
        }, cancellationToken);
    }
}
