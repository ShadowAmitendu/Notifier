using System;
using System.Collections.Generic;
using System.Linq;
using Notifier.Models;
using Notifier.Services.Checkers;

namespace Notifier.Services
{
    public enum ChangeOutcome
    {
        Unchanged,
        BaselineRecorded,
        Changed,
        Error
    }

    public sealed class ChangeEvaluation
    {
        public ChangeOutcome Outcome { get; init; }
        public string Summary { get; init; } = string.Empty;
        public List<SiteItem> NewItems { get; init; } = new();
        public string? PrimaryOpenUrl { get; init; }
    }

    public static class ChangeDetector
    {
        private const int MaxStoredSeenKeys = 2000;

        public static ChangeEvaluation ApplyResult(
            SiteEntry site,
            SiteState state,
            SiteCheckOutput output,
            DateTimeOffset now)
        {
            if (output.IsError)
            {
                state.LastChecked = now;
                state.LastStatus = "Error";
                state.LastError = output.ErrorMessage;
                state.LastStatusMessage = output.ErrorMessage;
                state.ConsecutiveErrors++;

                return new ChangeEvaluation
                {
                    Outcome = ChangeOutcome.Error,
                    Summary = output.ErrorMessage
                };
            }

            if (output.IsNotModified)
            {
                state.LastChecked = now;
                state.LastStatus = "Success";
                state.LastError = string.Empty;
                state.LastStatusMessage = "Checked (304 Not Modified). No changes detected.";
                state.ConsecutiveErrors = 0;
                state.BackoffUntil = null;
                if (!string.IsNullOrWhiteSpace(output.ETag)) state.ETag = output.ETag;
                if (!string.IsNullOrWhiteSpace(output.LastModified)) state.LastModified = output.LastModified;

                return new ChangeEvaluation
                {
                    Outcome = ChangeOutcome.Unchanged,
                    Summary = state.LastStatusMessage
                };
            }

            bool isFirstBaseline = !state.HasBaseline;
            bool transitioningToItemMode = !isFirstBaseline && output.Items.Count > 0 && state.SeenItemKeys.Count == 0 && state.LastItems.Count == 0;

            if (isFirstBaseline || transitioningToItemMode)
            {
                state.LastChecked = now;
                state.LastStatus = "Success";
                state.LastError = string.Empty;
                state.LastStatusMessage = "Initial baseline recorded. Monitoring started.";
                state.LastContentHash = output.ContentHash;
                state.LastContent = output.NormalizedText;
                if (isFirstBaseline)
                {
                    state.PreviousContent = string.Empty;
                }
                state.ETag = output.ETag;
                state.LastModified = output.LastModified;
                state.ConsecutiveErrors = 0;
                state.BackoffUntil = null;

                if (output.Items.Count > 0)
                {
                    state.SeenItemKeys = output.Items
                        .Select(i => i.Key)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    state.LastItems = output.Items;
                }

                return new ChangeEvaluation
                {
                    Outcome = ChangeOutcome.BaselineRecorded,
                    Summary = state.LastStatusMessage
                };
            }

            state.LastChecked = now;
            state.LastError = string.Empty;
            state.ConsecutiveErrors = 0;
            state.BackoffUntil = null;
            state.ETag = output.ETag;
            state.LastModified = output.LastModified;

            // Item-set comparison for API endpoints and list-type pages
            if (output.Items.Count > 0)
            {
                var newItems = output.Items
                    .Where(i => !state.SeenItemKeys.Contains(i.Key))
                    .ToList();

                var updatedKeys = MergeSeenKeys(state.SeenItemKeys, output.Items);
                state.SeenItemKeys = updatedKeys;
                state.LastItems = output.Items;

                if (newItems.Count > 0)
                {
                    string summary = FormatNewItemsSummary(newItems);
                    state.LastStatus = "Changed";
                    state.LastChanged = now;
                    state.LastStatusMessage = summary;
                    state.PreviousContent = state.LastContent;
                    state.LastContent = output.NormalizedText;
                    state.LastContentHash = output.ContentHash;

                    string? openUrl = newItems.Count == 1 && !string.IsNullOrWhiteSpace(newItems[0].Url)
                        ? newItems[0].Url
                        : site.Url;

                    return new ChangeEvaluation
                    {
                        Outcome = ChangeOutcome.Changed,
                        Summary = summary,
                        NewItems = newItems,
                        PrimaryOpenUrl = openUrl
                    };
                }

                state.LastStatus = "Success";
                state.LastStatusMessage = "Checked. No new items.";
                state.LastContentHash = output.ContentHash;
                state.LastContent = output.NormalizedText;

                return new ChangeEvaluation
                {
                    Outcome = ChangeOutcome.Unchanged,
                    Summary = state.LastStatusMessage
                };
            }

            // Text hash comparison
            if (!string.Equals(state.LastContentHash, output.ContentHash, StringComparison.Ordinal))
            {
                string summary = BuildTextChangeSummary(state.LastContent, output.NormalizedText);
                state.LastStatus = "Changed";
                state.LastChanged = now;
                state.LastStatusMessage = summary;
                state.PreviousContent = state.LastContent;
                state.LastContent = output.NormalizedText;
                state.LastContentHash = output.ContentHash;

                return new ChangeEvaluation
                {
                    Outcome = ChangeOutcome.Changed,
                    Summary = summary,
                    PrimaryOpenUrl = site.Url
                };
            }

            state.LastStatus = "Success";
            state.LastStatusMessage = "Checked. No changes detected.";
            return new ChangeEvaluation
            {
                Outcome = ChangeOutcome.Unchanged,
                Summary = state.LastStatusMessage
            };
        }

        private static HashSet<string> MergeSeenKeys(HashSet<string> existing, List<SiteItem> currentItems)
        {
            var merged = new HashSet<string>(currentItems.Select(i => i.Key), StringComparer.OrdinalIgnoreCase);
            foreach (string key in existing)
            {
                if (merged.Count >= MaxStoredSeenKeys) break;
                merged.Add(key);
            }
            return merged;
        }

        private static string FormatNewItemsSummary(List<SiteItem> newItems)
        {
            const int maxListed = 3;
            var previewTitles = newItems
                .Take(maxListed)
                .Select(i => Truncate(i.Title, 70))
                .ToList();

            string joined = string.Join("; ", previewTitles);
            int remaining = newItems.Count - previewTitles.Count;

            string prefix = newItems.Count == 1 ? "1 new item: " : $"{newItems.Count} new items: ";
            return remaining > 0
                ? $"{prefix}{joined} (+{remaining} more)"
                : $"{prefix}{joined}";
        }

        private static string BuildTextChangeSummary(string previousText, string currentText)
        {
            if (string.IsNullOrWhiteSpace(previousText))
            {
                return "Page content updated.";
            }

            var prevLines = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in previousText.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                prevLines.Add(line.Trim());
            }

            var addedLines = new List<string>(2);
            foreach (string line in (currentText ?? string.Empty).Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed) && !prevLines.Contains(trimmed))
                {
                    addedLines.Add(trimmed);
                    if (addedLines.Count >= 2) break;
                }
            }

            if (addedLines.Count > 0)
            {
                string preview = Truncate(string.Join(" | ", addedLines), 140);
                return $"Updated: {preview}";
            }

            return "Page content changed.";
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen) return text;
            return text[..(maxLen - 3)] + "...";
        }
    }
}
