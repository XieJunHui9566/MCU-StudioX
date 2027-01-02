using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class VendorHardwareChecks
{
    private const string GdIdentity = "0123456789abcdef80000009";
    private const string TestIdentity = "4142434445464748aabbccdd00000078";
    // 不启动真实目标。仅验证工程下载快照、本地 GDB 符号与 noinit 下的配置和模拟身份。
    public static async Task<int> RunAsync(string runtime, string data, string project, bool checkPuyaDriver = false, string? archive = null)
    {
        ToolWorkspace.Configure(data);
        var catalog = new ToolsetCatalog(Path.Combine(runtime, "toolsets"), data);
        if (checkPuyaDriver && (!OperatingSystem.IsWindows() || project == "--offline"))

        {
            throw new InvalidOperationException("PY32 requires Windows restricted tooling and an imported project.");
        }
        if (project == "--offline")
        {
            var tools = await catalog.ResolveAsync(CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId);
            VerifyDriverLock(data);
            foreach (var gd in new[] { true, false })
            {
                var settings = gd ? new VendorProjectSettings("test.gdc", "GD32 Embedded Builder") : new("test.ATWP", "AT32 Work Bench");
                var manifest = new ProjectManifest(1, "test", "", "", "", gd ? "GD32F307VCT6" : "AT32F423VCT7",
                    "", CubeMxImportService.ToolsetId, CubeMxImportService.ToolsetVersion, CubeMxImportService.CompilerId,
                    ProjectKind.Vendor, Vendor: settings);
                var plan = new VendorBuildPlan("main.c", "firmware.ld", [], [], [], ["-mcpu=cortex-m4", "-mthumb"],
                    0x08000000, 262144, 0x20000000, gd ? 98304u : 49152u);
                var config = VendorHardware.Resolve(manifest, plan, data);
                if (VendorHardware.Supports(manifest with
                {
                    DeviceId = gd ? "GD32F307VGT7" : "AT32F421F8U7"
                }))

                {
                    throw new InvalidOperationException("Unsupported silicon identity must not be enabled.");
                }
                try
                {
                    VendorHardware.Resolve(manifest, plan with
                    {
                        RamBytes = 4096
                    }, data);
                    throw new InvalidOperationException("Unexpected RAM accepted.");
                }
                catch (StudioXException ex) when (ex.Code == "VENDOR_TARGET")
                {
                }
                await VerifyAsync(data, config, tools, "firmware.elf",
                    OpenOcdService.CreateArguments(data, config, config.Options, tools, "firmware.elf", "elf"));
            }
            return 0;
        }
        var downloads = new OpenOcdService(catalog);
        var projectInfo = await ProjectService.ReadAsync(project);
        if (checkPuyaDriver && !VendorPyHardware.Supports(projectInfo))

        {
            throw new InvalidOperationException("Expected a supported PY32 project.");
        }
        using var isolated = VendorPyHardware.Supports(projectInfo) || VendorGdHardware.Find(projectInfo.DeviceId)?.RequiresBinding == true
            ? new ToolWorkspace() : null;
        if (isolated != null)

        {
            downloads = await VerifyBindingAsync(runtime, data, project, projectInfo, isolated, archive,
                            await catalog.ResolveAsync(projectInfo.ToolsetId, projectInfo.ToolsetVersion, projectInfo.CompilerId));
        }
        var configuration = await downloads.ConfigurationAsync(project)
            ?? throw new InvalidOperationException("No verified vendor hardware profile.");
        var preview = await downloads.PreviewAsync(project, configuration.Options, default);
        var download = await downloads.PrepareAsync(project, configuration.Options);
        var preparation = await HardwareDebugPreparer.PrepareAsync(project, downloads);
        if (preview.Format != "elf" || preparation.ElfSha256 != download.Images.Single().Preview.Sha256 ||
            preparation.ImageByteCount != download.ImageByteCount)

        {
            throw new InvalidOperationException("Download and debug image disagree.");
        }
        if (download.BuildGuard is not { } guard || preparation.BuildGuard != guard)

        {
            throw new InvalidOperationException("Missing or inconsistent imported build provenance.");
        }
        using (await guard.AcquireAsync(project, download.Image, null, default))
        {
        }
        using (await guard.AcquireAsync(project, preparation.Elf, null, default))
        {
        }
        if (Stm32DebugTarget.Find(configuration.Device) != null)

        {
            await LegacyMdkProbeChecks.VerifyAsync(project, downloads, preparation);
        }
        else

        {
            await VerifyAsync(project, preparation.Configuration, preparation.Tools, preparation.Elf, download.Arguments, checkPuyaDriver);
        }
        await using var gdb = await GdbProcessTransport.StartLocalAsync(preparation);
        var entry = projectInfo.EntryFile!;
        var expected = Path.GetFullPath(entry, preparation.ProjectDirectory);
        var sources = await gdb.Adapter.SendAsync("-file-list-exec-source-files");
        bool Matches(string path) => Path.IsPathFullyQualified(path) && Path.GetFullPath(path).Equals(expected, StringComparison.OrdinalIgnoreCase);
        if (sources.Get("files")?.Values.Any(f => Matches(f.String("fullname"))) != true)

        {
            throw new InvalidOperationException("Missing GDB source: " + expected);
        }
        if (configuration.MappedMdkSources)
        {
            var gcc = Path.GetDirectoryName(Path.GetDirectoryName(preparation.Tools.Tool("gcc"))!)!;
            foreach (var file in sources.Get("files")!.Values)
            {
                var name = file.String("file");
                if (!name.StartsWith(VendorCMake.ArmGccPrefix + "/", StringComparison.Ordinal))
                {
                    continue;
                }
                var header = Path.GetFullPath(name[(VendorCMake.ArmGccPrefix.Length + 1)..], gcc);
                if (!string.Equals(header, file.String("fullname"), StringComparison.OrdinalIgnoreCase))

                {
                    throw new InvalidOperationException("GDB lost the mapped toolchain header: " + name);
                }
            }
        }
        var lines = await gdb.Adapter.SendAsync("-symbol-list-lines " + MiRecord.Quote(entry));
        // 函数序言对应的左花括号会被 GDB 自动前移到首条语句，直接选有实际代码的行验证精确映射。
        var source = await File.ReadAllLinesAsync(expected);
        var line = lines.Get("lines")?.Values.FirstOrDefault(v => int.TryParse(v.String("line"), out var n) &&
            n > 0 && n <= source.Length && source[n - 1].Contains(';'))?.String("line")
            ?? throw new InvalidOperationException("No executable line in " + expected);
        var response = await gdb.Adapter.SendAsync("-break-insert -f " + MiRecord.Quote(entry + ":" + line));
        var point = response.Get("bkpt");
        if (point is null || point.String("addr") == "<PENDING>" ||
            GdbDebugAdapter.BreakpointLocation(point, "", response) is not { } location ||
            !Matches(location.File) || location.Line.ToString(System.Globalization.CultureInfo.InvariantCulture) != line)

        {
            throw new InvalidOperationException($"Local GDB cannot bind {expected}:{line}");
        }
        Console.WriteLine($"PASS {configuration.Device.Id} preparation, {preparation.ImageByteCount} bytes, local GDB {expected}:{line}");
        return 0;
    }

    private static async Task<OpenOcdService> VerifyBindingAsync(string runtime, string data, string project,
        ProjectManifest manifest, ToolWorkspace isolated, string? archive, ResolvedToolset tools)
    {
        static async Task Reject(string code, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (StudioXException error) when (error.Code == code)
            {
                return;
            }
            throw new InvalidOperationException("Expected rejection: " + code);
        }
        var path = isolated.DirectoryPath;
        var gd = VendorGdHardware.Find(manifest.DeviceId)?.RequiresBinding == true;
        var uid = gd ? GdIdentity : TestIdentity;
        var downloads = new OpenOcdService(new ToolsetCatalog(Path.Combine(runtime, "toolsets"), path));
        if (!gd)
        {
            VendorPyChecks.Verify(manifest, path);
            foreach (var (id, flash, macro) in new[]
            {
                ("PY32F003F16P6TR", 32u, "PY32F003x6"), ("PY32F003F18P6", 64u, "PY32F003x8"),
                ("PY32F030F26U6", 32u, "PY32F030x6"), ("PY32F030F17P6", 48u, "PY32F030x7"),
                ("PY32F030K28U6TU", 64u, "PY32F030x8")
            })
            {
                var plan = new VendorBuildPlan("main.c", "firmware.ld", [], [], [macro], ["-mcpu=cortex-m0plus", "-mthumb"],
                    0x08000000, flash * 1024, 0x20000000, flash * 128);
                var device = manifest with
                {
                    DeviceId = id
                };
                var driver = id[..8].ToLowerInvariant();
                if (VendorHardware.Resolve(device, plan, path).TargetScriptText?.Contains($"flash bank {driver}.flash {driver} ") != true ||
                    VendorHardware.Supports(device with
                    {
                        DeviceId = VendorPyHardware.Model(id) + "-E"
                    }))

                {
                    throw new InvalidOperationException("Wrong PY32 family, driver or suffix: " + id);
                }
                await Reject("VENDOR_CONFLICT", () => Task.FromResult(VendorHardware.Resolve(device,
                    plan with
                    {
                        Defines = [macro.StartsWith("PY32F003") ? "PY32F030x8" : "PY32F003x8"]
                    }, path)));
            }
            if (VendorHardware.Supports(manifest with
            {
                DeviceId = "PY32F003F17U6"
            }))

            {
                throw new InvalidOperationException("Ambiguous PY32F003x7");
            }
        }
        var before = await downloads.ConfigurationAsync(project) ?? throw new InvalidOperationException("Missing binding profile");
        var marking = gd && VendorGdTarget.FindMdk(manifest.DeviceId) != null ? manifest.DeviceId + "T6" : manifest.DeviceId;
        if (!before.NeedsBoardBinding || before.BoardBinding is not { } binding)
        {
            throw new InvalidOperationException("Unbound profile");
        }
        await Reject(binding.Code("BINDING"), () => downloads.PreviewAsync(project, before.Options));
        await Reject(binding.Code("BINDING"), () => HardwareDebugPreparer.PrepareAsync(project, downloads));
        if (!gd)
        {
            await Reject("DOWNLOAD_OPTIONS", () => downloads.PreviewAsync(project, before.Options with { Serial = "探针" }));
        }
        await Reject(binding.Code("MARKING"), () => binding.BindAsync(manifest.DeviceId + "-E", uid, default));
        await Reject(binding.Code("IDENTITY"), () => binding.BindAsync(marking, gd ? new string('0', 24) : "00000000deadbeefdeadbeef00000078", default));
        var readArgs = OpenOcdService.BoardIdentifyArguments(before, tools);
        if (readArgs[^1] != "init; echo STUDIOX_BOARD_ID=[studiox_identity]; shutdown" ||
            readArgs.Any(a => a.Contains("write_image") || a.Contains("reset halt") || a.Contains("unlock")) ||
            readArgs.Count(a => a.EndsWith("port disabled")) != 3)

        {
            throw new InvalidOperationException("Unsafe identity command");
        }
        var observed = OpenOcdService.ParseBoardIdentity(binding, new(0, "", "STUDIOX_BOARD_ID=" + uid, false, false));
        await Reject(binding.Code("READ"), () => Task.FromResult(OpenOcdService.ParseBoardIdentity(binding,
            new(0, "STUDIOX_BOARD_ID=" + uid, "STUDIOX_BOARD_ID=" + uid, false, false))));
        var bound = await binding.BindAsync(gd ? marking : VendorPyHardware.Model(manifest.DeviceId), observed, default);
        var other = gd ? (manifest.DeviceId.StartsWith("GD32F303") ? "GD32F307VGT6" : "GD32F303ZGT6") :
            manifest.DeviceId.StartsWith("PY32F030") ? "PY32F003F18P6" : "PY32F030K28U6";
        var conflict = new VendorBoardBinding(path, project, other);
        await Reject(binding.Code("ID_CONFLICT"), () => conflict.BindAsync(other, uid, default));
        if (await conflict.LoadAsync(default) is not null)
        {
            throw new InvalidOperationException("Inherited another model");
        }
        var swapped = uid[..15] + "9" + uid[16..];
        var approved = (await downloads.ConfigurationAsync(project))!.Options;
        await Reject(binding.Code("BOARD_CHANGED"), () => OpenOcdService.StageBoardIdentityAsync(binding, isolated, swapped, bound, default));
        await binding.BindAsync(marking, swapped, default);
        await Reject(binding.Code("BINDING"), () => downloads.PreviewAsync(project, approved));
        await binding.BindAsync(marking, uid, default);
        var restored = await downloads.ConfigurationAsync(project);
        if (restored?.BoundBoard != bound[..12] || System.Text.Json.JsonSerializer.Serialize(restored.Options).Contains(bound))

        {
            throw new InvalidOperationException("Incorrect local-only binding");
        }
        if (await binding.LoadAsync(default) != bound ||
            Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories)
                .Any(f => File.ReadAllText(f).Contains(uid, StringComparison.OrdinalIgnoreCase)))

        {
            throw new InvalidOperationException("Binding persistence failure");
        }
        Console.WriteLine($"PASS {manifest.DeviceId} profiles, marking, unbound gates, conflicting model, UID swap and stale approval");
        if (archive is not null)
        {
            if (!downloads.NeedsPy32Driver(before))
            {
                throw new InvalidOperationException("Unexpected driver");
            }
            await Reject("PY32_DRIVER_HASH", () => downloads.ImportPy32DriverAsync(Path.Combine(project, ".studiox/project.json"), default));
            await downloads.ImportPy32DriverAsync(archive, default);
            if (downloads.NeedsPy32Driver(before))
            {
                throw new InvalidOperationException("Driver missing after import");
            }
            await Reject("PY32_DRIVER_EXISTS", () => downloads.ImportPy32DriverAsync(archive, default));
            Console.WriteLine("PASS PY32 archive validation, isolated import and overwrite protection");
            return downloads;
        }
        // 只从已校验组件复制驱动到隔离数据目录。模拟身份绝不写入正式用户数据。
        var source = gd ? VendorOpenOcd.Gd32(data) : VendorOpenOcd.Py32(data);
        var destination = gd ? VendorOpenOcd.Gd32(path) : VendorOpenOcd.Py32(path);
        using var lease = source.Acquire();
        var bin = Directory.CreateDirectory(Path.GetDirectoryName(destination.Executable)!).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source.Executable)!))

        {
            File.Copy(file, Path.Combine(bin, Path.GetFileName(file)));
        }
        return downloads;
    }

    // 模拟两颗相同密度的 XD/CL，三段 UID 任意一段改变都必须阻止 flash probe。
    private const string GdBindingSimulation = """
        array set chip {
            0xe000ed00 0x410fc241 0x1ffff7e0 0x00600400 0x4002201c 0
            0x1ffff7e8 0x01234567 0x1ffff7ec 0x89abcdef 0x1ffff7f0 0x80000009
        }
        proc studiox_read {addr} {return $::chip($addr)}
        proc studiox_flash_bank {} {
            incr ::probes
            return [list base 0x08000000 size 1048576]
        }
        set probes 0
        proc reject {addr bad field} {
            set old $::chip($addr)
            set ::chip($addr) $bad
            if {![catch {studiox_check_target} msg] || [string first $field $msg] < 0 || $::probes != 0} {
                error "Expected rejection before flash probe: $field ($msg)"
            }
            set ::chip($addr) $old
        }
        reject 0x1ffff7e0 0x00600200 FlashKiB
        reject 0x1ffff7e0 0x00400400 RamKiB
        reject 0x4002201c 1 OptionProtection
        reject 0x4002201c 2 OptionProtection
        reject 0x1ffff7e8 0x01234568 UID
        reject 0x1ffff7ec 0x89abcdee UID
        reject 0x1ffff7f0 0x8000000a UID
        echo STUDIOX_BOARD_ID=[studiox_identity]
        studiox_check_board
        if {$probes != 0} {error "Unexpected flash probe on bind"}
        studiox_check_target
        if {$probes != 1} {error "Missing bank check"}
        """;

    private static void VerifyDriverLock(string data)
    {
        using var workspace = new ToolWorkspace();
        var real = VendorOpenOcd.Gd32(data);
        using var lease = real.Acquire();
        var test = VendorOpenOcd.Gd32(workspace.DirectoryPath);
        void Reject(string code)
        {
            try
            {
                using var unexpected = test.Acquire();
            }
            catch (StudioXException error) when (error.Code == code)
            {
                return;
            }
            throw new InvalidOperationException($"Expected {code} before openocd startup.");
        }
        Reject("GD32_DRIVER_MISSING");
        var bin = Directory.CreateDirectory(Path.GetDirectoryName(test.Executable)!).FullName;
        foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(real.Executable)!))

        {
            File.Copy(path, Path.Combine(bin, Path.GetFileName(path)));
        }
        using (test.Acquire())
        {
        }
        File.WriteAllText(Path.Combine(bin, "unexpected.dll"), "fixture");
        Reject("GD32_DRIVER_HASH");
        File.Delete(Path.Combine(bin, "unexpected.dll"));
        File.WriteAllText(Path.Combine(bin, "libusb-1.0.dll"), "fixture");
        Reject("GD32_DRIVER_HASH");
        Console.WriteLine("PASS GD32 driver lock rejects missing, extra and modified files.");
    }

    internal static async Task VerifyAsync(string project, DownloadConfiguration config, ResolvedToolset tools, string elf, string[] download,
        bool checkPuyaDriver = false)
    {
        var debug = OpenOcdDebugPlanner.Create(project, config, tools, elf);
        var operation = download[^1];
        var prefix = config.RequiresBoardBinding ? "init; studiox_check_board; reset halt; studiox_check_target;" :
            "init; reset halt; studiox_check_target;";
        if (!operation.StartsWith(prefix, StringComparison.Ordinal) ||
            !operation.Contains("flash write_image erase") || !operation.Contains("verify_image") ||
            !debug.OpenOcdArguments.Contains(config.VendorDriver?.UsesCygwin == true ? "gdb_flash_program disable" : "gdb flash_program disable") ||
            !debug.AttachCommands.Any(c => c.Contains("monitor studiox_check_target")) ||
            debug.AttachCommands.Any(c => c.Contains("write_image")) ||
            debug.OpenOcd != config.OpenOcdExecutable(tools) ||
            (config.VendorDriver is not null) != (debug.OpenOcd != tools.Tool("openocd")))

        {
            throw new InvalidOperationException("Invalid hardware command sequence.");
        }
        using var lease = config.VendorDriver?.Acquire();
        var debugSetup = debug.OpenOcdArguments;
        if (config.RequiresBoardBinding)
        {
            if (!debug.AttachCommands[1].Contains("monitor studiox_check_board") ||
                debugSetup is not [.., "-c", "init; studiox_check_board"])

            {
                throw new InvalidOperationException("Missing pre-halt board check.");
            }
            debugSetup = debugSetup[..^2];
        }
        if (config.VendorDriver?.IsPy32 == true)
        {
            foreach (var args in new[] { download[..^2], debugSetup })
            {
                if (args.Any(s => s is "-s" or "-f" || s.StartsWith("init") || s.Contains("write_image")) ||
                    args.Any(s => s.Any(c => !char.IsAscii(c))) || !args.Contains("adapter driver cmsis-dap") || !args.Contains("transport select swd") ||
                    !args.Contains("telnet_port disabled") || !args.Contains("tcl_port disabled") ||
                    !args.Any(s => s.StartsWith("gdb_port ", StringComparison.Ordinal)) ||
                    !args.Any(s => s.Contains("flash bank py32f") && s.Contains("studiox_check_target") &&
                        s.Contains("0x40015800") && s.Contains("0x1fff0ff8") && s.Contains("0x1fff0ffc")))

                {
                    throw new InvalidOperationException("Unexpected offline PY32 configuration.");
                }
            }
            Console.WriteLine($"PASS {config.Device.Id} static component and arguments.");
            if (!checkPuyaDriver)
            {
                return;
            }
        }
        var uid = checkPuyaDriver ? TestIdentity : GdIdentity;
        using var session = config.RequiresBoardBinding ? new ToolWorkspace() : null;
        using var selected = session == null ? null : await OpenOcdService.StageBoardIdentityAsync(config.BoardBinding!, session, uid,
            config.BoardBinding!.Fingerprint(uid), default);
        List<string[]> plans = [download[..^2], debugSetup];
        if (config.RequiresBoardBinding)

        {
            plans.Add(OpenOcdService.BoardIdentifyArguments(config, tools)[..^2]);
        }
        foreach (var args in plans)
        {
            if (args.Any(s => s.StartsWith("init") || s.Contains("write_image")))

            {
                throw new InvalidOperationException("Refusing active OpenOCD command.");
            }
            // 本地验证只检查驱动、目标脚本和模拟寄存器。移除真实调试端口，不运行 init 或任何连接指令。
            var offlineArguments = args.Select(arg => arg switch
            {
                "gdb_port 3333" => "gdb_port disabled",
                "gdb port 3333" => "gdb port disabled",
                _ => arg
            }).ToArray();
            foreach (var port in new[] { "gdb", "tcl", "telnet" })
            {
                var commands = offlineArguments.Where(a => a.StartsWith(port + " port ") || a.StartsWith(port + "_port ")).ToArray();
                if (commands.Length != 1 || !commands[0].EndsWith(" disabled", StringComparison.Ordinal))

                {
                    throw new InvalidOperationException($"Expected disabled {port} service.");
                }
            }
            const string simulation = """
                proc studiox_read {addr} {
                    if {$addr == 0xe000ed00} {return 0}
                    return $::mock
                }
                proc studiox_flash_bank {} {return [list base 0x08000000 size 262144]}
                set mock 0
                if {![catch {studiox_check_target} reason] || [string first "STUDIOX_TARGET_MISMATCH" $reason] == -1} {error "Wrong target was not blocked: $reason"}
                proc studiox_read {addr} {
                    if {$addr == 0xe000ed00} {return 0x410fc241}
                    return $::mock
                }
                if {![catch {studiox_check_target} reason] || [string first "STUDIOX_TARGET_MISMATCH" $reason] == -1} {error "Wrong device identity was not blocked: $reason"}
                """;
            var check = config.Device.Id switch
            {
                _ when config.RequiresBoardBinding && config.VendorDriver?.IsGd32 == true => GdBindingSimulation,
                "GD32F307VCT6" => "set mock 0x00600100; studiox_check_target",
                var id when id.StartsWith("AT32", StringComparison.OrdinalIgnoreCase) => VendorAtChecks.CheckIdentity(id),
                _ => ""
            };
            if (checkPuyaDriver)
            {
                check = FormattableString.Invariant($$"""
                    set flash {{config.Device.FlashBytes / 1024}}
                    proc studiox_read {addr} {
                        if {$addr == 0xe000ed00} {return 0x410cc601}
                        if {$addr == 0x40015800} {return 0x1234}
                        if {$addr == 0x1fff0ff8} {return $::mirror}
                        if {$addr == 0x1fff0e00} {return $::lot}
                        if {$addr == 0x1fff0e04} {return 0x45464748}
                        if {$addr == 0x1fff0e08} {return 0xaabbccdd}
                        if {$addr == 0x1fff0e0c} {return $::marker}
                        if {$addr == 0x1fff0ffc} {return $::size}
                        error "Unexpected read"
                    }
                    proc studiox_flash_bank {} {return [list base 0x08000000 size $::bank]}
                    proc expect_rejected {key} {
                        if {![catch {studiox_check_target} reason] || [string first $key $reason] == -1} {error "Missing $key rejection: $reason"}
                    }
                    set mirror 0
                    set marker 0
                    set bank 0
                    set size 0
                    expect_rejected DBG_IDCODE
                    set mirror 0x1234
                    expect_rejected UID_MARKER
                    set marker 0x78
                    expect_rejected FlashKiB
                    set size 0xffffffff
                    expect_rejected FlashKiB
                    set size $flash
                    expect_rejected FlashKiB
                    set size [expr {($flash / {{(config.Device.Id.StartsWith("PY32F031") ? 16 : 8)}}) - 1}]
                    set lot 0
                    expect_rejected UID
                    set lot 0x41424345
                    expect_rejected UID
                    set lot 0x41424344
                    expect_rejected FlashBank
                    set bank [expr {$flash * 1024}]
                    studiox_check_target
                    echo STUDIOX_BOARD_ID=[studiox_identity]
                    set lot 0x41424345
                    expect_rejected UID
                    """);
            }
            var result = await new ProcessRunner().RunAsync(new(debug.OpenOcd,
                ["-c", "noinit", .. offlineArguments, "-c", simulation, "-c", check, "-c", "echo STUDIOX_OFFLINE_OK", "-c", "shutdown"],
                session?.DirectoryPath ?? "", TimeSpan.FromSeconds(15), ToolsetEnvironment.Create(tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            });
            var output = result.StandardOutput + result.StandardError;
            if (!result.Success || !output.Contains("STUDIOX_OFFLINE_OK") || output.Contains("Error:"))

            {
                throw new InvalidOperationException(output);
            }
            if (config.RequiresBoardBinding && OpenOcdService.ParseBoardIdentity(config.BoardBinding!, result) != uid)

            {
                throw new InvalidOperationException("Wrong simulated UID");
            }
        }
        Console.WriteLine($"PASS {config.Device.Id} download and debug noinit, target mismatch blocked, {debug.OpenOcd}");
    }
}
