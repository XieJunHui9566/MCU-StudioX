namespace StudioX.Engine;

/// <summary>独立 CMake 工程的原 MDK 文件只作为用户的历史资料，不参与构建或固件凭据。</summary>
public static class StandaloneCMakeInputs
{
    public static bool Excludes(string relative)
    {
        // 独立命令行构建的输出不能使 IDE 下载凭据失效，也不应当被复制进私有目录。
        if (relative.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase) &&
            relative.IndexOfAny(['/', '\\']) >= 0)
        {
            return true;
        }
        // 不能按 MDK-ARM、Keil 等目录名排除。旧工程常把仍参与编译的 C 文件、汇编和库放在同一目录。
        var extension = Path.GetExtension(relative).ToLowerInvariant();
        // uVision 把用户名附在 .uvguix 后。后缀能作为源码或脚本时优先保留，避免误排同名用户输入。
        if (extension is ".cmake" or ".c" or ".cpp" or ".cc" or ".cxx" or ".s" or ".asm" or ".h" or ".hpp" or
            ".inc" or ".ld" or ".lds" or ".a" or ".lib")
        {
            return false;
        }
        var name = Path.GetFileName(relative);
        if (extension is ".bak" or ".old" or ".orig")

        {
            extension = Path.GetExtension(Path.GetFileNameWithoutExtension(name)).ToLowerInvariant();
        }
        return extension is ".uvprojx" or ".uvproj" or ".uvoptx" or ".uvopt" or ".uvmpw" or ".uvgui" or ".uvguix" or ".sct" ||
            name.Contains(".uvguix.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains(".uvgui.", StringComparison.OrdinalIgnoreCase);
    }
}
