namespace KryonDesk.Core.Markdown;

// Spesifikasi ukuran satu kolom tabel Markdown hasil analisis konten terlihat
public readonly record struct MarkdownTableColumnSpec(
    bool IsAuto,
    double Weight,
    double MinWidth,
    int MaxVisibleLength);

// Rencana tata letak tabel responsif: fit & wrap ke lebar viewport dulu, baru scroll horizontal bila kolom terlalu banyak
public sealed record MarkdownTableLayoutPlan(
    IReadOnlyList<MarkdownTableColumnSpec> Columns,
    double MinTableWidth)
{
    // Tentukan lebar target Grid tabel terhadap lebar viewport chat yang tersedia
    public double ResolveTargetWidth(double availableViewportWidth)
    {
        if (double.IsNaN(availableViewportWidth) || double.IsInfinity(availableViewportWidth) || availableViewportWidth <= 0)
        {
            return MinTableWidth;
        }

        // Bila viewport cukup menampung lebar minimum semua kolom, fit ke viewport agar semua sel wrap tanpa horizontal scroll
        return Math.Max(availableViewportWidth, MinTableWidth);
    }

    public bool NeedsHorizontalScroll(double availableViewportWidth)
    {
        if (double.IsNaN(availableViewportWidth) || double.IsInfinity(availableViewportWidth) || availableViewportWidth <= 0)
        {
            return false;
        }

        return MinTableWidth > availableViewportWidth + 0.5;
    }
}

public static class MarkdownTableLayoutHelper
{
    public static MarkdownTableLayoutPlan ComputePlan(MdBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (block.TableRows.Count == 0)
        {
            return new MarkdownTableLayoutPlan([], 0);
        }

        var cols = block.TableRows.Max(r => r.Count);
        if (cols <= 0)
        {
            return new MarkdownTableLayoutPlan([], 0);
        }

        var specs = new List<MarkdownTableColumnSpec>(cols);
        var minTotal = 0.0;

        for (var c = 0; c < cols; c++)
        {
            var maxVisibleLen = 0;
            for (var r = 0; r < block.TableRows.Count; r++)
            {
                var visibleLen = GetVisibleCellLength(block, r, c);
                if (visibleLen > maxVisibleLen)
                {
                    maxVisibleLen = visibleLen;
                }
            }

            MarkdownTableColumnSpec spec;
            if (maxVisibleLen <= 6)
            {
                // Kolom sangat pendek seperti "#", "No", "ID" memakai Auto agar hemat ruang
                var minW = Math.Clamp(maxVisibleLen * 9.0 + 26.0, 38.0, 68.0);
                spec = new MarkdownTableColumnSpec(IsAuto: true, Weight: 0, MinWidth: minW, MaxVisibleLength: maxVisibleLen);
            }
            else if (maxVisibleLen <= 14)
            {
                var minW = Math.Clamp(maxVisibleLen * 7.2 + 24.0, 76.0, 124.0);
                spec = new MarkdownTableColumnSpec(IsAuto: false, Weight: 1.0, MinWidth: minW, MaxVisibleLength: maxVisibleLen);
            }
            else
            {
                // Kolom teks/catatan diberi bobot proporsional dan batas min width wajar agar dapat membungkus baris dengan rapi
                var minW = Math.Clamp(110.0 + (maxVisibleLen - 14) * 1.35, 110.0, 185.0);
                var weight = Math.Clamp(maxVisibleLen / 22.0, 1.1, 3.2);
                spec = new MarkdownTableColumnSpec(IsAuto: false, Weight: weight, MinWidth: minW, MaxVisibleLength: maxVisibleLen);
            }

            specs.Add(spec);
            minTotal += spec.MinWidth;
        }

        // Pastikan minimal ada 1 kolom Star agar Grid mengisi penuh lebar viewport saat diperlebar
        if (specs.All(s => s.IsAuto) && specs.Count > 0)
        {
            var last = specs[^1];
            specs[^1] = last with { IsAuto = false, Weight = 1.0 };
        }

        return new MarkdownTableLayoutPlan(specs, Math.Max(160.0, Math.Ceiling(minTotal)));
    }

    private static int GetVisibleCellLength(MdBlock block, int row, int col)
    {
        if (row < block.TableCellInlines.Count && col < block.TableCellInlines[row].Count)
        {
            var inlines = block.TableCellInlines[row][col];
            var sum = 0;
            for (var i = 0; i < inlines.Count; i++)
            {
                var part = inlines[i];
                if (part.Kind == MdInlineKind.LineBreak) continue;
                sum += part.Text.Length + (part.IsFileRef ? 3 : 0);
            }
            return sum;
        }

        return col < block.TableRows[row].Count ? block.TableRows[row][col].Length : 0;
    }
}
