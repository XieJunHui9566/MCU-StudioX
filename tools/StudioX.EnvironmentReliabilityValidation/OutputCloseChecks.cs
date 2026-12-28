namespace StudioX.EnvironmentReliabilityValidation;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using StudioX.Foundation;

/// <summary>在独立输出树中重现 Windows 待删除索引，验证关闭后低完整性工具已失去写权限。</summary>
[SupportedOSPlatform("windows")]
internal static class OutputCloseChecks
{
    internal static void Probe()
    {
        try
        {
            using var file = File.OpenHandle(Guid.NewGuid().ToString("N"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
            Console.WriteLine("allowed");
        }
        catch (UnauthorizedAccessException)
        {
            Console.WriteLine("denied");
        }
    }

    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要新的隔离验收目录。");
        }
        ToolWorkspace.Configure(Path.Combine(output, "隔离 数据"));
        var cache = Directory.CreateDirectory(Path.Combine(output, ".cache")).FullName;
        var index = Directory.CreateDirectory(Path.Combine(cache, "clangd", "index")).FullName;
        var temp = Path.Combine(index, "core_cm4.h.idx.temp-stream-test");
        await RunToolAsync(index, null);
        await RunToolAsync(index, cache, () => new DelayedClose(MarkForDeletion(temp), 75));
        if (WindowsFileIdentity.Read(temp) is not null)
        {
            throw new InvalidOperationException("待删除索引没有消失。");
        }
        await RunToolAsync(index, null);
        await RunToolAsync(index, cache);
        Console.WriteLine("PASS pending deletion, restored low-integrity write boundary, reacquired output lease");

        try
        {
            await RunToolAsync(index, cache, () => MarkForDeletion(temp));
            throw new InvalidOperationException("持续拒绝访问的索引不应被忽略。");
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions is
            [Win32Exception { NativeErrorCode: 5 } denied] && denied.Message.Contains(temp, StringComparison.Ordinal))
        {
            Console.WriteLine("PASS persistent access denied retains the original Win32 error and path");
        }

        var outside = Path.Combine(output, "outside.txt");
        File.WriteAllText(outside, "outside");
        try
        {
            await RunToolAsync(index, cache, () =>
            {
                if (!SandboxRuntimeChecks.CreateHardLink(temp, outside, 0))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
                return null;
            });
            throw new InvalidOperationException("临时文件名不能豁免硬链接校验。");
        }
        catch (AggregateException error) when (error.Flatten().InnerExceptions is [StudioXException { Code: "PATH_LINK" }])
        {
            Console.WriteLine("PASS hard link rejected at shutdown despite the temporary index suffix");
        }
        File.Delete(temp);
        Directory.Delete(index);
        Directory.Delete(Path.Combine(cache, "clangd"));
        Directory.Delete(cache);
    }

    private static async Task RunToolAsync(string index, string? cache, Func<IDisposable?>? atExit = null)
    {
        IDisposable? held = null;
        try
        {
            using var tool = ToolProtocolProcess.Launch(new ProcessStartInfo(Environment.ProcessPath!)
            {
                WorkingDirectory = index,
                ArgumentList = { "--output-close-probe" },
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }, writeDirectories: cache is null ? [] : [cache]);
            await tool.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var result = (await tool.StandardOutput.ReadToEndAsync()).Trim();
            if (tool.ExitCode != 0 || result != (cache is null ? "denied" : "allowed"))
            {
                throw new InvalidOperationException($"Unexpected output access: {result}. {await tool.StandardError.ReadToEndAsync()}");
            }
            held = atExit?.Invoke();
        }
        finally
        {
            held?.Dispose();
        }
    }

    private static SafeFileHandle MarkForDeletion(string path)
    {
        var hold = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            // 新版 Windows 的 DeleteFileW 可立即移除目录项。显式设置传统 FileDispositionInfo。
            using (var delete = CreateFile(path, 0x10000, 7, 0, 3, 0x00200000, 0))
            {
                byte pending = 1;
                if (delete.IsInvalid || !SetFileInformationByHandle(delete, 4, ref pending, 1))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
            }
            try
            {
                WindowsFileIdentity.Read(path);
                throw new InvalidOperationException("未能重现待删除文件的拒绝访问。");
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 5)
            {
                return hold;
            }
        }
        catch
        {
            hold.Dispose();
            throw;
        }
    }

    private sealed class DelayedClose(SafeFileHandle file, int delay) : IDisposable
    {
        private readonly Timer timer = new(_ => file.Dispose(), null, delay, Timeout.Infinite);
        public void Dispose()
        {
            timer.Dispose();
            file.Dispose();
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte value, uint size);
}
