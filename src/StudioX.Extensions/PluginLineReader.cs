namespace StudioX.Extensions;

using StudioX.Extensions.Abstractions;
using StudioX.Foundation;

/// <summary>每个协议输入通道独占一个读取器。分块读入且保留下一行，不让无换行消息突破各协议的长度限制。</summary>
public sealed class PluginLineReader
{
    internal const int MaximumMessageLength = 1024 * 1024;
    private readonly BufferedLineReader lines;
    private readonly Protocol protocol;

    private enum Protocol
    {
        Decoder,
        Script,
        Extension
    }

    private PluginLineReader(TextReader input, int limit, Protocol protocol)
    {
        lines = new(input, limit, requireTerminator: protocol != Protocol.Decoder);
        this.protocol = protocol;
    }

    public static PluginLineReader ForDecoder(TextReader input) => new(input, 100000, Protocol.Decoder);
    public static PluginLineReader ForScript(TextReader input) => new(input, SerialScriptContract.MaxLine, Protocol.Script);
    public static PluginLineReader ForScript(Stream input) => ForScript(new PluginPipeReader(input));
    internal static PluginLineReader ForExtension(TextReader input) => new(input, MaximumMessageLength, Protocol.Extension);

    /// <summary>返回的缓冲区仅在下一次读取前有效。调用方在读取下一行之前完成 JSON 反序列化。</summary>
    public async ValueTask<ReadOnlyMemory<char>?> ReadAsync(CancellationToken token = default)
    {
        try
        {
            if (await lines.ReadAsync(token).ConfigureAwait(false) is not { } line)
            {
                return null;
            }
            var result = line.TrimEnd('\r');
            // 旧脚本协议忽略行内 CR。常规 LF/CRLF 消息直接使用原缓冲区。
            return protocol == Protocol.Script && result.Span.Contains('\r')
                ? result.ToString().Replace("\r", "", StringComparison.Ordinal).AsMemory()
                : result;
        }
        catch (InvalidDataException error)
        {
            throw protocol switch
            {
                Protocol.Script => new InvalidDataException("脚本宿主通信超出长度限制。", error),
                Protocol.Decoder => new StudioXException("PLUGIN_INPUT_LIMIT", "协议输入过长。", error),
                _ => new StudioXException("PLUGIN_PROTOCOL_LIMIT", "插件协议行超过限制。", error)
            };
        }
        catch (EndOfStreamException error)
        {
            throw protocol == Protocol.Script
                ? new EndOfStreamException("脚本宿主响应被截断。", error)
                : new StudioXException("PLUGIN_EXIT", "插件标准输出在消息结束前关闭。", error);
        }
    }
}
