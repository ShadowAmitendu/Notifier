using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Notifier.Models;

namespace Notifier.Services
{
    public static class StateStore
    {
        public const int MaxStoredContentChars = 256 * 1024; // 256 KB per snapshot field

        private static readonly string AppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SiteNotifier"
        );
        private static readonly string StatePath = Path.Combine(AppDir, "site_state.json");
        private static readonly string LegacySnapshotsDir = Path.Combine(AppDir, "Snapshots");
        private static readonly SemaphoreSlim _gate = new(1, 1);
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private static Dictionary<string, SiteState>? _cache;
        private static long _version;

        public static string StateFilePath => StatePath;
        public static long Version => Interlocked.Read(ref _version);

        public static string CapContentForStorage(string? content, int maxChars = MaxStoredContentChars)
        {
            if (string.IsNullOrEmpty(content) || content.Length <= maxChars)
            {
                return content ?? string.Empty;
            }

            const string suffix = "\n\n... (content truncated in diff snapshot)";
            int keep = Math.Max(0, maxChars - suffix.Length);
            return content[..keep] + suffix;
        }

        public static SiteState GetOrCreateSnapshot(string siteId)
        {
            _gate.Wait();
            try
            {
                var cache = EnsureLoadedUnlocked();
                if (!cache.TryGetValue(siteId, out var state))
                {
                    state = new SiteState { SiteId = siteId };
                    cache[siteId] = state;
                }
                return CloneState(state);
            }
            finally
            {
                _gate.Release();
            }
        }

        public static Dictionary<string, SiteState> GetAllSnapshots()
        {
            _gate.Wait();
            try
            {
                var cache = EnsureLoadedUnlocked();
                return cache.ToDictionary(kvp => kvp.Key, kvp => CloneState(kvp.Value));
            }
            finally
            {
                _gate.Release();
            }
        }

        public static async Task<SiteState> UpdateStateAsync(
            string siteId,
            Action<SiteState> updateAction,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var cache = EnsureLoadedUnlocked();
                if (!cache.TryGetValue(siteId, out var state))
                {
                    state = new SiteState { SiteId = siteId };
                    cache[siteId] = state;
                }

                updateAction(state);
                state.SiteId = siteId;
                state.LastContent = CapContentForStorage(state.LastContent);
                state.PreviousContent = CapContentForStorage(state.PreviousContent);

                await PersistUnlockedAsync(cache, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _version);
                return CloneState(state);
            }
            finally
            {
                _gate.Release();
            }
        }

        public static void SeedIfMissing(string siteId, SiteState seededState)
        {
            _gate.Wait();
            try
            {
                var cache = EnsureLoadedUnlocked();
                if (!cache.ContainsKey(siteId))
                {
                    var clone = CloneState(seededState);
                    clone.SiteId = siteId;
                    clone.LastContent = CapContentForStorage(clone.LastContent);
                    clone.PreviousContent = CapContentForStorage(clone.PreviousContent);
                    cache[siteId] = clone;
                    PersistUnlockedSync(cache);
                    Interlocked.Increment(ref _version);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public static void RemoveState(string siteId)
        {
            _gate.Wait();
            try
            {
                var cache = EnsureLoadedUnlocked();
                if (cache.Remove(siteId))
                {
                    PersistUnlockedSync(cache);
                    Interlocked.Increment(ref _version);
                }
                DeleteLegacySnapshot(siteId);
            }
            finally
            {
                _gate.Release();
            }
        }

        public static async Task ResetBaselineAsync(string siteId, CancellationToken cancellationToken = default)
        {
            await UpdateStateAsync(siteId, state =>
            {
                state.LastContentHash = string.Empty;
                state.LastContent = string.Empty;
                state.PreviousContent = string.Empty;
                state.SeenItemKeys.Clear();
                state.LastItems.Clear();
                state.ETag = null;
                state.LastModified = null;
                state.LastError = string.Empty;
                state.LastStatus = "Pending";
                state.LastStatusMessage = string.Empty;
                state.LastChecked = null;
                state.LastChanged = null;
                state.NextCheck = null;
                state.ConsecutiveErrors = 0;
                state.BackoffUntil = null;
            }, cancellationToken).ConfigureAwait(false);

            DeleteLegacySnapshot(siteId);
        }

        public static void DeleteLegacySnapshot(string siteId)
        {
            try
            {
                string legacyPath = Path.Combine(LegacySnapshotsDir, $"{siteId}.html");
                if (File.Exists(legacyPath))
                {
                    File.Delete(legacyPath);
                }
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        private static Dictionary<string, SiteState> EnsureLoadedUnlocked()
        {
            if (_cache != null) return _cache;

            try
            {
                Directory.CreateDirectory(AppDir);
                if (File.Exists(StatePath))
                {
                    string json = File.ReadAllText(StatePath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, SiteState>>(json);
                    if (loaded != null)
                    {
                        foreach (var kvp in loaded)
                        {
                            kvp.Value.SiteId = kvp.Key;
                            kvp.Value.SeenItemKeys = new HashSet<string>(
                                kvp.Value.SeenItemKeys ?? new HashSet<string>(),
                                StringComparer.OrdinalIgnoreCase);
                            kvp.Value.LastItems ??= new List<SiteItem>();
                        }
                        _cache = loaded;
                        return _cache;
                    }
                }
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("StateStore", "Failed to read site_state.json; starting with empty state.", ex);
            }

            _cache = new Dictionary<string, SiteState>();
            return _cache;
        }

        private static async Task PersistUnlockedAsync(Dictionary<string, SiteState> cache, CancellationToken ct)
        {
            Directory.CreateDirectory(AppDir);
            string json = JsonSerializer.Serialize(cache, JsonOptions);
            string tempPath = StatePath + ".tmp";
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
            File.Move(tempPath, StatePath, overwrite: true);
        }

        private static void PersistUnlockedSync(Dictionary<string, SiteState> cache)
        {
            Directory.CreateDirectory(AppDir);
            string json = JsonSerializer.Serialize(cache, JsonOptions);
            string tempPath = StatePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, StatePath, overwrite: true);
        }

        private static SiteState CloneState(SiteState source)
        {
            return new SiteState
            {
                SiteId = source.SiteId,
                LastContentHash = source.LastContentHash,
                LastContent = source.LastContent,
                PreviousContent = source.PreviousContent,
                SeenItemKeys = new HashSet<string>(source.SeenItemKeys, StringComparer.OrdinalIgnoreCase),
                LastItems = source.LastItems.Select(i => new SiteItem
                {
                    Key = i.Key,
                    Title = i.Title,
                    Url = i.Url
                }).ToList(),
                ETag = source.ETag,
                LastModified = source.LastModified,
                LastStatus = source.LastStatus,
                LastStatusMessage = source.LastStatusMessage,
                LastError = source.LastError,
                LastChecked = source.LastChecked,
                LastChanged = source.LastChanged,
                NextCheck = source.NextCheck,
                ConsecutiveErrors = source.ConsecutiveErrors,
                BackoffUntil = source.BackoffUntil
            };
        }
    }
}
