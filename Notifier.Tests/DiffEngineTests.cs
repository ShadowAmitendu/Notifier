using System.Collections.Generic;
using System.Linq;
using Notifier.Models;
using Notifier.Services;
using Xunit;

namespace Notifier.Tests
{
    public class DiffEngineTests
    {
        [Fact]
        public void ComputeDiff_TrimsPrefixSuffixAndPreservesLineNumbers()
        {
            string oldText = "header\nkeep1\noldLine\nkeep2\nfooter";
            string newText = "header\nkeep1\nnewLine\naddedLine\nkeep2\nfooter";

            var lines = DiffEngine.ComputeDiff(oldText, newText);
            var (added, deleted) = DiffEngine.CountChanges(lines);

            Assert.Equal(2, added);
            Assert.Equal(1, deleted);
            Assert.Equal(DiffType.Unchanged, lines[0].Type);
            Assert.Equal(1, lines[0].OldLineNumber);
            Assert.Equal(1, lines[0].NewLineNumber);
            Assert.Equal("footer", lines[^1].Text);
            Assert.Equal(5, lines[^1].OldLineNumber);
            Assert.Equal(6, lines[^1].NewLineNumber);
        }

        [Fact]
        public void ComputeDiff_LargeDiffUsesLinearFallbackWithoutThrowing()
        {
            var oldList = Enumerable.Range(0, 900).Select(i => $"old-row-{i}").ToList();
            var newList = Enumerable.Range(0, 900).Select(i => i % 10 == 0 ? $"changed-row-{i}" : $"old-row-{i}").ToList();
            newList.Add("extra-tail-row");

            var lines = DiffEngine.ComputeDiff(string.Join('\n', oldList), string.Join('\n', newList));
            var (added, deleted) = DiffEngine.CountChanges(lines);

            Assert.True(added >= 91);
            Assert.True(deleted >= 90);
            Assert.Contains(lines, l => l.Type == DiffType.Added && l.Text == "extra-tail-row");
        }

        [Fact]
        public void StateStore_CapsOversizedDiffContentAt256KB()
        {
            string shortText = "hello world";
            Assert.Equal(shortText, StateStore.CapContentForStorage(shortText));

            string oversized = new string('x', StateStore.MaxStoredContentChars + 5000);
            string capped = StateStore.CapContentForStorage(oversized);

            Assert.Equal(StateStore.MaxStoredContentChars, capped.Length);
            Assert.EndsWith("(content truncated in diff snapshot)", capped);
        }

        [Fact]
        public void SiteEntry_RaisesPropertyChangedAndReflectsPausedState()
        {
            var site = new SiteEntry { Id = "p1", Name = "Paused Site", IsEnabled = false };
            var changedProps = new HashSet<string>();
            site.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != null) changedProps.Add(e.PropertyName);
            };

            site.UpdateStateInPlace(new SiteState
            {
                SiteId = "p1",
                LastStatus = "Success",
                LastStatusMessage = "Checked"
            });

            Assert.Contains(nameof(SiteEntry.DisplayMetadataLine), changedProps);
            Assert.Contains(nameof(SiteEntry.StatusGlyph), changedProps);
            Assert.Equal("\uE768", site.PauseResumeGlyph);
            Assert.Equal(0.65, site.CardOpacity);
            Assert.Contains("Paused", site.DisplayMetadataLine);
        }
    }
}
