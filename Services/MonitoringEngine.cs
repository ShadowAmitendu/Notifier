using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Notifier.Models;
using Notifier.Services.Checkers;

namespace Notifier.Services
{
    public sealed class MonitoringEngine : IAsyncDisposable
    {
        private static readonly TimeSpan SchedulerPollInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaxBackoffDelay = TimeSpan.FromMinutes(60);

        private readonly Dictionary<CheckMode, ISiteChecker> _checkers;
        private readonly NotificationService _notificationService;
        private readonly SemaphoreSlim _concurrencyGate;
        private readonly SemaphoreSlim _wakeSignal = new(0, 1);
        private readonly ConcurrentDictionary<string, byte> _inFlightSites = new();
        private readonly CancellationTokenSource _lifecycleCts = new();

        private Task? _loopTask;
        private int _activeChecks;
        private int _isManualCheckRunning;

        public bool IsChecking => Volatile.Read(ref _activeChecks) > 0;

        public event Action? ChecksUpdated;
        public event Action<bool>? CheckingStateChanged;

        public MonitoringEngine(NotificationService notificationService, int maxConcurrency = 3)
        {
            _notificationService = notificationService;
            _concurrencyGate = new SemaphoreSlim(Math.Clamp(maxConcurrency, 1, 8));

            _checkers = new Dictionary<CheckMode, ISiteChecker>
            {
                [CheckMode.Static] = new StaticChecker(),
                [CheckMode.Api] = new ApiChecker(),
                [CheckMode.Rendered] = new RenderedChecker()
            };
        }

        public void Start()
        {
            if (_loopTask != null) return;
            _loopTask = Task.Run(() => RunLoopAsync(_lifecycleCts.Token));
            RollingFileLogger.Info("Scheduler", "MonitoringEngine PeriodicTimer loop started.");
        }

        public void TriggerEvaluation()
        {
            if (_lifecycleCts.IsCancellationRequested) return;
            try
            {
                if (_wakeSignal.CurrentCount == 0)
                {
                    _wakeSignal.Release();
                }
            }
            catch (SemaphoreFullException)
            {
            }
        }

        public async Task CheckAllNowAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _isManualCheckRunning, 1, 0) != 0)
            {
                return;
            }

            try
            {
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
                var config = ConfigManager.Load();
                var activeSites = config.Sites.Where(s => s.IsEnabled).ToList();
                if (activeSites.Count == 0) return;

                var tasks = activeSites
                    .Select(site => CheckSingleSiteAsync(site, config.Settings, linkedCts.Token))
                    .ToList();

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _isManualCheckRunning, 0);
            }
        }

        public async Task CheckSiteByIdAsync(string siteId, CancellationToken cancellationToken = default)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
            var config = ConfigManager.Load();
            var site = config.Sites.Find(s => s.Id == siteId);
            if (site == null) return;

            await CheckSingleSiteAsync(site, config.Settings, linkedCts.Token).ConfigureAwait(false);
        }

        public async Task<SiteCheckOutput> TestCheckAsync(SiteEntry draftSite, CancellationToken cancellationToken = default)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, cancellationToken);
            if (!_checkers.TryGetValue(draftSite.CheckMode, out var checker))
            {
                return SiteCheckOutput.Failure($"Unsupported check mode: {draftSite.CheckMode}");
            }

            RollingFileLogger.Info("TestCheck", $"Testing {draftSite.CheckMode} check for {RollingFileLogger.SanitizeUrl(draftSite.Url)}");
            return await checker.CheckAsync(draftSite, previousState: null, linkedCts.Token).ConfigureAwait(false);
        }

        public static TimeSpan ComputeIntervalWithJitter(int baseMinutes, int jitterPercent = 20, double? randomUnit = null)
        {
            int safeMinutes = Math.Max(1, baseMinutes);
            int safeJitter = Math.Clamp(jitterPercent, 0, 50);
            double unit = randomUnit ?? Random.Shared.NextDouble();
            double delta = safeJitter / 100.0;
            double multiplier = (1.0 - delta) + (unit * 2.0 * delta);

            double seconds = Math.Max(10.0, safeMinutes * 60.0 * multiplier);
            return TimeSpan.FromSeconds(seconds);
        }

        public static TimeSpan ComputeErrorBackoff(
            int baseMinutes,
            int consecutiveErrors,
            TimeSpan? retryAfter = null,
            int jitterPercent = 20,
            double? randomUnit = null)
        {
            int safeMinutes = Math.Max(1, baseMinutes);
            int exponent = Math.Clamp(consecutiveErrors - 1, 0, 5);
            double backoffMinutes = safeMinutes * Math.Pow(2, exponent);
            double maxMinutes = Math.Max(safeMinutes, MaxBackoffDelay.TotalMinutes);
            double cappedMinutes = Math.Min(backoffMinutes, maxMinutes);

            TimeSpan baseBackoff = TimeSpan.FromMinutes(cappedMinutes);
            if (retryAfter.HasValue && retryAfter.Value > baseBackoff)
            {
                baseBackoff = retryAfter.Value <= TimeSpan.FromMinutes(120)
                    ? retryAfter.Value
                    : TimeSpan.FromMinutes(120);
            }

            double unit = randomUnit ?? Random.Shared.NextDouble();
            double delta = Math.Clamp(jitterPercent, 0, 50) / 100.0;
            double multiplier = (1.0 - delta) + (unit * 2.0 * delta);
            return TimeSpan.FromSeconds(Math.Max(10.0, baseBackoff.TotalSeconds * multiplier));
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(SchedulerPollInterval);

            await EvaluateAndDispatchDueSitesAsync(ct).ConfigureAwait(false);

            Task<bool>? tickTask = null;
            Task? wakeTask = null;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    tickTask ??= timer.WaitForNextTickAsync(ct).AsTask();
                    wakeTask ??= _wakeSignal.WaitAsync(ct);

                    var completed = await Task.WhenAny(tickTask, wakeTask).ConfigureAwait(false);
                    if (completed == tickTask)
                    {
                        bool ticked = await tickTask.ConfigureAwait(false);
                        tickTask = null;
                        if (!ticked) break;
                    }
                    else
                    {
                        await wakeTask.ConfigureAwait(false);
                        wakeTask = null;
                    }

                    await EvaluateAndDispatchDueSitesAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Clean shutdown
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Scheduler", "Unexpected error in PeriodicTimer loop.", ex);
            }
        }

        private async Task EvaluateAndDispatchDueSitesAsync(CancellationToken ct)
        {
            if (ct.IsCancellationRequested) return;

            ConfigData config;
            try
            {
                config = ConfigManager.Load();
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Scheduler", "Failed loading configuration during tick.", ex);
                return;
            }

            if (!config.Settings.IsMonitoringEnabled || config.Sites.Count == 0)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            var dueSites = config.Sites
                .Where(s =>
                {
                    if (!s.IsEnabled) return false;
                    var next = s.RuntimeState.NextCheck;
                    var backoff = s.RuntimeState.BackoffUntil;
                    bool dueBySchedule = !next.HasValue || next.Value <= now;
                    bool backoffElapsed = !backoff.HasValue || backoff.Value <= now;
                    return dueBySchedule && backoffElapsed && !_inFlightSites.ContainsKey(s.Id);
                })
                .ToList();

            if (dueSites.Count == 0) return;

            var tasks = dueSites
                .Select(site => CheckSingleSiteAsync(site, config.Settings, ct))
                .ToList();

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        private async Task CheckSingleSiteAsync(SiteEntry site, AppSettings settings, CancellationToken ct)
        {
            if (!_inFlightSites.TryAdd(site.Id, 0))
            {
                return;
            }

            bool semaphoreAcquired = false;
            bool incrementedActive = false;

            try
            {
                await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
                semaphoreAcquired = true;

                if (Interlocked.Increment(ref _activeChecks) == 1)
                {
                    CheckingStateChanged?.Invoke(true);
                }
                incrementedActive = true;

                if (!_checkers.TryGetValue(site.CheckMode, out var checker))
                {
                    RollingFileLogger.Warn("Scheduler", $"No checker registered for mode {site.CheckMode}.");
                    return;
                }

                var previousState = StateStore.GetOrCreateSnapshot(site.Id);
                var output = await checker.CheckAsync(site, previousState, ct).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;

                ChangeEvaluation? evaluation = null;
                int intervalMinutes = site.IntervalMinutes > 0 ? site.IntervalMinutes : settings.CheckIntervalMinutes;

                await StateStore.UpdateStateAsync(site.Id, state =>
                {
                    evaluation = ChangeDetector.ApplyResult(site, state, output, now);

                    if (evaluation.Outcome == ChangeOutcome.Error)
                    {
                        var backoffDelay = ComputeErrorBackoff(
                            intervalMinutes,
                            state.ConsecutiveErrors,
                            output.RetryAfter,
                            settings.JitterPercent);
                        state.BackoffUntil = now.Add(backoffDelay);
                        state.NextCheck = state.BackoffUntil;
                    }
                    else
                    {
                        var delay = ComputeIntervalWithJitter(intervalMinutes, settings.JitterPercent);
                        state.NextCheck = now.Add(delay);
                    }
                }, ct).ConfigureAwait(false);

                if (evaluation != null)
                {
                    await HandlePostCheckSideEffectsAsync(site, settings, evaluation).ConfigureAwait(false);
                }

                ChecksUpdated?.Invoke();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Clean exit
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Scheduler", $"Unhandled error checking site '{site.Name}'.", ex);
            }
            finally
            {
                if (incrementedActive && Interlocked.Decrement(ref _activeChecks) == 0)
                {
                    CheckingStateChanged?.Invoke(false);
                }

                if (semaphoreAcquired)
                {
                    _concurrencyGate.Release();
                }

                _inFlightSites.TryRemove(site.Id, out _);
            }
        }

        private Task HandlePostCheckSideEffectsAsync(SiteEntry site, AppSettings settings, ChangeEvaluation evaluation)
        {
            string safeUrl = RollingFileLogger.SanitizeUrl(site.Url);

            switch (evaluation.Outcome)
            {
                case ChangeOutcome.Changed:
                    RollingFileLogger.Info("Checker", $"CHANGE detected on '{site.Name}' ({site.CheckMode}, {safeUrl}): {evaluation.Summary}");
                    LogManager.AddLog(site.Id, site.Name, site.Url, "Changed", evaluation.Summary);
                    _notificationService.ShowUpdate(site, evaluation.Summary, evaluation.PrimaryOpenUrl);

                    if (settings.PlaySoundOnUpdate && !string.IsNullOrWhiteSpace(settings.CustomSoundPath))
                    {
                        NotificationService.PlaySound(settings.CustomSoundPath);
                    }
                    break;

                case ChangeOutcome.BaselineRecorded:
                    RollingFileLogger.Info("Checker", $"BASELINE recorded for '{site.Name}' ({site.CheckMode}, {safeUrl}).");
                    LogManager.AddLog(site.Id, site.Name, site.Url, "Success", evaluation.Summary);
                    break;

                case ChangeOutcome.Error:
                    RollingFileLogger.Warn("Checker", $"ERROR checking '{site.Name}' ({site.CheckMode}, {safeUrl}): {evaluation.Summary}");
                    LogManager.AddLog(site.Id, site.Name, site.Url, "Error", evaluation.Summary);
                    break;

                case ChangeOutcome.Unchanged:
                    RollingFileLogger.Info("Checker", $"OK '{site.Name}' ({site.CheckMode}): {evaluation.Summary}");
                    if (settings.LogUnchangedChecksInHistory)
                    {
                        LogManager.AddLog(site.Id, site.Name, site.Url, "Success", evaluation.Summary);
                    }
                    break;
            }

            if (settings.AutoPruneLogs)
            {
                LogManager.PruneLogs(settings.PruneLogsDays);
            }

            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            _lifecycleCts.Cancel();
            if (_loopTask != null)
            {
                try
                {
                    await _loopTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch
                {
                    // Timeout or cancellation during exit
                }
            }
            _lifecycleCts.Dispose();
            _concurrencyGate.Dispose();
            _wakeSignal.Dispose();
        }
    }
}
