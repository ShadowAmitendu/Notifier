using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Notifier.Models;

namespace Notifier.Services
{
    public static class LogManager
    {
        private static readonly string AppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SiteNotifier"
        );
        private static readonly string LogPath = Path.Combine(AppDir, "history_logs.json");
        private const int MaxLogEntries = 500;

        private static readonly object _lock = new();
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private static List<CheckLogEntry>? _cache;

        public static List<CheckLogEntry> LoadLogs()
        {
            lock (_lock)
            {
                var cache = EnsureLoadedUnlocked();
                return new List<CheckLogEntry>(cache);
            }
        }

        public static void AddLog(string siteId, string siteName, string url, string status, string details)
        {
            lock (_lock)
            {
                try
                {
                    var cache = EnsureLoadedUnlocked();
                    var newEntry = new CheckLogEntry
                    {
                        SiteId = siteId,
                        SiteName = siteName,
                        Url = RollingFileLogger.SanitizeUrl(url),
                        Status = status,
                        Details = RollingFileLogger.SanitizeText(details),
                        Timestamp = DateTime.Now
                    };

                    cache.Insert(0, newEntry);

                    if (cache.Count > MaxLogEntries)
                    {
                        cache.RemoveRange(MaxLogEntries, cache.Count - MaxLogEntries);
                    }

                    SaveUnlocked(cache);
                }
                catch
                {
                    // Never crash background operations
                }
            }
        }

        public static void ClearLogs()
        {
            lock (_lock)
            {
                try
                {
                    _cache = new List<CheckLogEntry>();
                    if (File.Exists(LogPath))
                    {
                        File.Delete(LogPath);
                    }
                }
                catch
                {
                    // Ignore
                }
            }
        }

        public static int PruneLogs(int olderThanDays)
        {
            lock (_lock)
            {
                try
                {
                    var cache = EnsureLoadedUnlocked();
                    int initialCount = cache.Count;
                    var cutoff = DateTime.Now.AddDays(-olderThanDays);

                    cache.RemoveAll(log => log.Timestamp < cutoff);
                    int removedCount = initialCount - cache.Count;

                    if (removedCount > 0)
                    {
                        SaveUnlocked(cache);
                    }

                    return removedCount;
                }
                catch
                {
                    return 0;
                }
            }
        }

        private static List<CheckLogEntry> EnsureLoadedUnlocked()
        {
            if (_cache != null) return _cache;

            try
            {
                Directory.CreateDirectory(AppDir);
                if (File.Exists(LogPath))
                {
                    string json = File.ReadAllText(LogPath);
                    var logs = JsonSerializer.Deserialize<List<CheckLogEntry>>(json);
                    if (logs != null)
                    {
                        _cache = logs;
                        return _cache;
                    }
                }
            }
            catch
            {
                // Fallback to empty cache
            }

            _cache = new List<CheckLogEntry>();
            return _cache;
        }

        private static void SaveUnlocked(List<CheckLogEntry> logs)
        {
            Directory.CreateDirectory(AppDir);
            string json = JsonSerializer.Serialize(logs, JsonOptions);
            string tempPath = LogPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, LogPath, overwrite: true);
        }
    }
}
