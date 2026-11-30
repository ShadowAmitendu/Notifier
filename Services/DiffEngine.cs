using System;
using System.Collections.Generic;

namespace Notifier.Services
{
    public enum DiffType
    {
        Unchanged,
        Added,
        Deleted
    }

    public class DiffLine
    {
        public DiffType Type { get; set; }
        public string Text { get; set; } = string.Empty;
        public int? OldLineNumber { get; set; }
        public int? NewLineNumber { get; set; }

        public string LinePrefix => Type switch
        {
            DiffType.Added => "+",
            DiffType.Deleted => "-",
            _ => " "
        };

        public string BackgroundColor => Type switch
        {
            DiffType.Added => "#2610B981",  // Translucent green (15% opacity)
            DiffType.Deleted => "#26EF4444", // Translucent red (15% opacity)
            _ => "#00000000"                // Transparent
        };

        public string ForegroundColor => Type switch
        {
            DiffType.Added => "#10B981",
            DiffType.Deleted => "#EF4444",
            _ => "#888888"
        };

        public string DisplayOldLine => OldLineNumber?.ToString() ?? string.Empty;
        public string DisplayNewLine => NewLineNumber?.ToString() ?? string.Empty;
    }

    public static class DiffEngine
    {
        public const long MaxLcsMatrixCells = 400_000;

        public static List<DiffLine> ComputeDiff(string oldText, string newText)
        {
            string[] oldLines = SplitLines(oldText);
            string[] newLines = SplitLines(newText);

            int prefix = 0;
            while (prefix < oldLines.Length && prefix < newLines.Length && oldLines[prefix] == newLines[prefix])
            {
                prefix++;
            }

            int oldEnd = oldLines.Length - 1;
            int newEnd = newLines.Length - 1;
            while (oldEnd >= prefix && newEnd >= prefix && oldLines[oldEnd] == newLines[newEnd])
            {
                oldEnd--;
                newEnd--;
            }

            int midOld = Math.Max(0, oldEnd - prefix + 1);
            int midNew = Math.Max(0, newEnd - prefix + 1);

            var result = new List<DiffLine>(oldLines.Length + Math.Max(0, midNew - midOld));

            // 1. Common prefix
            for (int i = 0; i < prefix; i++)
            {
                result.Add(new DiffLine
                {
                    Type = DiffType.Unchanged,
                    Text = oldLines[i],
                    OldLineNumber = i + 1,
                    NewLineNumber = i + 1
                });
            }

            // 2. Changed middle slice
            if (midOld > 0 || midNew > 0)
            {
                if ((long)midOld * midNew <= MaxLcsMatrixCells)
                {
                    AppendLcsMiddleDiff(result, oldLines, newLines, prefix, midOld, midNew);
                }
                else
                {
                    AppendLinearFallbackDiff(result, oldLines, newLines, prefix, oldEnd, newEnd);
                }
            }

            // 3. Common suffix
            int suffixCount = oldLines.Length - 1 - oldEnd;
            for (int k = 0; k < suffixCount; k++)
            {
                int oldIdx = oldEnd + 1 + k;
                int newIdx = newEnd + 1 + k;
                result.Add(new DiffLine
                {
                    Type = DiffType.Unchanged,
                    Text = oldLines[oldIdx],
                    OldLineNumber = oldIdx + 1,
                    NewLineNumber = newIdx + 1
                });
            }

            return result;
        }

        public static (int Added, int Deleted) CountChanges(IEnumerable<DiffLine> lines)
        {
            int added = 0;
            int deleted = 0;
            foreach (var line in lines)
            {
                if (line.Type == DiffType.Added) added++;
                else if (line.Type == DiffType.Deleted) deleted++;
            }
            return (added, deleted);
        }

        private static string[] SplitLines(string? text)
        {
            if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
            return text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        }

        private static void AppendLcsMiddleDiff(
            List<DiffLine> output,
            string[] oldLines,
            string[] newLines,
            int offset,
            int midOld,
            int midNew)
        {
            int[,] dp = new int[midOld + 1, midNew + 1];

            for (int i = 1; i <= midOld; i++)
            {
                string o = oldLines[offset + i - 1];
                for (int j = 1; j <= midNew; j++)
                {
                    if (o == newLines[offset + j - 1])
                    {
                        dp[i, j] = dp[i - 1, j - 1] + 1;
                    }
                    else
                    {
                        dp[i, j] = Math.Max(dp[i - 1, j], dp[i, j - 1]);
                    }
                }
            }

            var middle = new List<DiffLine>(midOld + midNew);
            int x = midOld;
            int y = midNew;

            while (x > 0 || y > 0)
            {
                if (x > 0 && y > 0 && oldLines[offset + x - 1] == newLines[offset + y - 1])
                {
                    middle.Add(new DiffLine
                    {
                        Type = DiffType.Unchanged,
                        Text = oldLines[offset + x - 1],
                        OldLineNumber = offset + x,
                        NewLineNumber = offset + y
                    });
                    x--;
                    y--;
                }
                else if (y > 0 && (x == 0 || dp[x, y - 1] >= dp[x - 1, y]))
                {
                    middle.Add(new DiffLine
                    {
                        Type = DiffType.Added,
                        Text = newLines[offset + y - 1],
                        NewLineNumber = offset + y
                    });
                    y--;
                }
                else
                {
                    middle.Add(new DiffLine
                    {
                        Type = DiffType.Deleted,
                        Text = oldLines[offset + x - 1],
                        OldLineNumber = offset + x
                    });
                    x--;
                }
            }

            middle.Reverse();
            output.AddRange(middle);
        }

        private static void AppendLinearFallbackDiff(
            List<DiffLine> output,
            string[] oldLines,
            string[] newLines,
            int prefix,
            int oldEnd,
            int newEnd)
        {
            const int LookaheadWindow = 64;

            var newPositions = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
            for (int j = prefix; j <= newEnd; j++)
            {
                string line = newLines[j];
                if (!newPositions.TryGetValue(line, out var q))
                {
                    q = new Queue<int>();
                    newPositions[line] = q;
                }
                q.Enqueue(j);
            }

            int oldIdx = prefix;
            int newIdx = prefix;

            while (oldIdx <= oldEnd && newIdx <= newEnd)
            {
                if (oldLines[oldIdx] == newLines[newIdx])
                {
                    output.Add(new DiffLine
                    {
                        Type = DiffType.Unchanged,
                        Text = oldLines[oldIdx],
                        OldLineNumber = oldIdx + 1,
                        NewLineNumber = newIdx + 1
                    });
                    oldIdx++;
                    newIdx++;
                    continue;
                }

                int matchNew = -1;
                if (newPositions.TryGetValue(oldLines[oldIdx], out var q))
                {
                    while (q.Count > 0 && q.Peek() < newIdx) q.Dequeue();
                    if (q.Count > 0 && q.Peek() - newIdx <= LookaheadWindow)
                    {
                        matchNew = q.Dequeue();
                    }
                }

                if (matchNew >= newIdx)
                {
                    while (newIdx < matchNew)
                    {
                        output.Add(new DiffLine
                        {
                            Type = DiffType.Added,
                            Text = newLines[newIdx],
                            NewLineNumber = newIdx + 1
                        });
                        newIdx++;
                    }
                    output.Add(new DiffLine
                    {
                        Type = DiffType.Unchanged,
                        Text = oldLines[oldIdx],
                        OldLineNumber = oldIdx + 1,
                        NewLineNumber = newIdx + 1
                    });
                    oldIdx++;
                    newIdx++;
                }
                else
                {
                    output.Add(new DiffLine
                    {
                        Type = DiffType.Deleted,
                        Text = oldLines[oldIdx],
                        OldLineNumber = oldIdx + 1
                    });
                    oldIdx++;
                }
            }

            while (oldIdx <= oldEnd)
            {
                output.Add(new DiffLine
                {
                    Type = DiffType.Deleted,
                    Text = oldLines[oldIdx],
                    OldLineNumber = oldIdx + 1
                });
                oldIdx++;
            }

            while (newIdx <= newEnd)
            {
                output.Add(new DiffLine
                {
                    Type = DiffType.Added,
                    Text = newLines[newIdx],
                    NewLineNumber = newIdx + 1
                });
                newIdx++;
            }
        }
    }
}
