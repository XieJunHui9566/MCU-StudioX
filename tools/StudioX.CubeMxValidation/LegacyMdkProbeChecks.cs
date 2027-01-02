using System.Buffers.Binary;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class LegacyMdkProbeChecks
{
    // 只构造启动参数、校验编译快照。无 init、探针枚举或下载操作。
    internal static async Task VerifyAsync(string root, OpenOcdService downloads, HardwareDebugPreparation prepared)
    {
        var device = prepared.Configuration.ImageDevice;
        foreach (var driver in new[] { "stlink", "stlink-hla", "cmsis-dap", "jlink" })
        {
            var hla = driver == "stlink-hla";
            var options = new DownloadOptions(hla ? "stlink" : driver, 4000, "MDK_TEST") { UseStLinkHla = hla };
            var download = await downloads.PrepareAsync(root, options);
            var config = download.Configuration;
            var args = download.Arguments;
            var operation = args[^1];
            if (config.Device.Id != device.Id || download.Images.Single().Preview.Sha256 != prepared.ElfSha256 ||
                download.Images.Single().Preview.Address != device.FlashOrigin ||
                config.Device.FlashOrigin != 0x08000000 || config.ImageDevice.FlashBytes != device.FlashBytes ||
                config.TargetScriptText == null || !args.Contains(config.TargetScriptText) ||
                !args.Any(s => Path.GetFileName(s) == driver + ".cfg") || !args.Contains("adapter serial \"MDK_TEST\"") ||
                !operation.Contains("studiox_check_target;") || !operation.Contains("flash write_image erase") ||
                !operation.Contains("verify_image") || operation.IndexOf("studiox_check_target", StringComparison.Ordinal) >
                    operation.IndexOf("flash write_image", StringComparison.Ordinal))

            {
                throw new InvalidOperationException("Incorrect MDK download selection for " + driver);
            }
            if (driver == "jlink")
            {
                try
                {
                    OpenOcdDebugPlanner.ResolveProbe(config);
                }
                catch (StudioXException error) when (error.Code == "DEBUG_PROBE")
                {
                    continue;
                }
                throw new InvalidOperationException("Unexpected J-Link debug support.");
            }
            var debug = OpenOcdDebugPlanner.Create(root, config, prepared.Tools, prepared.Elf, useStLinkHla: hla);
            var speed = "adapter speed " + Stm32SwdPolicy.SpeedKhz(config);
            if (!args.Contains(speed) || !debug.OpenOcdArguments.Contains(speed) ||
                !debug.OpenOcdArguments.Any(s => Path.GetFileName(s) == driver + ".cfg") ||
                !debug.OpenOcdArguments.Contains(config.TargetScriptText) ||
                !debug.AttachCommands.Any(s => s.Contains("monitor studiox_check_target")) ||
                !debug.AttachCommands.Any(s => s.Contains("monitor verify_image")) ||
                debug.AttachCommands.Any(s => s.Contains("write_image")))

            {
                throw new InvalidOperationException("Incorrect MDK attach plan for " + driver);
            }
        }
        var project = await ProjectService.ReadAsync(root);
        if (project.Vendor?.TargetName != null)
        {
            await VerifyEntryLookupAsync(root, project.EntryFile!);
            var image = await File.ReadAllBytesAsync(prepared.Elf);
            var table = (int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(28));
            var count = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(44));
            var row = Enumerable.Range(0, count).Select(i => table + i * 32).Single(i =>
                BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(i)) == 1 &&
                BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(i + 12)) == device.FlashOrigin);
            var start = (int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(row + 4));
            var pools = prepared.Configuration.RamPools;
            for (var i = 0; i < count && pools.Length > 0; i++)
            {
                var header = table + i * 32;
                var address = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(header + 12));
                var region = pools.FirstOrDefault(pool => pool.Origin == address ||
                    pool.Heap is { } lvgl && (address == lvgl.Start || address == pool.TableOrigin));
                if (region == null || BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(header)) != 1)

                {
                    continue;
                }
                var edits = new List<(int Field, uint Value)> { (16, 4), (20, uint.MaxValue), (24, 7) };
                if (region.Heap != null)
                {
                    edits.Add((0, 0));
                } // 删除整个 PT_LOAD 时也必须被拒绝。
                if (region.Origin == region.TableOrigin || region.Heap != null)
                {
                    var length = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(header + 20));
                    edits.Add((20, length + 1));
                    if (length > 1)
                    {
                        edits.Add((20, length - 1));
                    }
                    edits.Add((8, address + 4));
                }
                foreach (var (field, value) in edits)
                {
                    var copy = image.ToArray();
                    BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(header + field), value);
                    try
                    {
                        FirmwareImage.Validate(copy, "elf", device, out _, strictArmLayout: true, ramPools: pools);
                        throw new InvalidOperationException("Accepted loaded, oversized or executable static pool.");
                    }
                    catch (StudioXException error) when (error.Code == "DOWNLOAD_IMAGE")
                    {
                    }
                }
            }
            if (prepared.Configuration.Partition != null)
            {
                // 把初始化数据的物理装载地址挪到分区外，保持向量、VMA、入口和整片容量不变。
                var data = Enumerable.Range(0, count).Select(i => table + i * 32).FirstOrDefault(i =>
                    BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(i)) == 1 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(i + 16)) > 0 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(i + 8)) >= device.RamOrigin);
                if (data != 0)
                {
                    var physical = prepared.Configuration.Device;
                    var outside = device.FlashOrigin != physical.FlashOrigin
                        ? physical.FlashOrigin : device.FlashOrigin + device.FlashBytes;
                    var copy = image.ToArray();
                    BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(data + 12), outside);
                    try
                    {
                        FirmwareImage.Validate(copy, "elf", device, out _, strictArmLayout: true);
                        throw new InvalidOperationException("Accepted .data load image outside MDK partition.");
                    }
                    catch (StudioXException error) when (error.Code == "DOWNLOAD_IMAGE")
                    {
                    }
                }
            }
            foreach (var index in new[] { start, start + 4 })
            {
                image[index] ^= 1;
                try
                {
                    FirmwareImage.Validate(image, "elf", device, out _, strictArmLayout: true, ramPools: pools);
                }
                catch (StudioXException error) when (error.Code == "DOWNLOAD_IMAGE")
                {
                    continue;
                }
                finally
                {
                    image[index] ^= 1;
                }
                throw new InvalidOperationException("Invalid MDK vector accepted.");
            }
        }
        Console.WriteLine($"PASS {device.Id} ST-Link, HLA, CMSIS-DAP, download-only J-Link and vector checks.");
    }

    private static async Task VerifyEntryLookupAsync(string root, string entry)
    {
        var commands = new List<string>();
        var success = MiRecord.Parse("^done").Data;
        var failure = "";
        Task<MiValue> Send(string command, CancellationToken token)
        {
            commands.Add(command);
            if (commands.Count == 1 && failure.Length != 0)
            {
                throw new StudioXException(failure, "GDB test");
            }
            return Task.FromResult(success);
        }

        var qualified = "-break-insert --source " + MiRecord.Quote(entry) + " --function main";
        await LegacyMdkOfflineChecks.InsertMainAsync(root, entry, Send, default);
        if (!commands.SequenceEqual([qualified]))
        {
            throw new InvalidDataException("Expected one qualified main lookup.");
        }
        commands.Clear();
        failure = "GDB_COMMAND";
        await LegacyMdkOfflineChecks.InsertMainAsync(root, entry, Send, default);
        if (!commands.SequenceEqual([qualified, "-break-insert main"]))
        {
            throw new InvalidDataException("Expected legacy fallback.");
        }
        commands.Clear();
        failure = "GDB_PROTOCOL";
        try
        {
            await LegacyMdkOfflineChecks.InsertMainAsync(root, entry, Send, default);
        }
        catch (StudioXException ex) when (ex.Code == "GDB_PROTOCOL" && commands.Count == 1)
        {
            return;
        }
        throw new InvalidDataException("Unexpected retry after GDB protocol failure.");
    }
}
