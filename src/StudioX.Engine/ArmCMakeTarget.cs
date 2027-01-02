namespace StudioX.Engine;

using System.Text.Json;
using StudioX.Foundation;

/// <summary>独立 ARM 工程的器件与镜像限制。这里不保存源文件表、编译配方或可执行脚本。</summary>
public sealed record ArmCMakeTarget(string Device, string Startup, uint FlashOrigin, uint FlashBytes,
    uint RamOrigin, uint RamBytes, string[] CpuFlags, string[] DeviceSymbols, string? MemoryOverlap, ArmCMakeTarget.RamWindow[] Windows)
{
    public sealed record RamWindow(uint Origin, uint TableOrigin, ulong End, uint? TableEnd, uint? HeapStart);

    // 工程清单和构建凭据分别反序列化，数组按值比较。
    public bool Equals(ArmCMakeTarget? other) => ReferenceEquals(this, other) || other != null &&
        Device == other.Device && Startup == other.Startup && FlashOrigin == other.FlashOrigin &&
        FlashBytes == other.FlashBytes && RamOrigin == other.RamOrigin && RamBytes == other.RamBytes &&
        MemoryOverlap == other.MemoryOverlap && CpuFlags.AsSpan().SequenceEqual(other.CpuFlags) &&
        DeviceSymbols.AsSpan().SequenceEqual(other.DeviceSymbols) && Windows.AsSpan().SequenceEqual(other.Windows);

    public override int GetHashCode() => HashCode.Combine(Device, Startup, FlashOrigin, FlashBytes, RamOrigin, RamBytes);

    internal static ArmCMakeTarget From(string device, VendorBuildPlan plan)
    {
        var startup = plan.Startup ?? throw new StudioXException("MDK_HARDWARE", "转换缺少已核对的启动文件。");
        return new(device, Path.GetFileName(startup), plan.FlashOrigin, plan.FlashBytes, plan.RamOrigin, plan.RamBytes,
            plan.CpuFlags, plan.Defines.Select(d => d.Split('=', 2)[0]).Where(IsDeviceSymbol).ToArray(),
            plan.Mdk?.MemoryOverlap, (plan.Mdk?.RamPools ?? []).Select(p =>
                new RamWindow(p.Origin, p.TableOrigin, p.End, p.Heap?.TableEnd, p.Heap?.Start)).ToArray());
    }

    private static bool IsDeviceSymbol(string name) =>
        name.StartsWith("STM32", StringComparison.OrdinalIgnoreCase) || name.StartsWith("GD32", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("AT32", StringComparison.OrdinalIgnoreCase) || name.StartsWith("PY32", StringComparison.OrdinalIgnoreCase);

    // 使用 CMake 展开条件和 include 后的实际编译组。只限制硬件相关选项，用户宏和优化等级由根工程决定。
    internal void CheckCompilation(JsonElement target)
    {
        if (!target.TryGetProperty("compileGroups", out var groups) || groups.GetArrayLength() == 0)

        {
            throw Conflict();
        }
        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("compileCommandFragments", out var fragments))
            {
                throw Conflict();
            }
            var options = fragments.EnumerateArray()
                .SelectMany(f => ProjectBuildSettings.SplitCommand(f.GetProperty("fragment").GetString()!)).ToArray();
            var cpu = options.Where(a => a.StartsWith("-mcpu=", StringComparison.Ordinal) || a.StartsWith("-mfpu=", StringComparison.Ordinal) ||
                    a.StartsWith("-mfloat-abi=", StringComparison.Ordinal) || a is "-mthumb" or "-marm")
                .ToHashSet(StringComparer.Ordinal);
            if (!cpu.SetEquals(CpuFlags))
            {
                throw Conflict();
            }
            var symbols = new HashSet<string>(StringComparer.Ordinal);
            if (group.TryGetProperty("defines", out var defs))

            {
                foreach (var d in defs.EnumerateArray())
                {
                    symbols.Add(d.GetProperty("define").GetString()!.Split('=', 2)[0]);
                }
            }
            // CMAKE_C_FLAGS 和 target_compile_options 中手写的 -D/-U 不会进入 File API 的 defines 字段。
            for (var i = 0; i < options.Length; i++)
            {
                var flag = options[i];
                if (!flag.StartsWith("-D", StringComparison.Ordinal) && !flag.StartsWith("-U", StringComparison.Ordinal))
                {
                    continue;
                }
                var name = (flag.Length == 2 && i + 1 < options.Length ? options[++i] : flag[2..]).Split('=', 2)[0];
                if (flag[1] == 'D')
                {
                    symbols.Add(name);
                }
                else
                {
                    symbols.Remove(name);
                }
            }
            var actual = new VendorBuildPlan("", "", [], [], symbols.Where(IsDeviceSymbol).ToArray(), CpuFlags, FlashOrigin, FlashBytes, RamOrigin, RamBytes)
            {
                CMakeTarget = this
            };
            LegacyMdkService.CheckDevice(Device, actual);
            if (LegacyMdkHardware.Restriction(Device, actual with
            {
                Defines = DeviceSymbols
            }) == null &&
                LegacyMdkHardware.Restriction(Device, actual) is { } issue)

            {
                throw new StudioXException("MDK_CONFLICT", "请核对根 CMake 的目标宏。" + issue);
            }
        }
        StudioXException Conflict() => new("MDK_CONFLICT", $"CMake 实际编译参数与 {Device} 的内核或浮点配置不一致，请检查根 CMakeLists.txt。");
    }

    internal LegacyMdkRamPool[] Pools() => Windows.Select(w => new LegacyMdkRamPool(w.Origin, w.TableOrigin, w.End)
    {
        Heap = w.TableEnd is uint end && w.HeapStart is uint start ? (end, start) : null
    }).ToArray();

    internal VendorBuildPlan Resolve(ProjectManifest project)
    {
        var flash = new LegacyMdkCpu.Region(FlashOrigin, FlashBytes);
        var ram = new LegacyMdkCpu.Region(RamOrigin, RamBytes);
        if (Device != project.DeviceId || string.IsNullOrEmpty(Startup) || Startup != Path.GetFileName(Startup) ||
            !Path.GetFileNameWithoutExtension(Startup).StartsWith("startup", StringComparison.OrdinalIgnoreCase) ||
            FlashBytes == 0 || RamBytes == 0 || flash.End > 1UL << 32 || ram.End > 1UL << 32 || flash.Overlaps(ram) ||
            CpuFlags is not { Length: >= 2 and <= 8 } ||
            CpuFlags.Any(s => string.IsNullOrEmpty(s) || s.Length > 64 || s.Any(char.IsWhiteSpace)) ||
            !CpuFlags.Contains("-mthumb") || CpuFlags.Count(s => s.StartsWith("-mcpu=cortex-m", StringComparison.Ordinal)) != 1 ||
            DeviceSymbols == null || DeviceSymbols.Any(s => string.IsNullOrEmpty(s) || !IsDeviceSymbol(s)) ||
            Windows == null || Windows.Any(w => w == null || w.Origin > w.TableOrigin || w.TableOrigin >= w.End ||
                w.End > 1UL << 32 || w.TableEnd.HasValue != w.HeapStart.HasValue ||
                w.TableEnd is uint end && (end <= w.TableOrigin || end > w.HeapStart || w.HeapStart >= w.End)))

        {
            throw new StudioXException("MDK_HARDWARE", "独立 CMake 工程的器件或存储窗口记录无效。");
        }

        var plan = new VendorBuildPlan(project.EntryFile!, "CMakeLists.txt", [], [], DeviceSymbols, CpuFlags,
            FlashOrigin, FlashBytes, RamOrigin, RamBytes)
        {
            CMakeTarget = this
        };
        LegacyMdkService.CheckDevice(Device, plan);
        if (project.Vendor!.MdkBuildOnly != (LegacyMdkHardware.Restriction(Device, plan) != null))

        {
            throw new StudioXException("MDK_HARDWARE", "工程记录与目标器件或分区的硬件支持范围不一致。");
        }
        return plan;
    }
}
