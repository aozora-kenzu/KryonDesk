using System.Text;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using DiffPlex.Model;
using KryonDesk.Core.Models;

namespace KryonDesk.Core.Agent;

// Potongan teks dalam satu baris diff untuk penyorotan perubahan per kata/karakter
public sealed record DiffSpan(string Text, bool IsEmphasized);

// Representasi baris diff kaya untuk tab Review Diff (mendukung word-level inline highlight)
public sealed record RichDiffLine(
    string Prefix,
    string Text,
    string BackgroundHex,
    string ForegroundHex,
    string EmphasisBackgroundHex,
    bool IsContextCodeLine,
    List<DiffSpan> Spans);

// Pembuat unified diff berbasis DiffPlex (Myers diff cepat untuk file besar + inline word highlight)
public static class UnifiedDiffBuilder
{
    public static FileDiffRecord Build(string relativePath, string fullPath, string before, string after, bool isNewFile = false)
    {
        var normalizedRel = relativePath.Replace('\\', '/');
        var normBefore = StripSingleTrailingNewline(NormalizeNewlines(before));
        var normAfter = StripSingleTrailingNewline(NormalizeNewlines(after));

        var model = InlineDiffBuilder.Diff(normBefore, normAfter, ignoreWhiteSpace: false, ignoreCase: false);
        var ops = new List<DiffOp>(model.Lines.Count);

        int oldLine = 0;
        int newLine = 0;
        foreach (var piece in model.Lines)
        {
            switch (piece.Type)
            {
                case ChangeType.Unchanged:
                    oldLine++;
                    newLine++;
                    ops.Add(new DiffOp(' ', piece.Text ?? string.Empty, oldLine, newLine));
                    break;
                case ChangeType.Deleted:
                    oldLine++;
                    ops.Add(new DiffOp('-', piece.Text ?? string.Empty, oldLine, newLine));
                    break;
                case ChangeType.Inserted:
                    newLine++;
                    ops.Add(new DiffOp('+', piece.Text ?? string.Empty, oldLine, newLine));
                    break;
            }
        }

        // Tangani kasus teks kosong vs file baru/dihapus tanpa menghitung baris kosong dari trailing newline
        if (string.IsNullOrEmpty(normBefore) && string.IsNullOrEmpty(normAfter))
        {
            ops.Clear();
        }
        else if (string.IsNullOrEmpty(normBefore))
        {
            ops.Clear();
            var newLines = SplitLogicalLines(normAfter);
            for (var i = 0; i < newLines.Length; i++)
            {
                ops.Add(new DiffOp('+', newLines[i], 0, i + 1));
            }
        }
        else if (string.IsNullOrEmpty(normAfter))
        {
            ops.Clear();
            var oldLines = SplitLogicalLines(normBefore);
            for (var i = 0; i < oldLines.Length; i++)
            {
                ops.Add(new DiffOp('-', oldLines[i], i + 1, 0));
            }
        }

        var added = ops.Count(o => o.Kind == '+');
        var removed = ops.Count(o => o.Kind == '-');

        var sb = new StringBuilder();
        sb.AppendLine($"--- {(isNewFile ? "/dev/null" : $"a/{normalizedRel}")}");
        sb.AppendLine($"+++ b/{normalizedRel}");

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

                var slice = ops.Skip(hunkStart).Take(hunkEnd - hunkStart + 1).ToList();
                var oldStart = slice.FirstOrDefault(o => o.Kind is ' ' or '-').OldLine;
                var newStart = slice.FirstOrDefault(o => o.Kind is ' ' or '+').NewLine;
                if (oldStart <= 0) oldStart = isNewFile ? 0 : 1;
                if (newStart <= 0) newStart = 1;
                var oldCount = slice.Count(o => o.Kind is ' ' or '-');
                var newCount = slice.Count(o => o.Kind is ' ' or '+');

                sb.AppendLine($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@");
                foreach (var op in slice)
                {
                    sb.Append(op.Kind);
                    sb.AppendLine(op.Text);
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
            RelativePath = normalizedRel,
            FullPath = fullPath,
            BeforeContent = before,
            AfterContent = after,
            UnifiedDiff = sb.ToString().TrimEnd(),
            AddedLines = added,
            RemovedLines = removed,
            IsNewFile = isNewFile
        };
    }

    // Membangun daftar baris diff dengan penyorotan perbedaan per kata pada pasangan baris '-' dan '+'
    public static List<RichDiffLine> BuildRichDiffLines(FileDiffRecord record)
    {
        var rawLines = NormalizeNewlines(record.UnifiedDiff).Split('\n');
        var result = new List<RichDiffLine>(rawLines.Length);
        var i = 0;

        while (i < rawLines.Length)
        {
            var raw = rawLines[i];

            if (raw.StartsWith("+++", StringComparison.Ordinal) || raw.StartsWith("---", StringComparison.Ordinal))
            {
                result.Add(MakeSimpleLine(raw, "#18181f", "#9a9aa6", "Transparent", false));
                i++;
                continue;
            }

            if (raw.StartsWith("@@", StringComparison.Ordinal))
            {
                result.Add(MakeSimpleLine(raw, "#161b2e", "#93c5fd", "Transparent", false));
                i++;
                continue;
            }

            if (raw.StartsWith('-'))
            {
                var deletedBlock = new List<string>();
                while (i < rawLines.Length && rawLines[i].StartsWith('-') && !rawLines[i].StartsWith("---", StringComparison.Ordinal))
                {
                    deletedBlock.Add(rawLines[i][1..]);
                    i++;
                }

                var insertedBlock = new List<string>();
                while (i < rawLines.Length && rawLines[i].StartsWith('+') && !rawLines[i].StartsWith("+++", StringComparison.Ordinal))
                {
                    insertedBlock.Add(rawLines[i][1..]);
                    i++;
                }

                var pairedCount = Math.Min(deletedBlock.Count, insertedBlock.Count);
                var delLines = new List<RichDiffLine>(deletedBlock.Count);
                var insLines = new List<RichDiffLine>(insertedBlock.Count);

                for (var p = 0; p < pairedCount; p++)
                {
                    var (oldSpans, newSpans) = ComputeWordSpans(deletedBlock[p], insertedBlock[p]);
                    delLines.Add(new RichDiffLine("-", deletedBlock[p], "#2a1215", "#fca5a5", "#5c2026", false, oldSpans));
                    insLines.Add(new RichDiffLine("+", insertedBlock[p], "#0f241c", "#6ee7b7", "#1d4d38", false, newSpans));
                }

                for (var d = pairedCount; d < deletedBlock.Count; d++)
                {
                    delLines.Add(new RichDiffLine("-", deletedBlock[d], "#2a1215", "#fca5a5", "#5c2026", false, [new DiffSpan(deletedBlock[d], false)]));
                }

                for (var a = pairedCount; a < insertedBlock.Count; a++)
                {
                    insLines.Add(new RichDiffLine("+", insertedBlock[a], "#0f241c", "#6ee7b7", "#1d4d38", false, [new DiffSpan(insertedBlock[a], false)]));
                }

                result.AddRange(delLines);
                result.AddRange(insLines);
                continue;
            }

            if (raw.StartsWith('+'))
            {
                var body = raw[1..];
                result.Add(new RichDiffLine("+", body, "#0f241c", "#6ee7b7", "#1d4d38", false, [new DiffSpan(body, false)]));
                i++;
                continue;
            }

            if (raw.StartsWith(' '))
            {
                var body = raw[1..];
                result.Add(new RichDiffLine(" ", body, "Transparent", "#d4d4d8", "Transparent", true, [new DiffSpan(body, false)]));
                i++;
                continue;
            }

            result.Add(MakeSimpleLine(raw, "Transparent", "#d4d4d8", "Transparent", false));
            i++;
        }

        return result;
    }

    internal static (List<DiffSpan> OldSpans, List<DiffSpan> NewSpans) ComputeWordSpans(string oldText, string newText)
    {
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
        {
            return ([new DiffSpan(oldText, false)], [new DiffSpan(newText, false)]);
        }

        DiffResult diff = Differ.Instance.CreateWordDiffs(oldText, newText, ignoreWhitespace: false, separators: WordSeparators);
        var oldSpans = new List<DiffSpan>();
        var newSpans = new List<DiffSpan>();

        int oi = 0, ni = 0;
        foreach (var block in diff.DiffBlocks)
        {
            while (oi < block.DeleteStartA && oi < diff.PiecesOld.Count)
            {
                AppendSpan(oldSpans, diff.PiecesOld[oi++], false);
            }
            while (ni < block.InsertStartB && ni < diff.PiecesNew.Count)
            {
                AppendSpan(newSpans, diff.PiecesNew[ni++], false);
            }

            for (var d = 0; d < block.DeleteCountA && oi < diff.PiecesOld.Count; d++)
            {
                AppendSpan(oldSpans, diff.PiecesOld[oi++], true);
            }
            for (var a = 0; a < block.InsertCountB && ni < diff.PiecesNew.Count; a++)
            {
                AppendSpan(newSpans, diff.PiecesNew[ni++], true);
            }
        }

        while (oi < diff.PiecesOld.Count)
        {
            AppendSpan(oldSpans, diff.PiecesOld[oi++], false);
        }
        while (ni < diff.PiecesNew.Count)
        {
            AppendSpan(newSpans, diff.PiecesNew[ni++], false);
        }

        return (oldSpans, newSpans);
    }

    private static readonly char[] WordSeparators =
    [
        ' ', '\t', '.', ',', ';', ':', '(', ')', '[', ']', '{', '}', '<', '>', '=', '+', '-', '*', '/', '\\', '"', '\'', '!', '?', '&', '|', '^', '~', '%'
    ];

    private static void AppendSpan(List<DiffSpan> list, string text, bool isEmphasized)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (list.Count > 0 && list[^1].IsEmphasized == isEmphasized)
        {
            list[^1] = new DiffSpan(list[^1].Text + text, isEmphasized);
        }
        else
        {
            list.Add(new DiffSpan(text, isEmphasized));
        }
    }

    private static RichDiffLine MakeSimpleLine(string raw, string bg, string fg, string emphBg, bool isContextCode)
        => new(string.Empty, raw, bg, fg, emphBg, isContextCode, [new DiffSpan(raw, false)]);

    private static string NormalizeNewlines(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string StripSingleTrailingNewline(string normalizedText)
        => normalizedText.EndsWith('\n') ? normalizedText[..^1] : normalizedText;

    private static string[] SplitLogicalLines(string normalizedText)
    {
        if (string.IsNullOrEmpty(normalizedText))
        {
            return [];
        }
        return StripSingleTrailingNewline(normalizedText).Split('\n');
    }

    private readonly record struct DiffOp(char Kind, string Text, int OldLine, int NewLine);
}
