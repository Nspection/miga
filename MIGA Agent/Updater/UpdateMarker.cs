using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MIGA_Agent.Updater
{
    /// <summary>
    /// Cross-process marker from ARCH-B-PRODUCT §2.4. The GUI dies, msiexec works
    /// without it and the CA relaunches a new GUI; the marker is the only memory.
    /// </summary>
    public sealed class UpdateMarker
    {
        [JsonPropertyName("schema")] public int Schema { get; set; } = 1;
        [JsonPropertyName("stage")] public string Stage { get; set; } = "launched";
        [JsonPropertyName("from")] public string? From { get; set; }
        [JsonPropertyName("to")] public string? To { get; set; }
        [JsonPropertyName("package")] public string? Package { get; set; }
        [JsonPropertyName("package_sha256")] public string? PackageSha256 { get; set; }
        [JsonPropertyName("app_sha256")] public string? AppSha256 { get; set; }
        [JsonPropertyName("service_sha256")] public string? ServiceSha256 { get; set; }
        [JsonPropertyName("windivert_sha256")] public string? WindivertSha256 { get; set; }
        [JsonPropertyName("was_service_running")] public bool WasServiceRunning { get; set; }
        [JsonPropertyName("was_tunnel_active")] public bool WasTunnelActive { get; set; }
        [JsonPropertyName("event")] public string? Event { get; set; }
        [JsonPropertyName("pid")] public int Pid { get; set; }
        [JsonPropertyName("started_at")] public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        [JsonPropertyName("outcome")] public string? Outcome { get; set; }
        [JsonPropertyName("detail")] public string? Detail { get; set; }
        [JsonPropertyName("reported_at")] public DateTimeOffset? ReportedAt { get; set; }
    }

    public static class UpdateMarkerStore
    {
        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static string PathFor(UpdateOptions options) => Path.Combine(options.UpdatesRoot, "state.json");

        public static UpdateMarker? Read(UpdateOptions options)
        {
            try
            {
                var path = PathFor(options);
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<UpdateMarker>(File.ReadAllBytes(path), Json);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                UpdateLog.Warn("marker read failed: " + error.Message);
                return null;
            }
        }

        public static void Write(UpdateOptions options, UpdateMarker marker)
        {
            try
            {
                Directory.CreateDirectory(options.UpdatesRoot);
                var path = PathFor(options);
                var temporary = path + ".tmp";
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(marker, Json));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("marker write failed: " + error.Message);
            }
        }

        public static void Delete(UpdateOptions options)
        {
            try
            {
                var path = PathFor(options);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("marker delete failed: " + error.Message);
            }
        }

        /// <summary>result.json is the durable report for support (ARCH-B §2.2 step 10).</summary>
        public static void WriteResult(UpdateOptions options, UpdateMarker marker, string outcome, string? detail)
        {
            try
            {
                var directory = Path.Combine(options.UpdatesRoot, marker.To ?? "unknown");
                Directory.CreateDirectory(directory);
                var document = new
                {
                    schema = 1,
                    from = marker.From,
                    to = marker.To,
                    package = marker.Package,
                    package_sha256 = marker.PackageSha256,
                    app_sha256 = marker.AppSha256,
                    service_sha256 = marker.ServiceSha256,
                    windivert_sha256 = marker.WindivertSha256,
                    outcome,
                    detail,
                    reported_at = DateTimeOffset.UtcNow.ToString("O")
                };
                var path = Path.Combine(directory, "result.json");
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(document, Json));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                UpdateLog.Warn("result.json write failed: " + error.Message);
            }
        }
    }
}
