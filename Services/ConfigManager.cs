using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Notifier.Models;

namespace Notifier.Services
{
    public class ConfigData
    {
        public List<SiteEntry> Sites { get; set; } = new();
        public AppSettings Settings { get; set; } = new();
    }

    public static class ConfigManager
    {
        private static readonly string AppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SiteNotifier"
        );
        private static readonly string ConfigPath = Path.Combine(AppDir, "config.json");
        private static readonly object _lock = new();
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private static ConfigData? _cachedConfig;
        private static long _version;

        public static string ConfigFilePath => ConfigPath;
        public static long Version => Interlocked.Read(ref _version);

        public static ConfigData Load()
        {
            lock (_lock)
            {
                if (_cachedConfig == null)
                {
                    _cachedConfig = LoadFromDiskUnlocked();
                }

                return BuildHydratedSnapshotUnlocked(_cachedConfig);
            }
        }

        public static void Save(ConfigData data)
        {
            lock (_lock)
            {
                SaveUnlocked(data);
                _cachedConfig = new ConfigData
                {
                    Settings = (data.Settings ?? new AppSettings()).Clone(),
                    Sites = (data.Sites ?? new List<SiteEntry>())
                        .Select(s => s.CloneForConfig())
                        .ToList()
                };
                Interlocked.Increment(ref _version);
            }
        }

        public static void InvalidateCache()
        {
            lock (_lock)
            {
                _cachedConfig = null;
                Interlocked.Increment(ref _version);
            }
        }

        private static ConfigData LoadFromDiskUnlocked()
        {
            ConfigData data = new();
            bool migrated = false;

            try
            {
                Directory.CreateDirectory(AppDir);

                if (File.Exists(ConfigPath))
                {
                    string json = File.ReadAllText(ConfigPath);
                    var parsed = JsonSerializer.Deserialize<ConfigData>(json);
                    if (parsed != null)
                    {
                        data = parsed;
                    }
                }
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("ConfigManager", "Failed to load config.json; using defaults.", ex);
            }

            data.Sites ??= new List<SiteEntry>();
            data.Settings ??= new AppSettings();

            if (data.Settings.CheckIntervalMinutes < 1)
            {
                data.Settings.CheckIntervalMinutes = 2;
                migrated = true;
            }
            if (data.Settings.MaxConcurrency < 1)
            {
                data.Settings.MaxConcurrency = 3;
                migrated = true;
            }
            if (data.Settings.JitterPercent < 0 || data.Settings.JitterPercent > 50)
            {
                data.Settings.JitterPercent = 20;
                migrated = true;
            }

            foreach (var site in data.Sites)
            {
                if (MigrateSiteIfNeeded(site, data.Settings.CheckIntervalMinutes))
                {
                    migrated = true;
                }
            }

            if (migrated)
            {
                SaveUnlocked(data);
            }

            return data;
        }

        private static ConfigData BuildHydratedSnapshotUnlocked(ConfigData source)
        {
            var states = StateStore.GetAllSnapshots();
            var snapshot = new ConfigData
            {
                Settings = source.Settings.Clone(),
                Sites = new List<SiteEntry>(source.Sites.Count)
            };

            foreach (var siteDef in source.Sites)
            {
                var copy = siteDef.CloneForConfig();
                var state = states.TryGetValue(copy.Id, out var existing)
                    ? existing
                    : new SiteState { SiteId = copy.Id };
                copy.HydrateState(state);
                snapshot.Sites.Add(copy);
            }

            return snapshot;
        }

        private static void SaveUnlocked(ConfigData data)
        {
            try
            {
                Directory.CreateDirectory(AppDir);
                string json = JsonSerializer.Serialize(data, JsonOptions);
                string tempPath = ConfigPath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, ConfigPath, overwrite: true);
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("ConfigManager", "Failed to save config.json.", ex);
                throw;
            }
        }

        private static bool MigrateSiteIfNeeded(SiteEntry site, int defaultIntervalMinutes)
        {
            bool changed = false;

            if (site.Mode.HasValue)
            {
                site.CheckMode = CheckMode.Static;
                if (site.Mode == DiffMode.CssSelector && !string.IsNullOrWhiteSpace(site.Selector) && string.IsNullOrWhiteSpace(site.CssSelector))
                {
                    site.CssSelector = site.Selector.Trim();
                }
                site.Mode = null;
                site.Selector = null;
                changed = true;
            }
            else if (!string.IsNullOrWhiteSpace(site.Selector) && string.IsNullOrWhiteSpace(site.CssSelector))
            {
                site.CssSelector = site.Selector.Trim();
                site.Selector = null;
                changed = true;
            }

            if (site.UseCustomInterval.HasValue || site.CustomIntervalMinutes.HasValue)
            {
                if (site.UseCustomInterval == true && site.CustomIntervalMinutes is > 0)
                {
                    site.IntervalMinutes = site.CustomIntervalMinutes.Value;
                }
                else if (site.IntervalMinutes <= 0)
                {
                    site.IntervalMinutes = Math.Max(1, defaultIntervalMinutes);
                }
                site.UseCustomInterval = null;
                site.CustomIntervalMinutes = null;
                changed = true;
            }

            if (site.IntervalMinutes < 1)
            {
                site.IntervalMinutes = Math.Max(1, defaultIntervalMinutes);
                changed = true;
            }

            bool hasLegacyState =
                !string.IsNullOrEmpty(site.LastContentHash) ||
                !string.IsNullOrEmpty(site.LastContent) ||
                !string.IsNullOrEmpty(site.PreviousContent) ||
                !string.IsNullOrEmpty(site.LastStatus) ||
                !string.IsNullOrEmpty(site.LastStatusMessage) ||
                site.LastChecked.HasValue ||
                site.NextCheck.HasValue;

            if (hasLegacyState)
            {
                var seeded = new SiteState
                {
                    SiteId = site.Id,
                    LastContentHash = site.LastContentHash ?? string.Empty,
                    LastContent = site.LastContent ?? string.Empty,
                    PreviousContent = site.PreviousContent ?? string.Empty,
                    LastStatus = string.IsNullOrEmpty(site.LastStatus) ? "Pending" : site.LastStatus,
                    LastStatusMessage = site.LastStatusMessage ?? string.Empty,
                    LastError = string.Equals(site.LastStatus, "Error", StringComparison.OrdinalIgnoreCase)
                        ? (site.LastStatusMessage ?? string.Empty)
                        : string.Empty,
                    LastChecked = site.LastChecked.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(site.LastChecked.Value, DateTimeKind.Local)) : null,
                    LastChanged = string.Equals(site.LastStatus, "Changed", StringComparison.OrdinalIgnoreCase) && site.LastChecked.HasValue
                        ? new DateTimeOffset(DateTime.SpecifyKind(site.LastChecked.Value, DateTimeKind.Local))
                        : null,
                    NextCheck = site.NextCheck.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(site.NextCheck.Value, DateTimeKind.Local)) : null
                };
                StateStore.SeedIfMissing(site.Id, seeded);
                StateStore.DeleteLegacySnapshot(site.Id);

                site.LastContentHash = null;
                site.LastContent = null;
                site.PreviousContent = null;
                site.LastStatus = null;
                site.LastStatusMessage = null;
                site.LastChecked = null;
                site.NextCheck = null;
                changed = true;
            }

            return changed;
        }
    }
}
