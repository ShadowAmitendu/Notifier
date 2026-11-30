using System;
using System.Diagnostics;
using System.Windows.Forms;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Notifier.Models;

namespace Notifier.Services
{
    public sealed class NotificationService
    {
        private readonly NotifyIcon _notifyIcon;
        private readonly Action? _showMainWindowAction;
        private bool _registered;

        private static readonly object _soundLock = new();
        private static Windows.Media.Playback.MediaPlayer? _mediaPlayer;

        public NotificationService(NotifyIcon notifyIcon, Action? showMainWindowAction = null)
        {
            _notifyIcon = notifyIcon;
            _showMainWindowAction = showMainWindowAction;
        }

        public void Initialize()
        {
            if (_registered) return;

            try
            {
                AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
                AppNotificationManager.Default.Register();
                _registered = true;
                RollingFileLogger.Info("Notifications", "AppNotificationManager registered.");
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Notifications", "AppNotificationManager registration failed; balloon fallback active.", ex);
            }
        }

        public void HandleActivation(AppNotificationActivatedEventArgs args)
        {
            try
            {
                if (args.Arguments != null &&
                    args.Arguments.TryGetValue("url", out string? url) &&
                    !string.IsNullOrWhiteSpace(url))
                {
                    OpenUrlInDefaultBrowser(url);
                    return;
                }

                _showMainWindowAction?.Invoke();
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Notifications", "Error handling toast activation.", ex);
            }
        }

        public void ShowUpdate(SiteEntry site, string summary, string? openUrl = null)
        {
            string targetUrl = !string.IsNullOrWhiteSpace(openUrl) ? openUrl : site.Url;
            string body = string.IsNullOrWhiteSpace(summary) ? "Changes detected on page." : summary;

            try
            {
                var builder = new AppNotificationBuilder()
                    .AddArgument("action", "open")
                    .AddArgument("url", targetUrl)
                    .AddText($"{site.Name} updated")
                    .AddText(Truncate(body, 220))
                    .AddButton(new AppNotificationButton("Open site")
                        .AddArgument("action", "open")
                        .AddArgument("url", targetUrl));

                AppNotificationManager.Default.Show(builder.BuildNotification());
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Notifications", "AppNotificationManager.Show failed; falling back to tray balloon.", ex);
                _notifyIcon.ShowBalloonTip(
                    5000,
                    $"{site.Name} updated",
                    Truncate(body, 200),
                    ToolTipIcon.Info);
            }
        }

        public void ShowInfoBalloon(string title, string message)
        {
            _notifyIcon.ShowBalloonTip(3500, title, message, ToolTipIcon.Info);
        }

        private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        {
            HandleActivation(args);
        }

        public static void OpenUrlInDefaultBrowser(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                RollingFileLogger.Warn("Notifications", "Blocked toast activation with non-HTTP(S) URI.");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uri.ToString(),
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("Notifications", "Failed to open site URL in default browser.", ex);
            }
        }

        public static void PlaySound(string filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !System.IO.File.Exists(filePath)) return;

            lock (_soundLock)
            {
                try
                {
                    _mediaPlayer ??= new Windows.Media.Playback.MediaPlayer();
                    _mediaPlayer.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(filePath));
                    _mediaPlayer.Play();
                }
                catch (Exception ex)
                {
                    RollingFileLogger.Error("Notifications", "Failed to play notification sound.", ex);
                }
            }
        }

        public static void DisposeSoundPlayer()
        {
            lock (_soundLock)
            {
                try
                {
                    _mediaPlayer?.Dispose();
                }
                catch { }
                finally
                {
                    _mediaPlayer = null;
                }
            }
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen) return text;
            return text[..(maxLen - 3)] + "...";
        }
    }
}
