using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MIGA_Agent.Models;

namespace MIGA_Agent.Services;

internal static class AdminInvitationClaim
{
    internal static async Task<string> BindAsync(string invitation, string configPath)
    {
        var key = ReadDeviceKey();
        try
        {
            return await BindAsync(invitation, key, async (value, command) =>
            {
                var identity = ProtocolInvitation.Parse(value);
                using var session = await DirectServerAdminSession.OpenAsync(configPath, "",
                    identity.ServerKeyFingerprint!, identity.ClientId!, value);
                return await session.RequestAsync(Guid.NewGuid(), command, () => true);
            });
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static async Task<string> BindAsync(string invitation, byte[] key, Func<string, JsonElement, Task<JsonElement>> send)
    {
        var identity = ProtocolInvitation.Parse(invitation);
        if (!identity.RequiresClaim || key.Length != 32) throw new InvalidDataException();
        var document = JsonNode.Parse(ProtocolInvitation.Decode(invitation[6..]))!.AsObject();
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
            var bound = Encode(document);
            if (!ProtocolInvitation.Parse(bound).DeviceBound) throw new InvalidDataException();
            var command = JsonSerializer.SerializeToElement(new
            {
                scope = "client", operation = "claim",
                id = Convert.ToHexStringLower(id.AsSpan(0, 16)), secret = Convert.ToHexStringLower(secret)
            });
            try { await send(input, command); }
            catch (Exception error) when (ConnectionLost(error)) { }
            // A closed old session is expected. Only the new credentials can confirm the result.
            try
            {
                var result = await send(bound, JsonSerializer.SerializeToElement(new { operation = "capabilities" }));
                if (!result.TryGetProperty("error", out _) && result.TryGetProperty("management", out var right) &&
                    (right.ValueKind == JsonValueKind.True || right.ValueKind == JsonValueKind.Number && right.GetInt32() == 1))
                    return bound;
            }
            catch (Exception error) when (ConnectionLost(error)) { }
            throw new InvalidDataException("Не удалось подтвердить права. Проверьте связь с VPS и повторите импорт на устройстве, где приглашение открыли впервые.");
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
        static bool ConnectionLost(Exception error) =>
            error is IOException or ServerAdminAccessException or OperationCanceledException or JsonException;
        static string Encode(JsonObject document) => "miga2:" + Base64(JsonSerializer.SerializeToUtf8Bytes(document));
        static string Base64(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[] ReadDeviceKey()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIGA");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "admin-device.bin");
        byte[] purpose = "MIGA admin claim device v1"u8.ToArray();
        if (!File.Exists(path))
        {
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
