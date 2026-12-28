using StudioX.Engine;
using StudioX.Foundation;

internal static class OpenOcdImageChecks
{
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
