using System.Text;
using StudioX.Engine;
using StudioX.Foundation;

internal static class EspressifCompilerPolicyChecks
{
    internal static async Task<int> RunAsync(string runtime, string output)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        if (Path.Exists(output))
        {
            throw new IOException("Use a new output directory.");
        }
        var data = Directory.CreateDirectory(Path.Combine(output, "data")).FullName;
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = cancel.Token;
        var count = 0;
        const string id = "espressif.idf";
        var component = PathBoundary.Resolve(catalog.RootDirectory, id);
        var versions = Directory.GetDirectories(component);
        foreach (var path in versions.Where(path => File.Exists(Path.Combine(path, "toolset.json"))))
        {
            using var lease = ToolUsageLease.Acquire(path);
            var tools = await catalog.ResolveAsync(id, Path.GetFileName(path), "esp-idf", token);
            using var guard = BuildNinja.OpenEspGuard(data);
            foreach (var target in new[] { "esp32c3", "esp32" })
            {
                var sdk = new EspressifProjectSettings("esp-idf", target, EspressifSdkIdentity.DeclaredVersion(tools.Manifest));
                if (!EspressifCompilerSandbox.Supports(tools, sdk))
                {
                    continue;
                }
                var home = PathBoundary.Resolve(output, tools.Manifest.Version + "/" + target);
                var project = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
                var build = Directory.CreateDirectory(Path.Combine(project, ".build")).FullName;
                var environment = await EspressifBuildEnvironment.CreateAsync(project, tools, sdk, token);
                var compiler = EspressifNativePath.ForExecutable(EspressifXtensaBinding.Compilers(tools, sdk).Tool("gcc"));
                await EspressifNativeTools.PrepareAsync(build, tools, sdk, token, guard.Name);
                await File.WriteAllTextAsync(Path.Combine(project, "ok.h"), "#define VALUE 18\n", token);
                await File.WriteAllTextAsync(Path.Combine(home, "outside.h"), "#define VALUE 19\n", token);
                await File.WriteAllTextAsync(Path.Combine(project, ".env"), "#define VALUE 20\n", token);
                await File.WriteAllTextAsync(Path.Combine(home, "outside.rsp"), "-DVALUE=21\n", token);
                await File.WriteAllTextAsync(Path.Combine(project, "normal.rsp"), "-include ../ok.h\n", token);
                await File.WriteAllTextAsync(Path.Combine(project, "unit.c"), "int value(void) { return VALUE; }\n", token);
                const string script = "SECTIONS { . = 0x40000000; .text : { *(.text*) } }\n";
                await File.WriteAllTextAsync(Path.Combine(project, "ok.ld"), script, token);
                await File.WriteAllTextAsync(Path.Combine(home, "outside.ld"), script, token);
                using var policy = new ToolWorkspace();
                await EspressifScriptPolicy.PrepareAsync(policy, project, tools.RootDirectory, environment, token);
                var log = new StringBuilder();
                // 先证明夹具和测试参数都能生成对象，再以完全相同的输入验证内核拒绝。
                var cases = new[] { new[] { "@../normal.rsp" }, ["-include", "../../outside.h"],
                    ["-include", "../.env"], ["@../../outside.rsp"] };
                foreach (var item in cases)
                {
                    await Compile(item, null, true);
                }
                await Link("../../outside.ld", null, true);
                using var scope = await EspressifCompilerSandbox.PrepareAsync(guard.Name, project, build, tools, sdk, policy, environment, log, token);
                Console.WriteLine(log);
                await File.WriteAllTextAsync(Path.Combine(project, "sdkconfig"), "#define VALUE 22\n", token);
                var generated = Directory.CreateDirectory(Path.Combine(project, "managed_components")).FullName;
                await File.WriteAllTextAsync(Path.Combine(generated, "component.h"), "#define VALUE 23\n", token);
                scope.GrantConfiguredInputs(token);
                await Compile(["-include", "../sdkconfig"], scope, true);
                await Compile(["-include", "../managed_components/component.h"], scope, true);
                foreach (var item in cases.Reverse())
                {
                    await Compile(item, scope, item == cases[0]);
                }
                await Link("../ok.ld", scope, true);
                await Link("../../outside.ld", scope, false);
                // ld 会在多个路径查找脚本，最后一次查找可能报告 ENOENT。用同一文件做前后对照。
                await Link("../../outside.ld", null, true);
                Console.WriteLine("PASS " + target + " real compiler: forced header, outside, hidden, response inputs and linker scripts");
                ++count;

                async Task Link(string input, WindowsBuildSandbox? sandbox, bool success)
                {
                    var elf = Path.Combine(build, "unit.elf");
                    File.Delete(elf);
                    string[] arguments = ["-fno-lto", "-nostdlib", "-T", input, "unit.o", "-o", "unit.elf"];
                    var result = await new ProcessRunner().RunAsync(new(sandbox is null ? compiler : guard.Name,
                        sandbox is null ? arguments : ["--link", compiler, .. arguments], build, TimeSpan.FromSeconds(30), environment)
                    {
                        WriteDirectories = [project],
                        CompilerScope = sandbox
                    }, token);
                    var text = result.StandardOutput + result.StandardError;
                    Console.WriteLine($"{target} restricted={sandbox is not null} exit={result.ExitCode} {input} {text}");
                    if (result.TimedOut || result.Success != success || File.Exists(elf) != success ||
                        !success && !text.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) &&
                        !text.Contains("cannot open linker script file " + input, StringComparison.OrdinalIgnoreCase) &&
                        !text.Contains("Cannot open local GCC input", StringComparison.Ordinal))

                    {
                        throw new InvalidOperationException("Unexpected linker result");
                    }
                }

                async Task Compile(string[] flags, WindowsBuildSandbox? sandbox, bool success)
                {
                    var restricted = sandbox is not null;
                    var obj = Path.Combine(build, "unit.o");
                    File.Delete(obj);
                    string[] arguments = [.. flags, "-c", "../unit.c", "-o", "unit.o"];
                    var result = await new ProcessRunner().RunAsync(new(restricted ? guard.Name : compiler,
                        restricted ? [compiler, .. arguments] : arguments, build, TimeSpan.FromSeconds(30), environment)
                    {
                        WriteDirectories = [project],
                        CompilerScope = sandbox
                    }, token);
                    var text = result.StandardOutput + result.StandardError;
                    Console.WriteLine($"{target} restricted={restricted} exit={result.ExitCode} {string.Join(' ', flags)} {text}");
                    if (result.TimedOut || result.Success != success || File.Exists(obj) != success ||
                        !success && !text.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) &&
                        !text.Contains("Cannot open local GCC input", StringComparison.Ordinal))

                    {
                        throw new InvalidOperationException("Unexpected compiler result");
                    }
                }
            }
        }
        if (count == 0 || Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any())

        {
            throw new InvalidOperationException("No qualified compiler or residual tool sessions");
        }
        return 0;
    }
}
