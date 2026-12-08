using System;
using System.IO;
using System.Linq;
using System.Text;

namespace MIGA_Agent.Updater
{
    /// <summary>Best-effort updater journal (%ProgramData%\MIGA\updates\updater.log).</summary>
    public static class UpdateLog
    {
        private static readonly object Gate = new();
        private static string? path;

        public static void Configure(string filePath) => path = filePath;

        /// <summary>Journal for «Открыть журнал»: the newest MSI log, otherwise updater.log.</summary>
        public static string? FindJournal(string updatesRoot)
        {
            try
            {
                if (!Directory.Exists(updatesRoot)) return null;
                var newest = Directory.GetFiles(updatesRoot, "install-*.log")
                    .Select(file => new FileInfo(file))
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (newest != null && newest.Length > 0) return newest.FullName;
                var own = Path.Combine(updatesRoot, "updater.log");
                return File.Exists(own) ? own : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static void Info(string message) => Write("INFO", message);

        public static void Warn(string message) => Write("WARN", message);

        public static void Error(string message) => Write("ERROR", message);

        public static void Error(string message, Exception error) =>
            Write("ERROR", message + ": " + error.GetType().Name + ": " + error.Message);

        private static void Write(string level, string message)
        {
            try
            {
                var target = path;
                if (string.IsNullOrEmpty(target)) return;
                lock (Gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}{Environment.NewLine}";
                    File.AppendAllText(target, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // Logging must never break the update flow.
            }
        }
    }
}
