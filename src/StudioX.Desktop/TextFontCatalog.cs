namespace StudioX.Desktop;

using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Media;
using StudioX.Application;
using StudioX.Foundation;

/// <summary>以实际字形覆盖筛选文本字体，防止符号字体把工程名和代码渲染成图形。</summary>
internal static class TextFontCatalog
{
    private const string RequiredCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_.-/";
    private static readonly ConcurrentQueue<string> diagnostics = new();
    private static readonly ConcurrentDictionary<string, bool> textFamilies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<Task<string[]>> installed = new(() => Task.Run(() => Fonts.SystemFontFamilies
        .Select(family => family.Source).Distinct(StringComparer.OrdinalIgnoreCase)
        .Where(IsTextName).Order(StringComparer.CurrentCultureIgnoreCase).ToArray()));

    internal static Task<string[]> ListAsync() => installed.Value;
    internal static bool ListingStarted => installed.IsValueCreated;

    internal static IEnumerable<string> TakeDiagnostics()
    {
        while (diagnostics.TryDequeue(out var message))
        {
            yield return message;
        }
    }

    internal static FontFamily InterfaceFont(string family)
    {
        // 西文字体可能完全不含汉字。显式指定简体中文后备，避免 WPF 按系统语言逐字选用其他字形。
        const string fallback = "Microsoft YaHei UI";
        return new FontFamily(family.Split(',', StringSplitOptions.TrimEntries).Contains(fallback, StringComparer.OrdinalIgnoreCase)
            ? family : family + ", " + fallback);
    }

    internal static bool IsTextFamily(string family) => !string.IsNullOrWhiteSpace(family) &&
        family.Split(',', StringSplitOptions.TrimEntries).All(IsTextName);

    internal static void Validate(string family)
    {
        TypographyService.ValidateFontFamily(family);
        if (!IsTextFamily(family))
        {
            throw new StudioXException("TYPOGRAPHY_TEXT_FONT", "请选择能正常显示字母、数字和文件名的已安装文本字体，不能使用符号或图标字体：" + family);
        }
    }

    internal static TypographySettings Recover(TypographySettings settings) => IsTextFamily(settings.FontFamily)
        ? settings : settings with
        {
            FontFamily = new TypographySettings().FontFamily
        };

    internal static EditorSettings Recover(EditorSettings settings) => IsTextFamily(settings.FontFamily)
        ? settings : settings with
        {
            FontFamily = "Consolas"
        };

    // 启动时只核对设置里实际使用的字体。打开外观页后再枚举，复用相同的字形校验。
    private static bool IsTextName(string name) => name.Length is > 0 and <= 100 && textFamilies.GetOrAdd(name, CheckFamily);

    private static bool CheckFamily(string name)
    {
        try
        {
            TypographyService.ValidateFontFamily(name);
            var family = new FontFamily(name);
            // WPF 会把不存在的变体映射到其他字体。比对字族名称，保留已安装字体的本地化名称。
            if (!family.FamilyNames.Values.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
            var face = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            // 部分工程符号字体未标记 Symbol，仍需逐字检查常见文件名字符。
            return face.TryGetGlyphTypeface(out var glyph) && !glyph.Symbol &&
                RequiredCharacters.All(character => glyph.CharacterToGlyphMap.TryGetValue(character, out var index) && index != 0);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.IO.IOException or System.IO.FileFormatException or StudioXException)
        {
            diagnostics.Enqueue("字体元数据读取失败：" + name + "\n" + error);
            return false;
        }
    }
}
