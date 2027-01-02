using StudioX.Engine;
using StudioX.Foundation;

internal static class OpenOcdImageChecks
{
    public static void CheckDownloadPolicy(DownloadPreparation download)
    {
        // 故意让调用时选项与已保存的 ST-Link 选项不同，防止命令继续沿用旧探针、旧速度或旧序列号。
        var config = download.Configuration;
        var part = config.Device.Id;
        string[] Plan(DownloadOptions options) => OpenOcdService.CreateArguments(Path.GetDirectoryName(download.Image)!,
            config, options, download.Tools, "firmware.elf", "elf");
        var dap = new DownloadOptions("cmsis-dap", 100, "selected-dap");
        var args = Plan(dap);
        var command = args[^1];
        var guard = command.IndexOf("studiox_check_target;", StringComparison.Ordinal);
        var prepare = command.IndexOf("studiox_prepare_flash;", StringComparison.Ordinal);
        var write = command.IndexOf("flash write_image erase \"firmware.elf\" 0 elf", StringComparison.Ordinal);
        var verify = command.IndexOf("verify_image \"firmware.elf\" 0 elf", StringComparison.Ordinal);
        if (!args.Any(arg => arg.EndsWith("cmsis-dap.cfg", StringComparison.Ordinal)) ||
            !args.Contains("adapter serial \"selected-dap\"") || !args.Contains("adapter speed 100") ||
            guard < 0 || write <= guard || verify <= write ||
            (part[..7] is "STM32L5" or "STM32U3" ? prepare <= guard || prepare >= write : prepare >= 0))

        {
            throw new InvalidOperationException("Wrong DAP selection or guarded write order for " + part);
        }
        try
        {
            Plan(dap with
            {
                UseStLinkHla = true
            });
            throw new InvalidOperationException("Accepted ST-Link HLA on CMSIS-DAP for " + part);
        }
        catch (StudioXException error) when (error.Code == "DOWNLOAD_OPTIONS")
        {
        }

        var hla = Plan(download.Options with
        {
            UseStLinkHla = true
        });
        if (!hla.Any(arg => arg.EndsWith("stlink-hla.cfg", StringComparison.Ordinal)) ||
            !hla.Contains("transport select swd") || !hla.Contains("adapter serial \"" + download.Options.Serial + "\"") ||
            !hla.Contains("adapter speed " + Stm32SwdPolicy.SpeedKhz(config)))

        {
            throw new InvalidOperationException("ST-Link HLA lost the selected serial number or speed for " + part);
        }

        var slow = config with
        {
            Options = dap
        };
        if (Stm32SwdPolicy.TransferTimeout(slow, 1024, 5) != TimeSpan.FromMinutes(5) ||
            config.Device.FlashBytes >= 2 * 1024 * 1024 && Stm32SwdPolicy.TransferTimeout(slow, 2 * 1024 * 1024, 5) <= TimeSpan.FromMinutes(5))

        {
            throw new InvalidOperationException("Unexpected SWD transfer timeout for " + part);
        }
        if (!OpenOcdDownloadDiagnostics.FailureSummary(config, "The firmware in the ST-Link adapter only supports deprecated HLA", false, false)
                .Contains("兼容模式", StringComparison.Ordinal) ||
            !OpenOcdDownloadDiagnostics.FailureSummary(slow, "STUDIOX_STM32_RDP\nError: open failed", false, false)
                .Contains("读保护", StringComparison.Ordinal))

        {
            throw new InvalidOperationException("Missing connection or target diagnostics for " + part);
        }
    }

    public static async Task RunAsync(DownloadPreparation download)
    {
        string directory;
        var image = download.Images.Single().Preview;
        using (var workspace = await OpenOcdService.StageImageAsync(download.Configuration, download.Image, image.Sha256, default)
            ?? throw new InvalidOperationException("Expected an isolated OpenOCD image directory."))
        {
            directory = workspace.DirectoryPath;
            // 不传下载命令、探针脚本或目标脚本。只在配置阶段用随包 Tcl 读取快照。
            var script = """
                noinit
                gdb port disabled
                tcl port disabled
                telnet port disabled
                set f [open "firmware.elf" rb]
                set signature [read $f 4]
                close $f
                if {$signature ne "\x7fELF"} { error WRONG_ELF }
                echo "STUDIOX_ELF_BYTES [file size firmware.elf]"
                shutdown
                """;
            var result = await new ProcessRunner().RunAsync(new(download.Tools.Tool("openocd"), ["-c", script],
                directory, TimeSpan.FromSeconds(15), ToolsetEnvironment.Create(download.Tools),
                RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
            {
                WriteDirectories = []
            });
            var log = result.StandardOutput + result.StandardError;
            if (!result.Success || !log.Split(['\r', '\n']).Contains("STUDIOX_ELF_BYTES " + image.Bytes))
            {
                throw new InvalidOperationException("OpenOCD could not read the staged ELF. " + log);
            }
        }
        if (Directory.Exists(directory) || !File.Exists(download.Image))
        {
            throw new InvalidOperationException("OpenOCD workspace cleanup or snapshot retention failed.");
        }
    }
}
