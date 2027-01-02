namespace StudioX.Desktop;

using System.Windows;
using System.Windows.Controls;

/// <summary>列表和详情使用同一份经过校验的折线图案。旧清单按能力选用工作台图标。</summary>
internal sealed class PluginGlyph : Viewbox
{
    public static readonly DependencyProperty RowProperty = DependencyProperty.Register(
        nameof(Row), typeof(PluginCatalogRow), typeof(PluginGlyph),
        new PropertyMetadata(null, (sender, _) => ((PluginGlyph)sender).Refresh()));

    public PluginGlyph() => IsHitTestVisible = false;

    public PluginCatalogRow? Row
    {
        get => (PluginCatalogRow?)GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    private void Refresh()
    {
        if (Row is not { } row)
        {
            Child = null;
            return;
        }

        var drawing = row.Entry.Manifest?.Activity?.Icon;
        FrameworkElement icon = drawing is null
            ? new Icon { Kind = Fallback(row) }
            : new PluginActivityIconView(drawing);
        var tile = new Border
        {
            Width = 48,
            Height = 48,
            Padding = new Thickness(7),
            CornerRadius = new CornerRadius(5),
            Child = icon
        };
        var (background, foreground) = row.HasDiagnostic ? ("DiagnosticErrorSurface", "DiagnosticError")
            : drawing is not null ? ("Accent", "OnAccent")
            : row.Entry.Enabled ? ("SelectionSurface", "Text") : ("Panel", "Muted");
        tile.SetResourceReference(Border.BackgroundProperty, background);
        icon.SetResourceReference(drawing is null ? Icon.ForegroundProperty : PluginActivityIconView.ForegroundProperty, foreground);
        Child = tile;
    }

    private static string Fallback(PluginCatalogRow row)
    {
        var capabilities = row.Entry.Capabilities;
        if (row.HasDiagnostic)
        {
            return "problems";
        }
        if (capabilities.Contains("mcuConfigurationPreview"))
        {
            return "chip-board";
        }
        if (capabilities.Contains("debugAdapters"))
        {
            return "debug";
        }
        if (capabilities.Contains("decode"))
        {
            return "wave";
        }
        if (capabilities.Contains("languages"))
        {
            return "structure";
        }
        if (capabilities.Contains("agentTools"))
        {
            return "ai";
        }
        if (capabilities.Contains("panels"))
        {
            return "tools-grid";
        }
        if (capabilities.Contains("commands"))
        {
            return "terminal-window";
        }
        if (capabilities.Contains("settings"))
        {
            return "settings";
        }
        return "plug";
    }
}
