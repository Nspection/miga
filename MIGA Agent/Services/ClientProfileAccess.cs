using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using MIGA_Agent.Models;

namespace MIGA_Agent.Services;

internal sealed class ProfileImportException(string message) : IOException(message);

public sealed class ProfileNotPublishedException() : IOException("Профиль ещё не появился в работающей конфигурации локальной службы.");

public sealed record ProfileSessionStatus(string State, string? CompatibilityAction = null,
    string? Reason = null, uint RetryAfterMs = 0)
{
    internal string? Protocol { get; init; }
    internal bool AdminReady { get; init; }
    // null: legacy service, empty: direct, otherwise the active mirror profile ID.
    internal string? MirrorProfileId { get; init; }
    internal string? Stage { get; init; }
    internal ulong Generation { get; init; }
    internal bool Ipv6 { get; init; }
}

public interface IClientProfileAccess
{
    Task<string> GetStatusAsync(string profileId);
    async Task<ProfileSessionStatus> GetSessionStatusAsync(string profileId) => new(await GetStatusAsync(profileId));
    Task<bool> RequestCompatibilityAsync(string profileId, string action) => Task.FromResult(false);
    Task<JsonElement> RunBoundServerAdminAsync(string profileId, Guid operationId, JsonElement command,
        string expectedFingerprint, string expectedClientId, string? expectedMirrorProfileId = null) => throw new NotSupportedException();
    Task<string> ImportNewAsync(string invitation, IReadOnlyList<string> existingProfiles);
    Task<string> ExportAccessAsync(string profileId) => throw new NotSupportedException();
    Task RemoveUnreferencedAccessAsync(string profileId) => throw new NotSupportedException();
    Task UpdateControlPortsAsync(string profileId, JsonElement update) => throw new NotSupportedException();
    Task CheckOnlineControlPortsTargetAsync(string profileId, string credentialId, string host) => throw new NotSupportedException();
    Task UpdateOnlineControlPortsAsync(string profileId, string credentialId, string host, JsonElement update) => throw new NotSupportedException();
}

internal sealed class ClientProfileAccess : IClientProfileAccess
{
    public Task<string> GetStatusAsync(string profileId) => new ProfileService().GetStatusAsync(profileId);
    public Task<ProfileSessionStatus> GetSessionStatusAsync(string profileId) => new ProfileService().GetSessionStatusAsync(profileId);
    public Task<bool> RequestCompatibilityAsync(string profileId, string action) => new ProfileService().RequestCompatibilityAsync(profileId, action);
    public Task<JsonElement> RunBoundServerAdminAsync(string profileId, Guid operationId, JsonElement command,
        string expectedFingerprint, string expectedClientId, string? expectedMirrorProfileId = null) =>
        new ProfileService().RunSessionAdminAsync(profileId, operationId, command, expectedFingerprint, expectedClientId, expectedMirrorProfileId: expectedMirrorProfileId);
    public Task UpdateControlPortsAsync(string profileId, JsonElement update) =>
        new ProfileService().UpdateControlPortsAsync(profileId, update);
    public Task CheckOnlineControlPortsTargetAsync(string profileId, string credentialId, string host) =>
        new ProfileService().CheckOnlineControlPortsTargetAsync(profileId, credentialId, host);
    public Task UpdateOnlineControlPortsAsync(string profileId, string credentialId, string host, JsonElement update) =>
        new ProfileService().UpdateOnlineControlPortsAsync(profileId, credentialId, host, update);

    public async Task<string> ImportNewAsync(string invitation, IReadOnlyList<string> existingProfiles)
    {
        if (!invitation.StartsWith("miga37:", StringComparison.Ordinal) || AccessInvitation.Parse(invitation).AccessProtocol == null)
            return await StoreAsync(invitation, existingProfiles);

        // A dropped response must never cause a second device allocation. Keep the same
        // request ID and protect a received config until the service confirms storage.
        var identity = AccessInvitation.Parse(invitation);
        var purpose = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{identity.ServerKeyFingerprint}/{identity.ClientId}/{identity.CredentialDigest}/{identity.AccessProtocol}/{identity.Host}/{identity.FirstPort}/{identity.PinnedPort}"));
        var directory = Directory.CreateDirectory(Path.Combine(UserStateDirectory.BaseDirectory, "pending-awg"));
        var path = Path.Combine(directory.FullName, Convert.ToHexString(purpose));
        await using var locked = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        static void SavePending(string file, byte[] bytes)
        {
            string temp = file + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                File.Move(temp, file);
            }
            finally { File.Delete(temp); }
        }
        var id = File.Exists(path) ? File.ReadAllText(path) : Guid.NewGuid().ToString("N");
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException();
        if (!File.Exists(path)) SavePending(path, System.Text.Encoding.ASCII.GetBytes(id));
        var recoveryPath = path + ".recovery";
        if (!File.Exists(recoveryPath))
            SavePending(recoveryPath, ProtectedData.Protect(RandomNumberGenerator.GetBytes(32), purpose,
                DataProtectionScope.CurrentUser));
        var recoveryKey = Convert.ToHexStringLower(ProtectedData.Unprotect(File.ReadAllBytes(recoveryPath), purpose,
            DataProtectionScope.CurrentUser));
        string activated;
        if (File.Exists(path + ".bin"))
            activated = System.Text.Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path + ".bin"),
                purpose, DataProtectionScope.CurrentUser));
        else
        {
            try
            {
                using var capabilities = await ProfileService.RequestAsync("""{"operation":"capabilities"}""",
                    TimeSpan.FromSeconds(5), CancellationToken.None, storage: true);
                CheckActivationSupport(capabilities.RootElement);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or
                UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
            {
                throw new IOException("Служба MIGA не готова к активации AmneziaWG. Восстановите MIGA полным установщиком MSI.");
            }
            activated = await AccessInvitation.ActivateAsync(invitation, id, recoveryKey);
            SavePending(path + ".bin", ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(activated),
                purpose, DataProtectionScope.CurrentUser));
        }
        var profile = await StoreAsync(activated, existingProfiles);
        File.Delete(recoveryPath);
        File.Delete(path + ".bin");
        File.Delete(path);
        return profile;
    }

    internal static void CheckActivationSupport(JsonElement reply)
    {
        if (!reply.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True ||
            !reply.TryGetProperty("awg_activation_v1", out var feature) || feature.ValueKind != JsonValueKind.True)
            throw new IOException();
    }

    private static async Task<string> StoreAsync(string invitation, IReadOnlyList<string> existingProfiles)
    {
        using var reply = await ProfileService.RequestAsync(JsonSerializer.Serialize(new
        {
            operation = "import", invitation, existing = existingProfiles.Where(IsProfileId).Take(1000)
        }), TimeSpan.FromSeconds(15), CancellationToken.None, storage: true);
        return ReadImportReply(reply.RootElement);
    }

    internal static string ReadImportReply(JsonElement reply)
    {
        if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("ok", out var ok))
        {
            if (ok.ValueKind == JsonValueKind.True && reply.TryGetProperty("profile_id", out var profile) &&
                profile.ValueKind == JsonValueKind.String && profile.GetString() is string id && IsProfileId(id))
                return id;
            if (ok.ValueKind == JsonValueKind.False)
            {
                var code = reply.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? error.GetString() : null;
                // Only predefined messages may reach dialogs and logs, including for older services.
                var reason = code switch
                {
                    "invalid_invitation" => "Служба не распознала приглашение. Проверьте файл и версию службы MigaClient.",
                    "storage_path" => "Путь к хранилищу профилей недоступен или небезопасен.",
                    "storage_owner" => "Небезопасный владелец папки хранилища. Обратитесь к администратору Windows.",
                    "storage_acl" => "Службе не удалось защитить папку хранилища.",
                    "storage_create_directory" => "Службе не удалось создать папку хранилища.",
                    "storage_encrypt" => "Windows не удалось зашифровать профиль.",
                    "storage_create_file" => "Службе не удалось создать временный файл профиля.",
                    "storage_write" => "Ошибка записи профиля. Проверьте свободное место на диске.",
                    "storage_protect_file" => "Службе не удалось защитить файл профиля.",
                    "storage_commit" => "Службе не удалось переместить файл профиля в хранилище.",
                    _ => "Служба не сообщила причину. Проверьте, что агент и служба MigaClient обновлены вместе."
                };
                throw new ProfileImportException("Не удалось сохранить VPN-профиль в локальной службе. " + reason);
            }
        }
        throw new ProfileImportException("Локальная служба вернула неверный ответ при сохранении VPN-профиля.");
    }

    public Task<string> ExportAccessAsync(string profileId) => new ProfileService().ExportAsync(profileId);

    public async Task RemoveUnreferencedAccessAsync(string profileId)
    {
        if (!IsProfileId(profileId)) throw new InvalidDataException("Неверная ссылка на временный VPN-профиль.");
        using var reply = await ProfileService.RequestAsync(JsonSerializer.Serialize(new
        {
            operation = "remove_unreferenced", profile_id = profileId
        }), TimeSpan.FromSeconds(15), CancellationToken.None, storage: true);
        if (!reply.RootElement.GetProperty("ok").GetBoolean())
            throw new IOException("Не удалось удалить временный VPN-профиль.");
    }

    private static bool IsProfileId(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigitLower);
}
