using System;
using System.Collections.Generic;
using Notifier.Models;
using Notifier.Services;
using Notifier.Services.Checkers;
using Xunit;

namespace Notifier.Tests
{
    public class ChangeDetectorTests
    {
        [Fact]
        public void ApplyResult_FirstCheck_RecordsBaselineWithoutNotification()
        {
            var site = new SiteEntry { Id = "s1", Name = "Docs", Url = "https://example.com" };
            var state = new SiteState { SiteId = "s1" };
            var output = new SiteCheckOutput
            {
                NormalizedText = "Hello docs",
                ContentHash = ContentNormalizer.ComputeSha256("Hello docs"),
                ETag = "\"abc\""
            };

            var eval = ChangeDetector.ApplyResult(site, state, output, DateTimeOffset.UtcNow);

            Assert.Equal(ChangeOutcome.BaselineRecorded, eval.Outcome);
            Assert.True(state.HasBaseline);
            Assert.Equal("\"abc\"", state.ETag);
            Assert.Null(state.LastChanged);
        }

        [Fact]
        public void ApplyResult_304NotModified_ReturnsUnchangedAndResetsErrors()
        {
            var site = new SiteEntry { Id = "s1", Name = "Docs", Url = "https://example.com" };
            var state = new SiteState
            {
                SiteId = "s1",
                LastContentHash = "hash1",
                LastContent = "Old",
                ETag = "\"etag1\"",
                ConsecutiveErrors = 3,
                LastError = "Previous error"
            };

            var eval = ChangeDetector.ApplyResult(site, state, SiteCheckOutput.NotModified("\"etag1\"", null), DateTimeOffset.UtcNow);

            Assert.Equal(ChangeOutcome.Unchanged, eval.Outcome);
            Assert.Equal(0, state.ConsecutiveErrors);
            Assert.Equal(string.Empty, state.LastError);
        }

        [Fact]
        public void ApplyResult_ItemSet_NotifiesOnlyOnNewItemsAndIncludesTitles()
        {
            var site = new SiteEntry { Id = "api1", Name = "Releases", Url = "https://api.example.com/releases", CheckMode = CheckMode.Api };
            var state = new SiteState { SiteId = "api1" };

            var initialOutput = new SiteCheckOutput
            {
                ContentHash = "h1",
                NormalizedText = "- v1.0",
                Items = new List<SiteItem>
                {
                    new() { Key = "https://example.com/1\nv1.0", Title = "v1.0", Url = "https://example.com/1" }
                }
            };
            var eval1 = ChangeDetector.ApplyResult(site, state, initialOutput, DateTimeOffset.UtcNow);
            Assert.Equal(ChangeOutcome.BaselineRecorded, eval1.Outcome);

            // Same item -> unchanged
            var eval2 = ChangeDetector.ApplyResult(site, state, initialOutput, DateTimeOffset.UtcNow);
            Assert.Equal(ChangeOutcome.Unchanged, eval2.Outcome);

            // New item added -> changed, only new item reported
            var updatedOutput = new SiteCheckOutput
            {
                ContentHash = "h2",
                NormalizedText = "- v2.0\n- v1.0",
                Items = new List<SiteItem>
                {
                    new() { Key = "https://example.com/2\nv2.0", Title = "v2.0", Url = "https://example.com/2" },
                    new() { Key = "https://example.com/1\nv1.0", Title = "v1.0", Url = "https://example.com/1" }
                }
            };
            var eval3 = ChangeDetector.ApplyResult(site, state, updatedOutput, DateTimeOffset.UtcNow);
            Assert.Equal(ChangeOutcome.Changed, eval3.Outcome);
            Assert.Single(eval3.NewItems);
            Assert.Equal("v2.0", eval3.NewItems[0].Title);
            Assert.Contains("v2.0", eval3.Summary);
            Assert.DoesNotContain("v1.0", eval3.Summary);
            Assert.Equal("https://example.com/2", eval3.PrimaryOpenUrl);

            // Old item dropped without new items -> should not false-alert
            var shrunkOutput = new SiteCheckOutput
            {
                ContentHash = "h3",
                NormalizedText = "- v2.0",
                Items = new List<SiteItem>
                {
                    new() { Key = "https://example.com/2\nv2.0", Title = "v2.0", Url = "https://example.com/2" }
                }
            };
            var eval4 = ChangeDetector.ApplyResult(site, state, shrunkOutput, DateTimeOffset.UtcNow);
            Assert.Equal(ChangeOutcome.Unchanged, eval4.Outcome);
        }
    }
}
