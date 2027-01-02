namespace StudioX.Updater;

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using StudioX.Foundation;
using static UpdateFiles;

/// <summary>仅启动刚安装的桌面自检，不恢复会话，不接受补丁提供的命令或参数。</summary>
internal static class StartupProbe
{
    private const string Success = "Window initialized; two subscribers received simulation frames; dark/light rendered.";

    internal static void Run(string root, string scratch)
    {
        root = Root(root);
        foreach (var name in new[] { "MCU StudioX.exe", "MCU StudioX.dll", "MCU StudioX.deps.json", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll" })

        {
            if (!File.Exists(At(root, name)))
            {
                throw new IOException($"启动验证缺少自包含运行文件。{name}");
            }
        }
        using var config = JsonDocument.Parse(Read(At(root, "MCU StudioX.runtimeconfig.json"), 64 * 1024));
        var options = config.RootElement.GetProperty("runtimeOptions");
        if (!options.TryGetProperty("includedFrameworks", out var frameworks) || frameworks.ValueKind != JsonValueKind.Array ||
            frameworks.GetArrayLength() == 0 || options.TryGetProperty("framework", out _) || options.TryGetProperty("frameworks", out _))

        {
            throw new InvalidDataException("启动验证要求自包含的 MCU StudioX 运行时。");
        }

        var output = At(Root(scratch), "probe-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(output))
        {
            throw new IOException("启动验证输出目录已存在。");
        }
        Directory.CreateDirectory(output);
        var start = new ProcessStartInfo(At(root, "MCU StudioX.exe"))
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "--smoke", output }
        };
        // --smoke 的工作台数据固定在输出目录。子进程也不继承开发机启动钩子、工具搜索路径或临时目录。
        start.Environment.Clear();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["SystemRoot"] = start.Environment["WINDIR"] = windows;
        start.Environment["PATH"] = Environment.SystemDirectory + ";" + windows;
        start.Environment["USERPROFILE"] = start.Environment["HOME"] = output;
        start.Environment["APPDATA"] = start.Environment["LOCALAPPDATA"] = output;
        start.Environment["TMP"] = start.Environment["TEMP"] = output;
        start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";

        using var permit = InstallationActivity.AuthorizeProbe(root, start, output);
        using var child = Process.Start(start) ?? throw new IOException("无法启动 MCU StudioX 自检。");
        if (!child.WaitForExit(90_000))
        {
            // 只终止此处新建的自检进程，不触碰用户的工作台实例。
            child.Kill(entireProcessTree: true);
            if (!child.WaitForExit(10_000))
            {
                throw new IOException("启动自检超时且尚未退出。");
            }
            throw new TimeoutException("MCU StudioX 启动自检超过 90 秒。");
        }
        output = Root(output);
        var failure = At(output, "error.txt");
        if (File.Exists(failure))

        {
            throw new IOException($"MCU StudioX 启动自检失败，退出代码 {child.ExitCode}。{Environment.NewLine}" +
                            Encoding.UTF8.GetString(Read(failure, 1024 * 1024)));
        }
        if (child.ExitCode != 0 ||
            Encoding.UTF8.GetString(Read(At(output, "result.txt"), 4096)).TrimEnd('\r', '\n') != Success)

        {
            throw new IOException($"MCU StudioX 启动自检失败，退出代码 {child.ExitCode}。{output}");
        }
        foreach (var theme in new[] { "studiox.dark.png", "studiox.light.png" })
        {
            using var image = File.OpenRead(At(output, theme));
            Span<byte> header = new byte[8];
            image.ReadExactly(header);
            if (image.Length <= 32 || header[0] != 0x89 || !header[1..].SequenceEqual("PNG\r\n\u001a\n"u8))

            {
                throw new InvalidDataException($"启动自检缺少有效的主题渲染。{theme}");
            }
        }
    }
}
