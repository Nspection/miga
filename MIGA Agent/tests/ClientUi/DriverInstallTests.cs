using MIGA_Agent.Services;
using System.IO;
using System.Net;
using System.Net.Http;

internal static class DriverInstallTests
{
    private sealed class Reply(HttpResponseMessage response) : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++Requests > 1) throw new InvalidOperationException("Unexpected redirect");
            return Task.FromResult(response);
        }
    }

    internal static async Task RunAsync()
    {
        foreach (var address in new[] { "http://github.com", "https://github.com.attacker.invalid/",
            "https://github.com:9000/", "https://test@github.com", "https://127.0.0.1/" })
        {
            var handler = new Reply(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(address) } });
            using var client = new HttpClient(handler);
            try
            {
                await DriverInstall.DownloadAsync(client, Stream.Null, default);
                throw new InvalidOperationException("Unexpected package accepted");
            }
            catch (HttpRequestException) when (handler.Requests == 1) { }
        }
        foreach (int offset in new[] { -1, 0, 1 })
        {
            using var client = new HttpClient(new Reply(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new ByteArrayContent(new byte[DriverPackage.Size + offset]) }));
            using var buffer = new MemoryStream();
            try
            {
                await DriverInstall.DownloadAsync(client, buffer, default);
                buffer.Position = 0;
                if (offset != 0 || DriverPackage.Matches(buffer)) throw new InvalidOperationException("Invalid MSI accepted");
            }
            catch (InvalidDataException) when (offset != 0) { }
        }
        if (DriverInstall.Result(0) != "" || DriverInstall.Result(1602) != DriverInstall.Cancelled
            || DriverInstall.Result(1618) != DriverInstall.Busy || !DriverInstall.Result(3010).Contains("перезагруз")
            || DriverInstall.Result(1603) == "") throw new InvalidOperationException("Installer result");
        if (Environment.GetEnvironmentVariable("MIGA34_TEST_MSI") is { Length: > 0 } path)
        {
            using var file = File.OpenRead(path);
            if (!DriverPackage.Matches(file) || !DriverPackage.Trusted(path)) throw new InvalidOperationException("Official MSI validation failed");
        }
    }
}
