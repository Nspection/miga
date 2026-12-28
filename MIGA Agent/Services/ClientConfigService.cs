using Microsoft.Win32;
using MIGA_Agent.Models;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;

namespace MIGA_Agent.Services
{
    public class ClientConfigService : IClientConfigService
    {
        private static readonly SemaphoreSlim WriteGate = new(1, 1);
        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private string _configFilePath;
        private readonly string? installedPath;

        public string ConfigFilePath
        {
            get => _configFilePath;
            set => _configFilePath = value;
        }

        public ClientConfigService()
        {
            _configFilePath = installedPath = GetConfigFilePath();
        }

        public ClientConfigService(string configFilePath)
        {
            _configFilePath = Path.GetFullPath(configFilePath);
        }

        private string GetConfigFilePath()
        {
            string? servicePath = GetServiceExecutablePath("MigaClient");
            if (string.IsNullOrEmpty(servicePath))
                throw new InvalidOperationException("Локальная служба не установлена. Пожалуйста, переустановите приложение.");

            string? directory = Path.GetDirectoryName(servicePath);
            if (string.IsNullOrEmpty(directory))
                throw new InvalidOperationException("Не удалось определить директорию локальной службы.");

            return Path.Combine(directory, "config.json");
        }

        private string? GetServiceExecutablePath(string serviceName)
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}"))
                {
                    if (key?.GetValue("ImagePath") is string imagePath)
                    {
                        imagePath = imagePath.Trim();

                        // 1. Если путь в кавычках
                        if (imagePath.StartsWith("\""))
                        {
                            int endQuote = imagePath.IndexOf('\"', 1);
                            if (endQuote > 0)
                            {
                                string path = imagePath.Substring(1, endQuote - 1);
                                if (File.Exists(path))
                                    return path;
                            }
                        }
                        else
                        {
                            // 2. Без кавычек: пробуем собрать существующий файл, объединяя части
                            var parts = imagePath.Split(' ');
                            for (int i = 1; i <= parts.Length; i++)
                            {
                                string candidate = string.Join(" ", parts.Take(i));
                                if (File.Exists(candidate))
                                    return candidate;
                            }
                            // 3. Запасной вариант: берём до первого пробела
                            int firstSpace = imagePath.IndexOf(' ');
                            if (firstSpace > 0)
                                return imagePath.Substring(0, firstSpace);
                            else
                                return imagePath;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        public async Task<ClientConfig> LoadAsync() => (await ReadSnapshotAsync()).Config;

        public Task<ClientConfigSnapshot> ReadSnapshotAsync() => ReadSnapshotAsync(Path.GetFullPath(ConfigFilePath));

        internal static async Task<ClientConfigSnapshot> ReadSnapshotAsync(string path)
        {
            var data = await ReadConfigBytesAsync(path);
            if (data == null) return new(new ClientConfig(), null, false);

            try
            {
                var config = DecodeConfigBytes(data, out bool migrated, out var legacyProfiles);
                return new(config, Revision(data), migrated) { OriginalBytes = data, LegacyAdministrationProfiles = legacyProfiles };
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Файл конфигурации MIGA содержит некорректный JSON.", ex);
            }
        }

        private static ClientConfig DecodeConfigBytes(byte[] data, out bool migrated, out string[]? legacyProfiles)
        {
            using var reader = new StreamReader(new MemoryStream(data, writable: false));
            return ClientConfigCodec.Decode(reader.ReadToEnd(), out migrated, out legacyProfiles);
        }

        public async Task SaveAsync(ClientConfig config) =>
            await SaveAsync(Path.GetFullPath(ConfigFilePath), config, expected: null);

        public async Task<bool> TrySaveAsync(ClientConfig config, ClientConfigSnapshot expected) =>
            await TrySaveWithRevisionAsync(config, expected) != null;

        public Task<string?> TrySaveWithRevisionAsync(ClientConfig config, ClientConfigSnapshot expected) =>
            SaveAsync(Path.GetFullPath(ConfigFilePath), config, expected);

        public Task<string?> TrySavePreparedRoutingAsync(ClientConfig config, ClientConfigSnapshot expected) =>
            SaveAsync(Path.GetFullPath(ConfigFilePath), config, expected, preparedRouting: true);

        internal static bool HasCanonicalBytes(ClientConfigSnapshot snapshot) =>
            snapshot.OriginalBytes is { } bytes && !snapshot.RequiresMigration && RulePlan.Create(snapshot.Config).HasSafeRoutes &&
            RulePlan.Encode(snapshot.Config, SerializerOptions, snapshot.LegacyAdministrationProfiles).AsSpan().SequenceEqual(bytes);

        private async Task<string?> SaveAsync(string path, ClientConfig config, ClientConfigSnapshot? expected,
            bool preparedRouting = false)
        {
            if (config.RoutingLists != null)
                config = ClientConfigCodec.Decode(JsonSerializer.Serialize(config), out _);
            ClientConfigCodec.Validate(config);
            if (config.Servers.Any(profile => profile.RequiresInvitation && profile.SharedId == null))
            {
                var clone = JsonSerializer.Deserialize<ClientConfig>(JsonSerializer.Serialize(config))!;
                clone.WorkingRoutes = config.WorkingRoutes;
                clone.WorkingDomainBlocks = config.WorkingDomainBlocks;
                ClientConfigCodec.AssignMissingInvitationProfileIds(clone);
                config = clone;
            }
            string[]? frozen = null;
            ClientConfig? original = null;
            if (expected != null)
            {
                // Callers can edit snapshot.Config in place. Only the original bytes describe the pre-edit profiles.
                original = expected.OriginalBytes is { } bytes ? DecodeConfigBytes(bytes, out _, out _) : new ClientConfig();
                frozen = LegacyAdministrationProfiles.FreezeForSave(path, original, expected.LegacyAdministrationProfiles);
            }
            if (!preparedRouting && config.Choices?.RetainWorkingRoutes == true && original != null)
            {
                bool safe = RulePlan.Create(original).HasSafeRoutes;
                config.WorkingRoutes = safe ? original.WorkingRoutes : null;
                config.WorkingDomainBlocks = safe ? original.WorkingDomainBlocks : null;
            }
            byte[] data = RulePlan.Encode(config, SerializerOptions, frozen);
            if (string.Equals(path, installedPath, StringComparison.OrdinalIgnoreCase))
            {
                using var document = JsonDocument.Parse(data);
                if (document.RootElement.GetProperty("config_version").GetInt32() == 3)
                    await EnsureRoutingPolicySupportAsync(document.RootElement.TryGetProperty("blocked_routes", out _));
            }

            var verified = DecodeConfigBytes(data, out _, out var savedLegacyProfiles);
            if (!RulePlan.Encode(verified, SerializerOptions, savedLegacyProfiles).AsSpan().SequenceEqual(data))
                throw new InvalidDataException("Обратное чтение конфигурации изменило правила.");
            return await WriteBytesAsync(path, data, expected);
        }

        private static async Task EnsureRoutingPolicySupportAsync(bool needsBlocks)
        {
            const string message = "Для новых назначений нужна совместимая локальная служба MIGA. Прежние маршруты сохранены.";
            try
            {
                using var reply = await ProfileService.RequestAsync("""{"operation":"capabilities"}""",
                    TimeSpan.FromSeconds(5), CancellationToken.None, storage: true);
                if (SupportsRoutingPolicy(reply.RootElement, needsBlocks)) return;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or JsonException)
            {
                throw new InvalidDataException(message, error);
            }
            throw new InvalidDataException(message);
        }
        internal static bool SupportsRoutingPolicy(JsonElement reply, bool needsBlocks) =>
            reply.ValueKind == JsonValueKind.Object &&
            reply.TryGetProperty("routing_policy_version", out var version) &&
            version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int value) && value == 1 &&
            (!needsBlocks || reply.TryGetProperty("blocked_routes_version", out var blocks) &&
                blocks.ValueKind == JsonValueKind.Number && blocks.TryGetInt32(out int blockVersion) && blockVersion == 1);

        public Task<string?> TryRestoreAsync(ClientConfigSnapshot original, ClientConfigSnapshot written)
        {
            if (original.OriginalBytes is not { } bytes)
                return TrySaveWithRevisionAsync(original.Config, written);
            if (Revision(bytes) != original.Revision) throw new InvalidDataException("Повреждён снимок конфигурации.");
            return WriteBytesAsync(Path.GetFullPath(ConfigFilePath), bytes, written);
        }

        private async Task<string?> WriteBytesAsync(string path, byte[] data, ClientConfigSnapshot? expected)
        {
            await WriteGate.WaitAsync();
            try
            {
                if (string.Equals(path, installedPath, StringComparison.OrdinalIgnoreCase))
                    return await ProfileService.SaveConfigAsync(data, expected) ? Revision(data) : null;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, data);
                    return await CommitTemporaryAsync(temporary, path, expected) ? Revision(data) : null;
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            finally { WriteGate.Release(); }
        }

        private static async Task<bool> CommitTemporaryAsync(string temporary, string path, ClientConfigSnapshot? expected)
        {
            const int maxRetries = 5;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var writeLock = new FileStream(path + ".write-lock", FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                    var current = await ReadSnapshotAsync(path);
                    if (expected != null && current.Revision != expected.Revision) return false;
                    if (current.Revision == null)
                    {
                        File.Move(temporary, path);
                        return true;
                    }

                    // ReplaceFile keeps the original file in the same protected directory.
                    // Re-applying the same migration must never overwrite a prior backup.
                    string? backup = null;
                    if (current.RequiresMigration)
                    {
                        backup = path + ".pre-1.4-" + current.Revision + ".bak";
                        if (File.Exists(backup))
                        {
                            if ((File.GetAttributes(backup) & FileAttributes.ReparsePoint) != 0 ||
                                Revision(await ReadConfigBytesAsync(backup)) != current.Revision)
                                throw new IOException("Не удалось проверить резервную копию конфигурации.");
                            backup = null;
                        }
                    }
                    File.Replace(temporary, path, backup, ignoreMetadataErrors: false);
                    return true;
                }
                catch (IOException error) when (error.HResult is unchecked((int)0x80070020)
                    or unchecked((int)0x80070021)
                    or unchecked((int)0x80070497))
                {
                    if (attempt == maxRetries)
                        throw new IOException("Не удалось заменить файл конфигурации. Закройте программы, которые используют этот файл, и повторите действие.", error);
                    await Task.Delay(50 * (attempt + 1));
                }
            }
        }

        private static async Task<byte[]?> ReadConfigBytesAsync(string path)
        {
            try
            {
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
                using var output = new MemoryStream();
                await input.CopyToAsync(output);
                return output.ToArray();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static string? Revision(byte[]? data) =>
            data == null ? null : Convert.ToHexString(SHA256.HashData(data));

    }
}
