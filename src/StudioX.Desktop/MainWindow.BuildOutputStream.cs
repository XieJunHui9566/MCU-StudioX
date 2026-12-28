namespace StudioX.Desktop;

using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using System.Windows.Threading;
using StudioX.Application.Output;

public partial class MainWindow
{
    private async Task<T> StreamBuildOutputAsync<T>(Func<IProgress<string>, IProgress<string>, Task<T>> operation,
        Stopwatch? buildClock = null)
    {
        var stream = new BuildOutputStream(this);
        var display = stream.DisplayAsync();
        try
        {
            return await operation(stream.Activity, stream.Output);
        }
        finally
        {
            buildClock?.Stop();
            // 后端可能还通过 Progress 投递了最后一段诊断。成功、取消和异常都先排空，再显示结论。
            await Dispatcher.InvokeAsync(stream.Complete, DispatcherPriority.Background);
            await display;
        }
    }

    private sealed class BuildOutputStream(MainWindow window)
    {
        // RTL 等后端会持续转发完整日志。限制待显示的分块数，进度和原文按同一顺序消费。
        private readonly Channel<(bool Activity, string Text)> updates =
            Channel.CreateBounded<(bool, string)>(new BoundedChannelOptions(256) { SingleReader = true });
        private readonly OutputLineBuffer lines = new();
        private readonly StringBuilder batch = new();
        private ReadOnlyMemory<char> remainingOutput;
        private int count;
        private string? lastProgress;
        internal IProgress<string> Activity => new Reporter(this, true);
        internal IProgress<string> Output => new Reporter(this, false);
        internal void Complete() => updates.Writer.TryComplete();

        private sealed class Reporter(BuildOutputStream stream, bool activity) : IProgress<string>
        {
            // 同一回调的原文作为整体入队，防止其他输出流插入其间。
            public void Report(string value) => stream.Post((activity, value));
        }

        private void Post((bool Activity, string Text) update)
        {
            while (!updates.Writer.TryWrite(update))
            {
                // 同步 IProgress 没有异步写入口。界面线程自己取出一批，绝不等待自己。
                // 后台生产者只在队列已满时等待空位，不丢失跨块诊断。
                if (window.Dispatcher.CheckAccess())
                {
                    if (!DisplayBatch())
                    {
                        return;
                    }
                }
                else if (!updates.Writer.WaitToWriteAsync().AsTask().GetAwaiter().GetResult())
                {
                    return;
                }
            }
        }

        internal async Task DisplayAsync()
        {
            try
            {
                while (!remainingOutput.IsEmpty || await updates.Reader.WaitToReadAsync())
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    DisplayBatch();
                }
                if (lines.Flush() is { } tail)
                {
                    Append(tail);
                    Flush();
                }
            }
            finally
            {
                // 绘制异常也要唤醒正在等待空间的工具回调。
                Complete();
            }
        }

        private bool DisplayBatch()
        {
            // 限制单次界面工作量，密集输出时给绘制、选择复制和停止按钮留出调度机会。
            // 生产者的一次回调可能包含整个日志。按字符和时间分片，不让下一条消息越过本条尾部。
            var started = Stopwatch.GetTimestamp();
            var remaining = 128 * 1024;
            var processed = 0;
            while (processed < 128 && remaining > 0)
            {
                if (processed > 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 8)
                {
                    break;
                }
                if (remainingOutput.IsEmpty)
                {
                    if (!updates.Reader.TryRead(out var item))
                    {
                        break;
                    }
                    if (item.Activity)
                    {
                        processed++;
                        remaining -= item.Text.Length;
                        Flush();
                        window.Status.Text = item.Text;
                        window.ReportBuildActivity(item.Text);
                        continue;
                    }
                    remainingOutput = item.Text.AsMemory();
                }
                processed++;
                var length = Math.Min(remainingOutput.Length, Math.Min(2048, remaining));
                var linesInChunk = lines.AppendChunk(remainingOutput.Span[..length]);
                remainingOutput = length == remainingOutput.Length ? default : remainingOutput[length..];
                remaining -= length;
                foreach (var line in linesInChunk)
                {
                    Append(line);
                }
            }
            Flush();
            return processed > 0;
        }

        private void Append(string line)
        {
            var phase = BuildOutputParser.Stage(line);
            if (phase != null && phase != window.buildOutputPhase)
            {
                // 跨阶段时，保留上一阶段的真实计数和原始诊断的相对位置。
                Flush();
                window.Log(line);
                window.ReportBuildToolLine(line);
                return;
            }
            // Log 为首行加时间戳并维护显示上限。只合并活动行刷新，所有原文逐行保留。
            if (count++ > 0)
            {
                batch.Append($"\n[{DateTime.Now:HH:mm:ss}] ");
            }
            batch.Append(line);
            if (phase != null || BuildOutputParser.Measure(line) != null)
            {
                lastProgress = line;
            }
            if (batch.Length >= 128 * 1024)
            {
                Flush();
            }
        }

        private void Flush()
        {
            if (count == 0)
            {
                return;
            }
            window.Log(batch.ToString());
            batch.Clear();
            count = 0;
            if (lastProgress != null)
            {
                window.ReportBuildToolLine(lastProgress);
                lastProgress = null;
            }
        }
    }
}
