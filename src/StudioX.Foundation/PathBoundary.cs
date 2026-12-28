namespace StudioX.Foundation;

using System.Buffers;

/// <summary>所有包、工具和插件的路径均限制在所属目录内；不接受平台相关的别名路径。</summary>
public static class PathBoundary
{
    private static readonly SearchValues<char> InvalidCharacters = SearchValues.Create("<>:\"|?*/\\");

    public static string Resolve(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') || Path.IsPathRooted(relative))
        {
            throw new StudioXException("PATH_UNSAFE", $"路径必须是正斜杠分隔的相对路径：{relative}");
        }
        var path = relative.AsSpan();
        foreach (var part in path.Split('/'))
        {
            ValidateFileName(path[part]);
        }
        var absoluteRoot = Path.GetFullPath(root);
        if (!Path.EndsInDirectorySeparator(absoluteRoot))
        {
            absoluteRoot += Path.DirectorySeparatorChar;
        }
        var result = Path.GetFullPath(Path.Join(absoluteRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!result.StartsWith(absoluteRoot, HostPlatform.PathComparison))
        {
            throw new StudioXException("PATH_ESCAPE", "路径超出了组件目录。");
        }
        // 每层只读一次属性。FileInfo 对不存在的路径返回 -1，目录和悬空链接也须检查。
        for (var start = absoluteRoot.Length; ;)
        {
            var end = result.IndexOf(Path.DirectorySeparatorChar, start);
            var attributes = new FileInfo(end < 0 ? result : result[..end]).Attributes;
            if (attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new StudioXException("PATH_LINK", $"组件内不能包含符号链接或重解析点：{relative}");
            }
            if (end < 0)
            {
                break;
            }
            start = end + 1;
        }
        return result;
    }

    /// <summary>校验单个文件名，同时拒绝 Windows 设备别名；不访问文件系统。</summary>
    public static void ValidateFileName(string name) => ValidateFileName(name.AsSpan());

    private static void ValidateFileName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name[^1] is '.' or ' ' || name.ContainsAnyInRange('\0', '\x1f') ||
            name.ContainsAny(InvalidCharacters) || IsReserved(name))
        {
            throw new StudioXException("PATH_UNSAFE", $"路径含非法组成部分：{name}");
        }
    }

    private static bool IsReserved(ReadOnlySpan<char> part)
    {
        var dot = part.IndexOf('.');
        var stem = (dot < 0 ? part : part[..dot]).TrimEnd(' ');
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        return stem.Equals("CON", comparison) || stem.Equals("PRN", comparison) ||
            stem.Equals("AUX", comparison) || stem.Equals("NUL", comparison) ||
            // Win32 同样把上标 ¹、²、³ 当作端口设备数字，不能作为普通组件文件名。
            (stem.Length == 4 && (stem.StartsWith("COM", comparison) || stem.StartsWith("LPT", comparison)) &&
             stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }
}
