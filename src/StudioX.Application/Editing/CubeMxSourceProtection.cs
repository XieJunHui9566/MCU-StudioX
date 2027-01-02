namespace StudioX.Application.Editing;

/// <summary>只检查 CubeMX 标记，绝不自动搬移代码或改写 .ioc。</summary>
public static class CubeMxSourceProtection
{
    public const string MainPath = "Core/Src/main.c";

    public static bool IsGeneratedSource(SourceDocument document) =>
        document.RelativePath.StartsWith("Core/", StringComparison.OrdinalIgnoreCase) &&
        document.Text.Contains("/* USER CODE BEGIN ", StringComparison.Ordinal);

    public static string? Warning(SourceDocument document) => FindRisk(document)?.Warning;

    public static CubeMxSourceRisk? FindRisk(SourceDocument document)
    {
        if (!document.RelativePath.Equals(MainPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var lineNumber = 0;
        var marker = 0;
        var firstLine = 0;
        var lastLine = 0;
        var count = 0;
        var preceding = 0;
        var missing = false;
        var inBlock = false;
        foreach (var line in document.Text.AsSpan().EnumerateLines())
        {
            lineNumber++;
            var trimmed = line.Trim();
            if (trimmed.SequenceEqual("/* USER CODE END WHILE */"))
            {
                if (marker != 0)
                {
                    MissingMarker();
                }
                marker = lineNumber;
                preceding = count;
                inBlock = false;
            }
            else if (marker != 0 && trimmed.SequenceEqual("/* USER CODE BEGIN 3 */"))
            {
                marker = 0;
            }
            else if (marker != 0)
            {
                // 只把连续的非空代码行作为一处。缺失结束标记时不能把其余整个文件都选中。
                if (!trimmed.IsEmpty)
                {
                    if (!inBlock)
                    {
                        count++;
                    }
                    if (count == 1)
                    {
                        if (firstLine == 0)
                        {
                            firstLine = lineNumber;
                        }
                        lastLine = lineNumber;
                    }
                }
                inBlock = !trimmed.IsEmpty;
            }
        }
        if (marker != 0)
        {
            MissingMarker();
        }
        return count == 0 ? null : new(document.RelativePath, document.DiskHash, firstLine, lastLine, count, missing);

        void MissingMarker()
        {
            count = preceding + 1;
            if (preceding == 0)
            {
                missing = true;
                firstLine = lastLine = marker;
            }
        }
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
