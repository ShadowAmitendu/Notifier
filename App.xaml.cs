using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Notifier.Services;
using Notifier.Services.Checkers;

namespace Notifier
{
    public partial class App : Application
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SW_SHOW = 5;

        private readonly CancellationTokenSource _appShutdownCts = new();
        private System.Windows.Forms.NotifyIcon? _notifyIcon;
        private System.Windows.Forms.ContextMenuStrip? _contextMenu;
        private System.Windows.Forms.ToolStripMenuItem? _pauseResumeMenuItem;
        private System.Drawing.Icon? _appIcon;
        private NotificationService? _notificationService;
        private MonitoringEngine? _monitoringEngine;
        private int _isExiting;

        public static MainWindow? m_mainWindow;

        public MonitoringEngine? Engine => _monitoringEngine;
        public NotificationService? Notifications => _notificationService;
        public bool IsChecking => _monitoringEngine?.IsChecking ?? false;

        public App()
        {
            this.InitializeComponent();
            RollingFileLogger.Initialize();

            this.UnhandledException += App_UnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                try
                {
                    if (e.ExceptionObject is Exception ex)
                    {
                        RollingFileLogger.Error("UnhandledDomain", "Fatal AppDomain exception.", ex);
                    }
                    string appDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SiteNotifier");
                    System.IO.Directory.CreateDirectory(appDir);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(appDir, "crash_domain.txt"), e.ExceptionObject.ToString());
                }
                catch { }
            };
            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                try
                {
                    RollingFileLogger.Error("UnobservedTask", "Unobserved task exception.", e.Exception);
                    e.SetObserved();
                }
                catch { }
            };
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            try
            {
                RollingFileLogger.Error("UnhandledUI", "Unhandled WinUI exception.", e.Exception);
                string appDir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SiteNotifier");
                System.IO.Directory.CreateDirectory(appDir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(appDir, "crash.txt"), e.Exception.ToString());
            }
            catch { }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            var config = ConfigManager.Load();

            var appInstance = AppInstance.GetCurrent();
            appInstance.Activated += OnAppInstanceActivated;

            _appIcon = CreateAppIcon();

            _contextMenu = new System.Windows.Forms.ContextMenuStrip();
            _contextMenu.Items.Add("Check Now", null, async (s, e) => await CheckNowAsync());
            _pauseResumeMenuItem = new System.Windows.Forms.ToolStripMenuItem(
                config.Settings.IsMonitoringEnabled ? "Pause Monitoring" : "Resume Monitoring",
                null,
                (s, e) => ToggleMonitoringEnabled());
            _contextMenu.Items.Add(_pauseResumeMenuItem);
            _contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            _contextMenu.Items.Add("Add Site...", null, (s, e) => ShowAddSiteWindow());
            _contextMenu.Items.Add("Manage Sites...", null, (s, e) => ShowMainWindow());
            _contextMenu.Items.Add("Settings...", null, (s, e) => ShowSettingsWindow());
            _contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            _contextMenu.Items.Add("Exit", null, async (s, e) => await ExitAppAsync());

            _notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = _appIcon,
                Text = "Notifier",
                Visible = true,
                ContextMenuStrip = _contextMenu
            };
            _notifyIcon.DoubleClick += (s, e) => ShowMainWindow();

            _notificationService = new NotificationService(_notifyIcon, () =>
            {
                m_mainWindow?.DispatcherQueue.TryEnqueue(ShowMainWindow);
            });
            _notificationService.Initialize();

            _monitoringEngine = new MonitoringEngine(_notificationService, config.Settings.MaxConcurrency);
            _monitoringEngine.ChecksUpdated += () =>
            {
                m_mainWindow?.DispatcherQueue.TryEnqueue(() =>
                {
                    m_mainWindow?.LoadSites();
                    m_mainWindow?.LoadLogs();
                    UpdateTrayStatus();
                });
            };
            _monitoringEngine.CheckingStateChanged += _ =>
            {
                m_mainWindow?.DispatcherQueue.TryEnqueue(() =>
                {
                    m_mainWindow?.RefreshCheckStateFromEngine();
                    UpdateTrayStatus();
                });
            };

            var initialActivated = appInstance.GetActivatedEventArgs();
            bool launchedFromNotification = initialActivated.Kind == ExtendedActivationKind.AppNotification;
            if (launchedFromNotification && initialActivated.Data is AppNotificationActivatedEventArgs notifArgs)
            {
                _notificationService.HandleActivation(notifArgs);
            }

            bool hasMinimizedArg = Environment.GetCommandLineArgs()
                .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)
                       || a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
            bool startHidden = launchedFromNotification || hasMinimizedArg || config.Settings.StartMinimized;

            m_mainWindow = new MainWindow();
            if (!startHidden)
            {
                ShowMainWindow();
            }

            UpdateTrayStatus();
            _monitoringEngine.Start();

            // Check & install Playwright Chromium asynchronously on first run
            _ = Task.Run(async () =>
            {
                try
                {
                    bool installed = await PlaywrightBrowserHost.Instance
                        .IsChromiumInstalledAsync(_appShutdownCts.Token)
                        .ConfigureAwait(false);
                    if (!installed)
                    {
                        await PlaywrightBrowserHost.Instance
                            .EnsureChromiumInstalledAsync(_appShutdownCts.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    RollingFileLogger.Error("App", "First-run Playwright verification failed.", ex);
                }
            });
        }

        private void OnAppInstanceActivated(object? sender, AppActivationArguments args)
        {
            if (args.Kind == ExtendedActivationKind.AppNotification &&
                args.Data is AppNotificationActivatedEventArgs notifArgs)
            {
                _notificationService?.HandleActivation(notifArgs);
                return;
            }

            if (m_mainWindow != null)
            {
                m_mainWindow.DispatcherQueue.TryEnqueue(ShowMainWindow);
            }
        }

        public void ToggleMonitoringEnabled()
        {
            var config = ConfigManager.Load();
            config.Settings.IsMonitoringEnabled = !config.Settings.IsMonitoringEnabled;
            ConfigManager.Save(config);

            _monitoringEngine?.TriggerEvaluation();
            UpdateTrayStatus();

            m_mainWindow?.DispatcherQueue.TryEnqueue(() =>
            {
                m_mainWindow?.SyncMonitoringStateFromConfig();
            });
        }

        public void UpdateTrayStatus()
        {
            var config = ConfigManager.Load();
            bool enabled = config.Settings.IsMonitoringEnabled;
            int activeCount = config.Sites.Count(s => s.IsEnabled);

            if (_pauseResumeMenuItem != null)
            {
                _pauseResumeMenuItem.Text = enabled ? "Pause Monitoring" : "Resume Monitoring";
            }

            if (_notifyIcon != null)
            {
                string statusText;
                if (IsChecking)
                {
                    statusText = $"Notifier • Checking ({activeCount} sites)";
                }
                else if (!enabled)
                {
                    statusText = "Notifier • Paused";
                }
                else
                {
                    statusText = activeCount == 1
                        ? "Notifier • Active (1 site)"
                        : $"Notifier • Active ({activeCount} sites)";
                }

                // WinForms NotifyIcon.Text enforces max 63 characters
                _notifyIcon.Text = statusText.Length > 63 ? statusText[..63] : statusText;
            }
        }

        public async Task CheckNowAsync(CancellationToken cancellationToken = default)
        {
            if (_monitoringEngine == null) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_appShutdownCts.Token, cancellationToken);
            await _monitoringEngine.CheckAllNowAsync(linked.Token).ConfigureAwait(false);
        }

        public async Task<bool> EnsurePlaywrightReadyAsync(CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_appShutdownCts.Token, cancellationToken);
            return await PlaywrightBrowserHost.Instance.EnsureChromiumInstalledAsync(linked.Token).ConfigureAwait(false);
        }

        public static void ShowMainWindow()
        {
            if (m_mainWindow == null)
            {
                m_mainWindow = new MainWindow();
            }

            m_mainWindow.Activate();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(m_mainWindow);
            ShowWindow(hwnd, SW_SHOW);
            SetForegroundWindow(hwnd);
            m_mainWindow.OnWindowShown();
        }

        private void ShowAddSiteWindow()
        {
            ShowMainWindow();
            m_mainWindow?.NavigateTo("AddSite");
        }

        private void ShowSettingsWindow()
        {
            ShowMainWindow();
            m_mainWindow?.NavigateTo("Settings");
        }

        public static System.Drawing.Icon CreateAppIcon(int size = 16)
        {
            using var bitmap = new System.Drawing.Bitmap(size, size);
            using (var g = System.Drawing.Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.Transparent);

                using var bgBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(2, 132, 199));
                g.FillEllipse(bgBrush, 0, 0, size - 1, size - 1);

                float fontSize = size * 9f / 16f;
                using var font = new System.Drawing.Font("Segoe UI", fontSize, System.Drawing.FontStyle.Bold);
                using var textBrush = new System.Drawing.SolidBrush(System.Drawing.Color.White);

                var sf = new System.Drawing.StringFormat
                {
                    Alignment = System.Drawing.StringAlignment.Center,
                    LineAlignment = System.Drawing.StringAlignment.Center
                };
                g.DrawString("N", font, textBrush, new System.Drawing.RectangleF(0, 0, size, size), sf);
            }
            return System.Drawing.Icon.FromHandle(bitmap.GetHicon());
        }

        public async Task ExitAppAsync()
        {
            if (Interlocked.Exchange(ref _isExiting, 1) != 0) return;

            RollingFileLogger.Info("App", "Application exiting; disposing background services and Playwright browser.");

            _appShutdownCts.Cancel();

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }

            _contextMenu?.Dispose();
            _contextMenu = null;

            if (_appIcon != null)
            {
                IntPtr hIcon = _appIcon.Handle;
                _appIcon.Dispose();
                DestroyIcon(hIcon);
                _appIcon = null;
            }

            NotificationService.DisposeSoundPlayer();

            if (_monitoringEngine != null)
            {
                await _monitoringEngine.DisposeAsync();
                _monitoringEngine = null;
            }

            await PlaywrightBrowserHost.Instance.DisposeAsync();
            await RollingFileLogger.ShutdownAsync();

            _appShutdownCts.Dispose();

            if (m_mainWindow != null)
            {
                m_mainWindow.CanClose = true;
                m_mainWindow.Close();
            }

            this.Exit();
        }
    }
}
