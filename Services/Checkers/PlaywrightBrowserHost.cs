using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace Notifier.Services.Checkers
{
    public enum PlaywrightInstallState
    {
        NotChecked,
        Checking,
        Installing,
        Installed,
        Failed
    }

    public sealed record PlaywrightInstallProgress(
        PlaywrightInstallState State,
        string Message,
        double? Percent = null);

    public sealed class PlaywrightBrowserLease : IAsyncDisposable
    {
        private readonly Action _onRelease;
        private int _released;

        public IBrowser Browser { get; }

        internal PlaywrightBrowserLease(IBrowser browser, Action onRelease)
        {
            Browser = browser;
            _onRelease = onRelease;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _onRelease();
            }
            return ValueTask.CompletedTask;
        }
    }

    public sealed class PlaywrightBrowserHost : IAsyncDisposable
    {
        private const int RecycleAfterChecks = 250;

        private static readonly Regex AnsiRegex = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
        private static readonly Regex PercentRegex = new(@"(\d{1,3})\s*%", RegexOptions.Compiled);

        public static PlaywrightBrowserHost Instance { get; } = new();

        private readonly SemaphoreSlim _browserGate = new(1, 1);
        private readonly SemaphoreSlim _installGate = new(1, 1);

        private IPlaywright? _playwright;
        private IBrowser? _browser;
        private int _activeLeases;
        private int _checksSinceLaunch;
        private bool _disposed;

        public PlaywrightInstallProgress CurrentProgress { get; private set; } =
            new(PlaywrightInstallState.NotChecked, "Playwright status not checked.");

        public event Action<PlaywrightInstallProgress>? InstallProgressChanged;

        private PlaywrightBrowserHost()
        {
        }

        public async Task<bool> IsChromiumInstalledAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _browserGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var playwright = await EnsurePlaywrightUnlockedAsync().ConfigureAwait(false);
                string exePath = playwright.Chromium.ExecutablePath;
                bool exists = !string.IsNullOrEmpty(exePath) && File.Exists(exePath);

                UpdateProgress(new PlaywrightInstallProgress(
                    exists ? PlaywrightInstallState.Installed : PlaywrightInstallState.NotChecked,
                    exists ? "Headless Chromium is ready." : "Headless Chromium is not installed.",
                    exists ? 100 : null));

                return exists;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RollingFileLogger.Error("Playwright", "Failed checking Chromium installation status.", ex);
                return false;
            }
            finally
            {
                _browserGate.Release();
            }
        }

        public async Task<bool> EnsureChromiumInstalledAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (await IsChromiumInstalledAsync(cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                UpdateProgress(new PlaywrightInstallProgress(
                    PlaywrightInstallState.Installing,
                    "Installing headless Chromium for JS-rendered sites...",
                    0));

                RollingFileLogger.Info("Playwright", "Chromium binary missing; starting silent installation.");

                string baseDir = AppContext.BaseDirectory;
                string nodeExe = Path.Combine(baseDir, ".playwright", "node", "win32_x64", "node.exe");
                string cliJs = Path.Combine(baseDir, ".playwright", "package", "cli.js");

                int exitCode;
                if (File.Exists(nodeExe) && File.Exists(cliJs))
                {
                    exitCode = await RunSilentCliInstallAsync(nodeExe, cliJs, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    exitCode = await Task.Run(
                        () => Microsoft.Playwright.Program.Main(new[] { "install", "chromium" }),
                        cancellationToken).ConfigureAwait(false);
                }

                if (exitCode != 0)
                {
                    string msg = $"Playwright Chromium installation failed (exit code {exitCode}).";
                    RollingFileLogger.Error("Playwright", msg);
                    UpdateProgress(new PlaywrightInstallProgress(PlaywrightInstallState.Failed, msg));
                    return false;
                }

                bool installed = await IsChromiumInstalledAsync(cancellationToken).ConfigureAwait(false);
                if (installed)
                {
                    RollingFileLogger.Info("Playwright", "Headless Chromium installed successfully.");
                    UpdateProgress(new PlaywrightInstallProgress(
                        PlaywrightInstallState.Installed,
                        "Headless Chromium is ready.",
                        100));
                }
                else
                {
                    UpdateProgress(new PlaywrightInstallProgress(
                        PlaywrightInstallState.Failed,
                        "Chromium installer finished, but executable was not found."));
                }

                return installed;
            }
            catch (OperationCanceledException)
            {
                UpdateProgress(new PlaywrightInstallProgress(
                    PlaywrightInstallState.Failed,
                    "Chromium installation was canceled."));
                throw;
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Playwright", "Exception during Chromium installation.", ex);
                UpdateProgress(new PlaywrightInstallProgress(
                    PlaywrightInstallState.Failed,
                    $"Chromium installation error: {ex.Message}"));
                return false;
            }
            finally
            {
                _installGate.Release();
            }
        }

        public async Task<PlaywrightBrowserLease> AcquireBrowserAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!await IsChromiumInstalledAsync(cancellationToken).ConfigureAwait(false))
            {
                bool installed = await EnsureChromiumInstalledAsync(cancellationToken).ConfigureAwait(false);
                if (!installed)
                {
                    throw new InvalidOperationException("Headless Chromium could not be installed. Check logs for details.");
                }
            }

            await _browserGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                bool shouldRecycle = _browser != null &&
                                     Volatile.Read(ref _activeLeases) == 0 &&
                                     _checksSinceLaunch >= RecycleAfterChecks;

                if (shouldRecycle)
                {
                    RollingFileLogger.Info("Playwright", $"Recycling shared Chromium browser after {_checksSinceLaunch} checks.");
                    await CloseBrowserUnlockedAsync().ConfigureAwait(false);
                }

                if (_browser == null || !_browser.IsConnected)
                {
                    await CloseBrowserUnlockedAsync().ConfigureAwait(false);

                    var playwright = await EnsurePlaywrightUnlockedAsync().ConfigureAwait(false);
                    RollingFileLogger.Info("Playwright", "Launching shared headless Chromium browser instance.");

                    _browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                    {
                        Headless = true,
                        Args = new[]
                        {
                            "--disable-gpu",
                            "--no-first-run",
                            "--no-default-browser-check"
                        }
                    }).WaitAsync(cancellationToken).ConfigureAwait(false);

                    _checksSinceLaunch = 0;
                }

                Interlocked.Increment(ref _activeLeases);
                _checksSinceLaunch++;
                return new PlaywrightBrowserLease(_browser, () => Interlocked.Decrement(ref _activeLeases));
            }
            finally
            {
                _browserGate.Release();
            }
        }

        private async Task CloseBrowserUnlockedAsync()
        {
            if (_browser == null) return;
            try { await _browser.CloseAsync().ConfigureAwait(false); } catch { }
            try { await _browser.DisposeAsync().ConfigureAwait(false); } catch { }
            _browser = null;
        }

        private async Task<int> RunSilentCliInstallAsync(string nodeExe, string cliJs, CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = nodeExe,
                Arguments = $"\"{cliJs}\" install chromium",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = psi };
            double? lastPercent = 0;

            void HandleLine(string? raw, bool isError)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                string clean = AnsiRegex.Replace(raw, string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(clean)) return;

                var match = PercentRegex.Match(clean);
                if (match.Success && double.TryParse(match.Groups[1].Value, out double pct))
                {
                    lastPercent = Math.Clamp(pct, 0, 100);
                }

                if (isError)
                {
                    RollingFileLogger.Warn("PlaywrightInstall", clean);
                }
                else
                {
                    RollingFileLogger.Info("PlaywrightInstall", clean);
                }

                UpdateProgress(new PlaywrightInstallProgress(
                    PlaywrightInstallState.Installing,
                    clean,
                    lastPercent));
            }

            process.OutputDataReceived += (_, e) => HandleLine(e.Data, false);
            process.ErrorDataReceived += (_, e) => HandleLine(e.Data, true);

            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start Playwright CLI installer process.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var reg = ct.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch { }
            });

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return process.ExitCode;
        }

        private async Task<IPlaywright> EnsurePlaywrightUnlockedAsync()
        {
            _playwright ??= await Playwright.CreateAsync().ConfigureAwait(false);
            return _playwright;
        }

        private void UpdateProgress(PlaywrightInstallProgress progress)
        {
            CurrentProgress = progress;
            InstallProgressChanged?.Invoke(progress);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;

            await _browserGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _disposed = true;
                await CloseBrowserUnlockedAsync().ConfigureAwait(false);

                if (_playwright != null)
                {
                    try { _playwright.Dispose(); } catch { }
                    _playwright = null;
                }
            }
            finally
            {
                _browserGate.Release();
                _browserGate.Dispose();
                _installGate.Dispose();
            }
        }
    }
}
