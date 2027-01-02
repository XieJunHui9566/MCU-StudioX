namespace StudioX.EnvironmentReliabilityValidation;

using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

/// <summary>按明确给定的已安装组件验证工具执行边界。只在全新的隔离目录编译，不连接硬件。</summary>
internal static class SandboxRuntimeChecks
{
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    internal static extern bool CreateHardLink(string link, string target, nint security);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static async Task YosysAsync(string runtime, string output)
    {
        if (Directory.Exists(output))
        {
            throw new ArgumentException("需要全新的验证目录。");
        }
        ToolWorkspace.Configure(Path.Combine(output, "隔离 数据"));
        var allowed = Directory.CreateDirectory(Path.Combine(output, "artifacts")).FullName;
        var outside = Path.Combine(output, "outside.txt");
        var outputFile = Path.Combine(allowed, "new.txt");
        var runner = new ProcessRunner();
        var python = Path.Combine(runtime, "stc-isp/python.exe");
        static string Rights(string directory)
        {
            var security = new DirectoryInfo(directory).GetAccessControl();
            var descriptor = new System.Security.AccessControl.RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            // SetNamedSecurityInfo 的自动继承历史位不影响规则，比较所有者、组、保护位及逐条 ACE。
            descriptor.SetFlags(descriptor.ControlFlags & ~System.Security.AccessControl.ControlFlags.DiscretionaryAclAutoInherited);
            return descriptor.GetSddlForm(System.Security.AccessControl.AccessControlSections.All);
        }
        var before = Rights(allowed);
        var check = await runner.RunAsync(new(python, ["-I", "-B", "-c",
            "import os,sys; open(os.path.join(os.environ['TEMP'],'a'), 'w').write('x'); open(sys.argv[1], 'w').write('x'); open(sys.argv[2], 'w').write('y')",
            outputFile, outside], output, TimeSpan.FromSeconds(12))
        {
            WriteDirectories = [allowed]
        });
        await File.WriteAllTextAsync(Path.Combine(output, "denied.log"), check.StandardError);
        if (!File.Exists(outputFile) || File.Exists(outside) || !check.StandardError.Contains("PermissionError"))
        {
            throw new InvalidOperationException("Restricted process did not respect write directories.");
        }
        var sleeper = new ProcessRequest(python, ["-I", "-B", "-c", "import time; time.sleep(20)"], output,
            TimeSpan.FromMilliseconds(500))
        {
            WriteDirectories = [allowed]
        };
        var timeout = await runner.RunAsync(sleeper);
        if (!timeout.TimedOut || Rights(allowed) != before)
        {
            throw new InvalidOperationException("Timeout did not restore access");
        }
        using (var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var active = runner.RunAsync(sleeper with
            {
                Timeout = TimeSpan.FromSeconds(10)
            }, lifetime.Token);
            try
            {
                await runner.RunAsync(sleeper);
                throw new InvalidOperationException("Two processes acquired the same output");
            }
            catch (StudioXException error) when (error.Code == "TOOL_OUTPUT_BUSY")
            {
            }
            finally
            {
                await lifetime.CancelAsync();
                try
                {
                    await active;
                    throw new InvalidOperationException("Cancellation not observed");
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                }
            }
        }
        var after = Rights(allowed);
        var retry = await runner.RunAsync(new(python, ["-I", "-B", "-c", "import sys; open(sys.argv[1], 'w').write('y')", outputFile],
            output, TimeSpan.FromSeconds(10))
        {
            WriteDirectories = []
        });
        if (before != after || !retry.StandardError.Contains("PermissionError") || File.ReadAllText(outputFile) != "x")
        {
            throw new InvalidOperationException("Output ACL changed");
        }
        var linked = Directory.CreateDirectory(Path.Combine(output, "links")).FullName;
        if (!CreateHardLink(Path.Combine(linked, "shared.txt"), outputFile, 0))
        {
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
        }
        try
        {
            await runner.RunAsync(sleeper with
            {
                WriteDirectories = [linked]
            });
            throw new InvalidOperationException("Shared output accepted");
        }
        catch (StudioXException error) when (error.Code == "PATH_LINK")
        {
        }
        Console.WriteLine("PASS restricted token write boundary, ACL restoration, timeout, cancellation, exclusive ownership and hard link rejection");
        var project = Path.Combine(output, "中文 项目");
        Directory.CreateDirectory(Path.Combine(project, "logic"));
        var manifest = new ProjectManifest(1, "示例", "studiox.ag32", "1.0.0", new string('a', 64),
            "AG32VF303CCT6", "logic", "agm.agrv", "1.0.0", "agrv-gcc-11.1.0",
            Logic: new("AGRV2KL48", "logic/user_logic.v", "logic/pins.ve"));
        await JsonStore.WriteAsync(Path.Combine(project, ".studiox/project.json"), manifest);
        var source = Path.Combine(project, "logic/user_logic.v");
        File.WriteAllText(source, "module user_logic(input a, output b); assign b = ~a; endmodule\n");
        var engine = new HdlSchematicEngine(runtime);
        var settings = new HdlSchematicSettings(1, ["logic/user_logic.v"], ["logic"], [], "user_logic");
        var preview = await engine.GenerateAsync(project, settings);
        if (preview.TopModule != "user_logic" || !File.Exists(preview.NetlistPath) || !File.Exists(preview.LogPath)
            || !await engine.IsCurrentAsync(preview))
        {
            throw new InvalidOperationException("Yosys preview invalid");
        }
        Console.WriteLine("PASS Yosys netlist under AppContainer");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static async Task WindowsAsync(string runtime, string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要新的隔离验收目录。");
        }
        Directory.CreateDirectory(output);
        ToolWorkspace.Configure(Path.Combine(output, "独立 数据"));
        using var work = new ToolWorkspace();
        var root = work.DirectoryPath;
        var executable = Path.Combine(root, "python.exe");
        var source = PathBoundary.Resolve(runtime, "stc-isp");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            File.Copy(file, PathBoundary.Resolve(root, Path.GetFileName(file)));
        }
        Task<ProcessResult> Run(string file) => WindowsOfflineTool.RunAsync(work, new(executable,
            ["-I", "-B", "-c", "import os,sys; assert os.getenv('HOME') == os.getcwd(); open(sys.argv[1], 'w').write('result')", file],
            root, TimeSpan.FromSeconds(20)), default);
        Directory.CreateDirectory(Path.Combine(root, "run"));
        var allowed = await Run("run/inside.json");
        if (!allowed.Success || !File.Exists(Path.Combine(root, "run/inside.json")))
        {
            throw new InvalidOperationException($"Private write failed {allowed.ExitCode:X} {allowed.StandardError} {allowed.StandardOutput}");
        }
        var protectedFile = Path.Combine(root, "tool.txt");
        File.WriteAllText(protectedFile, "original");
        var change = await Run("tool.txt");
        if (change.Success || File.ReadAllText(protectedFile) != "original" ||
            !change.StandardError.Contains("PermissionError", StringComparison.Ordinal))

        {
            throw new InvalidOperationException("AppContainer modified a staged tool");
        }
        Console.WriteLine("PASS staged tool files are read-only");
        var outside = Path.Combine(output, "outside.json");
        var denied = await Run(outside.Replace('\\', '/'));
        if (denied.Success || File.Exists(outside) || !denied.StandardError.Contains("PermissionError", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("AppContainer wrote outside its workspace");
        }
        // 授权不能沿着工具产生的硬链接影响工作区外的文件，即使下一次调用本身只读。
        File.WriteAllText(outside, "untouched");
        // 让同一批包含足够多的普通文件，验证并行检查仍能原样报告 PATH_LINK。
        for (var index = 0; index < 160; ++index)

        {
            File.WriteAllText(Path.Combine(root, "run", $"input-{index}.txt"), "input");
        }
        var link = Path.Combine(root, "run", "shared.txt");
        if (!CreateHardLink(link, outside, 0))

        {
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
        }
        try
        {
            await Run("run/shared.txt");
            throw new InvalidOperationException("AppContainer accepted a hard link in the private copy");
        }
        catch (StudioXException error) when (error.Code == "PATH_LINK")
        {
        }
        finally
        {
            File.Delete(link);
        }
        if (File.ReadAllText(outside) != "untouched")
        {
            throw new InvalidOperationException("Shared target changed");
        }
        Console.WriteLine("PASS shared files rejected before granting container access");
        await File.WriteAllTextAsync(Path.Combine(output, "denied.log"), denied.StandardOutput + denied.StandardError);
        var stc = new StcIspService(new ToolsetCatalog(Path.Combine(runtime, "toolsets")), runtime, output);
        var status = await stc.GetToolStatusAsync();
        if (!status.Available)
        {
            throw new InvalidOperationException(status.Message);
        }
        Console.WriteLine("PASS Windows AppContainer private I/O, rejected outside write and bundled STC probe");
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), output);
        foreach (var (component, role) in new[] { ("stc.sdcc/1.0.0", "sdcc"), ("studiox.cmake/4.4.0", "ninja") })
        {
            var manifest = await JsonStore.ReadAsync<ToolsetManifest>(PathBoundary.Resolve(catalog.RootDirectory, component + "/toolset.json"));
            var tools = await catalog.ResolveAsync(manifest.Id, manifest.Version, manifest.CompilerId);
            var result = await ToolVersionProbe.RunAsync(tools, role, TimeSpan.FromSeconds(15), default);
            if (!result.Success || string.IsNullOrWhiteSpace(result.StandardOutput))
            {
                throw new InvalidOperationException($"{role} exit={result.ExitCode:X} {result.StandardError} {result.StandardOutput}");
            }
            Console.WriteLine($"PASS {role} version probe in AppContainer");
        }
    }

    internal static async Task RunAsync(string runtime, string output, string[] components)
    {
        if (components.Length == 0 || Directory.Exists(output))
        {
            throw new ArgumentException("需要指定组件和全新的结果目录。");
        }
        Directory.CreateDirectory(output);
        var data = Path.Combine(output, "data");
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        var sentinel = Directory.CreateDirectory(Path.Combine(output, "ambient")).FullName;
        var names = new[] { "PATH", "CC", "CXX", "CMAKE_TOOLCHAIN_FILE", "PYTHONHOME", "PYTHONPATH", "GCC_EXEC_PREFIX",
            "CFLAGS", "GIT_CONFIG_GLOBAL", "ARDUINO_DIRECTORIES_USER", "JAVA_TOOL_OPTIONS", "IDF_PATH", "ZEPHYR_BASE", "PSModulePath" };
        var original = names.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        var results = new List<string>();
        try
        {
            foreach (var key in names)
            {
                Environment.SetEnvironmentVariable(key, sentinel);
            }
            ResolvedToolset? pinTools = null;
            foreach (var component in components)
            {
                var path = PathBoundary.Resolve(catalog.RootDirectory, component);
                var manifest = await JsonStore.ReadAsync<ToolsetManifest>(PathBoundary.Resolve(path, "toolset.json"));
                if (component != manifest.Id + "/" + manifest.Version)
                {
                    throw new InvalidOperationException(component);
                }
                var tools = await catalog.ResolveAsync(manifest.Id, manifest.Version, manifest.CompilerId);
                var work = Directory.CreateDirectory(PathBoundary.Resolve(output, component)).FullName;
                var environment = ToolsetEnvironment.Create(tools);
                async Task Run(string role, params string[] args)
                {
                    var result = await new ProcessRunner().RunAsync(new(tools.Tool(role), args, work,
                        TimeSpan.FromMinutes(2), environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
                    {
                        WriteDirectories = [work]
                    });
                    await File.AppendAllTextAsync(Path.Combine(work, "run.log"), result.StandardOutput + result.StandardError);
                    if (!result.Success)
                    {
                        throw new InvalidOperationException($"{component} {role} exit={result.ExitCode:X}, timeout={result.TimedOut} {result.StandardError} {result.StandardOutput}");
                    }
                }
                File.WriteAllText(Path.Combine(work, "input.c"), "unsigned int sum(unsigned int a, unsigned int b) { return a + b; }\n");
                if (manifest.Id == "arm.gnu")
                {
                    File.WriteAllText(Path.Combine(work, "CMakeLists.txt"), """
                        cmake_minimum_required(VERSION 3.20)
                        project(isolated C)
                        if(CMAKE_FIND_USE_PACKAGE_REGISTRY OR CMAKE_FIND_USE_SYSTEM_PACKAGE_REGISTRY OR CMAKE_EXPORT_PACKAGE_REGISTRY OR NOT CMAKE_EXPORT_NO_PACKAGE_REGISTRY)
                          message(FATAL_ERROR "package registry not isolated")
                        endif()
                        add_library(firmware STATIC input.c)
                        """);
                    await Run("cmake", ["-S", ".", "-B", "build", "-G", "Ninja", "-DCMAKE_SYSTEM_NAME=Generic",
                        "-DCMAKE_TRY_COMPILE_TARGET_TYPE=STATIC_LIBRARY", "-DCMAKE_C_COMPILER=" + tools.Tool("gcc"),
                        "-DCMAKE_MAKE_PROGRAM=" + tools.Tool("ninja"), .. ToolsetEnvironment.CMakeRegistryOptions]);
                    await Run("cmake", "--build", "build");
                    RequireArtifact("build/libfirmware.a");
                }
                else if (manifest.Id == "studiox.cmake")
                {
                    await Run("cmake", "--version");
                    await Run("ninja", "--version");
                }
                else if (manifest.Id == "studiox.mx251")
                {
                    environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(tools.Tool("pwsh"))!, "Modules");
                    await Run("pwsh", "-NonInteractive", "-NoProfile", "-Command",
                        "if ($env:CFLAGS) { exit 1 }; [IO.File]::WriteAllText('session.txt', $env:PSModulePath)");
                    RequireArtifact("session.txt");
                    await Run("sdcc", "--version");
                }
                else if (manifest.Id == "stc.sdcc")
                {
                    await Run("sdcc", "-mmcs51", "-c", "input.c", "-o", "input.rel");
                    RequireArtifact("input.rel");
                }
                else if (manifest.Id == "hdl.iverilog")
                {
                    File.WriteAllText(Path.Combine(work, "test.v"), "module test; initial $finish; endmodule\n");
                    await Run("iverilog", "-o", "test.vvp", "test.v");
                    await Run("vvp", "test.vvp");
                    RequireArtifact("test.vvp");
                }
                else if (manifest.Id is "microchip.ipe" or "microchip.mdb")
                {
                    // 只检查随包 JVM，不装载厂商 JAR、枚举编程器或触发调试协议。
                    await Run("java", "-XX:-UsePerfData", "-Duser.home=" + work, "-Djava.io.tmpdir=" + work, "-version");
                }
                else if (manifest.Id == "agm.pin-mapping")
                {
                    pinTools = tools;
                    await Run("python", "-B", "-c", "import os,sys; assert not os.getenv('PYTHONPATH'); print(sys.version)");
                }
                else if (manifest.Id == "agm.logic")
                {
                    if (pinTools is null)
                    {
                        throw new ArgumentException("请在 agm.logic 前指定 agm.pin-mapping 组件以提供原生综合脚本。");
                    }
                    File.WriteAllText(Path.Combine(work, "pins.v"), "module pins(input a,b,c, output y); assign y = a ? b : c; endmodule\n");
                    var result = await YosysRunner.MapAsync(tools, pinTools, work, new(1, [], [], [], []), 0);
                    await File.WriteAllTextAsync(Path.Combine(work, "run.log"), result.StandardOutput + result.StandardError);
                    if (!result.Success)
                    {
                        throw new InvalidOperationException($"mapper exit={result.ExitCode:X} {result.StandardError} {result.StandardOutput}");
                    }
                    RequireArtifact("pins.vqm");
                    RequireArtifact("mapper.log");
                    var log = await File.ReadAllTextAsync(Path.Combine(work, "mapper.log"));
                    var mapped = await File.ReadAllTextAsync(Path.Combine(work, "pins.vqm"));
                    if (!log.Contains("ABC RESULTS:", StringComparison.Ordinal) ||
                        !mapped.Contains("module pins(", StringComparison.Ordinal) ||
                        Directory.EnumerateFileSystemEntries(work, "_tmp_*").Any())
                    {
                        throw new InvalidOperationException("未确认 ABC 映射结果或存在临时文件残留。");
                    }
                }
                else if (manifest.Id == "microchip.xc8")
                {
                    await Run("xc8-cc", "--version");
                }
                else if (manifest.Executables.ContainsKey("gcc"))
                {
                    await Run("gcc", "-c", "input.c", "-o", "input.o");
                    RequireArtifact("input.o");
                    if (manifest.Executables.ContainsKey("arduino-cli"))
                    {
                        await Run("arduino-cli", "version");
                    }
                    if (manifest.Executables.ContainsKey("python"))
                    {
                        await Run("python", "-B", "-c", "import os,sys; assert not os.getenv('PYTHONPATH'); print(sys.version)");
                    }
                }
                else
                {
                    throw new ArgumentException("未定义离线操作 " + component);
                }

                void RequireArtifact(string file)
                {
                    if (new FileInfo(Path.Combine(work, file)).Length == 0)
                    {
                        throw new InvalidOperationException(file);
                    }
                }
                var current = await catalog.ResolveAsync(manifest.Id, manifest.Version, manifest.CompilerId);
                if (current.Fingerprint != tools.Fingerprint)
                {
                    throw new InvalidOperationException("工具指纹发生变化 " + component);
                }
                results.Add(component);
                Console.WriteLine("PASS " + component);
            }
            if (Directory.EnumerateFileSystemEntries(sentinel).Any() ||
                Directory.EnumerateFileSystemEntries(Path.Combine(data, "tool-sessions")).Any() ||
                names.Any(name => Environment.GetEnvironmentVariable(name) != sentinel))
            {
                throw new InvalidOperationException("组件运行后存在越界写入或会话残留。");
            }
            await JsonStore.WriteAsync(Path.Combine(output, "results.json"), new
            {
                components = results,
                hardware = false
            });
        }
        finally
        {
            foreach (var (name, value) in original)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
