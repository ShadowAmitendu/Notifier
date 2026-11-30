using System;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Notifier.Services
{
    public static class StartupHelper
    {
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "SiteNotifier";
        private const string PackagedTaskId = "SiteNotifierStartupTask";

        private static bool IsPackaged()
        {
            try
            {
                return Windows.ApplicationModel.Package.Current.Id != null;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<bool> IsStartupEnabledAsync()
        {
            if (IsPackaged())
            {
                try
                {
                    var task = await Windows.ApplicationModel.StartupTask.GetAsync(PackagedTaskId).AsTask().ConfigureAwait(false);
                    return task.State == Windows.ApplicationModel.StartupTaskState.Enabled ||
                           task.State == Windows.ApplicationModel.StartupTaskState.EnabledByPolicy;
                }
                catch
                {
                    return false;
                }
            }

            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
                return key?.GetValue(AppName) != null;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<(bool Success, string? ErrorMessage)> SetStartupAsync(bool enable)
        {
            if (IsPackaged())
            {
                try
                {
                    var task = await Windows.ApplicationModel.StartupTask.GetAsync(PackagedTaskId).AsTask().ConfigureAwait(false);
                    if (enable)
                    {
                        var state = await task.RequestEnableAsync().AsTask().ConfigureAwait(false);
                        if (state == Windows.ApplicationModel.StartupTaskState.DisabledByUser)
                        {
                            return (false, "Startup has been disabled in Task Manager. Please enable it under Startup Apps in Windows Settings.");
                        }
                    }
                    else
                    {
                        task.Disable();
                    }
                    return (true, null);
                }
                catch (Exception ex)
                {
                    RollingFileLogger.Error("StartupHelper", "Failed to configure packaged startup task.", ex);
                    return (false, $"Failed to configure startup task: {ex.Message}");
                }
            }

            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                if (key == null)
                {
                    return (false, "Could not open Windows Run registry key.");
                }

                if (enable)
                {
                    string? executablePath = Environment.ProcessPath;
                    if (string.IsNullOrWhiteSpace(executablePath))
                    {
                        return (false, "Could not resolve executable path for startup registration.");
                    }
                    key.SetValue(AppName, $"\"{executablePath}\" --minimized");
                }
                else
                {
                    key.DeleteValue(AppName, throwOnMissingValue: false);
                }

                return (true, null);
            }
            catch (Exception ex)
            {
                RollingFileLogger.Error("StartupHelper", "Failed to configure startup registry key.", ex);
                return (false, $"Failed to configure startup registry: {ex.Message}");
            }
        }
    }
}
