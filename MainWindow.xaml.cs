using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Notifier.Models;
using Notifier.Services;
using Notifier.Services.Checkers;

namespace Notifier
{
    public sealed class DiffLineRow
    {
        private static readonly Brush AddedBg = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(38, 16, 185, 129));
        private static readonly Brush DeletedBg = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(38, 239, 68, 68));
        private static readonly Brush TransparentBg = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0, 0, 0, 0));

        private static readonly Brush AddedFg = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
        private static readonly Brush DeletedFg = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 239, 68, 68));
        private static readonly Brush MutedFg = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 136, 136, 136));

        public DiffType Type { get; }
        public string DisplayOldLine { get; }
        public string DisplayNewLine { get; }
        public string LinePrefix { get; }
        public string Text { get; }
        public Brush BackgroundBrush { get; }
        public Brush ForegroundBrush { get; }

        public DiffLineRow(DiffLine line)
        {
            Type = line.Type;
            DisplayOldLine = line.DisplayOldLine;
            DisplayNewLine = line.DisplayNewLine;
            LinePrefix = line.LinePrefix;
            Text = line.Text;
            BackgroundBrush = line.Type switch
            {
                DiffType.Added => AddedBg,
                DiffType.Deleted => DeletedBg,
                _ => TransparentBg
            };
            ForegroundBrush = line.Type switch
            {
                DiffType.Added => AddedFg,
                DiffType.Deleted => DeletedFg,
                _ => MutedFg
            };
        }
    }

    public partial class MainWindow : Window
    {
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        private const int SW_HIDE = 0;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private const int WM_SETICON = 0x0080;
        private const int ICON_SMALL = 0;
        private const int ICON_BIG = 1;

        private System.Drawing.Icon? _windowIconSmall;
        private System.Drawing.Icon? _windowIconBig;

        public bool CanClose { get; set; } = false;
        public string DisplayVersion => $"Version {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.2.6"}";

        private readonly Stack<string> _backStack = new();
        private string _currentTag = "Dashboard";
        private bool _lastIsCheckingState = false;
        private readonly ObservableCollection<SiteEntry> _sitesList = new();
        private readonly List<SiteEntry> _allSitesList = new();
        private string? _editingSiteId = null;
        private bool _isMonitoringEnabled = true;

        private readonly DispatcherTimer _statusBarTimer = new();
        private bool _isLoadingSettings = false;
        private bool _savedStartupEnabled = false;
        private CancellationTokenSource? _testCheckCts;
        private DataTemplate? _diffItemTemplate;
        private ItemsStackPanel? _sitesItemsPanel;
        private ItemsStackPanel? _logsItemsPanel;
        private double _lastContentWidth = 740.0;

        private const int DefaultIntervalMinutes = 2;
        private const int DefaultJitterPercent = 20;
        private const bool DefaultRunAtStartup = false;
        private const bool DefaultStartMinimized = false;
        private const bool DefaultMonitoringEnabled = true;
        private const string DefaultAppTheme = "Default";

        public MainWindow()
        {
            this.InitializeComponent();
            this.Title = "Site Monitor Dashboard";

            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(AppTitleBar);

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            appWindow.Resize(new Windows.Graphics.SizeInt32(960, 700));

            if (Microsoft.UI.Windowing.AppWindowTitleBar.IsCustomizationSupported())
            {
                appWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Tall;
            }

            try
            {
                _windowIconSmall = App.CreateAppIcon(16);
                _windowIconBig = App.CreateAppIcon(32);
                SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, _windowIconSmall.Handle);
                SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, _windowIconBig.Handle);
            }
            catch (Exception ex)
            {
                RollingFileLogger.Warn("MainWindow", $"Failed to set window icon: {ex.Message}");
            }

            SetupWindowClosingIntercept(appWindow, hwnd);

            _statusBarTimer.Interval = TimeSpan.FromSeconds(1);
            _statusBarTimer.Tick += (s, e) => UpdateStatusBar();

            PlaywrightBrowserHost.Instance.InstallProgressChanged += OnPlaywrightInstallProgressChanged;
            UpdatePlaywrightBanner(PlaywrightBrowserHost.Instance.CurrentProgress);

            NavView.SelectedItem = NavDashboard;
            SitesListView.ItemsSource = _sitesList;
            LoadSites();

            var config = ConfigManager.Load();
            ApplyTheme(config.Settings.AppTheme);
            UpdateTitlebarStatus(config.Settings.IsMonitoringEnabled);
            UpdateAddModeHints();
        }

        // ─── Window Visibility & Close Intercept ─────────────────────────────────

        private void SetupWindowClosingIntercept(Microsoft.UI.Windowing.AppWindow appWindow, IntPtr hwnd)
        {
            appWindow.Changed += (s, e) =>
            {
                if (e.DidPresenterChange &&
                    appWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter &&
                    presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
                {
                    _statusBarTimer.Stop();
                }
            };

            appWindow.Closing += (s, e) =>
            {
                if (!CanClose)
                {
                    e.Cancel = true;
                    _statusBarTimer.Stop();
                    ShowWindow(hwnd, SW_HIDE);
                }
                else
                {
                    PlaywrightBrowserHost.Instance.InstallProgressChanged -= OnPlaywrightInstallProgressChanged;
                    _statusBarTimer.Stop();
                    _testCheckCts?.Cancel();

                    if (_windowIconSmall != null)
                    {
                        IntPtr hIcon = _windowIconSmall.Handle;
                        _windowIconSmall.Dispose();
                        DestroyIcon(hIcon);
                    }
                    if (_windowIconBig != null)
                    {
                        IntPtr hIcon = _windowIconBig.Handle;
                        _windowIconBig.Dispose();
                        DestroyIcon(hIcon);
                    }
                }
            };
        }

        public void OnWindowShown()
        {
            LoadSites();
            if (!_statusBarTimer.IsEnabled)
            {
                _statusBarTimer.Start();
            }
            UpdateStatusBar();
        }

        public void SyncMonitoringStateFromConfig()
        {
            var config = ConfigManager.Load();
            UpdateTitlebarStatus(config.Settings.IsMonitoringEnabled);
            UpdateStatusBar();
            if (_currentTag == "Settings")
            {
                UpdateMonitoringButtonsState(config.Settings.IsMonitoringEnabled);
                UpdateSettingsButtonsState();
            }
        }

        // ─── Keyboard Accelerators ───────────────────────────────────────────────

        private void OnCheckNowAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            args.Handled = true;
            _ = RunCheckNowAsync();
        }

        private void OnAddSiteAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            args.Handled = true;
            NavigateTo("AddSite");
        }

        // ─── Playwright First-Run / Status Banner ────────────────────────────────

        private void OnPlaywrightInstallProgressChanged(PlaywrightInstallProgress progress)
        {
            DispatcherQueue.TryEnqueue(() => UpdatePlaywrightBanner(progress));
        }

        private void UpdatePlaywrightBanner(PlaywrightInstallProgress progress)
        {
            if (SettingsPlaywrightStatusText != null)
            {
                SettingsPlaywrightStatusText.Text = progress.Message;
            }
            if (SettingsInstallPlaywrightButton != null)
            {
                SettingsInstallPlaywrightButton.IsEnabled = progress.State != PlaywrightInstallState.Installing;
            }

            if (PlaywrightInfoBar == null || PlaywrightInfoMessageText == null || PlaywrightInstallProgressBar == null || PlaywrightRetryButton == null)
            {
                return;
            }

            switch (progress.State)
            {
                case PlaywrightInstallState.Installing:
                    PlaywrightInfoBar.Severity = InfoBarSeverity.Informational;
                    PlaywrightInfoBar.Title = "Setting up Headless Chromium";
                    PlaywrightInfoMessageText.Text = progress.Message;
                    PlaywrightInstallProgressBar.Visibility = Visibility.Visible;
                    if (progress.Percent.HasValue && progress.Percent.Value > 0)
                    {
                        PlaywrightInstallProgressBar.IsIndeterminate = false;
                        PlaywrightInstallProgressBar.Value = progress.Percent.Value;
                    }
                    else
                    {
                        PlaywrightInstallProgressBar.IsIndeterminate = true;
                    }
                    PlaywrightRetryButton.Visibility = Visibility.Collapsed;
                    PlaywrightInfoBar.IsOpen = true;
                    PlaywrightInfoBar.Visibility = Visibility.Visible;
                    break;

                case PlaywrightInstallState.Failed:
                    PlaywrightInfoBar.Severity = InfoBarSeverity.Warning;
                    PlaywrightInfoBar.Title = "Headless Chromium Setup Issue";
                    PlaywrightInfoMessageText.Text = progress.Message;
                    PlaywrightInstallProgressBar.Visibility = Visibility.Collapsed;
                    PlaywrightRetryButton.Visibility = Visibility.Visible;
                    PlaywrightInfoBar.IsOpen = true;
                    PlaywrightInfoBar.Visibility = Visibility.Visible;
                    break;

                default:
                    PlaywrightInfoBar.IsOpen = false;
                    PlaywrightInfoBar.Visibility = Visibility.Collapsed;
                    break;
            }
        }

        private async void OnInstallPlaywrightClick(object sender, RoutedEventArgs e)
        {
            if (Application.Current is not App myApp) return;

            try
            {
                await myApp.EnsurePlaywrightReadyAsync();
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("MainWindow", "Manual Playwright Chromium setup failed.", ex);
            }
        }

        // ─── Hamburger / pane toggle ─────────────────────────────────────────────

        private void HamburgerButton_Click(object sender, RoutedEventArgs e)
        {
            NavView.IsPaneOpen = !NavView.IsPaneOpen;
        }

        // ─── NavigationView selection ────────────────────────────────────────────

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (args.SelectedItem is not NavigationViewItem item) return;
            NavigateTo(item.Tag?.ToString() ?? string.Empty);
        }

        public void NavigateTo(string tag, bool clearForm = true)
        {
            NavigateToInternal(tag, clearForm, isBackNavigation: false);
        }

        private void NavigateToInternal(string tag, bool clearForm = true, bool isBackNavigation = false)
        {
            if (string.IsNullOrEmpty(tag)) return;
            if (tag == _currentTag && _backStack.Count > 0) return;

            if (!isBackNavigation && tag != _currentTag)
            {
                _backStack.Push(_currentTag);
            }

            if (tag == "Dashboard")
            {
                _backStack.Clear();
            }

            _currentTag = tag;
            UpdateBackButtonState();

            NavView.SelectionChanged -= NavView_SelectionChanged;

            switch (tag)
            {
                case "Dashboard":
                    NavView.SelectedItem = NavDashboard;
                    ShowPage(DashboardPage);
                    LoadSites();
                    break;

                case "AddSite":
                    NavView.SelectedItem = NavAddSite;
                    ShowPage(AddSitePage);
                    if (clearForm)
                    {
                        ClearAddSiteForm();
                    }
                    break;

                case "Logs":
                    NavView.SelectedItem = NavLogs;
                    ShowPage(LogsPage);
                    LoadLogs();
                    if (RollingLogContainer?.Visibility == Visibility.Visible)
                    {
                        _ = RefreshRollingLogAsync();
                    }
                    break;

                case "Settings":
                    NavView.SelectedItem = NavSettings;
                    ShowPage(SettingsPage);
                    _ = LoadSettingsFormAsync();
                    break;

                case "Help":
                    NavView.SelectedItem = NavHelp;
                    ShowPage(HelpPage);
                    break;

                case "About":
                    NavView.SelectedItem = NavAbout;
                    ShowPage(AboutPage);
                    break;
            }

            NavView.SelectionChanged += NavView_SelectionChanged;
        }

        private void UpdateBackButtonState()
        {
            if (BackButton != null)
            {
                BackButton.IsEnabled = _backStack.Count > 0;
            }
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_backStack.Count > 0)
            {
                string prevTag = _backStack.Pop();
                NavigateToInternal(prevTag, clearForm: false, isBackNavigation: true);
            }
        }

        private void OnSitesItemsPanelLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is ItemsStackPanel panel)
            {
                _sitesItemsPanel = panel;
                ApplyResponsiveMargins(_lastContentWidth);
            }
        }

        private void OnLogsItemsPanelLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is ItemsStackPanel panel)
            {
                _logsItemsPanel = panel;
                ApplyResponsiveMargins(_lastContentWidth);
            }
        }

        private void OnContentHostSizeChanged(object sender, SizeChangedEventArgs e)
        {
            _lastContentWidth = e.NewSize.Width;
            ApplyResponsiveMargins(_lastContentWidth);
        }

        private void ApplyResponsiveMargins(double w)
        {
            if (ContentHostGrid == null || w <= 0) return;

            // Keep outer page ScrollViewers/ListViews flush against the window right border
            // while smoothly collapsing horizontal content gutters to 0 on small viewports (<= 520 DIPs).
            double ratio = Math.Clamp((w - 520.0) / 200.0, 0.0, 1.0);
            double sidePad = Math.Round(ratio * 24.0);
            double vertPad = Math.Round(10.0 + ratio * 6.0);
            double scrollRightPad = Math.Max(sidePad, 14.0);

            var listHeaderPad = new Thickness(sidePad, vertPad, sidePad, 0);
            var formHeaderPad = new Thickness(sidePad, vertPad, sidePad, 14);
            var formBodyPad = new Thickness(sidePad, 0, scrollRightPad, 12);
            var formFooterPad = new Thickness(sidePad, 12, sidePad, vertPad);
            var docBodyPad = new Thickness(sidePad, 0, scrollRightPad, vertPad);
            var listPanelMargin = new Thickness(sidePad, 4, scrollRightPad, 12);
            var rollingPad = new Thickness(sidePad, 0, sidePad, vertPad);
            var emptyPad = new Thickness(sidePad, vertPad, sidePad, vertPad);

            if (DashboardHeaderHost != null) DashboardHeaderHost.Padding = listHeaderPad;
            if (LogsHeaderHost != null) LogsHeaderHost.Padding = listHeaderPad;

            if (AddSiteHeaderHost != null) AddSiteHeaderHost.Padding = formHeaderPad;
            if (AddSiteBodyHost != null) AddSiteBodyHost.Padding = formBodyPad;
            if (AddSiteFooterHost != null) AddSiteFooterHost.Padding = formFooterPad;

            if (SettingsHeaderHost != null) SettingsHeaderHost.Padding = formHeaderPad;
            if (SettingsBodyHost != null) SettingsBodyHost.Padding = formBodyPad;
            if (SettingsFooterHost != null) SettingsFooterHost.Padding = formFooterPad;

            if (HelpHeaderHost != null) HelpHeaderHost.Padding = formHeaderPad;
            if (HelpBodyHost != null) HelpBodyHost.Padding = docBodyPad;

            if (AboutHeaderHost != null) AboutHeaderHost.Padding = formHeaderPad;
            if (AboutBodyHost != null) AboutBodyHost.Padding = docBodyPad;

            if (RollingLogContainer != null) RollingLogContainer.Padding = rollingPad;
            if (_sitesItemsPanel != null) _sitesItemsPanel.Margin = listPanelMargin;
            if (_logsItemsPanel != null) _logsItemsPanel.Margin = listPanelMargin;

            if (EmptyTextBlock != null) EmptyTextBlock.Padding = emptyPad;
            if (EmptyFilteredPanel != null) EmptyFilteredPanel.Padding = emptyPad;
            if (EmptyLogsTextBlock != null) EmptyLogsTextBlock.Padding = emptyPad;

            // Stack Dashboard filter/sort dropdowns below the search box on narrow widths.
            if (SearchBox != null && DashboardFilterSortPanel != null)
            {
                double innerWidth = Math.Max(0.0, w - (sidePad * 2.0));
                bool narrowFilters = innerWidth < 620.0;
                bool isCurrentlyNarrow = Grid.GetColumnSpan(SearchBox) == 2;
                if (narrowFilters != isCurrentlyNarrow)
                {
                    if (narrowFilters)
                    {
                        Grid.SetColumnSpan(SearchBox, 2);
                        Grid.SetRow(DashboardFilterSortPanel, 1);
                        Grid.SetColumn(DashboardFilterSortPanel, 0);
                        Grid.SetColumnSpan(DashboardFilterSortPanel, 2);
                    }
                    else
                    {
                        Grid.SetColumnSpan(SearchBox, 1);
                        Grid.SetRow(DashboardFilterSortPanel, 0);
                        Grid.SetColumn(DashboardFilterSortPanel, 1);
                        Grid.SetColumnSpan(DashboardFilterSortPanel, 1);
                    }
                }
            }
        }

        private void ShowPage(UIElement page)
        {
            DashboardPage.Visibility = Visibility.Collapsed;
            AddSitePage.Visibility = Visibility.Collapsed;
            SettingsPage.Visibility = Visibility.Collapsed;
            HelpPage.Visibility = Visibility.Collapsed;
            AboutPage.Visibility = Visibility.Collapsed;
            if (LogsPage != null) LogsPage.Visibility = Visibility.Collapsed;

            page.Opacity = 0.0;
            var transform = new TranslateTransform { X = 24.0 };
            page.RenderTransform = transform;
            page.Visibility = Visibility.Visible;

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();

            var opacityAnim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.QuadraticEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(opacityAnim, page);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(opacityAnim, "Opacity");

            var slideAnim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 24.0,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.QuadraticEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slideAnim, page);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slideAnim, "(UIElement.RenderTransform).(TranslateTransform.X)");

            storyboard.Children.Add(opacityAnim);
            storyboard.Children.Add(slideAnim);
            storyboard.Begin();
        }

        // ─── Status Bar ──────────────────────────────────────────────────────────

        public void RefreshCheckStateFromEngine()
        {
            UpdateCheckNowButtonState();
            UpdateStatusBar();
        }

        private void UpdateStatusBar()
        {
            UpdateCheckNowButtonState();

            if (StatusBarText == null || StatusBarCountdownText == null || StatusBarIcon == null) return;
            if (Application.Current is not App app) return;

            var config = ConfigManager.Load();
            bool monitoringEnabled = config.Settings.IsMonitoringEnabled;

            if (app.IsChecking)
            {
                StatusBarIcon.Fill = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 251, 191, 36));
                StatusBarText.Text = "Checking sites now...";
                StatusBarCountdownText.Text = string.Empty;
            }
            else if (!monitoringEnabled)
            {
                StatusBarIcon.Fill = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 148, 163, 184));
                StatusBarText.Text = "Monitoring Disabled";
                StatusBarCountdownText.Text = string.Empty;
            }
            else
            {
                DateTimeOffset? nextCheck = null;
                string nextSiteName = string.Empty;
                foreach (var s in config.Sites)
                {
                    if (!s.IsEnabled) continue;

                    var candidate = s.EffectiveNextCheck;
                    if (candidate.HasValue)
                    {
                        if (nextCheck == null || candidate.Value < nextCheck.Value)
                        {
                            nextCheck = candidate.Value;
                            nextSiteName = s.Name;
                        }
                    }
                    else
                    {
                        nextCheck = DateTimeOffset.UtcNow;
                        nextSiteName = s.Name;
                        break;
                    }
                }

                if (nextCheck.HasValue)
                {
                    var remaining = nextCheck.Value - DateTimeOffset.UtcNow;
                    StatusBarIcon.Fill = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 34, 197, 94));
                    StatusBarText.Text = "Monitoring Active";

                    string siteSuffix = string.IsNullOrEmpty(nextSiteName) ? "" : $" ({nextSiteName})";
                    if (remaining.TotalSeconds <= 0)
                    {
                        StatusBarCountdownText.Text = $"Checking now...{siteSuffix}";
                    }
                    else if (remaining.TotalHours >= 1)
                    {
                        StatusBarCountdownText.Text = $"Next check in {(int)remaining.TotalHours}h {remaining.Minutes:D2}m {remaining.Seconds:D2}s{siteSuffix}";
                    }
                    else
                    {
                        StatusBarCountdownText.Text = $"Next check in {remaining.Minutes:D2}m {remaining.Seconds:D2}s{siteSuffix}";
                    }
                }
                else
                {
                    StatusBarIcon.Fill = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 34, 197, 94));
                    StatusBarText.Text = "Monitoring Active";
                    StatusBarCountdownText.Text = "No active sites scheduled";
                }
            }
        }

        private void UpdateCheckNowButtonState()
        {
            if (TitleCheckNowButton == null || TitleCheckNowIcon == null || TitleCheckNowRing == null || TitleCheckNowText == null) return;
            if (Application.Current is not App app) return;

            bool isChecking = app.IsChecking;
            if (isChecking == _lastIsCheckingState) return;

            _lastIsCheckingState = isChecking;

            TitleCheckNowButton.IsEnabled = !isChecking;
            TitleCheckNowIcon.Visibility = isChecking ? Visibility.Collapsed : Visibility.Visible;
            TitleCheckNowRing.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;
            TitleCheckNowRing.IsActive = isChecking;
            TitleCheckNowText.Text = isChecking ? "Checking..." : "Check Now";
        }

        private void ApplyTheme(string themeName)
        {
            if (this.Content is FrameworkElement rootElement)
            {
                rootElement.RequestedTheme = themeName switch
                {
                    "Light" => ElementTheme.Light,
                    "Dark" => ElementTheme.Dark,
                    _ => ElementTheme.Default
                };
            }
        }

        // ─── Dashboard (Incremental INotifyPropertyChanged Updates) ──────────────

        public void LoadSites()
        {
            var config = ConfigManager.Load();
            var existingById = _allSitesList.ToDictionary(s => s.Id, s => s);
            var desiredAll = new List<SiteEntry>(config.Sites.Count);

            foreach (var configSite in config.Sites)
            {
                if (existingById.TryGetValue(configSite.Id, out var existing))
                {
                    existing.UpdateInPlaceFrom(configSite);
                    desiredAll.Add(existing);
                }
                else
                {
                    desiredAll.Add(configSite);
                }
            }

            _allSitesList.Clear();
            _allSitesList.AddRange(desiredAll);

            if (SitesListView != null && SitesListView.ItemsSource == null)
            {
                SitesListView.ItemsSource = _sitesList;
            }

            ApplyFilterAndSort();
        }

        private void ApplyFilterAndSort()
        {
            if (SearchBox == null || FilterComboBox == null || SortComboBox == null || EmptyTextBlock == null || EmptyFilteredPanel == null) return;

            string query = SearchBox.Text?.Trim() ?? string.Empty;
            int filterIdx = FilterComboBox.SelectedIndex;
            int sortIdx = SortComboBox.SelectedIndex;

            var filtered = new List<SiteEntry>();
            foreach (var site in _allSitesList)
            {
                bool matchesSearch = string.IsNullOrEmpty(query)
                    || site.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || site.Url.Contains(query, StringComparison.OrdinalIgnoreCase);

                if (!matchesSearch) continue;

                bool matchesFilter = filterIdx switch
                {
                    1 => site.EffectiveStatus == "Changed",
                    2 => site.EffectiveStatus == "Success",
                    3 => site.EffectiveStatus == "Error",
                    4 => site.EffectiveStatus == "Pending",
                    _ => true
                };

                if (matchesFilter)
                {
                    filtered.Add(site);
                }
            }

            switch (sortIdx)
            {
                case 0:
                    filtered.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
                    break;
                case 1:
                    filtered.Sort((a, b) => string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase));
                    break;
                case 2:
                    filtered.Sort((a, b) =>
                    {
                        var ac = a.EffectiveLastChecked;
                        var bc = b.EffectiveLastChecked;
                        if (!ac.HasValue && !bc.HasValue) return 0;
                        if (!ac.HasValue) return 1;
                        if (!bc.HasValue) return -1;
                        return bc.Value.CompareTo(ac.Value);
                    });
                    break;
                case 3:
                    filtered.Sort((a, b) =>
                    {
                        var an = a.EffectiveNextCheck;
                        var bn = b.EffectiveNextCheck;
                        if (!an.HasValue && !bn.HasValue) return 0;
                        if (!an.HasValue) return 1;
                        if (!bn.HasValue) return -1;
                        return an.Value.CompareTo(bn.Value);
                    });
                    break;
            }

            SyncSitesCollection(filtered);

            if (_allSitesList.Count == 0)
            {
                EmptyTextBlock.Visibility = Visibility.Visible;
                EmptyFilteredPanel.Visibility = Visibility.Collapsed;
            }
            else if (_sitesList.Count == 0)
            {
                EmptyTextBlock.Visibility = Visibility.Collapsed;
                EmptyFilteredPanel.Visibility = Visibility.Visible;
            }
            else
            {
                EmptyTextBlock.Visibility = Visibility.Collapsed;
                EmptyFilteredPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void SyncSitesCollection(List<SiteEntry> desired)
        {
            var desiredIds = desired.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

            for (int i = _sitesList.Count - 1; i >= 0; i--)
            {
                if (!desiredIds.Contains(_sitesList[i].Id))
                {
                    _sitesList.RemoveAt(i);
                }
            }

            for (int targetIdx = 0; targetIdx < desired.Count; targetIdx++)
            {
                var target = desired[targetIdx];
                if (targetIdx < _sitesList.Count && _sitesList[targetIdx].Id == target.Id)
                {
                    continue;
                }

                int existingIdx = -1;
                for (int j = targetIdx + 1; j < _sitesList.Count; j++)
                {
                    if (_sitesList[j].Id == target.Id)
                    {
                        existingIdx = j;
                        break;
                    }
                }

                if (existingIdx >= 0)
                {
                    _sitesList.Move(existingIdx, targetIdx);
                }
                else
                {
                    _sitesList.Insert(targetIdx, target);
                }
            }
        }

        private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e) => ApplyFilterAndSort();
        private void OnFilterSelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilterAndSort();
        private void OnSortSelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilterAndSort();

        private void OnResetFiltersClick(object sender, RoutedEventArgs e)
        {
            SearchBox.Text = string.Empty;
            FilterComboBox.SelectedIndex = 0;
            SortComboBox.SelectedIndex = 0;
            ApplyFilterAndSort();
        }

        // ─── Per-Site Quick Card Actions ─────────────────────────────────────────

        private async void OnCheckSingleSiteClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is SiteEntry site && Application.Current is App myApp && myApp.Engine != null)
            {
                button.IsEnabled = false;
                try
                {
                    await myApp.Engine.CheckSiteByIdAsync(site.Id);
                }
                finally
                {
                    button.IsEnabled = true;
                    LoadSites();
                }
            }
        }

        private void OnOpenSiteUrlClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is SiteEntry site)
            {
                NotificationService.OpenUrlInDefaultBrowser(site.Url);
            }
        }

        private void OnToggleSiteEnabledClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is SiteEntry site)
            {
                var config = ConfigManager.Load();
                var target = config.Sites.Find(s => s.Id == site.Id);
                if (target == null) return;

                target.IsEnabled = !target.IsEnabled;
                ConfigManager.Save(config);

                site.IsEnabled = target.IsEnabled;
                site.NotifyAllDisplayProperties();

                if (Application.Current is App myApp)
                {
                    myApp.Engine?.TriggerEvaluation();
                    myApp.UpdateTrayStatus();
                }

                UpdateStatusBar();
            }
        }

        // ─── Virtualized Diff Viewer Dialog ──────────────────────────────────────

        private DataTemplate GetDiffItemTemplate()
        {
            if (_diffItemTemplate != null) return _diffItemTemplate;

            const string xaml = @"
<DataTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"">
    <Grid Background=""{Binding BackgroundBrush}"" Padding=""6,2"">
        <Grid.ColumnDefinitions>
            <ColumnDefinition Width=""40""/>
            <ColumnDefinition Width=""40""/>
            <ColumnDefinition Width=""18""/>
            <ColumnDefinition Width=""*""/>
        </Grid.ColumnDefinitions>
        <TextBlock Grid.Column=""0"" Text=""{Binding DisplayOldLine}"" FontSize=""11"" Foreground=""#888888"" HorizontalAlignment=""Right"" Margin=""0,0,8,0"" FontFamily=""Consolas""/>
        <TextBlock Grid.Column=""1"" Text=""{Binding DisplayNewLine}"" FontSize=""11"" Foreground=""#888888"" HorizontalAlignment=""Right"" Margin=""0,0,8,0"" FontFamily=""Consolas""/>
        <TextBlock Grid.Column=""2"" Text=""{Binding LinePrefix}"" FontSize=""12"" FontWeight=""Bold"" Foreground=""{Binding ForegroundBrush}"" HorizontalAlignment=""Center"" FontFamily=""Consolas""/>
        <TextBlock Grid.Column=""3"" Text=""{Binding Text}"" FontSize=""11"" Foreground=""{Binding ForegroundBrush}"" TextWrapping=""Wrap"" IsTextSelectionEnabled=""True"" FontFamily=""Consolas""/>
    </Grid>
</DataTemplate>";

            _diffItemTemplate = (DataTemplate)XamlReader.Load(xaml);
            return _diffItemTemplate;
        }

        private async void OnViewDiffClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is SiteEntry site)
            {
                var oldText = site.EffectivePreviousContent;
                var newText = site.EffectiveLastContent;

                var (allRows, addedCount, deletedCount) = await Task.Run(() =>
                {
                    var lines = DiffEngine.ComputeDiff(oldText, newText);
                    var counts = DiffEngine.CountChanges(lines);
                    return (lines, counts.Added, counts.Deleted);
                });

                var uiAllRows = allRows.Select(l => new DiffLineRow(l)).ToList();
                var uiChangesOnlyRows = uiAllRows.Where(r => r.Type != DiffType.Unchanged).ToList();

                var dialogContent = new Grid
                {
                    Width = 720,
                    Height = 480,
                    RowDefinitions =
                    {
                        new RowDefinition { Height = GridLength.Auto },
                        new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }
                    }
                };

                var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var summaryText = new TextBlock
                {
                    Text = $"{site.Name} — +{addedCount} added, -{deletedCount} removed",
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 12,
                    Foreground = Application.Current.Resources["SystemControlPageTextBaseMediumBrush"] as Brush
                };
                Grid.SetColumn(summaryText, 0);
                headerGrid.Children.Add(summaryText);

                var changesOnlyToggle = new ToggleSwitch
                {
                    OffContent = "All lines",
                    OnContent = "Changes only",
                    IsOn = false,
                    Margin = new Thickness(12, 0, 0, 0)
                };
                Grid.SetColumn(changesOnlyToggle, 1);
                headerGrid.Children.Add(changesOnlyToggle);

                dialogContent.Children.Add(headerGrid);
                Grid.SetRow(headerGrid, 0);

                var diffListView = new ListView
                {
                    SelectionMode = ListViewSelectionMode.None,
                    IsItemClickEnabled = false,
                    ItemTemplate = GetDiffItemTemplate(),
                    ItemsSource = uiAllRows,
                    Background = Application.Current.Resources["SystemControlBackgroundChromeMediumLowBrush"] as Brush,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4)
                };

                var containerStyle = new Style(typeof(ListViewItem));
                containerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
                containerStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0)));
                containerStyle.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0.0));
                containerStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
                diffListView.ItemContainerStyle = containerStyle;

                changesOnlyToggle.Toggled += (s, args) =>
                {
                    diffListView.ItemsSource = changesOnlyToggle.IsOn ? uiChangesOnlyRows : uiAllRows;
                };

                dialogContent.Children.Add(diffListView);
                Grid.SetRow(diffListView, 1);

                var dialog = new ContentDialog
                {
                    Title = "Visual Content Diff",
                    Content = dialogContent,
                    CloseButtonText = "Close",
                    XamlRoot = this.Content.XamlRoot
                };

                await dialog.ShowAsync();
            }
        }

        private void OnAddSiteNavClick(object sender, RoutedEventArgs e)
        {
            NavigateTo("AddSite");
        }

        private async void OnCheckNowClick(object sender, RoutedEventArgs e)
        {
            await RunCheckNowAsync();
        }

        private async Task RunCheckNowAsync()
        {
            if (Application.Current is not App myApp) return;

            try
            {
                var checkTask = myApp.CheckNowAsync();
                UpdateCheckNowButtonState();
                await checkTask;
            }
            finally
            {
                UpdateCheckNowButtonState();
                LoadSites();
            }
        }

        private void OnRemoveSiteClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is SiteEntry site)
            {
                var config = ConfigManager.Load();
                config.Sites.RemoveAll(s => s.Id == site.Id);
                ConfigManager.Save(config);
                StateStore.RemoveState(site.Id);
                LoadSites();
                if (Application.Current is App myApp)
                {
                    myApp.UpdateTrayStatus();
                }
            }
        }

        // ─── Add / Edit Site (inline form) ───────────────────────────────────────

        private void ClearAddSiteForm()
        {
            _testCheckCts?.Cancel();
            _editingSiteId = null;

            if (AddSiteTitleText != null) AddSiteTitleText.Text = "Add New Site";
            if (AddSiteSaveButton != null) AddSiteSaveButton.Content = "Add Site";
            if (AddSiteCancelButton != null) AddSiteCancelButton.Content = "Clear";

            AddNameTextBox.Text = string.Empty;
            AddUrlTextBox.Text = string.Empty;
            if (AddModeComboBox != null) AddModeComboBox.SelectedIndex = 0;
            if (AddSelectorTextBox != null) AddSelectorTextBox.Text = string.Empty;
            if (AddTrackAsListCheckBox != null) AddTrackAsListCheckBox.IsChecked = false;
            if (AddSiteEnabledCheckBox != null) AddSiteEnabledCheckBox.IsChecked = true;

            int defaultMinutes = ConfigManager.Load().Settings.CheckIntervalMinutes;
            if (defaultMinutes >= 60 && defaultMinutes % 60 == 0)
            {
                if (AddIntervalBox != null) AddIntervalBox.Value = defaultMinutes / 60;
                if (AddIntervalUnit != null) AddIntervalUnit.SelectedIndex = 1;
            }
            else
            {
                if (AddIntervalBox != null) AddIntervalBox.Value = Math.Max(1, defaultMinutes);
                if (AddIntervalUnit != null) AddIntervalUnit.SelectedIndex = 0;
            }

            if (AddMethodComboBox != null) AddMethodComboBox.SelectedIndex = 0;
            if (AddHeadersTextBox != null) AddHeadersTextBox.Text = string.Empty;
            if (AddCookiesTextBox != null) AddCookiesTextBox.Text = string.Empty;
            if (AddBodyTextBox != null)
            {
                AddBodyTextBox.Text = string.Empty;
                AddBodyTextBox.Visibility = Visibility.Collapsed;
            }

            AddValidationText.Visibility = Visibility.Collapsed;
            AddValidationText.Text = string.Empty;

            if (TestCheckResultPanel != null) TestCheckResultPanel.Visibility = Visibility.Collapsed;
            if (TestCheckPreviewText != null) TestCheckPreviewText.Text = string.Empty;
            UpdateAddModeHints();
        }

        private void OnEditSiteClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is SiteEntry site)
            {
                _testCheckCts?.Cancel();
                _editingSiteId = site.Id;

                AddNameTextBox.Text = site.Name;
                AddUrlTextBox.Text = site.Url;

                int modeIdx = site.CheckMode switch
                {
                    CheckMode.Api => 1,
                    CheckMode.Rendered => 2,
                    _ => 0
                };
                if (AddModeComboBox != null) AddModeComboBox.SelectedIndex = modeIdx;
                if (AddSelectorTextBox != null) AddSelectorTextBox.Text = site.CssSelector;
                if (AddTrackAsListCheckBox != null) AddTrackAsListCheckBox.IsChecked = site.TrackAsList;
                if (AddSiteEnabledCheckBox != null) AddSiteEnabledCheckBox.IsChecked = site.IsEnabled;

                if (site.IntervalMinutes >= 60 && site.IntervalMinutes % 60 == 0)
                {
                    if (AddIntervalBox != null) AddIntervalBox.Value = site.IntervalMinutes / 60;
                    if (AddIntervalUnit != null) AddIntervalUnit.SelectedIndex = 1;
                }
                else
                {
                    if (AddIntervalBox != null) AddIntervalBox.Value = Math.Max(1, site.IntervalMinutes);
                    if (AddIntervalUnit != null) AddIntervalUnit.SelectedIndex = 0;
                }

                if (AddMethodComboBox != null) AddMethodComboBox.SelectedIndex = site.HttpMethod == "POST" ? 1 : 0;
                if (AddHeadersTextBox != null) AddHeadersTextBox.Text = site.CustomHeaders;
                if (AddCookiesTextBox != null) AddCookiesTextBox.Text = site.CustomCookies;
                if (AddBodyTextBox != null)
                {
                    AddBodyTextBox.Text = site.RequestBody;
                    AddBodyTextBox.Visibility = site.HttpMethod == "POST" ? Visibility.Visible : Visibility.Collapsed;
                }

                AddValidationText.Visibility = Visibility.Collapsed;
                if (TestCheckResultPanel != null) TestCheckResultPanel.Visibility = Visibility.Collapsed;
                UpdateAddModeHints();

                AddSiteTitleText.Text = "Edit Site Details";
                AddSiteSaveButton.Content = "Save Changes";
                AddSiteCancelButton.Content = "Cancel";

                NavigateTo("AddSite", clearForm: false);
            }
        }

        private bool TryBuildDraftSite(out SiteEntry? draftSite, out string error)
        {
            draftSite = null;
            error = string.Empty;

            string name = AddNameTextBox.Text?.Trim() ?? string.Empty;
            string url = AddUrlTextBox.Text?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(url) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                error = "Please enter a valid HTTP or HTTPS URL.";
                return false;
            }

            var checkMode = AddModeComboBox?.SelectedIndex switch
            {
                1 => CheckMode.Api,
                2 => CheckMode.Rendered,
                _ => CheckMode.Static
            };

            double intervalVal = AddIntervalBox?.Value ?? 2;
            if (double.IsNaN(intervalVal) || intervalVal < 1)
            {
                error = "Check interval must be at least 1.";
                return false;
            }

            int intervalMinutes = AddIntervalUnit?.SelectedIndex == 1
                ? (int)intervalVal * 60
                : (int)intervalVal;

            string selector = AddSelectorTextBox?.Text?.Trim() ?? string.Empty;
            bool trackAsList = AddTrackAsListCheckBox?.IsChecked == true && checkMode != CheckMode.Api;
            bool isEnabled = AddSiteEnabledCheckBox?.IsChecked ?? true;
            string httpMethod = AddMethodComboBox?.SelectedIndex == 1 ? "POST" : "GET";
            string headers = AddHeadersTextBox?.Text?.Trim() ?? string.Empty;
            string cookies = AddCookiesTextBox?.Text?.Trim() ?? string.Empty;
            string requestBody = AddBodyTextBox?.Text ?? string.Empty;

            draftSite = new SiteEntry
            {
                Id = _editingSiteId ?? Guid.NewGuid().ToString(),
                Name = string.IsNullOrEmpty(name) ? uri.Host : name,
                Url = url,
                CheckMode = checkMode,
                CssSelector = selector,
                TrackAsList = trackAsList,
                IntervalMinutes = Math.Max(1, intervalMinutes),
                IsEnabled = isEnabled,
                HttpMethod = httpMethod,
                CustomHeaders = headers,
                CustomCookies = cookies,
                RequestBody = requestBody
            };
            return true;
        }

        private async void OnTestCheckClick(object sender, RoutedEventArgs e)
        {
            if (_testCheckCts != null)
            {
                _testCheckCts.Cancel();
                return;
            }

            AddValidationText.Visibility = Visibility.Collapsed;
            if (!TryBuildDraftSite(out var draft, out string err) || draft == null)
            {
                ShowAddValidation(err);
                return;
            }

            if (Application.Current is not App myApp || myApp.Engine == null) return;

            var cts = new CancellationTokenSource();
            _testCheckCts = cts;

            TestCheckButton.Content = "Cancel test";
            TestCheckResultPanel.Visibility = Visibility.Visible;
            TestCheckProgressRing.Visibility = Visibility.Visible;
            TestCheckProgressRing.IsActive = true;
            TestCheckStatusText.Foreground = Application.Current.Resources["SystemControlPageTextBaseHighBrush"] as Brush;

            bool installingPlaywright = draft.CheckMode == CheckMode.Rendered &&
                PlaywrightBrowserHost.Instance.CurrentProgress.State == PlaywrightInstallState.Installing;
            TestCheckStatusText.Text = installingPlaywright
                ? "Installing headless Chromium first, then running test check..."
                : $"Running {draft.CheckMode} test check...";
            TestCheckPreviewText.Text = string.Empty;

            try
            {
                var output = await myApp.Engine.TestCheckAsync(draft, cts.Token);

                if (output.IsError)
                {
                    TestCheckStatusText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 220, 38, 38));
                    TestCheckStatusText.Text = $"Test check failed: {output.ErrorMessage}";
                    TestCheckPreviewText.Text = string.Empty;
                }
                else
                {
                    TestCheckStatusText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
                    string statusSummary = output.Items.Count > 0
                        ? $"Success ({draft.CheckMode}) • {output.Items.Count} item(s) extracted"
                        : $"Success ({draft.CheckMode}) • {output.NormalizedText.Length} chars extracted";
                    if (output.StatusCode.HasValue)
                    {
                        statusSummary = $"HTTP {output.StatusCode.Value} • " + statusSummary;
                    }
                    TestCheckStatusText.Text = statusSummary;

                    const int maxPreviewChars = 8000;
                    string preview = output.NormalizedText;
                    if (string.IsNullOrEmpty(preview))
                    {
                        preview = "(No text content matched.)";
                    }
                    else if (preview.Length > maxPreviewChars)
                    {
                        preview = preview[..maxPreviewChars] + "\n\n... (preview truncated)";
                    }
                    TestCheckPreviewText.Text = preview;
                }
            }
            catch (OperationCanceledException)
            {
                TestCheckStatusText.Foreground = Application.Current.Resources["SystemControlPageTextBaseMediumBrush"] as Brush;
                TestCheckStatusText.Text = "Test check canceled.";
            }
            catch (Exception ex)
            {
                TestCheckStatusText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 220, 38, 38));
                TestCheckStatusText.Text = $"Test check error: {ex.Message}";
            }
            finally
            {
                if (ReferenceEquals(_testCheckCts, cts))
                {
                    TestCheckProgressRing.IsActive = false;
                    TestCheckProgressRing.Visibility = Visibility.Collapsed;
                    TestCheckButton.Content = "Test check";
                    _testCheckCts = null;
                }
                cts.Dispose();
            }
        }

        private async void OnAddSiteSaveClick(object sender, RoutedEventArgs e)
        {
            string rawName = AddNameTextBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(rawName))
            {
                ShowAddValidation("Please enter a site name.");
                return;
            }

            if (!TryBuildDraftSite(out var draft, out string err) || draft == null)
            {
                ShowAddValidation(err);
                return;
            }

            var config = ConfigManager.Load();
            string savedSiteId;

            if (!string.IsNullOrEmpty(_editingSiteId))
            {
                var site = config.Sites.Find(s => s.Id == _editingSiteId);
                if (site == null)
                {
                    ShowAddValidation("Site could not be found.");
                    return;
                }

                bool requestParamsChanged = site.Url != draft.Url
                    || site.CheckMode != draft.CheckMode
                    || site.CssSelector != draft.CssSelector
                    || site.TrackAsList != draft.TrackAsList
                    || site.HttpMethod != draft.HttpMethod
                    || site.CustomHeaders != draft.CustomHeaders
                    || site.CustomCookies != draft.CustomCookies
                    || site.RequestBody != draft.RequestBody;

                site.Name = rawName;
                site.Url = draft.Url;
                site.CheckMode = draft.CheckMode;
                site.CssSelector = draft.CssSelector;
                site.TrackAsList = draft.TrackAsList;
                site.IntervalMinutes = draft.IntervalMinutes;
                site.IsEnabled = draft.IsEnabled;
                site.HttpMethod = draft.HttpMethod;
                site.CustomHeaders = draft.CustomHeaders;
                site.CustomCookies = draft.CustomCookies;
                site.RequestBody = draft.RequestBody;

                ConfigManager.Save(config);

                if (requestParamsChanged)
                {
                    await StateStore.ResetBaselineAsync(site.Id);
                }
                else
                {
                    await StateStore.UpdateStateAsync(site.Id, s => s.NextCheck = DateTimeOffset.UtcNow);
                }

                savedSiteId = site.Id;
            }
            else
            {
                draft.Name = rawName;
                config.Sites.Add(draft);
                ConfigManager.Save(config);
                await StateStore.ResetBaselineAsync(draft.Id);
                savedSiteId = draft.Id;
            }

            if (Application.Current is App myApp)
            {
                myApp.UpdateTrayStatus();
                if (draft.IsEnabled && myApp.Engine != null)
                {
                    _ = myApp.Engine.CheckSiteByIdAsync(savedSiteId);
                }
            }

            ClearAddSiteForm();
            NavigateTo("Dashboard");
        }

        private void OnAddSiteClearClick(object sender, RoutedEventArgs e)
        {
            bool wasEditing = !string.IsNullOrEmpty(_editingSiteId);
            ClearAddSiteForm();
            if (wasEditing)
            {
                NavigateTo("Dashboard");
            }
        }

        private void ShowAddValidation(string message)
        {
            AddValidationText.Text = message;
            AddValidationText.Visibility = Visibility.Visible;
        }

        private void OnAddModeSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateAddModeHints();

        private void UpdateAddModeHints()
        {
            if (AddModeComboBox == null || AddSelectorTextBox == null || AddTrackAsListCheckBox == null) return;

            switch (AddModeComboBox.SelectedIndex)
            {
                case 1:
                    AddSelectorTextBox.Header = "Optional JSON Path";
                    AddSelectorTextBox.PlaceholderText = "e.g. data.items (leave blank to auto-detect arrays or hash JSON)";
                    AddTrackAsListCheckBox.Visibility = Visibility.Collapsed;
                    break;
                case 2:
                    AddSelectorTextBox.Header = "Optional CSS Selector";
                    AddSelectorTextBox.PlaceholderText = "e.g. #app-main, .product-price (waits for selector when set)";
                    AddTrackAsListCheckBox.Visibility = Visibility.Visible;
                    break;
                default:
                    AddSelectorTextBox.Header = "Optional CSS Selector";
                    AddSelectorTextBox.PlaceholderText = "e.g. #content, .article-body, ul.releases li (leave blank for full page)";
                    AddTrackAsListCheckBox.Visibility = Visibility.Visible;
                    break;
            }
        }

        private void OnAddMethodChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AddBodyTextBox != null && AddMethodComboBox != null)
            {
                AddBodyTextBox.Visibility = AddMethodComboBox.SelectedIndex == 1
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        // ─── Settings (inline form) ──────────────────────────────────────────────

        private async Task LoadSettingsFormAsync()
        {
            _isLoadingSettings = true;
            try
            {
                var config = ConfigManager.Load();

                int totalMinutes = config.Settings.CheckIntervalMinutes;
                if (totalMinutes >= 60 && totalMinutes % 60 == 0)
                {
                    SettingsIntervalBox.Value = totalMinutes / 60;
                    SettingsIntervalUnit.SelectedIndex = 1;
                }
                else
                {
                    SettingsIntervalBox.Value = Math.Max(1, totalMinutes);
                    SettingsIntervalUnit.SelectedIndex = 0;
                }

                SettingsJitterBox.Value = config.Settings.JitterPercent;

                _savedStartupEnabled = await StartupHelper.IsStartupEnabledAsync();
                SettingsStartupCheck.IsChecked = _savedStartupEnabled;
                if (SettingsStartMinimizedCheck != null) SettingsStartMinimizedCheck.IsChecked = config.Settings.StartMinimized;

                _isMonitoringEnabled = config.Settings.IsMonitoringEnabled;
                UpdateMonitoringButtonsState(config.Settings.IsMonitoringEnabled);

                string theme = config.Settings.AppTheme ?? "Default";
                int themeIdx = theme switch
                {
                    "Light" => 1,
                    "Dark" => 2,
                    _ => 0
                };
                if (SettingsThemeComboBox != null) SettingsThemeComboBox.SelectedIndex = themeIdx;

                if (SettingsPlaySoundCheck != null) SettingsPlaySoundCheck.IsChecked = config.Settings.PlaySoundOnUpdate;
                if (SettingsSoundPathTextBox != null) SettingsSoundPathTextBox.Text = config.Settings.CustomSoundPath ?? "";
                if (SettingsLogUnchangedCheck != null) SettingsLogUnchangedCheck.IsChecked = config.Settings.LogUnchangedChecksInHistory;
                if (SettingsAutoPruneCheck != null) SettingsAutoPruneCheck.IsChecked = config.Settings.AutoPruneLogs;
                if (SettingsPruneDaysBox != null) SettingsPruneDaysBox.Value = config.Settings.PruneLogsDays;

                if (SettingsBrowseSoundButton != null) SettingsBrowseSoundButton.IsEnabled = config.Settings.PlaySoundOnUpdate;
                if (SettingsTestSoundButton != null) SettingsTestSoundButton.IsEnabled = config.Settings.PlaySoundOnUpdate && !string.IsNullOrEmpty(config.Settings.CustomSoundPath);
                if (SettingsPruneDaysBox != null) SettingsPruneDaysBox.IsEnabled = config.Settings.AutoPruneLogs;
                if (SettingsPruneNowButton != null) SettingsPruneNowButton.IsEnabled = config.Settings.AutoPruneLogs;

                UpdatePlaywrightBanner(PlaywrightBrowserHost.Instance.CurrentProgress);
                SettingsValidationText.Visibility = Visibility.Collapsed;
            }
            finally
            {
                _isLoadingSettings = false;
            }

            SetSettingsButtonsSaved();
        }

        private bool HasSettingsChanged()
        {
            if (_isLoadingSettings) return false;
            if (SettingsIntervalBox == null || SettingsIntervalUnit == null || SettingsJitterBox == null || SettingsStartupCheck == null || SettingsThemeComboBox == null) return false;
            if (SettingsPlaySoundCheck == null || SettingsSoundPathTextBox == null || SettingsAutoPruneCheck == null || SettingsPruneDaysBox == null) return false;

            var config = ConfigManager.Load();
            var saved = config.Settings;

            double intervalVal = SettingsIntervalBox.Value;
            if (double.IsNaN(intervalVal)) return true;
            int value = (int)intervalVal;
            int currentIntervalMinutes = SettingsIntervalUnit.SelectedIndex == 1 ? value * 60 : value;

            double jitterVal = SettingsJitterBox.Value;
            if (double.IsNaN(jitterVal)) return true;
            int currentJitter = (int)jitterVal;

            bool currentStartup = SettingsStartupCheck.IsChecked == true;
            bool currentStartMinimized = SettingsStartMinimizedCheck?.IsChecked == true;
            bool currentMonitoring = _isMonitoringEnabled;

            string currentTheme = SettingsThemeComboBox.SelectedIndex switch
            {
                1 => "Light",
                2 => "Dark",
                _ => "Default"
            };

            bool currentPlaySound = SettingsPlaySoundCheck.IsChecked == true;
            string currentSoundPath = SettingsSoundPathTextBox.Text ?? "";
            bool currentLogUnchanged = SettingsLogUnchangedCheck?.IsChecked == true;
            bool currentAutoPrune = SettingsAutoPruneCheck.IsChecked == true;

            double pruneDaysVal = SettingsPruneDaysBox.Value;
            if (double.IsNaN(pruneDaysVal)) return true;
            int currentPruneDays = (int)pruneDaysVal;

            return currentIntervalMinutes != saved.CheckIntervalMinutes
                || currentJitter != saved.JitterPercent
                || currentStartup != _savedStartupEnabled
                || currentStartMinimized != saved.StartMinimized
                || currentMonitoring != saved.IsMonitoringEnabled
                || currentTheme != (saved.AppTheme ?? "Default")
                || currentPlaySound != saved.PlaySoundOnUpdate
                || currentSoundPath != (saved.CustomSoundPath ?? "")
                || currentLogUnchanged != saved.LogUnchangedChecksInHistory
                || currentAutoPrune != saved.AutoPruneLogs
                || currentPruneDays != saved.PruneLogsDays;
        }

        private void UpdateSettingsButtonsState()
        {
            if (_isLoadingSettings) return;
            if (SettingsIntervalBox == null || SettingsIntervalUnit == null || SettingsJitterBox == null || SettingsStartupCheck == null || SettingsStartMinimizedCheck == null || SettingsThemeComboBox == null || SettingsSaveButton == null || SettingsDiscardButton == null || SettingsValidationText == null) return;
            if (SettingsPlaySoundCheck == null || SettingsSoundPathTextBox == null || SettingsBrowseSoundButton == null || SettingsTestSoundButton == null || SettingsLogUnchangedCheck == null || SettingsAutoPruneCheck == null || SettingsPruneDaysBox == null || SettingsPruneNowButton == null) return;

            if (HasSettingsChanged())
            {
                SettingsSaveButton.IsEnabled = true;
                SettingsDiscardButton.IsEnabled = true;
                SettingsSaveButton.Content = "Save Settings";
                SettingsSaveButton.Style = Application.Current.Resources["AccentButtonStyle"] as Style;
                SettingsValidationText.Visibility = Visibility.Collapsed;
            }
            else
            {
                SetSettingsButtonsSaved();
            }
        }

        private void SetSettingsButtonsSaved()
        {
            SettingsSaveButton.IsEnabled = false;
            SettingsDiscardButton.IsEnabled = false;
            SettingsSaveButton.Content = "Save Settings";
        }

        private async void OnSettingsSaveClick(object sender, RoutedEventArgs e)
        {
            double intervalVal = SettingsIntervalBox.Value;
            double jitterVal = SettingsJitterBox.Value;
            double pruneDaysVal = SettingsPruneDaysBox.Value;

            if (double.IsNaN(intervalVal) || intervalVal < 1)
            {
                ShowSettingsValidation("Default check interval must be at least 1.");
                return;
            }
            if (double.IsNaN(jitterVal) || jitterVal < 0 || jitterVal > 50)
            {
                ShowSettingsValidation("Jitter percentage must be between 0 and 50.");
                return;
            }
            if (SettingsAutoPruneCheck.IsChecked == true && (double.IsNaN(pruneDaysVal) || pruneDaysVal < 1))
            {
                ShowSettingsValidation("Prune logs days must be at least 1.");
                return;
            }

            int value = (int)intervalVal;
            int totalMinutes = SettingsIntervalUnit.SelectedIndex == 1 ? value * 60 : value;
            int jitter = (int)jitterVal;
            bool runAtStart = SettingsStartupCheck.IsChecked == true;
            bool startMinimized = SettingsStartMinimizedCheck?.IsChecked == true;
            bool enableCheck = _isMonitoringEnabled;

            string selectedTheme = SettingsThemeComboBox.SelectedIndex switch
            {
                1 => "Light",
                2 => "Dark",
                _ => "Default"
            };

            var config = ConfigManager.Load();
            config.Settings.CheckIntervalMinutes = totalMinutes;
            config.Settings.JitterPercent = jitter;
            config.Settings.RunAtStartup = runAtStart;
            config.Settings.StartMinimized = startMinimized;
            config.Settings.IsMonitoringEnabled = enableCheck;
            config.Settings.AppTheme = selectedTheme;
            config.Settings.PlaySoundOnUpdate = SettingsPlaySoundCheck.IsChecked == true;
            config.Settings.CustomSoundPath = SettingsSoundPathTextBox.Text ?? "";
            config.Settings.LogUnchangedChecksInHistory = SettingsLogUnchangedCheck?.IsChecked == true;
            config.Settings.AutoPruneLogs = SettingsAutoPruneCheck.IsChecked == true;
            config.Settings.PruneLogsDays = (int)pruneDaysVal;

            ConfigManager.Save(config);
            ApplyTheme(selectedTheme);
            UpdateTitlebarStatus(enableCheck);

            if (Application.Current is App myApp)
            {
                myApp.Engine?.TriggerEvaluation();
                myApp.UpdateTrayStatus();
            }

            var (startupOk, startupError) = await StartupHelper.SetStartupAsync(runAtStart);
            if (!startupOk && !string.IsNullOrEmpty(startupError))
            {
                ShowSettingsValidation(startupError);
            }
            else
            {
                _savedStartupEnabled = runAtStart;
                SettingsValidationText.Visibility = Visibility.Collapsed;
            }

            var donePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            donePanel.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 13 });
            donePanel.Children.Add(new TextBlock { Text = "Done", VerticalAlignment = VerticalAlignment.Center });
            SettingsSaveButton.Content = donePanel;
            SettingsSaveButton.IsEnabled = false;
            SettingsDiscardButton.IsEnabled = false;
        }

        private void OnSettingsDiscardClick(object sender, RoutedEventArgs e)
        {
            _ = LoadSettingsFormAsync();
        }

        private async void OnExportConfigClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var includeSecretsCheck = new CheckBox
                {
                    Content = "Include custom request headers, cookies, and POST bodies (may contain API tokens)",
                    IsChecked = false
                };

                var exportPrompt = new ContentDialog
                {
                    Title = "Export Configuration",
                    Content = new StackPanel
                    {
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "Choose whether to include sensitive request headers/cookies in the backup file.",
                                TextWrapping = TextWrapping.Wrap
                            },
                            includeSecretsCheck
                        }
                    },
                    PrimaryButtonText = "Choose File...",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.Content.XamlRoot
                };

                if (await exportPrompt.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                bool includeSecrets = includeSecretsCheck.IsChecked == true;

                var savePicker = new Windows.Storage.Pickers.FileSavePicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(savePicker, hwnd);

                savePicker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
                savePicker.FileTypeChoices.Add("JSON Files", new List<string> { ".json" });
                savePicker.SuggestedFileName = "notifier_config_backup.json";

                var file = await savePicker.PickSaveFileAsync();
                if (file != null)
                {
                    var config = ConfigManager.Load();
                    var exportModel = new ConfigData
                    {
                        Settings = config.Settings,
                        Sites = config.Sites.Select(s => s.CloneForExport(includeSecrets)).ToList()
                    };

                    var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
                    string json = System.Text.Json.JsonSerializer.Serialize(exportModel, options);

                    await Windows.Storage.FileIO.WriteTextAsync(file, json);

                    SettingsValidationText.Text = includeSecrets
                        ? "Configuration exported (including headers/cookies)."
                        : "Configuration exported (custom headers/cookies omitted for safety).";
                    SettingsValidationText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
                    SettingsValidationText.Visibility = Visibility.Visible;

                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(4000);
                        DispatcherQueue.TryEnqueue(() => SettingsValidationText.Visibility = Visibility.Collapsed);
                    });
                }
            }
            catch (Exception ex)
            {
                ShowSettingsValidation($"Failed to export: {ex.Message}");
            }
        }

        private async void OnImportConfigClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var openPicker = new Windows.Storage.Pickers.FileOpenPicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(openPicker, hwnd);

                openPicker.ViewMode = Windows.Storage.Pickers.PickerViewMode.List;
                openPicker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
                openPicker.FileTypeFilter.Add(".json");

                var file = await openPicker.PickSingleFileAsync();
                if (file != null)
                {
                    string json = await Windows.Storage.FileIO.ReadTextAsync(file);
                    var importedData = System.Text.Json.JsonSerializer.Deserialize<ConfigData>(json);
                    if (importedData == null || importedData.Sites == null || importedData.Settings == null)
                    {
                        ShowSettingsValidation("Invalid configuration file format.");
                        return;
                    }

                    var confirmDialog = new ContentDialog
                    {
                        Title = "Import Configuration",
                        Content = $"This will merge {importedData.Sites.Count} imported site(s) and overwrite your current settings. Do you want to proceed?",
                        PrimaryButtonText = "Import & Merge",
                        CloseButtonText = "Cancel",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = this.Content.XamlRoot
                    };

                    if (await confirmDialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        var config = ConfigManager.Load();
                        var newlyAddedIds = new List<string>();
                        foreach (var importedSite in importedData.Sites)
                        {
                            if (!config.Sites.Exists(s => s.Id == importedSite.Id || s.Url.Equals(importedSite.Url, StringComparison.OrdinalIgnoreCase)))
                            {
                                config.Sites.Add(importedSite);
                                newlyAddedIds.Add(importedSite.Id);
                            }
                        }

                        config.Settings = importedData.Settings;
                        ConfigManager.Save(config);
                        ConfigManager.InvalidateCache();
                        ConfigManager.Load(); // Run migration if importing an older backup

                        foreach (string id in newlyAddedIds)
                        {
                            await StateStore.ResetBaselineAsync(id);
                        }

                        await StartupHelper.SetStartupAsync(config.Settings.RunAtStartup);
                        await LoadSettingsFormAsync();
                        LoadSites();
                        UpdateTitlebarStatus(config.Settings.IsMonitoringEnabled);

                        if (Application.Current is App myApp)
                        {
                            myApp.Engine?.TriggerEvaluation();
                            myApp.UpdateTrayStatus();
                        }

                        SettingsValidationText.Text = $"Import complete! Merged {newlyAddedIds.Count} site(s) and updated settings.";
                        SettingsValidationText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
                        SettingsValidationText.Visibility = Visibility.Visible;
                    }
                }
            }
            catch (Exception ex)
            {
                ShowSettingsValidation($"Failed to import: {ex.Message}");
            }
        }

        private void OnSettingsRestoreClick(object sender, RoutedEventArgs e)
        {
            _isLoadingSettings = true;
            try
            {
                SettingsIntervalBox.Value = DefaultIntervalMinutes;
                SettingsIntervalUnit.SelectedIndex = 0;
                SettingsJitterBox.Value = DefaultJitterPercent;
                SettingsStartupCheck.IsChecked = DefaultRunAtStartup;
                if (SettingsStartMinimizedCheck != null) SettingsStartMinimizedCheck.IsChecked = DefaultStartMinimized;
                UpdateMonitoringButtonsState(DefaultMonitoringEnabled);
                if (SettingsThemeComboBox != null) SettingsThemeComboBox.SelectedIndex = 0;

                if (SettingsPlaySoundCheck != null) SettingsPlaySoundCheck.IsChecked = false;
                if (SettingsSoundPathTextBox != null) SettingsSoundPathTextBox.Text = "";
                if (SettingsLogUnchangedCheck != null) SettingsLogUnchangedCheck.IsChecked = false;
                if (SettingsAutoPruneCheck != null) SettingsAutoPruneCheck.IsChecked = false;
                if (SettingsPruneDaysBox != null) SettingsPruneDaysBox.Value = 30;

                SettingsValidationText.Visibility = Visibility.Collapsed;
            }
            finally
            {
                _isLoadingSettings = false;
            }

            UpdateSettingsButtonsState();
        }

        private void OnSettingsEnableClick(object sender, RoutedEventArgs e)
        {
            UpdateMonitoringButtonsState(true);
            UpdateSettingsButtonsState();
        }

        private void OnSettingsDisableClick(object sender, RoutedEventArgs e)
        {
            UpdateMonitoringButtonsState(false);
            UpdateSettingsButtonsState();
        }

        private void OnSettingsIntervalBoxChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateSettingsButtonsState();
        private void OnSettingsIntervalUnitChanged(object sender, SelectionChangedEventArgs e) => UpdateSettingsButtonsState();
        private void OnSettingsJitterBoxChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateSettingsButtonsState();
        private void OnSettingsStartupCheckChanged(object sender, RoutedEventArgs e) => UpdateSettingsButtonsState();
        private void OnSettingsStartMinimizedCheckChanged(object sender, RoutedEventArgs e) => UpdateSettingsButtonsState();
        private void OnSettingsLogUnchangedCheckChanged(object sender, RoutedEventArgs e) => UpdateSettingsButtonsState();
        private void OnSettingsThemeChanged(object sender, SelectionChangedEventArgs e) => UpdateSettingsButtonsState();

        private void UpdateTitlebarStatus(bool enabled)
        {
            if (TitlebarStatusText != null)
            {
                TitlebarStatusText.Text = enabled ? "Active" : "Disabled";
            }
        }

        private void UpdateMonitoringButtonsState(bool enabled)
        {
            _isMonitoringEnabled = enabled;
            if (SettingsEnableButton == null || SettingsDisableButton == null) return;

            var accentStyle = Application.Current.Resources["AccentButtonStyle"] as Style;
            var defaultStyle = Application.Current.Resources["DefaultButtonStyle"] as Style;

            SettingsEnableButton.Style = enabled ? accentStyle : defaultStyle;
            SettingsDisableButton.Style = enabled ? defaultStyle : accentStyle;
        }

        private void ShowSettingsValidation(string message)
        {
            SettingsValidationText.Text = message;
            SettingsValidationText.Visibility = Visibility.Visible;
            SettingsValidationText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 220, 38, 38));
        }

        // ─── Help: Copy command ──────────────────────────────────────────────────

        private void OnCopyCommandClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string text)
            {
                try
                {
                    var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    dataPackage.SetText(text);
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);

                    var oldContent = button.Content;
                    var checkPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                    checkPanel.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 12 });
                    checkPanel.Children.Add(new TextBlock { Text = "Copied", FontSize = 12 });
                    button.Content = checkPanel;

                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(2000);
                        DispatcherQueue.TryEnqueue(() => button.Content = oldContent);
                    });
                }
                catch { }
            }
        }

        // ─── Logs & Rolling Log Viewer ───────────────────────────────────────────

        public void LoadLogs()
        {
            if (LogsListView == null || EmptyLogsTextBlock == null) return;

            var logs = LogManager.LoadLogs();
            int filterIdx = LogsFilterComboBox?.SelectedIndex ?? 0;

            var filtered = filterIdx switch
            {
                1 => logs.Where(l => l.Status == "Changed").ToList(),
                2 => logs.Where(l => l.Status == "Error").ToList(),
                3 => logs.Where(l => l.Status == "Success").ToList(),
                _ => logs
            };

            LogsListView.ItemsSource = filtered;
            EmptyLogsTextBlock.Text = logs.Count == 0
                ? "No checks have run yet."
                : "No log entries match the selected filter.";
            EmptyLogsTextBlock.Visibility = filtered.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void OnLogsFilterSelectionChanged(object sender, SelectionChangedEventArgs e) => LoadLogs();

        private void OnShowHistoryLogsTabClick(object sender, RoutedEventArgs e)
        {
            if (HistoryLogsContainer == null || RollingLogContainer == null) return;
            HistoryLogsContainer.Visibility = Visibility.Visible;
            RollingLogContainer.Visibility = Visibility.Collapsed;
            if (LogsFilterComboBox != null) LogsFilterComboBox.Visibility = Visibility.Visible;

            var accent = Application.Current.Resources["AccentButtonStyle"] as Style;
            var def = Application.Current.Resources["DefaultButtonStyle"] as Style;
            HistoryViewButton.Style = accent;
            RollingLogViewButton.Style = def;
            LoadLogs();
        }

        private void OnShowRollingLogTabClick(object sender, RoutedEventArgs e)
        {
            if (HistoryLogsContainer == null || RollingLogContainer == null) return;
            HistoryLogsContainer.Visibility = Visibility.Collapsed;
            RollingLogContainer.Visibility = Visibility.Visible;
            if (LogsFilterComboBox != null) LogsFilterComboBox.Visibility = Visibility.Collapsed;

            var accent = Application.Current.Resources["AccentButtonStyle"] as Style;
            var def = Application.Current.Resources["DefaultButtonStyle"] as Style;
            HistoryViewButton.Style = def;
            RollingLogViewButton.Style = accent;
            _ = RefreshRollingLogAsync();
        }

        private void OnRefreshRollingLogClick(object sender, RoutedEventArgs e)
        {
            _ = RefreshRollingLogAsync();
        }

        private async Task RefreshRollingLogAsync()
        {
            try
            {
                if (RollingLogPathText != null)
                {
                    RollingLogPathText.Text = $"Active log: {RollingFileLogger.CurrentLogFilePath}";
                }
                var lines = await RollingFileLogger.ReadRecentLinesAsync(250);
                if (RollingLogContentText != null)
                {
                    RollingLogContentText.Text = lines.Count == 0
                        ? "(No diagnostic log entries recorded yet.)"
                        : string.Join(Environment.NewLine, lines);
                }
            }
            catch (Exception ex)
            {
                if (RollingLogContentText != null)
                {
                    RollingLogContentText.Text = $"Failed to read log file: {ex.Message}";
                }
            }
        }

        private void OnOpenLogClick(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(RollingFileLogger.LogsFolderPath);
                string target = File.Exists(RollingFileLogger.CurrentLogFilePath)
                    ? RollingFileLogger.CurrentLogFilePath
                    : RollingFileLogger.LogsFolderPath;

                Process.Start(new ProcessStartInfo
                {
                    FileName = target,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("MainWindow", "Failed to open rolling log file.", ex);
                ShowLogsStatus($"Failed to open log file: {ex.Message}", isError: true);
            }
        }

        private async void OnClearLogsClick(object sender, RoutedEventArgs e)
        {
            if (this.Content == null || this.Content.XamlRoot == null)
            {
                LogManager.ClearLogs();
                LoadLogs();
                return;
            }

            var confirmDialog = new ContentDialog
            {
                Title = "Clear History Logs",
                Content = "Are you sure you want to permanently delete all check history logs? (Rolling diagnostic log files are kept separately.)",
                PrimaryButtonText = "Clear All",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.Content.XamlRoot
            };

            if (await confirmDialog.ShowAsync() == ContentDialogResult.Primary)
            {
                LogManager.ClearLogs();
                LoadLogs();

                ShowLogsStatus("All check history logs have been cleared.", isError: false);

                SettingsValidationText.Text = "All history logs have been cleared.";
                SettingsValidationText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
                SettingsValidationText.Visibility = Visibility.Visible;

                _ = Task.Run(async () =>
                {
                    await Task.Delay(4000);
                    DispatcherQueue.TryEnqueue(() => SettingsValidationText.Visibility = Visibility.Collapsed);
                });
            }
        }

        private void ShowLogsStatus(string message, bool isError)
        {
            if (LogsStatusText == null) return;
            LogsStatusText.Text = message;
            LogsStatusText.Foreground = new SolidColorBrush(isError
                ? Microsoft.UI.ColorHelper.FromArgb(255, 220, 38, 38)
                : Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
            LogsStatusText.Visibility = Visibility.Visible;

            _ = Task.Run(async () =>
            {
                await Task.Delay(4000);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (LogsStatusText != null) LogsStatusText.Visibility = Visibility.Collapsed;
                });
            });
        }

        // ─── Custom Sound & Log Pruning Event Handlers ───────────────────────────

        private void OnSettingsPlaySoundCheckChanged(object sender, RoutedEventArgs e)
        {
            if (SettingsPlaySoundCheck == null || SettingsBrowseSoundButton == null || SettingsTestSoundButton == null || SettingsSoundPathTextBox == null) return;

            bool isChecked = SettingsPlaySoundCheck.IsChecked == true;
            SettingsBrowseSoundButton.IsEnabled = isChecked;
            SettingsTestSoundButton.IsEnabled = isChecked && !string.IsNullOrEmpty(SettingsSoundPathTextBox.Text);
            UpdateSettingsButtonsState();
        }

        private void OnSettingsAutoPruneCheckChanged(object sender, RoutedEventArgs e)
        {
            if (SettingsAutoPruneCheck == null || SettingsPruneDaysBox == null || SettingsPruneNowButton == null) return;

            bool isChecked = SettingsAutoPruneCheck.IsChecked == true;
            SettingsPruneDaysBox.IsEnabled = isChecked;
            SettingsPruneNowButton.IsEnabled = isChecked;
            UpdateSettingsButtonsState();
        }

        private void OnSettingsPruneDaysBoxChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateSettingsButtonsState();

        private async void OnBrowseSoundClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var openPicker = new Windows.Storage.Pickers.FileOpenPicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WinRT.Interop.InitializeWithWindow.Initialize(openPicker, hwnd);

                openPicker.ViewMode = Windows.Storage.Pickers.PickerViewMode.List;
                openPicker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary;
                openPicker.FileTypeFilter.Add(".mp3");
                openPicker.FileTypeFilter.Add(".wav");

                var file = await openPicker.PickSingleFileAsync();
                if (file != null)
                {
                    SettingsSoundPathTextBox.Text = file.Path;
                    if (SettingsTestSoundButton != null) SettingsTestSoundButton.IsEnabled = true;
                    UpdateSettingsButtonsState();
                }
            }
            catch (Exception ex)
            {
                ShowSettingsValidation($"Failed to select sound file: {ex.Message}");
            }
        }

        private void OnTestSoundClick(object sender, RoutedEventArgs e)
        {
            if (SettingsSoundPathTextBox == null || string.IsNullOrEmpty(SettingsSoundPathTextBox.Text)) return;
            NotificationService.PlaySound(SettingsSoundPathTextBox.Text);
        }

        private void OnPruneLogsNowClick(object sender, RoutedEventArgs e)
        {
            if (SettingsPruneDaysBox == null) return;

            double pruneDaysVal = SettingsPruneDaysBox.Value;
            if (double.IsNaN(pruneDaysVal) || pruneDaysVal < 1)
            {
                ShowSettingsValidation("Prune logs days must be at least 1.");
                return;
            }

            int days = (int)pruneDaysVal;
            int removedCount = LogManager.PruneLogs(days);
            LoadLogs();

            SettingsValidationText.Text = $"Pruned {removedCount} history log record(s) older than {days} day(s).";
            SettingsValidationText.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
            SettingsValidationText.Visibility = Visibility.Visible;

            _ = Task.Run(async () =>
            {
                await Task.Delay(4000);
                DispatcherQueue.TryEnqueue(() => SettingsValidationText.Visibility = Visibility.Collapsed);
            });
        }

        private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
        {
            SettingsCheckUpdatesButton.IsEnabled = false;
            SettingsUpdateStatusText.Text = "Checking for updates...";
            SettingsUpdateProgressRing.IsActive = true;
            SettingsUpdateProgressBar.Visibility = Visibility.Collapsed;

            try
            {
                var releaseInfo = await UpdateManager.GetLatestReleaseAsync();
                SettingsUpdateProgressRing.IsActive = false;

                if (releaseInfo == null)
                {
                    SettingsUpdateStatusText.Text = "Failed to check for updates. Please try again.";
                    SettingsCheckUpdatesButton.IsEnabled = true;
                    return;
                }

                var currentVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
                var latestVersionStr = releaseInfo.TagName.TrimStart('v', 'V');
                var latestVersion = new Version(latestVersionStr);

                if (latestVersion <= currentVersion)
                {
                    SettingsUpdateStatusText.Text = "Your version is up to date.";
                    SettingsCheckUpdatesButton.IsEnabled = true;
                    return;
                }

                SettingsUpdateStatusText.Text = $"Version {latestVersionStr} is available.";

                ReleaseAsset? msixAsset = null;
                ReleaseAsset? cerAsset = null;

                foreach (var asset in releaseInfo.Assets)
                {
                    if (asset.Name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)) msixAsset = asset;
                    else if (asset.Name.EndsWith(".cer", StringComparison.OrdinalIgnoreCase)) cerAsset = asset;
                }

                if (msixAsset == null || cerAsset == null)
                {
                    SettingsUpdateStatusText.Text = "Release assets are missing. Cannot update.";
                    SettingsCheckUpdatesButton.IsEnabled = true;
                    return;
                }

                var updateDialog = new ContentDialog
                {
                    Title = "Update Available",
                    Content = $"A new version (v{latestVersionStr}) is available. Would you like to download and install it now?",
                    PrimaryButtonText = "Download & Install",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.Content.XamlRoot
                };

                if (await updateDialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    SettingsCheckUpdatesButton.IsEnabled = true;
                    return;
                }

                SettingsUpdateStatusText.Text = "Downloading update...";
                SettingsUpdateProgressBar.Visibility = Visibility.Visible;
                SettingsUpdateProgressBar.Value = 0;

                string tempFolder = Path.Combine(Path.GetTempPath(), "SiteNotifierUpdate");
                if (Directory.Exists(tempFolder))
                {
                    try { Directory.Delete(tempFolder, true); } catch { }
                }
                Directory.CreateDirectory(tempFolder);

                string msixPath = Path.Combine(tempFolder, "SiteUpdateNotifier.msix");
                string cerPath = Path.Combine(tempFolder, "NotifierPublisher.cer");

                using var cts = new CancellationTokenSource();

                await UpdateManager.DownloadFileWithProgressAsync(cerAsset.BrowserDownloadUrl, cerPath, new Progress<double>(_ => { }), cts.Token);
                var msixProgress = new Progress<double>(p => DispatcherQueue.TryEnqueue(() => SettingsUpdateProgressBar.Value = p));
                await UpdateManager.DownloadFileWithProgressAsync(msixAsset.BrowserDownloadUrl, msixPath, msixProgress, cts.Token);

                SettingsUpdateStatusText.Text = "Downloads complete. Installing certificate...";
                SettingsUpdateProgressBar.Visibility = Visibility.Collapsed;

                var installDialog = new ContentDialog
                {
                    Title = "Install Certificate & Update",
                    Content = "The update files have been successfully downloaded. To install the self-signed app, we need to import its certificate into your machine's local store.\n\nClick 'Install' to trigger the UAC prompt, install the certificate, and update the app automatically.",
                    PrimaryButtonText = "Install",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.Content.XamlRoot
                };

                if (await installDialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    SettingsUpdateStatusText.Text = "Installing certificate and shutting down to update...";
                    UpdateManager.TriggerUpdateInstallation(cerPath, msixPath);
                    if (Application.Current is App myApp)
                    {
                        await myApp.ExitAppAsync();
                    }
                }
                else
                {
                    SettingsUpdateStatusText.Text = "Update canceled.";
                    SettingsCheckUpdatesButton.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                SettingsUpdateStatusText.Text = $"Error: {ex.Message}";
                SettingsUpdateProgressBar.Visibility = Visibility.Collapsed;
                SettingsCheckUpdatesButton.IsEnabled = true;
            }
        }
    }
}
