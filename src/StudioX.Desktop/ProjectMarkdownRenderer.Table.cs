namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Documents;

internal sealed partial class ProjectMarkdownRenderer
{
    private Table? TryTable(string[] lines, ref int index)
    {
        var separators = Cells(lines[index + 1]);
        if (separators.Count is 0 or > 24 ||
            separators.Any(cell => cell.Trim(':') is not { Length: > 0 } rule || rule.Any(c => c != '-')))
        {
            return null;
        }
        var header = Cells(lines[index]);
        if (header.Count != separators.Count)
        {
            return null;
        }

        var table = new Table { CellSpacing = 0, Margin = new(0, 4, 0, 14) };
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        foreach (var _ in header)
        {
            table.Columns.Add(new TableColumn { Width = new(1, GridUnitType.Star) });
        }
        AddRow(header, true);
        index++;
        while (index + 1 < lines.Length && lines[index + 1].Contains('|'))
        {
            var cells = Cells(lines[index + 1]);
            if (cells.Count == 0 || cells.Count > header.Count)
            {
                break;
            }
            AddRow(cells, false);
            index++;
        }
        return table;

        void AddRow(List<string> cells, bool first)
        {
            Reserve(1 + header.Count);
            var row = new TableRow();
            for (int i = 0; i < header.Count; i++)
            {
                var paragraph = ParagraphOf(i < cells.Count ? cells[i] : "");
                paragraph.Margin = new(0);
                if (separators[i].EndsWith(':'))

                {
                    paragraph.TextAlignment = separators[i].StartsWith(':') ? TextAlignment.Center : TextAlignment.Right;
                }
                var cell = new TableCell(paragraph)
                {
                    Padding = new(5, 6, 5, 6),
                    BorderThickness = new(i == 0 ? 1 : 0, first ? 1 : 0, 1, 1)
                };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "Border");
                if (first)
                {
                    cell.FontWeight = FontWeights.SemiBold;
                    cell.SetResourceReference(TextElement.BackgroundProperty, "ToolSurface");
                }
                row.Cells.Add(cell);
            }
            group.Rows.Add(row);
        }
    }

    private static List<string> Cells(string line)
    {
        string row = line.Trim();
        int start = row.StartsWith('|') ? 1 : 0;
        bool code = false;
        var cells = new List<string>();
        for (int i = start; i < row.Length; i++)
        {
            if (row[i] == '\\')
            {
                i++;
                continue;
            }
            if (row[i] == '`')
            {
                code = !code;
            }
            if (row[i] != '|' || code)
            {
                continue;
            }
            cells.Add(row[start..i].Trim());
            if (cells.Count > 24)
            {
                return cells;
            }
            start = i + 1;
        }
        if (start < row.Length)
        {
            cells.Add(row[start..].Trim());
        }
        return cells;
    }
}
