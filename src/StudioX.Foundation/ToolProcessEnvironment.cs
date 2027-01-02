namespace StudioX.Foundation;

using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>只提供操作系统必需项、私有用户目录与调用方明确声明的组件配置。宿主环境不参与合并。</summary>
public static class ToolProcessEnvironment
{
    public static Dictionary<string, string> Create(ToolWorkspace workspace, string executable,
        IReadOnlyDictionary<string, string>? options = null, IReadOnlyList<string>? remove = null)
    {
        if (!Path.IsPathFullyQualified(executable))
        {
            throw new StudioXException("TOOL_MISSING", "工具必须指定完整路径：" + executable);
        }
        var home = workspace.DirectoryPath;
        var temp = workspace.TemporaryDirectory;
        var local = Path.Combine(home, "local");
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var windows = OperatingSystem.IsWindows();
        var result = new Dictionary<string, string>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            ["PATH"] = string.Join(Path.PathSeparator, Path.GetDirectoryName(executable)!, windows ? system : "/usr/bin:/bin"),
            ["LANG"] = "C.UTF-8",
            ["PYTHONNOUSERSITE"] = "1",
            ["PYTHONDONTWRITEBYTECODE"] = "1",
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = Path.Combine(home, ".gitconfig"),
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["PIP_CONFIG_FILE"] = windows ? "NUL" : "/dev/null",
            ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1",
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["POWERSHELL_TELEMETRY_OPTOUT"] = "1",
            ["POWERSHELL_UPDATECHECK"] = "Off"
        };
        if (windows)
        {
            var os = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            result["SystemRoot"] = os;
            result["WINDIR"] = os;
            result["COMSPEC"] = Path.Combine(system, "cmd.exe");
            result["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
            result["OS"] = "Windows_NT";
            result["PROCESSOR_ARCHITECTURE"] = RuntimeInformation.OSArchitecture == Architecture.X64
                ? "AMD64" : RuntimeInformation.OSArchitecture.ToString().ToUpperInvariant();
            result["NUMBER_OF_PROCESSORS"] = Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            result["SystemDrive"] = Path.GetPathRoot(os)!.TrimEnd('\\');
            result["HOMEDRIVE"] = Path.GetPathRoot(home)!.TrimEnd('\\');
            result["HOMEPATH"] = home[result["HOMEDRIVE"].Length..];
        }
        if (remove is not null)
        {
            foreach (var name in remove)
            {
                result.Remove(name);
            }
        }
        if (options is not null)
        {
            foreach (var (name, value) in options)
            {
                if (string.IsNullOrWhiteSpace(name) || name.Contains('=') || name.Contains('\0') || value.Contains('\0'))
                {
                    throw new StudioXException("TOOL_ENV", "工具环境变量包含非法名称或值。");
                }
                result[name] = value;
            }
        }
        // SDK 专用路径由后端声明，用户配置和临时目录只能由运行工作区分配。
        result["HOME"] = result["USERPROFILE"] = home;
        result["TMPDIR"] = result["TEMP"] = result["TMP"] = temp;
        result["APPDATA"] = Path.Combine(home, "roaming");
        result["LOCALAPPDATA"] = local;
        result["XDG_CACHE_HOME"] = Path.Combine(local, "cache");
        result["XDG_CONFIG_HOME"] = Path.Combine(home, ".config");
        result["XDG_DATA_HOME"] = Path.Combine(local, "data");
        result["XDG_STATE_HOME"] = Path.Combine(local, "state");
        result["DOTNET_CLI_HOME"] = home;
        result["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(local, "bundles");
        result["NUGET_PACKAGES"] = Path.Combine(local, "nuget");
        result["PSModuleAnalysisCachePath"] = Path.Combine(local, "PSModuleAnalysisCache");
        result["PYTHONPYCACHEPREFIX"] = Path.Combine(local, "pycache");
        result["PYTHONUSERBASE"] = Path.Combine(local, "python");
        result["PIP_CACHE_DIR"] = Path.Combine(local, "pip");
        result["CCACHE_DIR"] = Path.Combine(local, "ccache");
        if (!result.TryGetValue("PATH", out var path) || path.Split(Path.PathSeparator).Any(p => !Path.IsPathFullyQualified(p)))
        {
            throw new StudioXException("TOOL_PATH", "工具搜索目录必须使用绝对路径。");
        }
        return result;
    }

    internal static void ApplyOfflineDefaults(Dictionary<string, string> environment, ToolWorkspace workspace)
    {
        // 构建脚本可能间接调用包管理器。禁止这些工具自动获取依赖，私有化配置查找。
        // 这是工具级默认行为，不能替代 AppContainer 的内核访问检查。
        var home = workspace.DirectoryPath;
        environment["GIT_ALLOW_PROTOCOL"] = "file";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_ATTR_NOSYSTEM"] = "1";
        environment["GIT_CONFIG_GLOBAL"] = Path.Combine(home, ".gitconfig");
        environment["PIP_NO_INDEX"] = "1";
        environment["PIP_CONFIG_FILE"] = "NUL";
        environment["CARGO_NET_OFFLINE"] = "true";
        environment["CARGO_HOME"] = Path.Combine(home, ".cargo");
        environment["npm_config_offline"] = "true";
        environment["npm_config_userconfig"] = Path.Combine(home, ".npmrc");
        environment["CURL_HOME"] = home;
        environment["NETRC"] = Path.Combine(home, "_netrc");
    }

    internal static void Apply(ProcessStartInfo start, ToolWorkspace workspace,
        IReadOnlyDictionary<string, string>? options, IReadOnlyList<string>? remove)
    {
        if (start.UseShellExecute)
        {
            throw new StudioXException("TOOL_SHELL", "工具进程不能通过系统文件关联启动。");
        }
        var environment = Create(workspace, start.FileName, options, remove);
        start.Environment.Clear();
        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }
        if (string.IsNullOrEmpty(start.WorkingDirectory))
        {
            start.WorkingDirectory = workspace.DirectoryPath;
        }
    }
}
