using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Notifier.Models
{
    public enum CheckMode
    {
        Static,
        Api,
        Rendered
    }

    // Legacy enum retained solely for smooth deserialization/migration of v1.x config files.
    public enum DiffMode
    {
        FullPage,
        CssSelector,
        DomDiff,
        Both
    }

    public class SiteEntry : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public CheckMode CheckMode { get; set; } = CheckMode.Static;

        public string CssSelector { get; set; } = string.Empty;
        public bool TrackAsList { get; set; } = false;
        public int IntervalMinutes { get; set; } = 2;
        public bool IsEnabled { get; set; } = true;

        // Advanced optional request options (never written to logs)
        public string HttpMethod { get; set; } = "GET";
        public string CustomHeaders { get; set; } = string.Empty;
        public string CustomCookies { get; set; } = string.Empty;
        public string RequestBody { get; set; } = string.Empty;

        // Legacy fields preserved for one-time migration from v1.x config.json
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DiffMode? Mode { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Selector { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? UseCustomInterval { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? CustomIntervalMinutes { get; set; }

        // Legacy runtime fields migrated to SiteState / site_state.json
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LastContentHash { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LastContent { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PreviousContent { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LastStatus { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LastStatusMessage { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? LastChecked { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public DateTime? NextCheck { get; set; }

        // In-memory hydrated state from StateStore (not persisted in config.json)
        [JsonIgnore]
        public SiteState RuntimeState { get; set; } = new();

        public void HydrateState(SiteState state)
        {
            RuntimeState = state;
            RuntimeState.SiteId = Id;
        }

        public void UpdateInPlaceFrom(SiteEntry source)
        {
            Name = source.Name;
            Url = source.Url;
            CheckMode = source.CheckMode;
            CssSelector = source.CssSelector;
            TrackAsList = source.TrackAsList;
            IntervalMinutes = source.IntervalMinutes;
            IsEnabled = source.IsEnabled;
            HttpMethod = source.HttpMethod;
            CustomHeaders = source.CustomHeaders;
            CustomCookies = source.CustomCookies;
            RequestBody = source.RequestBody;
            RuntimeState = source.RuntimeState;
            RuntimeState.SiteId = Id;

            NotifyAllDisplayProperties();
        }

        public void UpdateStateInPlace(SiteState state)
        {
            RuntimeState = state;
            RuntimeState.SiteId = Id;
            NotifyAllDisplayProperties();
        }

        public void NotifyAllDisplayProperties()
        {
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Url));
            OnPropertyChanged(nameof(IsEnabled));
            OnPropertyChanged(nameof(EffectiveStatus));
            OnPropertyChanged(nameof(EffectiveLastChecked));
            OnPropertyChanged(nameof(EffectiveLastChanged));
            OnPropertyChanged(nameof(EffectiveNextCheck));
            OnPropertyChanged(nameof(EffectiveLastError));
            OnPropertyChanged(nameof(EffectiveLastStatusMessage));
            OnPropertyChanged(nameof(DisplayMode));
            OnPropertyChanged(nameof(DisplayLastChecked));
            OnPropertyChanged(nameof(DisplayLastChanged));
            OnPropertyChanged(nameof(DisplayLastError));
            OnPropertyChanged(nameof(DisplayInterval));
            OnPropertyChanged(nameof(DisplayMetadataLine));
            OnPropertyChanged(nameof(StatusColor));
            OnPropertyChanged(nameof(StatusGlyph));
            OnPropertyChanged(nameof(HasChangesToView));
            OnPropertyChanged(nameof(ViewDiffButtonVisibility));
            OnPropertyChanged(nameof(StatusMessageVisibility));
            OnPropertyChanged(nameof(LastErrorVisibility));
            OnPropertyChanged(nameof(PauseResumeGlyph));
            OnPropertyChanged(nameof(PauseResumeTooltip));
            OnPropertyChanged(nameof(CardOpacity));
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        [JsonIgnore]
        public string EffectiveStatus => string.IsNullOrEmpty(RuntimeState.LastStatus) ? "Pending" : RuntimeState.LastStatus;

        [JsonIgnore]
        public DateTimeOffset? EffectiveLastChecked => RuntimeState.LastChecked;

        [JsonIgnore]
        public DateTimeOffset? EffectiveLastChanged => RuntimeState.LastChanged;

        [JsonIgnore]
        public DateTimeOffset? EffectiveNextCheck => RuntimeState.NextCheck;

        [JsonIgnore]
        public string EffectiveLastError => RuntimeState.LastError;

        [JsonIgnore]
        public string EffectiveLastStatusMessage => RuntimeState.LastStatusMessage;

        [JsonIgnore]
        public string EffectiveLastContent => RuntimeState.LastContent;

        [JsonIgnore]
        public string EffectivePreviousContent => RuntimeState.PreviousContent;

        [JsonIgnore]
        public string DisplayMode
        {
            get
            {
                string modeLabel = CheckMode switch
                {
                    CheckMode.Api => "API (JSON)",
                    CheckMode.Rendered => "Rendered (Chromium)",
                    _ => "Static (HTTP)"
                };

                if (!string.IsNullOrWhiteSpace(CssSelector))
                {
                    return $"{modeLabel} ({CssSelector})";
                }
                return modeLabel;
            }
        }

        [JsonIgnore]
        public string DisplayLastChecked => RuntimeState.LastChecked.HasValue
            ? $"Checked: {RuntimeState.LastChecked.Value.ToLocalTime():g}"
            : "Checked: Never";

        [JsonIgnore]
        public string DisplayLastChanged => RuntimeState.LastChanged.HasValue
            ? $"Changed: {RuntimeState.LastChanged.Value.ToLocalTime():g}"
            : "Changed: Never";

        [JsonIgnore]
        public string DisplayLastError => string.IsNullOrWhiteSpace(RuntimeState.LastError)
            ? string.Empty
            : $"Last error: {RuntimeState.LastError}";

        [JsonIgnore]
        public string DisplayInterval
        {
            get
            {
                int mins = Math.Max(1, IntervalMinutes);
                return mins >= 60 && mins % 60 == 0
                    ? $"Every {mins / 60}h"
                    : $"Every {mins}m";
            }
        }

        [JsonIgnore]
        public string DisplayMetadataLine =>
            $"{DisplayLastChecked}  •  {DisplayLastChanged}  •  {DisplayMode}  •  {DisplayInterval}{(IsEnabled ? string.Empty : "  •  Paused")}";

        [JsonIgnore]
        public string StatusColor => !IsEnabled
            ? "#64748B"
            : EffectiveStatus switch
            {
                "Changed" => "#EF4444", // Red-500
                "Error" => "#F59E0B",   // Amber-500
                "Success" => "#10B981", // Green-500
                _ => "#94A6B8"          // Slate-400 (Pending)
            };

        [JsonIgnore]
        public string StatusGlyph => !IsEnabled
            ? "\uE769" // Pause
            : EffectiveStatus switch
            {
                "Changed" => "\uE783", // Warning
                "Error" => "\uE7BA",   // Alert / Error Info
                "Success" => "\uE73E", // Checkmark
                _ => "\uE712"          // Info / Pending
            };

        [JsonIgnore]
        public string PauseResumeGlyph => IsEnabled ? "\uE769" : "\uE768";

        [JsonIgnore]
        public string PauseResumeTooltip => IsEnabled ? "Pause monitoring for this site" : "Resume monitoring for this site";

        [JsonIgnore]
        public double CardOpacity => IsEnabled ? 1.0 : 0.65;

        [JsonIgnore]
        public bool HasChangesToView =>
            !string.IsNullOrEmpty(RuntimeState.PreviousContent) &&
            RuntimeState.PreviousContent != RuntimeState.LastContent;

        [JsonIgnore]
        public Microsoft.UI.Xaml.Visibility ViewDiffButtonVisibility => HasChangesToView
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

        [JsonIgnore]
        public Microsoft.UI.Xaml.Visibility StatusMessageVisibility => !string.IsNullOrWhiteSpace(RuntimeState.LastStatusMessage)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

        [JsonIgnore]
        public Microsoft.UI.Xaml.Visibility LastErrorVisibility => !string.IsNullOrWhiteSpace(RuntimeState.LastError)
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

        public SiteEntry CloneForConfig(bool includeSensitiveHeaders = true)
        {
            return new SiteEntry
            {
                Id = Id,
                Name = Name,
                Url = Url,
                CheckMode = CheckMode,
                CssSelector = CssSelector,
                TrackAsList = TrackAsList,
                IntervalMinutes = IntervalMinutes,
                IsEnabled = IsEnabled,
                HttpMethod = HttpMethod,
                CustomHeaders = includeSensitiveHeaders ? CustomHeaders : string.Empty,
                CustomCookies = includeSensitiveHeaders ? CustomCookies : string.Empty,
                RequestBody = includeSensitiveHeaders ? RequestBody : string.Empty
            };
        }

        public SiteEntry CloneForExport(bool includeSensitiveHeaders) => CloneForConfig(includeSensitiveHeaders);
    }
}
