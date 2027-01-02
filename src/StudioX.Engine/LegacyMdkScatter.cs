namespace StudioX.Engine;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>仅接受单个原地执行区和单个 RW/ZI 区的静态 Scatter，任何额外选择器都不能丢弃。</summary>
internal static class LegacyMdkScatter
{
    private static readonly Regex Template = new("""
        \A \s* LR_IROM1 \s+ (?<load>0x[0-9a-fA-F]{1,8}) \s+ (?<length>0x[0-9a-fA-F]{1,8}) \s* \{ \s*
        ER_IROM1 \s+ (?<code>0x[0-9a-fA-F]{1,8}) \s+ (?<size>0x[0-9a-fA-F]{1,8}) \s* \{ \s*
        \*\.o \s* \( \s* RESET \s* , \s* \+First \s* \) \s*
        \* \s* \( \s* InRoot\$\$Sections \s* \) \s*
        \.ANY \s* \( \s* \+RO \s* \) \s* (?: \.ANY \s* \( \s* \+XO \s* \) \s* )? \} \s*
        RW_IRAM1 \s+ (?<data>0x[0-9a-fA-F]{1,8}) \s+ (?<bytes>0x[0-9a-fA-F]{1,8}) \s* \{ \s*
        \.ANY \s* \( \s* \+RW \s+ \+ZI \s* \) \s* \} \s* \} \s* \z
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking);

    internal static async Task<(LegacyMdkCpu.Region Flash, LegacyMdkCpu.Region Ram)> ReadAsync(
        string root, string path, LegacyMdkCpu.Region flash, LegacyMdkCpu.Region ram, CancellationToken token)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, path), 64 * 1024, "MDK_SCATTER", token);
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var match = Template.Match(string.Join('\n', text.Split('\n').Select(line => line.Split(';', 2)[0])));
        if (!match.Success || Number("load") != Number("code") || Number("length") != Number("size"))

        {
            throw new StudioXException("MDK_SCATTER", $"{path} 必须是单个原地执行的 ER_IROM1 和一个 RW_IRAM1。无法自动迁移自定义选择器、多区或动态地址。");
        }
        var code = new LegacyMdkCpu.Region(Number("code"), Number("size"));
        var data = new LegacyMdkCpu.Region(Number("data"), Number("bytes"));
        if (code.Bytes == 0 || data.Bytes == 0 || !flash.Contains(code) || !ram.Contains(data) || code.Overlaps(data))

        {
            throw new StudioXException("MDK_MEMORY", $"{path} 的代码区或数据区超出 MDK 目标窗口。");
        }
        return (code, data);

        uint Number(string name) => uint.Parse(match.Groups[name].Value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
}
