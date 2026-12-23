using System;
using System.IO;
using System.Text;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Потокобезопасный внутренний диагностический журнал панели (logs\panel_diag.log) с авто-ротацией.
    /// </summary>
    public static class PanelDiagLog
    {
        private const long MaxFileSizeBytes = 512 * 1024;
        private const string LogFileName = "panel_diag.log";
        private const string PrevLogFileName = "panel_diag.prev.log";

        private static readonly object SyncLock = new();
        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private static string? _logFilePath;
        private static string? _prevLogFilePath;

        public static void Initialize(string logsDir)
        {
            if (string.IsNullOrWhiteSpace(logsDir))
            {
                return;
            }

            try
            {
                lock (SyncLock)
                {
                    Directory.CreateDirectory(logsDir);
                    _logFilePath = Path.Combine(logsDir, LogFileName);
                    _prevLogFilePath = Path.Combine(logsDir, PrevLogFileName);
                }
            }
            catch
            {
                // Внутренний логгер не должен ронять UI
            }
        }

        public static void Warn(string source, Exception ex, string? context = null)
        {
            if (ex == null)
            {
                return;
            }

            string exText = $"{ex.GetType().Name}: {ex.Message}";
            string msg = string.IsNullOrWhiteSpace(context)
                ? exText
                : $"{context}: {exText}";
            WriteEntry("WARN", source, msg);
        }

        public static void Warn(string source, string message)
        {
            WriteEntry("WARN", source, message);
        }

        public static void Info(string source, string message)
        {
            WriteEntry("INFO", source, message);
        }

        private static void WriteEntry(string level, string source, string message)
        {
            try
            {
                string safeSource = SanitizeOneLine(string.IsNullOrWhiteSpace(source) ? "Panel" : source);
                string safeMessage = SanitizeOneLine(message ?? string.Empty);
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] [{safeSource}] {safeMessage}{Environment.NewLine}";

                lock (SyncLock)
                {
                    if (string.IsNullOrEmpty(_logFilePath))
                    {
                        return;
                    }

                    RotateIfNeededLocked();
                    File.AppendAllText(_logFilePath, line, Utf8NoBom);
                }
            }
            catch
            {
                // Внутренний логгер не должен ронять UI
            }
        }

        private static void RotateIfNeededLocked()
        {
            if (string.IsNullOrEmpty(_logFilePath) || string.IsNullOrEmpty(_prevLogFilePath))
            {
                return;
            }

            var fi = new FileInfo(_logFilePath);
            if (!fi.Exists || fi.Length < MaxFileSizeBytes)
            {
                return;
            }

            if (File.Exists(_prevLogFilePath))
            {
                File.Delete(_prevLogFilePath);
            }

            File.Move(_logFilePath, _prevLogFilePath);
        }

        private static string SanitizeOneLine(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(value.Length);
            bool lastWasSpace = false;
            foreach (char ch in value)
            {
                if (ch == '\r' || ch == '\n' || ch == '\t')
                {
                    if (!lastWasSpace)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }
                }
                else
                {
                    sb.Append(ch);
                    lastWasSpace = ch == ' ';
                }
            }

            return sb.ToString().Trim();
        }
    }
}
