namespace Notifier.Models
{
    public class AppSettings
    {
        public int CheckIntervalMinutes { get; set; } = 2;
        public int JitterPercent { get; set; } = 20;
        public int MaxConcurrency { get; set; } = 3;
        public bool RunAtStartup { get; set; } = false;
        public bool StartMinimized { get; set; } = false;
        public bool IsMonitoringEnabled { get; set; } = true;
        public string AppTheme { get; set; } = "Default";
        public bool PlaySoundOnUpdate { get; set; } = false;
        public string CustomSoundPath { get; set; } = "";
        public bool AutoPruneLogs { get; set; } = false;
        public int PruneLogsDays { get; set; } = 30;
        public bool LogUnchangedChecksInHistory { get; set; } = false;

        public AppSettings Clone() => new()
        {
            CheckIntervalMinutes = CheckIntervalMinutes,
            JitterPercent = JitterPercent,
            MaxConcurrency = MaxConcurrency,
            RunAtStartup = RunAtStartup,
            StartMinimized = StartMinimized,
            IsMonitoringEnabled = IsMonitoringEnabled,
            AppTheme = AppTheme,
            PlaySoundOnUpdate = PlaySoundOnUpdate,
            CustomSoundPath = CustomSoundPath,
            AutoPruneLogs = AutoPruneLogs,
            PruneLogsDays = PruneLogsDays,
            LogUnchangedChecksInHistory = LogUnchangedChecksInHistory
        };
    }
}
