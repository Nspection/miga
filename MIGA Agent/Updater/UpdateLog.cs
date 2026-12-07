using System;
using System.IO;
using System.Text;

namespace MIGA_Agent.Updater
{
    /// <summary>Best-effort updater journal (%ProgramData%\MIGA\updates\updater.log).</summary>
    public static class UpdateLog
    {
        private static readonly object Gate = new();
        private static string? path;

        public static void Configure(string filePath) => path = filePath;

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
