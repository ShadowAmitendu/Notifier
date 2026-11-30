using System;
using System.Collections.Generic;

namespace Notifier.Models
{
    public sealed class SiteItem
    {
        public string Key { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }

    public sealed class SiteState
    {
        public string SiteId { get; set; } = string.Empty;
        public string LastContentHash { get; set; } = string.Empty;
        public string LastContent { get; set; } = string.Empty;
        public string PreviousContent { get; set; } = string.Empty;
        public HashSet<string> SeenItemKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<SiteItem> LastItems { get; set; } = new();
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
        public string LastStatus { get; set; } = "Pending";
        public string LastStatusMessage { get; set; } = string.Empty;
        public string LastError { get; set; } = string.Empty;
        public DateTimeOffset? LastChecked { get; set; }
        public DateTimeOffset? LastChanged { get; set; }
        public DateTimeOffset? NextCheck { get; set; }
        public int ConsecutiveErrors { get; set; }
        public DateTimeOffset? BackoffUntil { get; set; }

        public bool HasBaseline =>
            !string.IsNullOrEmpty(LastContentHash) || SeenItemKeys.Count > 0;
    }
}
