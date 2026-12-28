namespace StudioX.Engine.Debugging;

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using StudioX.Foundation;

/// <summary>本次调试进程的只读 Tcl 通道；不提供任意 Tcl 执行入口。</summary>
public sealed class OpenOcdMemoryClient : IAsyncDisposable
{
    private readonly TcpClient client = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly byte[] response = new byte[8192 + 1];
    private bool broken;

    public async Task ConnectAsync(int port, CancellationToken token) =>
        await client.ConnectAsync(IPAddress.Loopback, port, token);

    public async Task<byte[]> ReadAsync(uint address, int count, CancellationToken token)
    {
        if (count is < 1 or > 8 || (ulong)address + (uint)count > (ulong)uint.MaxValue + 1)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }
        await gate.WaitAsync(token);
        try
        {
            if (broken)
            {
                throw new IOException("OpenOCD 采样通道已关闭，请重新连接调试。");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            // 显式绑定当前 GDB 目标。mem2array 兼容厂商旧版；清除数组防止短读复用旧数据。
            // 只读字节，解码由主机按 ELF 字节序完成；绝不发送 halt/resume/write。
            var command = FormattableString.Invariant($"if {{[catch {{unset -nocomplain studiox_plot_bytes; $studiox_plot_target mem2array studiox_plot_bytes 8 0x{address:x8} {count}; set studiox_plot_result {{}}; for {{set i 0}} {{$i < {count}}} {{incr i}} {{lappend studiox_plot_result $studiox_plot_bytes($i)}}; set studiox_plot_result}} studiox_plot_reply]}} {{format {{ERR %s}} $studiox_plot_reply}} else {{format {{OK %s}} $studiox_plot_reply}}\x1a");
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(command), timeout.Token);
            // 单通道只允许一个未完成请求，额外留出一个字节接收最大长度响应的结束符。
            var offset = 0;
            while (offset < response.Length)
            {
                var read = await stream.ReadAsync(response.AsMemory(offset), timeout.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException("OpenOCD Tcl 连接中断。");
                }
                var end = response.AsSpan(offset, read).IndexOf((byte)0x1a);
                if (end >= 0)
                {
                    if (end != read - 1)
                    {
                        throw new IOException("OpenOCD Tcl 响应后存在未请求的数据，采样通道已关闭。");
                    }
                    return ParseResponse(Encoding.UTF8.GetString(response, 0, offset + end), count);
                }
                offset += read;
            }
            throw new IOException("OpenOCD Tcl 响应超过限制。");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
        {
            // Tcl 没有请求编号；超时/取消后的响应不可用于下一次采样。
            broken = true;
            client.Dispose();
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    public static byte[] ParseResponse(string response, int count)
    {
        if (!response.StartsWith("OK ", StringComparison.Ordinal))
        {
            throw new StudioXException("OPENOCD_PLOT_READ", "OpenOCD 内存读取失败；当前目标可能不支持运行中读取。\n" + response);
        }
        var text = response.AsSpan(3);
        if ((uint)count > (uint)text.Length)
        {
            throw new IOException("OpenOCD 返回字节数不匹配：" + response);
        }
        var bytes = new byte[count];
        var index = 0;
        var cursor = 0;
        while (cursor < text.Length)
        {
            if (char.IsWhiteSpace(text[cursor]))
            {
                cursor++;
                continue;
            }
            if (index == count)
            {
                throw new IOException("OpenOCD 返回字节数不匹配：" + response);
            }
            var start = cursor++;
            while (cursor < text.Length && !char.IsWhiteSpace(text[cursor]))
            {
                cursor++;
            }
            var part = text[start..cursor];
            var hex = part.Length >= 2 && part[0] == '0' && part[1] is 'x' or 'X';
            if (!byte.TryParse(hex ? part[2..] : part, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out bytes[index++]))
            {
                throw new IOException("OpenOCD 返回非法字节：" + response);
            }
        }
        return index == count ? bytes : throw new IOException("OpenOCD 返回字节数不匹配：" + response);
    }

    public ValueTask DisposeAsync()
    {
        broken = true;
        client.Dispose();
        return ValueTask.CompletedTask;
    }
}
