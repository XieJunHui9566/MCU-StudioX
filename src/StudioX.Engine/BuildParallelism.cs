namespace StudioX.Engine;

/// <summary>文件校验和编译分别限流。为工作台、链接器和并行运行的 SDK 辅助进程留出余量。</summary>
internal static class BuildParallelism
{
    private static readonly int Processors = Environment.ProcessorCount;
    internal static int FileWorkers { get; } = Math.Clamp((Processors + 1) / 2, 1, 8);
    internal static int ComponentWorkers { get; } = Math.Min(Processors, Math.Clamp(Processors / 4, 2, 3));
    private static readonly int HashWorkers = Math.Clamp(Processors - Processors / 4, 1, 16);
    private static readonly SemaphoreSlim HashSlots = new(HashWorkers, HashWorkers);

    // 按整台机器可供本进程使用的内存设稳定上限。任务池大小写入 CMake，不能随瞬时空闲内存来回变动。
    internal static int CompileJobs
    {
        get;
    } = Math.Min(Math.Clamp(Processors - Processors / 4, 1, 16),
        (int)Math.Clamp((GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 30) - 2, 1, 16));
    internal static string CompileJobsArgument { get; } = CompileJobs.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // 主工程和 bootloader 使用不同的 Ninja 实例。为子工程保留一部分并行度。
    internal static int BootloaderJobs => Math.Clamp(CompileJobs / 4, 1, 4);
    internal static int EspJobs => Math.Max(1, CompileJobs - BootloaderJobs);

    internal static Task HashFilesAsync<T>(IEnumerable<T> files, int count, CancellationToken token,
        Action<T, CancellationToken> verify)
    {
        var options = new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = Math.Min(HashWorkers, count < 256 ? 4 : HashWorkers)
        };
        // 大型 SDK 以短批次复用同一个名额，避免多个组件每读一个小头文件就轮换线程。
        // 仍逐个检查取消，单个文件读取出错时交还名额并让其余工作停止。
        if (count >= 1024)
        {
            return Parallel.ForEachAsync(files.Chunk(4), options, async (batch, stop) =>
            {
                await HashSlots.WaitAsync(stop);
                try
                {
                    foreach (var entry in batch)
                    {
                        stop.ThrowIfCancellationRequested();
                        verify(entry, stop);
                    }
                }
                finally
                {
                    HashSlots.Release();
                }
            });
        }
        // 同时校验多个组件时共享句柄和读盘并发上限，不把每个组件的线程数相乘。
        return Parallel.ForEachAsync(files, options, async (entry, stop) =>
        {
            await HashSlots.WaitAsync(stop);
            try
            {
                verify(entry, stop);
            }
            finally
            {
                HashSlots.Release();
            }
        });
    }
}
