namespace StudioX.Application;

using System.Buffers;
using System.Text;
using StudioX.Foundation;
using static StudioX.Application.AiChatProtocolLimits;

/// <summary>按物理行验证 UTF-8，跨行组合 SSE 事件。只有收到 [DONE] 才接受完整响应。</summary>
internal static class AiSseResponseReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<AiChatResponse> ReadAsync(HttpContent content,
        Action<AiStreamUpdate> onUpdate, CancellationToken token)
    {
        if (content.Headers.ContentLength is > MaximumStreamBytes)
        {
            throw new StudioXException("AI_RESPONSE_SIZE", "AI API 流式响应过大。");
        }

        await using var source = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var block = new byte[16 * 1024];
        var accumulator = new AiStreamAccumulator(onUpdate);
        var parser = new EventBuffer(accumulator);
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(block, token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaximumStreamBytes)
            {
                throw new StudioXException("AI_RESPONSE_SIZE", "AI API 流式响应过大。");
            }
            parser.Consume(block.AsSpan(0, read), token);
            if (parser.Done)
            {
                return accumulator.BuildResponse();
            }
        }
        parser.Finish(token);
        return accumulator.BuildResponse();
    }

    private sealed class EventBuffer(AiStreamAccumulator accumulator)
    {
        private readonly ArrayBufferWriter<byte> fragments = new();
        private readonly ArrayBufferWriter<byte> data = new();
        private int characters;

        public bool Done
        {
            get; private set;
        }

        public void Consume(ReadOnlySpan<byte> block, CancellationToken token)
        {
            while (!block.IsEmpty && !Done)
            {
                token.ThrowIfCancellationRequested();
                var end = block.IndexOf((byte)'\n');
                var part = end < 0 ? block : block[..end];
                if (fragments.WrittenCount + part.Length > MaximumStreamLineBytes)
                {
                    throw new StudioXException("AI_RESPONSE_SIZE", "AI API 流式事件过大。");
                }
                if (end < 0)
                {
                    fragments.Write(part);
                    return;
                }
                if (fragments.WrittenCount == 0)
                {
                    AddLine(part);
                }
                else
                {
                    fragments.Write(part);
                    AddLine(fragments.WrittenSpan);
                    fragments.ResetWrittenCount();
                }
                block = block[(end + 1)..];
            }
        }

        public void Finish(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (fragments.WrittenCount > 0)
            {
                AddLine(fragments.WrittenSpan);
            }
            FlushEvent();
            if (!Done)
            {
                throw new StudioXException("AI_RESPONSE_FORMAT", "AI API 流式响应未正常结束。");
            }
        }

        private void AddLine(ReadOnlySpan<byte> line)
        {
            if (!line.IsEmpty && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }
            while (line.StartsWith("\uFEFF"u8))
            {
                line = line[3..];
            }
            if (line.IsEmpty)
            {
                FlushEvent();
                return;
            }
            // 包括注释在内的所有行必须是合法 UTF-8。物理行按字节限长，合并事件沿用 UTF-16 字符预算。
            int count;
            try
            {
                count = StrictUtf8.GetCharCount(line);
            }
            catch (DecoderFallbackException)
            {
                throw new StudioXException("AI_RESPONSE_FORMAT", "AI API 流式响应不是有效的 UTF-8 文本。");
            }
            if (!line.StartsWith("data:"u8))
            {
                return;
            }
            var prefix = line.Length > 5 && line[5] == (byte)' ' ? 6 : 5;
            var length = count - prefix;
            if (characters + length + 1 > MaximumStreamLineBytes)
            {
                throw new StudioXException("AI_RESPONSE_SIZE", "AI API 流式事件过大。");
            }
            if (characters > 0)
            {
                data.Write("\n"u8);
                characters++;
            }
            data.Write(line[prefix..]);
            characters += length;
        }

        private void FlushEvent()
        {
            if (Done || data.WrittenCount == 0)
            {
                return;
            }
            if (data.WrittenSpan.SequenceEqual("[DONE]"u8))
            {
                Done = true;
                return;
            }
            accumulator.AppendEvent(data.WrittenMemory);
            data.ResetWrittenCount();
            characters = 0;
        }
    }
}
