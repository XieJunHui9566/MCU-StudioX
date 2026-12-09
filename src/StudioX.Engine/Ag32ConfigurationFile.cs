namespace StudioX.Engine;

using System.Text.Json;
using System.Text.Json.Serialization;
using StudioX.Foundation;

/// <summary>独立于源工程路径的可移植外设配置。应用由现有引脚规划服务负责。</summary>
public sealed record Ag32ConfigurationFile(string Format, int FormatVersion, string ProjectName,
    string DeviceId, string Package, string LogicTarget, Ag32PinPlanValues Peripherals, Ag32ConfigurationBinding[] VerilogBindings)
{
    private const string FormatId = "studiox.ag32.configuration";
    private const int Version = 1;
    private const int MaximumBytes = 1024 * 1024;
    public const string Extension = ".ag32cfg";
    private static readonly JsonSerializerOptions ReadOptions = new(JsonStore.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    public static bool IsConfigurationFile(string path) =>
        string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    public static string FileName(string projectName, string deviceId)
    {
        Engine.ProjectName.Validate(projectName);
        var profile = Ag32DeviceCatalog.Require(deviceId);
        return $"{projectName}_{profile.DeviceId}{Extension}";
    }

    public static Ag32ConfigurationFile Capture(string projectName, Ag32PinPlanSnapshot snapshot, Ag32PinPlanValues values)
    {
        RequireEditable(snapshot);
        Engine.ProjectName.Validate(projectName);
        var profile = Ag32DeviceCatalog.Require(snapshot.DeviceId);
        var ports = snapshot.VerilogPorts.SelectMany(port => port.Signals.Select(signal => (signal, port)))
            .ToDictionary(item => item.signal, item => item.port, StringComparer.Ordinal);
        var bindings = values.Pins.Where(pin => ports.ContainsKey(pin.Function)).Select(pin =>
        {
            var port = ports[pin.Function];
            return new Ag32ConfigurationBinding(pin, port.Name, port.Direction, port.Left, port.Right);
        }).ToArray();
        var file = new Ag32ConfigurationFile(FormatId, Version, projectName, profile.DeviceId, profile.PackageName, snapshot.TargetDevice,
            values with
            {
                Pins = values.Pins.Where(pin => !ports.ContainsKey(pin.Function)).ToArray()
            }, bindings);
        // 导出不能把当前草稿中的引脚冲突当成可复用的配置。
        _ = file.PlanFor(snapshot, includeVerilog: true);
        return file;
    }

    public static async Task<Ag32ConfigurationFile> ReadAsync(string path, CancellationToken token)
    {
        RequireExtension(path);
        await using var stream = File.OpenRead(path);
        if (stream.Length > MaximumBytes)

        {
            throw Invalid("AG32 配置文件超过 1 MiB。");
        }
        try
        {
            var file = await JsonSerializer.DeserializeAsync<Ag32ConfigurationFile>(stream, ReadOptions, token)
                ?? throw Invalid("AG32 配置文件为空。");
            file.CheckFormat();
            return file;
        }
        catch (JsonException error)
        {
            throw new StudioXException("AG32_CONFIG_FORMAT", "无法读取 AG32 配置文件：" + error.Message, error);
        }
    }

    public Task WriteAsync(string path, CancellationToken token)
    {
        RequireExtension(path);
        CheckFormat();
        return JsonStore.WriteAsync(path, this, token);
    }

    public Ag32DeviceProfile RequireDeviceProfile()
    {
        CheckFormat();
        var profile = Ag32DeviceCatalog.Require(DeviceId);
        if (DeviceId != profile.DeviceId || Package != profile.PackageName || LogicTarget != profile.TargetDevice)

        {
            throw Invalid($"配置中的器件、封装和逻辑目标不匹配。{profile.DeviceId} 应使用 {profile.PackageName} / {profile.TargetDevice}。");
        }
        return profile;
    }

    public Ag32PinPlanValues PlanFor(Ag32PinPlanSnapshot target, bool includeVerilog)
    {
        CheckFormat();
        RequireEditable(target);
        var profile = Ag32DeviceCatalog.Require(target.DeviceId);
        if (DeviceId != profile.DeviceId || Package != profile.PackageName || LogicTarget != target.TargetDevice)

        {
            throw Invalid($"配置使用 {DeviceId} · {Package} · {LogicTarget}，目标工程使用 {profile.DeviceId} · {profile.PackageName} · {target.TargetDevice}。请选择相同器件和封装的工程。");
        }

        var verilogFunctions = target.Functions.Where(function => function.IsVerilog)
            .Select(function => function.Name).ToHashSet(StringComparer.Ordinal);
        if (Peripherals.Pins.Any(pin => verilogFunctions.Contains(pin.Function)))

        {
            throw Invalid("导入的 MCU 功能与目标工程的 Verilog 端口同名。");
        }

        var verilog = target.Assignments.Where(pin => verilogFunctions.Contains(pin.Function));
        if (includeVerilog && VerilogBindings.Length > 0)
        {
            foreach (var binding in VerilogBindings)
            {
                var port = target.VerilogPorts.FirstOrDefault(candidate => candidate.Name == binding.Port);
                if (port is null || port.Direction != binding.Direction || port.Left != binding.Left || port.Right != binding.Right ||
                    !port.Signals.Contains(binding.Pin.Function, StringComparer.Ordinal))

                {
                    throw Invalid($"目标工程的 Verilog 端口 {binding.Port} 缺失，或方向、总线位范围与源工程不同。可以取消勾选 Verilog 后仅导入 MCU 外设。");
                }
            }
            verilog = VerilogBindings.Select(binding => binding.Pin);
        }

        var plan = Peripherals with
        {
            Pins = [.. Peripherals.Pins, .. verilog]
        };
        new Ag32PinPlanCatalog(target.Pins, target.Functions).Validate(plan.Pins, plan.Clocks);
        if (Ag32ClockPolicy.Validate(target.DeviceId, plan.Clocks) is { } clockError)

        {
            throw Invalid(clockError);
        }
        var setup = plan.System.Setup;
        if (target.VerilogSourcePath is not null && Ag32PinPlanService.CustomLogicConflict(plan.Analog, setup) is { } conflict)

        {
            throw Invalid(conflict);
        }
        Ag32PeripheralSupport.ValidateSettings(target.DeviceId, plan.Analog);
        setup.Validate(target.DeviceId, plan.Pins, plan.Analog, plan.Uarts, plan.Buses, plan.Timers, plan.System, plan.Clocks);
        foreach (var pin in Ag32PeripheralSupport.ReservedPins(target.DeviceId, plan.Analog, setup))
        {
            if (plan.Pins.Any(assignment => assignment.PinNumber == pin.Pin))

            {
                throw Invalid($"PIN_{pin.Pin} 已预留给 {pin.ActiveFunctions(plan.Analog, setup)}。");
            }
        }
        return plan;
    }

    private static void RequireExtension(string path)
    {
        if (!IsConfigurationFile(path))

        {
            throw Invalid("请选择扩展名为 .ag32cfg 的 AG32 外设配置文件。");
        }
    }

    private static void RequireEditable(Ag32PinPlanSnapshot snapshot)
    {
        if (!snapshot.CanEdit)

        {
            throw Invalid("此工程的配置无法在图形化中完整表示。\n" + string.Join("\n", snapshot.Diagnostics));
        }
    }

    private void CheckFormat()
    {
        if (Format != FormatId || FormatVersion != Version)

        {
            throw Invalid("文件不是 StudioX 的 AG32 配置，或配置格式版本不受支持。");
        }
        Engine.ProjectName.Validate(ProjectName);
        if (string.IsNullOrWhiteSpace(DeviceId) || string.IsNullOrWhiteSpace(Package) || string.IsNullOrWhiteSpace(LogicTarget) ||
            Peripherals is not
            {
                Pins: not null, Clocks: not null, Analog: not null, Uarts: not null, Buses: not null,
                Timers: not null, System: { Setup.Units: not null }
            } ||
            Peripherals.Pins.Any(pin => pin is null || string.IsNullOrWhiteSpace(pin.Function)) ||
            Peripherals.Uarts.Any(setting => setting is null) || Peripherals.Buses.Any(setting => setting is null) ||
            Peripherals.Timers.Any(setting => setting is null) ||
            Peripherals.System.Setup.Units.Any(unit => unit.Value is null || unit.Value.Any(field => field.Value is null)) ||
            VerilogBindings is null || VerilogBindings.Any(binding => binding?.Pin is null ||
                string.IsNullOrWhiteSpace(binding.Pin.Function) || string.IsNullOrWhiteSpace(binding.Port) ||
                binding.Direction is not ("INPUT" or "OUTPUT" or "INOUT")))

        {
            throw Invalid("AG32 配置包含缺失或无效的字段。");
        }
    }

    private static StudioXException Invalid(string message) => new("AG32_CONFIG_FORMAT", message);
}
