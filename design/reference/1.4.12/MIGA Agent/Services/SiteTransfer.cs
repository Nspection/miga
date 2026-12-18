using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace MIGA_Agent.Services;

internal sealed class SiteTransfer(string host, ServerAdminRequest request, Func<CancellationToken, Task> updateModule)
{
    internal Task UpdateModuleAsync(CancellationToken token) => updateModule(token);

    internal async Task<JsonDocument> ExecuteAsync(string[] args, byte[]? owner,
        IReadOnlyList<(string Path, string Name)> files, TimeSpan timeout, CancellationToken token)
    {
        if (args.Any(value => value is "--folder" or "--staging")) throw new InvalidDataException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        token = deadline.Token;
        token.ThrowIfCancellationRequested();
        var ticket = await request(Guid.NewGuid(), "site", "open", null).WaitAsync(token);
        var pin = Convert.FromHexString(ticket.GetProperty("pin").GetString()!);
        var key = ticket.GetProperty("key").GetString();
        var port = ticket.GetProperty("port").GetInt32();
        if (port is < 1 or > 65535 || pin.Length != 32 || key?.Length != 64 || !key.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Не удалось проверить данные подключения к сайту.");
        using var socket = new TcpClient();
        await socket.ConnectAsync(host, port, token);
        using var tls = new SslStream(socket.GetStream(), false, (_, cert, _, _) =>
            cert != null && CryptographicOperations.FixedTimeEquals(pin, cert.GetCertHash(HashAlgorithmName.SHA256)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, token);
        var uploads = files.Select(file => new { name = file.Name, size = new FileInfo(file.Path).Length }).ToArray();
        using var input = owner == null ? null : JsonDocument.Parse(owner);
        var header = JsonSerializer.SerializeToUtf8Bytes(new { key, args, stdin = input?.RootElement, files = uploads });
        try { await tls.WriteAsync(header, token); }
        finally { CryptographicOperations.ZeroMemory(header); }
        await tls.WriteAsync(new byte[] { 10 }, token);
        for (int i = 0; i < files.Count; i++)
        {
            await using var file = File.OpenRead(files[i].Path);
            if (file.Length != uploads[i].size) throw new InvalidDataException("Файл публикации изменён.");
            await file.CopyToAsync(tls, token);
        }
        await tls.FlushAsync(token);
        var buffer = new byte[512 * 1024 + 1];
        try
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int count = await tls.ReadAsync(buffer.AsMemory(offset), token);
                if (count == 0) break;
                int end = Array.IndexOf(buffer, (byte)10, offset, count);
                if (end >= 0) return JsonDocument.Parse(buffer.AsSpan(0, end).ToArray());
                offset += count;
            }
            throw new InvalidDataException("Сайт не подтвердил результат. Обновите состояние перед повтором.");
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
