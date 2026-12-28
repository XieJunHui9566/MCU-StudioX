namespace StudioX.Application;

using System.Diagnostics;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>查找与替换共用匹配规则；先计算完整计划，再由编辑器作为一次可撤销操作应用。</summary>
public static class TextSearchService
{
    public static IReadOnlyList<TextSearchMatch> Find(string text, TextSearchOptions options, string? replacement = null)
        => Find(text, options, replacement, CancellationToken.None);

    public static IReadOnlyList<TextSearchMatch> Find(string text, TextSearchOptions options, string? replacement, CancellationToken token)
        => Prepare(options, replacement, token).Find(text, token);

    // 搜索计划只属于一次请求。工程内各文件复用表达式，超时、结果数量和替换长度仍按文件计算。
    internal static SearchPlan Prepare(TextSearchOptions options, string? replacement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (options.Pattern.Length == 0)
        {
            return new(null, false, null);
        }
        var pattern = options.RegularExpression ? options.Pattern : Regex.Escape(options.Pattern);
        if (options.WholeWord)
        {
            pattern = @"(?<![\p{L}\p{M}\p{N}_])(?:" + pattern + @")(?![\p{L}\p{M}\p{N}_])";
        }
        var flags = RegexOptions.CultureInvariant | RegexOptions.Multiline;
        if (!options.MatchCase)
        {
            flags |= RegexOptions.IgnoreCase;
        }
        if (options.RegularExpression && options.WholeWord)
        {
            // 先验证原表达式，避免全词边界中的 ] 意外补全用户尚未闭合的字符组。
            _ = new Regex(options.Pattern, flags, TimeSpan.FromMilliseconds(150));
        }
        return new(new Regex(pattern, flags, TimeSpan.FromMilliseconds(150)), options.RegularExpression, replacement);
    }

    internal sealed class SearchPlan(Regex? expression, bool regularExpression, string? replacement)
    {
        internal IReadOnlyList<TextSearchMatch> Find(string text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (expression is null)
            {
                return [];
            }
            var start = Stopwatch.GetTimestamp();
            var result = new List<TextSearchMatch>();
            long outputLength = text.Length;
            if (regularExpression && replacement is not null)
            {
                for (var match = expression.Match(text); match.Success; match = match.NextMatch())
                {
                    Add(match.Index, match.Length, match);
                }
            }
            else
            {
                foreach (var match in expression.EnumerateMatches(text))
                {
                    Add(match.Index, match.Length, null);
                }
            }
            token.ThrowIfCancellationRequested();
            return result;

            void Add(int index, int length, Match? capture)
            {
                token.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > 1000 || result.Count >= 50000)
                {
                    throw new StudioXException("SEARCH_LIMIT", "匹配结果超过 50,000 处或搜索耗时过长，请缩小查找范围。");
                }
                var value = capture is null ? replacement ?? "" : capture.Result(replacement!);
                if (replacement is not null)
                {
                    outputLength += value.Length - length;
                    if (outputLength > 4 * 1024 * 1024)
                    {
                        throw new StudioXException("REPLACE_LIMIT", "替换后文本超过编辑器的 4 MiB 限制，未修改文件。");
                    }
                }
                result.Add(new(index, length, value));
            }
        }
    }
}
