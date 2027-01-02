namespace StudioX.Engine;

using System.Runtime.Versioning;
using System.Text;
using StudioX.Foundation;

/// <summary>仅用于已验证过驱动计划格式和汇编器选择规则的 ESP 编译器，不参与下载或调试。</summary>
[SupportedOSPlatform("windows")]
internal static class EspressifCompilerSandbox
{
    internal static bool Supports(ResolvedToolset tools, EspressifProjectSettings sdk) =>
        sdk.Framework == "esp-idf" && tools.Manifest.ComponentVersions?.GetValueOrDefault("gcc") == "esp-14.2.0_20260121";

    internal static async Task<WindowsBuildSandbox> PrepareAsync(string launcher, string project, string build, ResolvedToolset tools,
        EspressifProjectSettings sdk, ToolWorkspace policy, Dictionary<string, string> environment, StringBuilder log,
        CancellationToken token)
    {
        var target = EspressifXtensaBinding.Compilers(tools, sdk);
        var gcc = target.Tool("gcc");
        var gxx = target.Tool("gxx");
        BindCompilers(gcc, gxx, environment, Indexed);
        var scope = new WindowsBuildSandbox(launcher, launcher, project, build, [tools.RootDirectory], [], token,
            nativeCompiler: true, customCommands: true);
        try
        {
            await VerifyAsync(launcher, build, scope, environment, Path.Combine(policy.DirectoryPath, "sitecustomize.py"),
                "studiox-native-tools.cmake", token);
            log.AppendLine("ESP GCC：驱动、编译前端、汇编器及 IDF 非 LTO 链接器使用 Windows 受限令牌，Winsock 与文件读取隔离自检通过。");
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        string Indexed(string path)
        {
            var relative = Path.GetRelativePath(tools.RootDirectory, path).Replace('\\', '/');
            if (!tools.Manifest.Sha256.ContainsKey(relative))

            {
                throw new StudioXException("ESPRESSIF_POLICY", "未找到已索引的编译阶段程序：" + relative);
            }
            // 驱动按自身路径推导库和子工具。保留其原来的目录别名和程序名。
            return EspressifNativePath.ForExecutable(path);
        }
    }

    internal static void BindCompilers(string gcc, string gxx, Dictionary<string, string> environment, Func<string, string> Indexed)
    {
        var prefix = Path.GetFileName(gcc) switch
        {
            "xtensa-esp-elf-gcc.exe" => "xtensa-esp-elf",
            "riscv32-esp-elf-gcc.exe" => "riscv32-esp-elf",
            _ => throw new StudioXException("ESPRESSIF_POLICY", "无法确认 ESP 编译器的目标架构。")
        };
        var home = Path.GetDirectoryName(Path.GetDirectoryName(gcc))!;
        var frontend = $"libexec/gcc/{prefix}/14.2.0/";
        var assembler = $"{prefix}/bin/";
        environment["STUDIOX_GCC_C"] = Indexed(gcc);
        environment["STUDIOX_GCC_CXX"] = Indexed(gxx);
        environment["STUDIOX_GCC_CC1"] = Indexed(Path.Combine(home, frontend, "cc1.exe"));
        environment["STUDIOX_GCC_CC1PLUS"] = Indexed(Path.Combine(home, frontend, "cc1plus.exe"));
        environment["STUDIOX_GCC_AS"] = Indexed(Path.Combine(home, assembler, "as.exe"));
        environment["STUDIOX_GCC_COLLECT"] = Indexed(Path.Combine(home, frontend, "collect2.exe"));
        environment["STUDIOX_GCC_LD"] = Indexed(Path.Combine(home, assembler, "ld.exe"));
        if (prefix == "riscv32-esp-elf")
        {
            environment["STUDIOX_GCC_AS1"] = Indexed(Path.Combine(home, assembler, "as-xespv2p1.exe"));
            environment["STUDIOX_GCC_AS2"] = Indexed(Path.Combine(home, assembler, "as-xespv2p2.exe"));
        }
    }

    internal static async Task VerifyAsync(string launcher, string build, WindowsBuildSandbox scope,
        Dictionary<string, string> environment, string outside, string approved, CancellationToken token)
    {
        var access = scope.CompilerAccess;
        environment["STUDIOX_GCC_STAGE"] = access.Stage;
        environment["STUDIOX_GCC_TOOLS"] = access.Component;
        environment["STUDIOX_GCC_TEMP"] = EspressifNativePath.ForProject(access.Temp);
        // 一次构建只检查一次。使用真实令牌与既有策略文件做反向检查，不能靠文件不存在证明拒绝读取。
        var result = await new ProcessRunner().RunAsync(new(launcher, ["--verify", outside, approved], build, TimeSpan.FromSeconds(15),
            environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
        {
            WriteDirectories = [],
            CompilerScope = scope
        }, token);
        if (!result.Success || !result.StandardOutput.Contains("STUDIOX_GCC_RESTRICTED_OK", StringComparison.Ordinal))

        {
            throw new StudioXException("ESPRESSIF_POLICY", $"ESP 编译隔离自检失败，已停止。退出码 {result.ExitCode:X}。{result.StandardError}");
        }
    }
}
