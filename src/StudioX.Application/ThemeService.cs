namespace StudioX.Application;

using System.Text.RegularExpressions;
using StudioX.Foundation;
using StudioX.Packages;
public sealed partial class ThemeService(string dataDirectory)
{
    public ThemeArtworkService Artwork { get; } = new(dataDirectory);
    private static readonly string[] Keys = ["Background", "Surface", "Panel", "Border", "Text", "Muted", "Accent", "OnAccent"];
    public static ThemeDefinition Dark => new(1, "studiox.dark", "StudioX Dark", new()
    {
        ["Background"] = "#151B22",
        ["Surface"] = "#202A33",
        ["Panel"] = "#2C3945",
        ["Border"] = "#384855",
        ["Text"] = "#E2EAF0",
        ["Muted"] = "#A0B2BF",
        ["Accent"] = "#54D9C1",
        ["OnAccent"] = "#102C29"
    });
    public static ThemeDefinition Light => new(1, "studiox.light", "StudioX Light", new()
    {
        ["Background"] = "#FFFFFF",
        ["Surface"] = "#EDF3F5",
        ["Panel"] = "#DBE7EB",
        ["Border"] = "#C9D6DC",
        ["Text"] = "#21343E",
        ["Muted"] = "#566D79",
        ["Accent"] = "#00796E",
        ["OnAccent"] = "#FFFFFF"
    });
    public static void Validate(ThemeDefinition theme)
    {
        if (theme.Artwork is not null)
        {
            ThemeArtworkService.Validate(theme.Artwork);
        }
        PackValidator.Token(theme.Id);
        if (theme.FormatVersion != 1 || string.IsNullOrWhiteSpace(theme.DisplayName) || theme.Colors is null ||
            !theme.Colors.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(Keys) || theme.Colors.Values.Any(c => c is null || !HexColor().IsMatch(c)))
        {
            throw new StudioXException("THEME_FORMAT", "主题需要格式 1 和完整的八个 #RRGGBB 语义颜色。");
        }
    }
    public async Task<ThemeDefinition> LoadAsync(CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(dataDirectory, "preferences.json");
        if (!File.Exists(path))
        {
            return Dark;
        }
        var preferences = await JsonStore.ReadAsync<UserPreferences>(path, cancellationToken);
        if (preferences.FormatVersion != 1)
        {
            throw new StudioXException("PREFERENCES_FORMAT", "用户偏好格式不支持。");
        }
        PackValidator.Token(preferences.ThemeId);
        var theme = preferences.ThemeId switch
        {
            "studiox.dark" => Dark,
            "studiox.light" => Light,
            _ => await JsonStore.ReadAsync<ThemeDefinition>(PathBoundary.Resolve(dataDirectory, "themes/" + preferences.ThemeId + ".json"), cancellationToken)
        };
        Validate(theme);
        return theme;
    }
    public async Task SelectAsync(ThemeDefinition theme, CancellationToken cancellationToken = default)
    {
        Validate(theme);
        if (theme.Id is not ("studiox.dark" or "studiox.light"))
        {
            await JsonStore.WriteAsync(PathBoundary.Resolve(dataDirectory, "themes/" + theme.Id + ".json"), theme, cancellationToken);
        }
        await JsonStore.WriteAsync(Path.Combine(dataDirectory, "preferences.json"), new UserPreferences(1, theme.Id), cancellationToken);
    }
    public async Task<ThemeDefinition> ImportAsync(string path, CancellationToken cancellationToken = default)
    {
        var theme = await JsonStore.ReadAsync<ThemeDefinition>(path, cancellationToken);
        if (theme.Id is "studiox.dark" or "studiox.light")
        {
            throw new StudioXException("THEME_RESERVED", "自定义主题不能覆盖内置主题 ID。");
        }
        await SelectAsync(theme, cancellationToken);
        return theme;
    }
    [GeneratedRegex("^#[0-9A-Fa-f]{6}$", RegexOptions.CultureInvariant)] private static partial Regex HexColor();
}
