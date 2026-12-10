namespace Shiguang.Core.Text;

/// <summary>
/// Pipe-table source transforms (tables phase 1): the Markdown
/// table implementation of the native surface. The Vditor surface
/// shares only the <see cref="Skeleton"/> constant (its insert
/// inserts the skeleton as source); its row/column/delete
/// operations run as DOM operations in the page
/// (<c>vditor-init.js tableOp</c> — the same operations Vditor's
/// own floating table toolbar performs), not as source transforms.
/// Pure string logic, no Avalonia types; unit-tested.
///
/// A table block is a run of consecutive row lines whose second line
/// is a separator row (<c>| --- | --- |</c>). Rows are parsed on
/// unescaped pipes, so <c>\|</c> inside a cell never splits it. All
/// operations rebuild the block from parsed cells (trimmed), so an
/// operation normalises the block's spacing — the same normalisation
/// Vditor's own serializer applies.
///
/// Degenerate deletes remove the whole table only when no valid
/// table can remain: deleting the sole remaining row, or the only
/// column, deletes the table. Deleting the header row promotes the
/// first body row to header; deleting the last body row leaves a
/// header-only table.
/// </summary>
public static class MarkdownTableEditing
{
    /// <summary>
    /// The default 3×3 skeleton (one header row, a separator row and
    /// two body rows), without surrounding blank lines. Callers add
    /// the blank lines their channel needs.
    /// </summary>
    public const string Skeleton =
        "|  |  |  |\n| --- | --- | --- |\n|  |  |  |\n|  |  |  |";

    /// <summary>One parsed data row (header or body) inside a table block.</summary>
    public sealed record TableRow(int LineIndex, int Start, int End, IReadOnlyList<string> Cells);

    /// <summary>One parsed table block: line span plus its data rows.</summary>
    public sealed record TableBlock(
        int Start,
        int End,
        int HeaderLineIndex,
        int SeparatorLineIndex,
        IReadOnlyList<TableRow> Rows,
        int ColumnCount);

    /// <summary>Whether the caret sits inside a pipe-table block (any row, separator included).</summary>
    public static bool IsCaretInTable(string source, int caret)
        => TryFindTable(source, caret, out _);

    /// <summary>
    /// Inserts the 3×3 skeleton at the caret, surrounded by blank
    /// lines. The caret lands in the header row's first cell.
    /// </summary>
    public static bool TryInsertTable(string source, int caret, out string newSource, out int newCaret)
    {
        newSource = source;
        newCaret = Math.Clamp(caret, 0, source.Length);
        var insert = "\n\n" + Skeleton + "\n\n";
        newSource = source[..newCaret] + insert + source[newCaret..];
        // "\n\n| " — the first cell's content starts 4 chars in.
        newCaret += 4;
        return true;
    }

    public static bool TryInsertRowAbove(string source, int caret, out string newSource, out int newCaret)
        => TryInsertRow(source, caret, above: true, out newSource, out newCaret);

    public static bool TryInsertRowBelow(string source, int caret, out string newSource, out int newCaret)
        => TryInsertRow(source, caret, above: false, out newSource, out newCaret);

    public static bool TryInsertColumnLeft(string source, int caret, out string newSource, out int newCaret)
        => TryInsertColumn(source, caret, left: true, out newSource, out newCaret);

    public static bool TryInsertColumnRight(string source, int caret, out string newSource, out int newCaret)
        => TryInsertColumn(source, caret, left: false, out newSource, out newCaret);

    public static bool TryDeleteRow(string source, int caret, out string newSource, out int newCaret)
    {
        newSource = source;
        newCaret = Math.Clamp(caret, 0, source.Length);
        if (!TryLocate(source, caret, out var table, out var rowIndex, out _))
        {
            return false;
        }

        // Only the last remaining row deletes the whole table.
        // Deleting the header row promotes the first body row to
        // header (pipe tables are positional: rows[0] is the
        // header, so removing it and rebuilding does exactly
        // that); deleting the last body row leaves a header-only
        // table. This matches the rich-text and Vditor surfaces,
        // whose DOM delete-row only removes the table when no
        // rows remain.
        if (table.Rows.Count <= 1)
        {
            return TryDeleteTable(source, caret, out newSource, out newCaret);
        }

        var rows = table.Rows.Where((_, i) => i != rowIndex).ToList();
        var target = Math.Min(rowIndex, rows.Count - 1);
        return Rebuild(source, table, rows, target, 0, out newSource, out newCaret);
    }

    public static bool TryDeleteColumn(string source, int caret, out string newSource, out int newCaret)
    {
        newSource = source;
        newCaret = Math.Clamp(caret, 0, source.Length);
        if (!TryLocate(source, caret, out var table, out var rowIndex, out var columnIndex))
        {
            return false;
        }

        if (table.ColumnCount <= 1)
        {
            return TryDeleteTable(source, caret, out newSource, out newCaret);
        }

        var rows = table.Rows
            .Select(row => row with { Cells = row.Cells.Where((_, i) => i != columnIndex).ToList() })
            .ToList();
        var targetColumn = Math.Min(columnIndex, table.ColumnCount - 2);
        return Rebuild(source, table, rows, rowIndex, targetColumn, out newSource, out newCaret);
    }

    public static bool TryDeleteTable(string source, int caret, out string newSource, out int newCaret)
    {
        newSource = source;
        newCaret = Math.Clamp(caret, 0, source.Length);
        if (!TryFindTable(source, caret, out var table))
        {
            return false;
        }

        newSource = source[..table.Start] + source[table.End..];
        newCaret = Math.Clamp(table.Start, 0, newSource.Length);
        return true;
    }

    /// <summary>Finds the table block containing the caret, if any.</summary>
    public static bool TryFindTable(string source, int caret, out TableBlock table)
    {
        table = null!;
        caret = Math.Clamp(caret, 0, source.Length);
        var lines = SplitLines(source);
        var caretLine = LineIndexAt(lines, caret);
        foreach (var block in FindBlocks(source, lines))
        {
            if (caretLine >= block.HeaderLineIndex && caretLine <= LastLineIndex(block))
            {
                table = block;
                return true;
            }
        }

        return false;
    }

    private static bool TryInsertRow(string source, int caret, bool above, out string newSource, out int newCaret)
    {
        newSource = source;
        newCaret = Math.Clamp(caret, 0, source.Length);
        if (!TryLocate(source, caret, out var table, out var rowIndex, out _))
        {
            return false;
        }

        var empty = new TableRow(-1, 0, 0, Enumerable.Repeat(string.Empty, table.ColumnCount).ToList());
        var rows = table.Rows.ToList();
        var insertAt = above ? rowIndex : rowIndex + 1;
        rows.Insert(insertAt, empty);
        return Rebuild(source, table, rows, insertAt, 0, out newSource, out newCaret);
    }

    private static bool TryInsertColumn(string source, int caret, bool left, out string newSource, out int newCaret)
    {
        newSource = source;
        newCaret = Math.Clamp(caret, 0, source.Length);
        if (!TryLocate(source, caret, out var table, out var rowIndex, out var columnIndex))
        {
            return false;
        }

        var insertAt = left ? columnIndex : columnIndex + 1;
        var rows = table.Rows
            .Select(row =>
            {
                var cells = row.Cells.ToList();
                cells.Insert(insertAt, string.Empty);
                return row with { Cells = cells };
            })
            .ToList();
        return Rebuild(source, table, rows, rowIndex, insertAt, out newSource, out newCaret);
    }

    /// <summary>
    /// Locates the caret's data row (separator counts as the header
    /// row) and column inside its table.
    /// </summary>
    private static bool TryLocate(string source, int caret, out TableBlock table, out int rowIndex, out int columnIndex)
    {
        table = null!;
        rowIndex = 0;
        columnIndex = 0;
        if (!TryFindTable(source, caret, out table))
        {
            return false;
        }

        var lines = SplitLines(source);
        var caretLine = LineIndexAt(lines, caret);
        // Separator line counts as the header row; body row k sits
        // at separator + k (rows[0] is the header).
        rowIndex = caretLine <= table.SeparatorLineIndex ? 0 : caretLine - table.SeparatorLineIndex;
        if (rowIndex < 0 || rowIndex >= table.Rows.Count)
        {
            return false;
        }

        var line = lines[caretLine];
        var offsetInLine = caret - line.Start;
        columnIndex = ColumnAt(line.Text, offsetInLine, table.ColumnCount);
        return true;
    }

    private static bool Rebuild(
        string source, TableBlock table, IReadOnlyList<TableRow> rows,
        int caretRow, int caretColumn, out string newSource, out int newCaret)
    {
        var columnCount = rows.Count == 0 ? table.ColumnCount : rows.Max(row => row.Cells.Count);
        var text = new System.Text.StringBuilder();
        var caretOffset = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == 0)
            {
                // Caret target: the start of this row's target cell
                // content (after "| ").
                caretOffset = text.Length + 2;
            }

            text.Append(RenderRow(Pad(rows[i].Cells, columnCount)));
            if (i == 0)
            {
                text.Append('\n');
                text.Append(RenderSeparator(columnCount));
            }

            if (i < rows.Count - 1)
            {
                text.Append('\n');
            }
        }

        // The caret offset above assumed the target row is the header
        // row; for any other row, walk to that row's start first.
        if (caretRow > 0)
        {
            var blockText = text.ToString();
            var blockLines = blockText.Split('\n');
            // Row lines in the rebuilt block: header (0), separator
            // (1), then body rows at 2.. — the caret row's line is
            // caretRow + 1.
            var lineStart = 0;
            for (var i = 0; i < caretRow + 1; i++)
            {
                lineStart += blockLines[i].Length + 1;
            }

            caretOffset = lineStart + 2;
        }

        // Column offset within the target cell: "| " + the widths of
        // the preceding cells ("cell | " each).
        var targetCells = Pad(rows[caretRow].Cells, columnCount);
        for (var i = 0; i < caretColumn; i++)
        {
            caretOffset += targetCells[i].Length + 3;
        }

        newSource = source[..table.Start] + text + source[table.End..];
        newCaret = Math.Clamp(table.Start + caretOffset, 0, newSource.Length);
        return true;
    }

    private static IReadOnlyList<string> Pad(IReadOnlyList<string> cells, int count)
    {
        if (cells.Count >= count)
        {
            return cells.Take(count).ToList();
        }

        return cells.Concat(Enumerable.Repeat(string.Empty, count - cells.Count)).ToList();
    }

    private static string RenderRow(IReadOnlyList<string> cells)
        => "| " + string.Join(" | ", cells) + " |";

    private static string RenderSeparator(int columnCount)
        => "| " + string.Join(" | ", Enumerable.Repeat("---", columnCount)) + " |";

    private static int ColumnAt(string lineText, int offsetInLine, int columnCount)
    {
        var column = 0;
        var pipes = 0;
        for (var i = 0; i < Math.Min(offsetInLine, lineText.Length); i++)
        {
            if (lineText[i] == '|' && (i == 0 || lineText[i - 1] != '\\'))
            {
                pipes++;
            }
        }

        // Before the first pipe → column 0; between pipe n and n+1
        // → column n-1 (the leading pipe opens column 0).
        column = Math.Clamp(pipes - 1, 0, columnCount - 1);
        return column;
    }

    private static int LastLineIndex(TableBlock block)
    {
        var last = block.HeaderLineIndex;
        foreach (var row in block.Rows)
        {
            last = Math.Max(last, row.LineIndex);
        }

        return Math.Max(last, block.SeparatorLineIndex);
    }

    private static IEnumerable<TableBlock> FindBlocks(string source, IReadOnlyList<Line> lines)
    {
        for (var i = 0; i + 1 < lines.Count; i++)
        {
            if (!IsRowLine(lines[i].Text) || !IsSeparatorLine(lines[i + 1].Text))
            {
                continue;
            }

            var rows = new List<TableRow>();
            var header = ParseRow(lines[i], i);
            if (header is null)
            {
                continue;
            }

            rows.Add(header);
            var j = i + 2;
            while (j < lines.Count && IsRowLine(lines[j].Text) && !IsSeparatorLine(lines[j].Text))
            {
                var row = ParseRow(lines[j], j);
                if (row is null)
                {
                    break;
                }

                rows.Add(row);
                j++;
            }

            var endLine = j - 1;
            yield return new TableBlock(
                lines[i].Start,
                lines[endLine].End,
                i,
                i + 1,
                rows,
                rows.Max(row => row.Cells.Count));
            i = j - 1;
        }
    }

    private static TableRow? ParseRow(Line line, int lineIndex)
    {
        var cells = SplitCells(line.Text);
        if (cells is null)
        {
            return null;
        }

        return new TableRow(lineIndex, line.Start, line.End, cells);
    }

    /// <summary>Splits a row line on unescaped pipes; null when the line is not a row.</summary>
    private static IReadOnlyList<string>? SplitCells(string lineText)
    {
        var trimmed = lineText.Trim();
        if (!trimmed.StartsWith('|') || trimmed.IndexOf('|', 1) < 0)
        {
            return null;
        }

        var cells = new List<string>();
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (ch == '|' && (i == 0 || trimmed[i - 1] != '\\'))
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        cells.Add(current.ToString());
        // Drop the empty fragments outside the outer pipes.
        if (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[0]))
        {
            cells.RemoveAt(0);
        }

        if (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[^1]))
        {
            cells.RemoveAt(cells.Count - 1);
        }

        return cells.Select(cell => cell.Trim()).ToList();
    }

    private static bool IsRowLine(string lineText)
    {
        var trimmed = lineText.Trim();
        return trimmed.StartsWith('|') && trimmed.IndexOf('|', 1) > 0;
    }

    private static bool IsSeparatorLine(string lineText)
    {
        var cells = SplitCells(lineText);
        return cells is { Count: > 0 }
            && cells.All(cell => System.Text.RegularExpressions.Regex.IsMatch(cell, @"^:?-+:?$"));
    }

    private static int LineIndexAt(IReadOnlyList<Line> lines, int caret)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            if (caret <= lines[i].End)
            {
                return i;
            }
        }

        return lines.Count - 1;
    }

    private static IReadOnlyList<Line> SplitLines(string source)
    {
        var lines = new List<Line>();
        var start = 0;
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] != '\n')
            {
                continue;
            }

            lines.Add(new Line(start, i, source[start..i]));
            start = i + 1;
        }

        lines.Add(new Line(start, source.Length, source[start..]));
        return lines;
    }

    private sealed record Line(int Start, int End, string Text);
}
