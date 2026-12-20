using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MIGA_Agent.Models;

namespace MIGA_Agent.Services;

internal sealed class UnconfirmedInvitationClaimException() : IOException(
    "Исход активации неизвестен. Проверьте связь и продолжите проверку доступа. " +
    "Если доступ не подтверждается, завершите этот импорт и попросите администратора отозвать прежнее приглашение и выдать новое.");

internal static class AdminInvitationClaim
{
    internal static bool SameCredentials(string incoming, string installed)
    {
        var a = ProtocolInvitation.Parse(incoming);
        var b = ProtocolInvitation.Parse(installed);
        if (a.PinnedPort != b.PinnedPort || a.AccessProtocol != b.AccessProtocol) return false;
        if (a.AccessProtocol != null) return JsonNode.DeepEquals(AccessInvitation.Body(incoming), AccessInvitation.Body(installed));
        incoming = AccessInvitation.Inner(incoming);
        installed = AccessInvitation.Inner(installed);
        using var first = JsonDocument.Parse(ProtocolInvitation.Decode(incoming[6..]));
        using var second = JsonDocument.Parse(ProtocolInvitation.Decode(installed[6..]));
        return new[] { "server_key", "server_secret", "client_id", "client_secret" }.All(key =>
            first.RootElement.GetProperty(key).ValueEquals(second.RootElement.GetProperty(key).GetString()));
    }
    internal static string? TryDerive(string invitation)
    {
        var key = ReadDeviceKey(create: false);
        if (key == null) return null;
        try { return Derive(invitation, key).Bound; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static async Task VerifyBoundAsync(string value, string configPath, string? mirrorCredential = null, string mode = "auto")
    {
        if (!await HasManagementAsync(value, (access, command) => SendAsync(configPath, access, command, null, mirrorCredential, mode)))
            throw CannotVerify();
    }

    internal static async Task<string> BindAsync(string invitation, string configPath, string? mirrorCredential = null, string mode = "auto")
    {
        var key = ReadDeviceKey()!;
        var marker = Path.Combine(UserStateDirectory.ForConfig(configPath),
            "claim-" + InvitationImportJournal.Id(ProtocolInvitation.Parse(invitation)));
        try
        {
            return await BindAsync(invitation, key, (value, command) =>
                SendAsync(configPath, value, command, command.GetProperty("operation").GetString() == "claim" ? MarkClaim : null, mirrorCredential, mode),
                () => !File.Exists(marker));
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        void MarkClaim()
        {
            using var state = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            state.WriteByte(1);
            state.Flush(flushToDisk: true);
        }
    }

    private static async Task<JsonElement> SendAsync(string configPath, string value, JsonElement command, Action? opened = null, string? mirrorCredential = null, string mode = "auto")
    {
        var identity = ProtocolInvitation.Parse(value);
        using var session = await DirectServerAdminSession.OpenAsync(configPath, "",
            identity.ServerKeyFingerprint!, identity.ClientId!, value, mirrorCredential, mode);
        opened?.Invoke();
        return await session.RequestAsync(Guid.NewGuid(), command, () => true);
    }

    internal static async Task<string> BindAsync(string invitation, byte[] key, Func<string, JsonElement, Task<JsonElement>> send,
        Func<bool>? startClaim = null)
    {
        var (input, bound) = Derive(invitation, key);
        if (startClaim != null && await HasManagementAsync(bound, send)) return bound;
        if (startClaim?.Invoke() != false)
        {
            var document = JsonNode.Parse(ProtocolInvitation.Decode(AccessInvitation.Inner(bound)[6..]))!.AsObject();
            var command = JsonSerializer.SerializeToElement(new
            {
                scope = "client", operation = "claim",
                id = Hex(document["client_id"]!), secret = Hex(document["client_secret"]!)
            });
            try { await send(input, command); }
            catch (Exception error) when (ConnectionLost(error)) { }
            if (await HasManagementAsync(bound, send)) return bound;
        }
        if (startClaim?.Invoke() == false) throw new UnconfirmedInvitationClaimException();
        throw CannotVerify();

        static string Hex(JsonNode field) => Convert.ToHexStringLower(ProtocolInvitation.Decode(field.GetValue<string>()));
    }

    private static async Task<bool> HasManagementAsync(string bound, Func<string, JsonElement, Task<JsonElement>> send)
    {
        try
        {
            var result = await send(bound, JsonSerializer.SerializeToElement(new { operation = "capabilities" }));
            return !result.TryGetProperty("error", out _) && result.TryGetProperty("management", out var right) &&
                (right.ValueKind == JsonValueKind.True || right.ValueKind == JsonValueKind.Number && right.GetInt32() == 1);
        }
        catch (Exception error) when (ConnectionLost(error)) { return false; }
    }

    private static bool ConnectionLost(Exception error) =>
        error is IOException or ServerAdminAccessException or OperationCanceledException or JsonException;

    private static InvalidDataException CannotVerify() =>
        new("Не удалось подтвердить права администратора. Проверьте связь с VPS. Приглашение могло быть использовано на другом устройстве или отозвано.");

    private static (string Source, string Bound) Derive(string invitation, byte[] key)
    {
        var identity = ProtocolInvitation.Parse(invitation);
        if (!identity.RequiresClaim || key.Length != 32) throw new InvalidDataException();
        var document = JsonNode.Parse(ProtocolInvitation.Decode(AccessInvitation.Inner(invitation)[6..]))!.AsObject();
        document["protocol"] = "2.1";
        var input = Encode(document);
        // The two credentials are reproducible only on this device, including after an interrupted save.
        var context = $"{identity.ServerKeyFingerprint}:{identity.ClientId}:{document["client_secret"]!.GetValue<string>()}";
        var id = Derive("id");
        var secret = Derive("secret");
        try
        {
            "MIGA17"u8.CopyTo(id);
            document["client_id"] = Base64(id.AsSpan(0, 16));
            document["client_secret"] = Base64(secret);
            return (input, Encode(document));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(id);
            CryptographicOperations.ZeroMemory(secret);
        }

        byte[] Derive(string label)
        {
            var data = Encoding.ASCII.GetBytes($"MIGA claim v1:{label}:{context}");
            try { return HMACSHA256.HashData(key, data); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        string Encode(JsonObject document)
        {
            var nested = "miga2:" + Base64(JsonSerializer.SerializeToUtf8Bytes(document));
            if (!identity.FixedTransport) return nested;
            var body = AccessInvitation.Body(invitation);
            body["invitation"] = nested;
            return AccessInvitation.Encode(body);
        }
        static string Base64(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[]? ReadDeviceKey(bool create = true)
    {
        string folder = UserStateDirectory.BaseOverride ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIGA");
        string path = Path.Combine(folder, "admin-device.bin");
        byte[] purpose = "MIGA admin claim device v1"u8.ToArray();
        if (!File.Exists(path))
        {
            if (!create) return null;
            Directory.CreateDirectory(folder);
            byte[] random = RandomNumberGenerator.GetBytes(32);
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var local = ProtectedData.Protect(random, purpose, DataProtectionScope.LocalMachine);
                var encrypted = ProtectedData.Protect(local, purpose, DataProtectionScope.CurrentUser);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(encrypted);
                    stream.Flush(true);
                }
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { File.Delete(temporary); }
            }
            finally { CryptographicOperations.ZeroMemory(random); }
        }
        var inner = ProtectedData.Unprotect(File.ReadAllBytes(path), purpose, DataProtectionScope.CurrentUser);
        return ProtectedData.Unprotect(inner, purpose, DataProtectionScope.LocalMachine);
    }
}
