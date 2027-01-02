namespace StudioX.Engine.Arduino;

using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using StudioX.Foundation;

/// <summary>固定 ESP32 核心的 Windows 命令适配。只影响本次 CLI 调用，不修改平台文件。</summary>
internal static class ArduinoEsp32Recipes
{
    [SupportedOSPlatform("windows")]
    internal static async Task<ProcessResult> CompileAsync(ProcessRequest request, IReadOnlyList<string> arguments,
        ResolvedToolset tools, string config, string data, string userData, string libraries, string buildCache,
        string[] outputs, CancellationToken token)
    {
        if (arguments is not ["compile", "--fqbn", var fqbn, .., var sketch] ||
            ArduinoBoard.Supported.SingleOrDefault(item => item.Fqbn == fqbn) is not { PlatformId: "esp32", Target: { } chip } ||
            outputs.Length == 0 || tools.Manifest.ComponentVersions?.GetValueOrDefault("esp32:esp32") != "3.3.8")

        {
            throw new StudioXException("ARDUINO_BOARD", "ESP32 编译需要明确的已适配板型。");
        }

        var packages = PathBoundary.Resolve(data, "packages");
        string Indexed(string path)
        {
            var relative = Path.GetRelativePath(packages, path).Replace('\\', '/');
            if (!tools.Manifest.Sha256.ContainsKey("seed/packages/" + relative))

            {
                throw new StudioXException("ARDUINO_RUNTIME", "未找到受索引的 ESP32 工具：" + relative);
            }
            return EspressifNativePath.ForExecutable(PathBoundary.Resolve(packages, relative));
        }

        var xtensa = chip is "esp32" or "esp32s3";
        var prefix = xtensa ? "xtensa-esp-elf" : "riscv32-esp-elf";
        var home = PathBoundary.Resolve(packages, xtensa ? "esp32/tools/esp-x32/2601" : "esp32/tools/esp-rv32/2601");
        var gcc = Path.Combine(home, "bin", prefix + "-gcc.exe");
        var gxx = Path.Combine(home, "bin", prefix + "-g++.exe");
        var platform = Indexed(Path.Combine(packages, "esp32/hardware/esp32/3.3.8/platform.txt"));
        var environment = ToolsetEnvironment.Create(tools);
        EspressifCompilerSandbox.BindCompilers(gcc, gxx, environment, Indexed);
        var dyn = "";
        if (xtensa)
        {
            var name = "xtensa_" + chip + ".so";
            environment["XTENSA_GNU_CONFIG"] = Indexed(Path.Combine(home, "lib", name));
            dyn = " -mdynconfig=" + name;
        }
        using var guard = BuildNinja.OpenEspGuard(userData);
        var launcher = EspressifNativePath.ForExecutable(guard.Name);
        using var scope = new WindowsBuildSandbox(guard.Name, packages, tools.Fingerprint, sketch, libraries, outputs[0], buildCache, token);
        await EspressifCompilerSandbox.VerifyAsync(launcher, outputs[0], scope, environment, config, platform, token);
        request.Output?.Report("Arduino ESP32：GCC、预处理、汇编和非 LTO 链接的 Windows 受限令牌自检通过。CLI 和其他辅助工具仍使用低完整性进程。\n");

        // 直接复用已校验的平台配方，只替换程序入口。保留原厂的 include、链接脚本、库顺序和输出参数。
        var result = arguments.Take(arguments.Count - 1).ToList();
        var lines = await File.ReadAllLinesAsync(platform, token);
        foreach (var rule in new[] { "c.o", "cpp.o", "S.o", "c.combine" })
        {
            var key = "recipe." + rule + ".pattern=";
            var link = rule == "c.combine";
            var driver = link || rule == "cpp.o" ? environment["STUDIOX_GCC_CXX"] : environment["STUDIOX_GCC_C"];
            var cmd = link ? "c.elf" : rule == "cpp.o" ? "cpp" : "c";
            var start = key + "\"{compiler.path}{compiler." + cmd + ".cmd}\"";
            var line = lines.SingleOrDefault(s => s.StartsWith(start + " ", StringComparison.Ordinal))
                ?? throw new StudioXException("ARDUINO_RUNTIME", "ESP32 平台配方与受保护的工具不匹配：" + rule);
            var mode = link ? " --link" : "";
            result.AddRange(["--build-property", $"{key}\"{launcher}\"{mode} \"{driver}\"{dyn}{line[start.Length..]}"]);
        }
        // AppContainer 不能通过 type 读取 NUL。break 无输出，重定向创建相同的零字节文件。
        Add("prebuild.6", "if not exist \"{build.path}\\build_opt.h\" break > \"{build.path}\\build_opt.h\"");
        Add("prebuild.7", "break > \"{file_opts.path}\"");
        Add("core.postbuild.1", "break > \"{file_opts.path}\"");

        if (arguments.Contains("--output-dir"))
        {
            // 保留厂商在 sketch_path 下建立的附加导出目录。该路径由构建服务指向私有构建区。
            // 只从受支持的 FQBN 取前三段，与平台脚本一致。这里不依赖宿主 PowerShell 或其配置。
            var target = @"{sketch_path}\build\" + string.Join('.', fqbn.Split(':').Take(3));
            var sources = new[]
            {
                @"{build.path}\{build.project_name}.*",
                @"{build.path}\partitions.csv",
                @"{build.path}\sdkconfig",
                @"{build.path}\flash_args",
                @"{runtime.platform.path}\tools\partitions\boot_app0.bin",
                @"{build.path}\build.options.json"
            };
            for (var index = 0; index < sources.Length; index++)
            {
                var ensure = index == 0 ? $"if not exist \"{target}\" mkdir \"{target}\" & " : "";
                Add("savehex.postsavehex." + index, $"{ensure}COPY /y \"{sources[index]}\" \"{target}\"");
            }
        }
        result.Add(sketch);
        var run = await new ProcessRunner().RunAsync(request with
        {
            Arguments = ["--config-file", config, "--no-color", .. result],
            Environment = environment,
            RemoveEnvironment = ToolsetEnvironment.AmbientVariables,
            CompilerScope = scope,
            WriteDirectories = [buildCache, .. outputs]
        }, token);
        var database = PathBoundary.Resolve(outputs[0], "compile_commands.json");
        if (run.Success && File.Exists(database))
        {
            // 分析数据库只描述真实编译器。语言服务不执行启动器，也不继承已释放的沙箱令牌。
            var entries = JsonNode.Parse(await File.ReadAllTextAsync(database, token))!.AsArray();
            foreach (var entry in entries)

            {
                if (entry?["arguments"] is JsonArray args && args.Count > 1 &&
                                    HostPlatform.PathComparer.Equals(args[0]?.GetValue<string>(), launcher))

                {
                    args.RemoveAt(0);
                }
            }
            await JsonStore.WriteAsync(database, entries, token);
        }
        return run;

        void Add(string hook, string command) =>
            result.AddRange(["--build-property", "recipe.hooks." + hook + ".pattern=cmd /d /c " + command]);
    }
}
