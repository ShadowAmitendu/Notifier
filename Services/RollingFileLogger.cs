using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Notifier.Services
{
    public static class RollingFileLogger
    {
        private const long MaxFileSizeBytes = 5 * 1024 * 1024; // 5 MB per file
        private const int RetentionDays = 14;

        private static readonly string LogDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SiteNotifier",
            "Logs"
        );

        private static readonly Regex SensitiveQueryRegex = new(
            @"([?&](?:api[_-]?key|key|token|access[_-]?token|auth|secret|password|passwd|sig|signature|session(?:id)?|cookie|credential|code)=)([^&#]*)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BearerOrHeaderRegex = new(
            @"((?:Authorization|Cookie|Set-Cookie|X-Api-Key|Api-Key)\s*:\s*|Bearer\s+)([^\r\n;]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Channel<string> _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        private static readonly CancellationTokenSource _shutdownCts = new();
        private static readonly Task _writerTask;
        private static int _initialized;

        static RollingFileLogger()
        {
            Directory.CreateDirectory(LogDirectory);
            _writerTask = Task.Run(ProcessQueueAsync);
        }

        public static string LogsFolderPath => LogDirectory;

        public static string CurrentLogFilePath =>
            Path.Combine(LogDirectory, $"notifier-{DateTime.Now:yyyyMMdd}.log");

        public static void Initialize()
        {
            if (Interlocked.Exchange(ref _initialized, 1) == 0)
            {
                PruneOldLogs();
                Info("App", "Rolling file logger initialized.");
            }
        }

        public static void Info(string component, string message) => Write("INFO", component, message);
        public static void Warn(string component, string message) => Write("WARN", component, message);
        public static void Error(string component, string message, Exception? ex = null)
        {
            string full = ex == null
                ? message
                : $"{message} | {ex.GetType().Name}: {SanitizeText(ex.Message)}";
            Write("ERROR", component, full);
        }

        private static void Write(string level, string component, string message)
        {
            string safeMessage = SanitizeText(message);
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level,-5}] [{component}] {safeMessage}";
            _channel.Writer.TryWrite(line);
        }

        public static string SanitizeUrl(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;

            string cleaned = rawUrl;
            if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            {
                if (!string.IsNullOrEmpty(uri.UserInfo))
                {
                    var builder = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty };
                    cleaned = builder.Uri.ToString();
                }
            }

            return SensitiveQueryRegex.Replace(cleaned, "$1***");
        }

        public static string SanitizeText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string sanitized = SensitiveQueryRegex.Replace(text, "$1***");
            sanitized = BearerOrHeaderRegex.Replace(sanitized, "$1[REDACTED]");
            return sanitized.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        public static async Task<IReadOnlyList<string>> ReadRecentLinesAsync(int maxLines = 250, CancellationToken ct = default)
        {
            string path = CurrentLogFilePath;
            if (!File.Exists(path))
            {
                // Fall back to latest existing log file if today's hasn't been created yet
                if (!Directory.Exists(LogDirectory)) return Array.Empty<string>();
                string? latest = Directory.GetFiles(LogDirectory, "notifier-*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (latest == null) return Array.Empty<string>();
                path = latest;
            }

            var lines = new Queue<string>(maxLines);
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                string? line;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
                {
                    if (lines.Count >= maxLines)
                    {
                        lines.Dequeue();
                    }
                    lines.Enqueue(line);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return Array.Empty<string>();
            }

            return lines.ToArray();
        }

        public static async Task ShutdownAsync()
        {
            _channel.Writer.TryComplete();
            try
            {
                await _writerTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                _shutdownCts.Cancel();
            }
        }

        private static async Task ProcessQueueAsync()
        {
            try
            {
                await foreach (string line in _channel.Reader.ReadAllAsync(_shutdownCts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        Directory.CreateDirectory(LogDirectory);
                        string activePath = CurrentLogFilePath;
                        RollIfOversized(activePath);

                        using var stream = new FileStream(activePath, FileMode.Append, FileAccess.Write, FileShare.Read);
                        using var writer = new StreamWriter(stream, Encoding.UTF8);
                        await writer.WriteLineAsync(line).ConfigureAwait(false);

                        while (_channel.Reader.TryRead(out string? nextLine))
                        {
                            await writer.WriteLineAsync(nextLine).ConfigureAwait(false);
                        }

                        await writer.FlushAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Logging must never crash background monitoring
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private static void RollIfOversized(string activePath)
        {
            try
            {
                if (!File.Exists(activePath)) return;
                var info = new FileInfo(activePath);
                if (info.Length < MaxFileSizeBytes) return;

                string rolledName = Path.Combine(
                    LogDirectory,
                    $"notifier-{DateTime.Now:yyyyMMdd_HHmmss}.log");
                File.Move(activePath, rolledName, overwrite: true);
            }
            catch
            {
                // Ignore roll errors
            }
        }

        private static void PruneOldLogs()
        {
            try
            {
                if (!Directory.Exists(LogDirectory)) return;
                DateTime cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
                foreach (string file in Directory.GetFiles(LogDirectory, "notifier-*.log"))
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
            }
            catch
            {
                // Ignore prune errors
            }
        }
    }
}
