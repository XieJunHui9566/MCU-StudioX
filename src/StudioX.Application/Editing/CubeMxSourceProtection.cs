namespace StudioX.Application.Editing;

/// <summary>只检查 CubeMX 标记，绝不自动搬移代码或改写 .ioc。</summary>
public static class CubeMxSourceProtection
{
    public const string MainPath = "Core/Src/main.c";

    public static bool IsGeneratedSource(SourceDocument document) =>
        document.RelativePath.StartsWith("Core/", StringComparison.OrdinalIgnoreCase) &&
        document.Text.Contains("/* USER CODE BEGIN ", StringComparison.Ordinal);

    public static string? Warning(SourceDocument document)
    {
        if (!document.RelativePath.Equals(MainPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var lineNumber = 0;
        var gap = false;
        var firstLine = 0;
        foreach (var line in document.Text.AsSpan().EnumerateLines())
        {
            lineNumber++;
            var trimmed = line.Trim();
            if (trimmed.SequenceEqual("/* USER CODE END WHILE */"))
            {
                gap = true;
            }
            else if (gap && trimmed.SequenceEqual("/* USER CODE BEGIN 3 */"))
            {
                return firstLine == 0 ? null
                    : $"{MainPath} 第 {firstLine} 行起有内容位于 END WHILE 与 BEGIN 3 之间，CubeMX 重新生成时可能删除。请将自己的循环代码放在 USER CODE BEGIN 3 之后、循环右花括号之前。";
            }
            else if (gap && firstLine == 0 && !trimmed.IsEmpty)
            {
                firstLine = lineNumber;
            }
        }
        return gap ? $"{MainPath} 缺少与主循环对应的 USER CODE BEGIN 3 标记，重新生成前请备份并核对。" : null;
    }

    public static async Task<string?> CaptureAsync(LocalHistoryService history, string directory, SourceDocument source,
        string reason, CancellationToken token)
    {
        if (!IsGeneratedSource(source))
        {
            return null;
        }
        await history.CaptureAsync(directory, source.RelativePath, source.Text, reason, token).ConfigureAwait(false);
        return Warning(source);
    }
}
