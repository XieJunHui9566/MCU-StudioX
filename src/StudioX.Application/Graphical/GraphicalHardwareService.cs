namespace StudioX.Application;

using System.Text;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>只读当前工程的配置和源文件。快速查询不枚举目录，完整扫描由用户打开资源页或请求分析触发。</summary>
public static partial class GraphicalHardwareService
{
    private const int MaximumConfigurationBytes = 8 * 1024 * 1024;
    private const int MaximumLocations = 24;
    private const string Pin = "引脚", Peripheral = "外设", Clock = "时钟", Interrupt = "中断", Dma = "DMA";
    private static readonly StringComparer Insensitive = StringComparer.OrdinalIgnoreCase;

    public static Task<GraphicalHardwareReport> ReadConfigurationAsync(string directory, string configurationFile,
        CancellationToken token = default) => ReadAsync(directory, configurationFile, null, false, token);

    public static Task<GraphicalHardwareReport> AnalyzeAsync(string directory, string configurationFile,
        string? previousConfiguration = null, CancellationToken token = default) =>
        ReadAsync(directory, configurationFile, previousConfiguration, true, token);

    public static Task<GraphicalHardwareReport> ReadProjectAsync(string directory, ProjectManifest project,
        bool scanSources, CancellationToken token, string? previous = null) =>
        ReadAsync(directory, GraphicalProjectService.Describe(project).ConfigurationFile, previous, scanSources, token, project);

    private static Task<GraphicalHardwareReport> ReadAsync(string directory, string file, string? previous,
        bool scanSources, CancellationToken token, ProjectManifest? project = null) => Task.Run(async () =>
    {
        var root = Path.GetFullPath(directory);
        var path = PathBoundary.Resolve(root, file);
        byte[] bytes;
        // 在同一份配置文件上核对厂商、器件与引脚。源码扫描期间不继续占有厂商文件。
        using (var lease = project == null ? null : File.OpenRead(path))
        {
            if (project != null)

            {
                await ProjectConfigurationLauncher.For(project)!.CheckConfigurationAsync(root, project, token);
            }
            bytes = await BoundedFile.ReadAllBytesAsync(path, MaximumConfigurationBytes, "GRAPHICAL_CONFIG", token);
        }
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var format = Path.GetExtension(file).ToLowerInvariant();
        var current = Parse(format, text, token);
        var warnings = new List<string>();
        if (current.Count == 0)

        {
            warnings.Add(format == ".pysprj" ? "仅识别 PY32Studio 格式 6 的器件声明，暂不解读引脚和时钟。"
                            : "当前配置未提供可解析的资源，不能据此判定引脚空闲。");
        }
        ResourceMap? old = null;
        if (previous is not null && previous.TrimStart('\uFEFF') != text)
        {
            try
            {
                old = Parse(format, previous.TrimStart('\uFEFF'), token);
                if (old.Count == 0 || current.Count == 0)
                {
                    warnings.Add("快照或当前配置缺少可对照的资源，已跳过差异推断。");
                    old = null;
                }
            }
            catch (StudioXException error)
            {
                warnings.Add("快照无法对照。" + error.Message);
            }
        }

        var clockChanged = old is not null && Compare(current, old).Any(pair => (pair.Before ?? pair.After)!.Kind == Clock);
        var timing = new Entry(Clock, "SystemCoreClock", "", 0);
        timing.Symbols.UnionWith(["HAL_Delay", "delay_us", "delay_ms", "HAL_RCC_GetHCLKFreq", "SysTick_Config", "HAL_RCC_GetPCLK1Freq", "HAL_RCC_GetPCLK2Freq"]);
        if (scanSources && current.Count > 0)
        {
            var all = current.Values.Concat(old?.Values ?? Enumerable.Empty<Entry>());
            await LocateAsync(root, clockChanged ? all.Append(timing) : all, warnings, token);
        }
        token.ThrowIfCancellationRequested();
        var impacts = old is null ? [] : AnalyzeChanges(current, old, timing);
        return new GraphicalHardwareReport(Display(current), impacts, warnings);
    }, token);

    private static IEnumerable<(GraphicalHardwareResource, IEnumerable<string>)> Display(ResourceMap map)
    {
        // 只关联信号中明写的外设实例。保留原始配置值用于比较，避免一次引脚重分配被重复计入外设变化。
        var pins = map.Values.Where(e => e.Kind == Pin && e.Value.Contains('_'))
            .ToLookup(e => e.Value[..e.Value.IndexOf('_')], StringComparer.Ordinal);
        foreach (var entry in map.Values.OrderBy(e => e.Kind switch
            {
                Peripheral => 0,
                Pin => 1,
                Dma => 2,
                Clock => 3,
                _ => 4
            }))
        {
            var value = entry.Value;
            if (entry.Kind == Peripheral && pins.Contains(entry.Name))
            {
                var links = pins[entry.Name].Select(p => p.Name + " " + p.Value[(entry.Name.Length + 1)..]).ToArray();
                value = string.Join("、", links.Take(8)) + (links.Length > 8 ? $" 等 {links.Length} 路" : "") +
                    (value == "已配置" ? "" : " · " + value);
            }
            yield return (new(entry.Kind, entry.Name, value, entry.Line, entry.Locations), entry.Symbols);
        }
    }

    private sealed class Entry(string kind, string name, string value, int line)
    {
        public string Kind { get; } = kind;
        public string Name { get; } = name;
        public string Value { get; } = value;
        public int Line { get; } = line;
        public HashSet<string> Symbols { get; } = new(Insensitive) { name };
        public List<GraphicalHardwareLocation> Locations { get; } = [];
    }

    private sealed class ResourceMap : Dictionary<(string Kind, string Name), Entry>
    {
        public Entry Record(string kind, string name, string value, int line)
        {
            if (Count >= 1024)
            {
                throw new StudioXException("GRAPHICAL_CONFIG", "配置项过多，无法安全展示硬件资源。");
            }
            var entry = new Entry(kind, name, value, line);
            if (!TryAdd((kind, name), entry))

            {
                throw new StudioXException("GRAPHICAL_CONFIG", $"配置中重复声明了{kind} {name}，请核对厂商配置。");
            }
            return entry;
        }
    }

    private static IEnumerable<(Entry? Before, Entry? After)> Compare(ResourceMap current, ResourceMap previous)
    {
        foreach (var key in previous.Keys.Union(current.Keys))
        {
            var before = previous.GetValueOrDefault(key);
            var after = current.GetValueOrDefault(key);
            if (before?.Value != after?.Value)
            {
                yield return (before, after);
            }
        }
    }

    private static List<GraphicalHardwareImpact> AnalyzeChanges(ResourceMap current, ResourceMap old, Entry timing)
    {
        var result = new List<GraphicalHardwareImpact>();
        var checkTiming = false;
        foreach (var (before, after) in Compare(current, old))
        {
            var entry = after ?? before!;
            var description = before == null ? "新增配置 · " + entry.Value :
                after == null ? "配置已移除 · " + entry.Value : before.Value + " → " + after.Value;
            var links = (after?.Locations ?? []).Concat(before?.Locations ?? []).Distinct().Take(MaximumLocations).ToArray();
            result.Add(new(entry.Kind, entry.Name, description, false, links));
            if (before == null)
            {
                continue;
            }
            if (entry.Kind == Clock)
            {
                checkTiming = true;
            }
            if (before.Locations.Count == 0)
            {
                continue;
            }
            if (after == null || entry.Kind == Pin)

            {
                result.Add(new(entry.Kind, entry.Name, after == null ? "源码仍含原配置相关标识符，请检查调用和中断处理。"
                                    : "引脚配置变化，请核对旧用途相关代码和外部接线。", true, before.Locations));
            }
        }
        if (checkTiming)
        {
            var dependent = current.Values.Where(item => item.Kind == Peripheral &&
                IsTimingSensitive(item.Name)).ToArray();
            var names = string.Join("、", dependent.Take(12).Select(item => item.Name));
            var links = timing.Locations.Concat(dependent.SelectMany(item => item.Locations)).Distinct().Take(MaximumLocations).ToArray();
            result.Add(new(Clock, "时基与通信", "时钟配置变化，请核对延时、定时器分频和通信速率。" +
                (names.Length == 0 ? "" : "可能涉及 " + names + (dependent.Length > 12 ? " 等。" : "。")), true, links));
        }
        return result;
    }

    private static bool IsTimingSensitive(string name) =>
        name.StartsWith("TIM", StringComparison.Ordinal) || name.StartsWith("TMR", StringComparison.Ordinal) ||
        name.StartsWith("USART", StringComparison.Ordinal) || name.StartsWith("UART", StringComparison.Ordinal) ||
        name.StartsWith("SPI", StringComparison.Ordinal) || name.StartsWith("I2C", StringComparison.Ordinal) ||
        name.StartsWith("CAN", StringComparison.Ordinal) || name.StartsWith("LPTIM", StringComparison.Ordinal);
}
