namespace StudioX.Desktop;

using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

/// <summary>只渲染随产品分发的文本、表格、流程图与代码，不执行脚本或加载外部内容。</summary>
internal static class HelpDocumentRenderer
{
    internal static FlowDocument Render(string markdown, string? summary = null)
    {
        var document = new FlowDocument { LineHeight = 25, TextAlignment = TextAlignment.Left, PagePadding = new(24, 0, 24, 24) };
        document.SetResourceReference(TextElement.FontFamilyProperty, "WorkbenchFontFamily");
        document.SetResourceReference(TextElement.FontSizeProperty, "WorkbenchFontSize");
        document.SetResourceReference(TextElement.ForegroundProperty, "Text");
        if (!string.IsNullOrWhiteSpace(summary))
        {
            var introduction = new Paragraph(new Run(summary)) { Margin = new(0) };
            introduction.SetResourceReference(TextElement.ForegroundProperty, "Muted");
            document.Blocks.Add(introduction);
        }
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("# ", StringComparison.Ordinal))
            {
                continue;
            }
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                var code = new List<string>();
                while (++index < lines.Length && !lines[index].StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[index]);
                }
                if (line == "```flow")
                {
                    foreach (var row in code.Where(row => !string.IsNullOrWhiteSpace(row)))

                    {
                        document.Blocks.Add(FlowRow(row));
                    }
                    continue;
                }
                var block = new Paragraph(new Run(string.Join('\n', code))) { FontFamily = new("Consolas"), LineHeight = 21, Padding = new(12), Margin = new(0, 8, 0, 14) };
                block.SetResourceReference(TextElement.BackgroundProperty, "ToolSurface");
                document.Blocks.Add(block);
            }
            else if (line.StartsWith('|'))
            {
                var rows = new List<string[]>();
                do
                {
                    var cells = lines[index].Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToArray();
                    if (!cells.All(cell => Regex.IsMatch(cell, "^:?-+:?$")))
                    {
                        rows.Add(cells);
                    }
                    index++;
                } while (index < lines.Length && lines[index].StartsWith('|'));
                index--;
                var table = new Table { CellSpacing = 0, Margin = new(0, 6, 0, 16) };
                var group = new TableRowGroup();
                table.RowGroups.Add(group);
                foreach (var cells in rows)
                {
                    var row = new TableRow();
                    foreach (var cell in cells)
                    {
                        var value = new TableCell(Paragraph(cell)) { Padding = new(8), BorderThickness = new(0, 0, 0, 1) };
                        value.SetResourceReference(TableCell.BorderBrushProperty, "Border");
                        if (group.Rows.Count == 0)
                        {
                            value.FontWeight = FontWeights.SemiBold;
                            value.SetResourceReference(TextElement.BackgroundProperty, "ToolSurface");
                        }
                        row.Cells.Add(value);
                    }
                    group.Rows.Add(row);
                }
                document.Blocks.Add(table);
            }
            else
            {
                var heading = line.StartsWith("## ", StringComparison.Ordinal) ? 2 : line.StartsWith("### ", StringComparison.Ordinal) ? 3 : 0;
                var block = Paragraph(heading > 0 ? line[(heading + 1)..] : line.StartsWith("- ", StringComparison.Ordinal) ? "•  " + line[2..] : line);
                block.Margin = heading > 0 ? new(0, 18, 0, 8) : new(0, 0, 0, 9);
                if (heading > 0)
                {
                    block.SetResourceReference(TextElement.FontSizeProperty, heading == 2 ? "WorkbenchHeadingSize" : "WorkbenchFontSize");
                    block.FontWeight = FontWeights.SemiBold;
                }
                document.Blocks.Add(block);
            }
        }
        return document;
    }

    // 源文只含节点文本和箭头，复制到剪贴板后仍可读。节点自动等宽换行。
    private static BlockUIContainer FlowRow(string source)
    {
        var grid = new Grid();
        AutomationProperties.SetName(grid, source);
        var nodes = source.Split('→', StringSplitOptions.TrimEntries);
        for (var index = 0; index < nodes.Length; index++)
        {
            if (index > 0)
            {
                var arrow = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M0,5 H18 M13,0 L18,5 13,10"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new(5, 0, 5, 0),
                    StrokeThickness = 1.5
                };
                arrow.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
                Add(arrow, GridLength.Auto);
            }
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var last = index == nodes.Length - 1;
            var parts = nodes[index].Split('|', 2, StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                var title = labels.Children.Count == 0;
                var label = new TextBlock
                {
                    Text = part,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center,
                    FontWeight = title ? FontWeights.SemiBold : FontWeights.Normal,
                    Margin = new(0, 2, 0, 2)
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, last ? "OnAccent" : title ? "Text" : "Muted");
                labels.Children.Add(label);
            }
            var box = new Border { Child = labels, Padding = new(5, 8, 5, 8), BorderThickness = new(1), CornerRadius = new(4) };
            box.SetResourceReference(Border.BackgroundProperty, last ? "Accent" : "ToolSurface");
            box.SetResourceReference(Border.BorderBrushProperty, last ? "Accent" : "Border");
            Add(box, new(1, GridUnitType.Star));
        }
        return new BlockUIContainer(grid) { Margin = new(0, 6, 0, 14) };

        void Add(UIElement item, GridLength width)
        {
            Grid.SetColumn(item, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            grid.Children.Add(item);
        }
    }

    private static Paragraph Paragraph(string text)
    {
        var paragraph = new Paragraph();
        foreach (var part in Regex.Split(text, "(`[^`]+`|\\*\\*[^*]+\\*\\*)"))
        {
            if (part.StartsWith('`') && part.EndsWith('`'))
            {
                paragraph.Inlines.Add(new Run(part[1..^1]) { FontFamily = new FontFamily("Consolas") });
            }
            else if (part.StartsWith("**", StringComparison.Ordinal) && part.EndsWith("**", StringComparison.Ordinal))
            {
                paragraph.Inlines.Add(new Bold(new Run(part[2..^2])));
            }
            else
            {
                paragraph.Inlines.Add(new Run(part));
            }
        }
        return paragraph;
    }
}
