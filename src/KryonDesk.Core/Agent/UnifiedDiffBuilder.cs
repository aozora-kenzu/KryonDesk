using System.Text;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

// Pembuat unified diff berbasis LCS baris untuk review perubahan file di UI
public static class UnifiedDiffBuilder
{
    public static FileDiffRecord Build(string relativePath, string fullPath, string before, string after, bool isNewFile = false)
    {
        var oldLines = SplitLines(before);
        var newLines = SplitLines(after);
        var ops = ComputeDiffOps(oldLines, newLines);

        var added = ops.Count(o => o.Kind == '+');
        var removed = ops.Count(o => o.Kind == '-');

        var sb = new StringBuilder();
        sb.AppendLine($"--- {(isNewFile ? "/dev/null" : $"a/{relativePath.Replace('\\', '/')}")}");
        sb.AppendLine($"+++ b/{relativePath.Replace('\\', '/')}");

        const int context = 3;
        var changedIndices = ops
            .Select((op, idx) => (op, idx))
            .Where(x => x.op.Kind != ' ')
            .Select(x => x.idx)
            .ToList();

        if (changedIndices.Count > 0)
        {
            var hunkStart = Math.Max(0, changedIndices[0] - context);
            var i = 0;
            while (i < changedIndices.Count)
            {
                var hunkEnd = Math.Min(ops.Count - 1, changedIndices[i] + context);
                while (i + 1 < changedIndices.Count && changedIndices[i + 1] - context <= hunkEnd + 1)
                {
                    i++;
                    hunkEnd = Math.Min(ops.Count - 1, changedIndices[i] + context);
                }

                var oldStart = ops[hunkStart].OldLine > 0 ? ops[hunkStart].OldLine : 1;
                var newStart = ops[hunkStart].NewLine > 0 ? ops[hunkStart].NewLine : 1;
                var oldCount = ops.Skip(hunkStart).Take(hunkEnd - hunkStart + 1).Count(o => o.Kind is ' ' or '-');
                var newCount = ops.Skip(hunkStart).Take(hunkEnd - hunkStart + 1).Count(o => o.Kind is ' ' or '+');

                sb.AppendLine($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@");
                for (var k = hunkStart; k <= hunkEnd; k++)
                {
                    sb.Append(ops[k].Kind);
                    sb.AppendLine(ops[k].Text);
                }

                i++;
                if (i < changedIndices.Count)
                {
                    hunkStart = Math.Max(hunkEnd + 1, changedIndices[i] - context);
                }
            }
        }

        return new FileDiffRecord
        {
            RelativePath = relativePath.Replace('\\', '/'),
            FullPath = fullPath,
            BeforeContent = before,
            AfterContent = after,
            UnifiedDiff = sb.ToString().TrimEnd(),
            AddedLines = added,
            RemovedLines = removed,
            IsNewFile = isNewFile
        };
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    }

    private readonly record struct DiffOp(char Kind, string Text, int OldLine, int NewLine);

    private static List<DiffOp> ComputeDiffOps(string[] oldLines, string[] newLines)
    {
        var m = oldLines.Length;
        var n = newLines.Length;

        // Untuk file sangat besar gunakan fallback diff linear agar memori tetap ringan
        if ((long)m * n > 250_000)
        {
            var fallback = new List<DiffOp>(m + n);
            var prefix = 0;
            while (prefix < m && prefix < n && oldLines[prefix] == newLines[prefix])
            {
                fallback.Add(new DiffOp(' ', oldLines[prefix], prefix + 1, prefix + 1));
                prefix++;
            }
            var suffix = 0;
            while (suffix < m - prefix && suffix < n - prefix && oldLines[m - 1 - suffix] == newLines[n - 1 - suffix])
            {
                suffix++;
            }
            for (var r = prefix; r < m - suffix; r++)
            {
                fallback.Add(new DiffOp('-', oldLines[r], r + 1, 0));
            }
            for (var a = prefix; a < n - suffix; a++)
            {
                fallback.Add(new DiffOp('+', newLines[a], 0, a + 1));
            }
            for (var s = 0; s < suffix; s++)
            {
                fallback.Add(new DiffOp(' ', oldLines[m - suffix + s], m - suffix + s + 1, n - suffix + s + 1));
            }
            return fallback;
        }

        var dp = new int[m + 1, n + 1];
        for (var i = m - 1; i >= 0; i--)
        {
            for (var j = n - 1; j >= 0; j--)
            {
                dp[i, j] = oldLines[i] == newLines[j]
                    ? dp[i + 1, j + 1] + 1
                    : Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        var ops = new List<DiffOp>();
        int oi = 0, ni = 0;
        while (oi < m && ni < n)
        {
            if (oldLines[oi] == newLines[ni])
            {
                ops.Add(new DiffOp(' ', oldLines[oi], oi + 1, ni + 1));
                oi++;
                ni++;
            }
            else if (dp[oi + 1, ni] >= dp[oi, ni + 1])
            {
                ops.Add(new DiffOp('-', oldLines[oi], oi + 1, ni + 1));
                oi++;
            }
            else
            {
                ops.Add(new DiffOp('+', newLines[ni], oi + 1, ni + 1));
                ni++;
            }
        }

        while (oi < m)
        {
            ops.Add(new DiffOp('-', oldLines[oi], oi + 1, ni + 1));
            oi++;
        }

        while (ni < n)
        {
            ops.Add(new DiffOp('+', newLines[ni], oi + 1, ni + 1));
            ni++;
        }

        return ops;
    }
}
