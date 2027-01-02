namespace StudioX.EnvironmentReliabilityValidation;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using StudioX.Foundation;

/// <summary>使用自己的离线子进程核对产品默认权限、实际内核策略和设备会话边界。</summary>
[SupportedOSPlatform("windows")]
internal static class ProcessPolicyChecks
{
    internal static async Task RunAsync(string directory)
    {
        if (Directory.Exists(directory))
        {
            throw new IOException("需要新的隔离验证目录。");
        }
        using var activity = InstallationActivity.EnterApplication();
        ToolWorkspace.Configure(Path.Combine(directory, "data"));
        var outside = Directory.CreateDirectory(Path.Combine(directory, "outside")).FullName;
        var runner = new ProcessRunner();
        foreach (var mode in new[] { "default", "output", "package", "device", "user" })
        {
            var request = new ProcessRequest(Environment.ProcessPath!, ["--process-policy-child", mode],
                outside, TimeSpan.FromSeconds(15));
            var result = await runner.RunAsync(mode switch
            {
                "output" => request with { WriteDirectories = [outside] },
                "package" => request with { WriteDirectories = [outside], IsPackageDownload = true },
                "user" => request with { RequiresUserAccess = true },
                "device" => request with { RequiresDeviceAccess = true },
                _ => request
            });
            if (!result.Success || !result.StandardOutput.Contains("PASS " + mode, StringComparison.Ordinal))

            {
                throw new InvalidOperationException(mode + " " + result.StandardOutput + result.StandardError);
            }
            Console.WriteLine(result.StandardOutput.Trim());
        }
        var mixed = new ProcessRequest(Environment.ProcessPath!, ["--process-policy-child", "user"],
            outside, TimeSpan.FromSeconds(5))
        {
            RequiresUserAccess = true,
            WriteDirectories = [outside]
        };
        foreach (var conflict in new[] { mixed, mixed with { RequiresUserAccess = false, RequiresDeviceAccess = true },
            mixed with { WriteDirectories = null, RequiresDeviceAccess = true },
            mixed with { RequiresUserAccess = false, WriteDirectories = [], IsPackageDownload = true } })
        {
            try
            {
                await runner.RunAsync(conflict);
                throw new InvalidOperationException("Mixed access modes accepted");
            }
            catch (StudioXException e) when (e.Code == "TOOL_MODE")
            {
            }
        }
        Console.WriteLine("PASS conflicting permission requests rejected");
    }

    internal static void Probe(string mode)
    {
        // 只向本轮新建的测试目录申请临时文件，设备模式不枚举或连接任何设备。
        bool writable;
        try
        {
            using var file = File.OpenHandle(Guid.NewGuid().ToString("N"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
            writable = true;
        }
        catch (UnauthorizedAccessException)
        {
            writable = false;
        }
        if (writable != (mode != "default"))
        {
            throw new InvalidOperationException("Unexpected directory access");
        }
        var offline = mode is "default" or "output";
        var home = Environment.GetEnvironmentVariable("HOME")!;
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["GIT_ALLOW_PROTOCOL"] = "file",
            ["PIP_NO_INDEX"] = "1",
            ["CARGO_NET_OFFLINE"] = "true",
            ["npm_config_offline"] = "true",
            ["NETRC"] = Path.Combine(home, "_netrc")
        })

        {
            if (Environment.GetEnvironmentVariable(key) != (offline ? value : null))

            {
                throw new InvalidOperationException($"Unexpected {key} in {mode}");
            }
        }
        if (offline || mode == "package")
        {
            if (!QueryInformationJobObject(0, 2, out var basic, (uint)Marshal.SizeOf<BasicLimits>(), 0) ||
                !GetProcessMitigationPolicy(-1, 6, out var policy, sizeof(uint)))

            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            if ((basic.Flags & 0x2008) != 0x2008 || basic.Active < 256 || (policy & 1) == 0)

            {
                throw new InvalidOperationException($"Unexpected limits {basic.Flags:X}, {basic.Active}, {policy:X}");
            }
            Console.WriteLine($"PASS {mode}, active process limit {basic.Active}, extension points disabled");
        }
        else
        {
            Console.WriteLine("PASS " + mode);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint Active;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(nint job, int type, out BasicLimits info, uint size, nint returned);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessMitigationPolicy(nint process, int type, out uint flags, nuint size);
}
