using KryonDesk.Core.Markdown;

namespace KryonDesk.App.Controls.Markdown;

// Helper perbandingan AST Markdown untuk rekonsiliasi in-place tanpa flicker saat streaming
internal static class MarkdownBlockEquality
{
    public static bool BlocksEqual(MdBlock a, MdBlock b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Kind != b.Kind || a.Level != b.Level) return false;
        if (!string.Equals(a.Language, b.Language, StringComparison.Ordinal)) return false;
        if (!string.Equals(a.Text, b.Text, StringComparison.Ordinal)) return false;
        if (!InlinesEqual(a.Inlines, b.Inlines)) return false;
        if (!ListItemsEqual(a.ListItems, b.ListItems)) return false;
        if (!BlockListsEqual(a.QuoteChildren, b.QuoteChildren)) return false;
        if (!TableRowsEqual(a.TableRows, b.TableRows)) return false;
        if (!TableCellInlinesEqual(a.TableCellInlines, b.TableCellInlines)) return false;
        return true;
    }

    public static bool BlockListsEqual(List<MdBlock> a, List<MdBlock> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!BlocksEqual(a[i], b[i])) return false;
        }
        return true;
    }

    public static bool ListItemEqual(MdListItem a, MdListItem b)
        => a.IsTaskChecked == b.IsTaskChecked &&
           string.Equals(a.Marker, b.Marker, StringComparison.Ordinal) &&
           BlockListsEqual(a.Children, b.Children);

    public static bool ListItemsEqual(List<MdListItem> a, List<MdListItem> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!ListItemEqual(a[i], b[i])) return false;
        }
        return true;
    }

    public static bool InlineStyleEqual(MdInline x, MdInline y)
        => x.Kind == y.Kind &&
           x.IsBold == y.IsBold &&
           x.IsItalic == y.IsItalic &&
           x.IsStrikethrough == y.IsStrikethrough &&
           x.IsCode == y.IsCode &&
           x.IsLink == y.IsLink &&
           x.IsFileRef == y.IsFileRef &&
           string.Equals(x.Target, y.Target, StringComparison.Ordinal);

    public static bool InlineEqual(MdInline x, MdInline y)
        => InlineStyleEqual(x, y) && string.Equals(x.Text, y.Text, StringComparison.Ordinal);

    public static bool InlinesEqual(List<MdInline> a, List<MdInline> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!InlineEqual(a[i], b[i])) return false;
        }
        return true;
    }

    public static bool TableRowsEqual(List<List<string>> a, List<List<string>> b)
    {
        if (a.Count != b.Count) return false;
        for (var r = 0; r < a.Count; r++)
        {
            if (a[r].Count != b[r].Count) return false;
            for (var c = 0; c < a[r].Count; c++)
            {
                if (!string.Equals(a[r][c], b[r][c], StringComparison.Ordinal)) return false;
            }
        }
        return true;
    }

    public static bool TableCellInlinesEqual(List<List<List<MdInline>>> a, List<List<List<MdInline>>> b)
    {
        if (a.Count != b.Count) return false;
        for (var r = 0; r < a.Count; r++)
        {
            if (a[r].Count != b[r].Count) return false;
            for (var c = 0; c < a[r].Count; c++)
            {
                if (!InlinesEqual(a[r][c], b[r][c])) return false;
            }
        }
        return true;
    }
}
