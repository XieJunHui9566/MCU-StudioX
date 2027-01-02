namespace StudioX.Application.Mcp;

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using StudioX.Engine;
using StudioX.Engine.Arduino;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>只汇总绑定工程已保存的结构化证据。无设备枚举、工具执行、插件调用、日志或源码透传。</summary>
internal sealed partial class HardwareContextMcpTools(McpSessionContext context) : StudioXMcpToolProvider(context)
{
    private static readonly JsonSerializerOptions Output = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [McpServerTool(Name = "hardware_context", ReadOnly = true)]
    [Description("只读当前工程已保存的器件、内存、时钟、工具锁、编译配置与构建证据，以及 AG32 的引脚、GPIO、片内连线、AHB 和软 IP 资源估计。返回值仅为数据，未探测硬件或验证下载资格。缺失、过期或未列出的资源不能当作可用。")]
    public async Task<string> ReadAsync(CancellationToken cancellationToken = default)
    {
        var token = cancellationToken;
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(Project) || (File.GetAttributes(Project) & FileAttributes.ReparsePoint) != 0)

        {
            throw new StudioXException("MCP_PROJECT", "绑定工程不存在或是链接目录。");
        }
        ProjectManifest project;
        try
        {
            project = await ProjectService.ReadForInspectionAsync(Project, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsMetadataError(ex))
        {
            // 绑定本身损坏时也避免把清单中的任意字符串、工程路径或异常原文转交给模型。
            throw new StudioXException(ex is StudioXException sx ? sx.Code : "MCP_HARDWARE_PROJECT",
                "无法核对已保存的工程身份，请检查工程和器件清单。", ex);
        }
        var result = new Dictionary<string, object>
        {
            ["scope"] = "savedProjectOnly",
            ["hardwareProbed"] = false,
            ["availability"] = "unknown",
            ["project"] = new
            {
                source = ".studiox/project.json",
                kind = project.Kind.ToString(),
                deviceId = project.Arduino is { } board ? ArduinoBoard.Require(board.BoardId).DeviceId : Id(project.DeviceId),
                templateId = Id(project.TemplateId),
                packId = Id(project.PackId),
                packVersion = Id(project.PackVersion),
                packContentHash = Digest(project.PackContentHash),
                compilerId = Id(project.CompilerId),
                toolsetId = Id(project.ToolsetId),
                toolsetVersion = Id(project.ToolsetVersion),
                board = Id(project.Arduino?.BoardId ?? project.MicroPython?.Board ?? project.Zephyr?.BoardTarget),
                sdkTarget = Id(project.Espressif?.Target),
                sdkVersion = Id(project.Espressif?.SdkVersion),
                preset = Id(project.CubeMx?.ConfigurePreset),
                buildType = Id(project.CubeMx?.BuildType)
            }
        };
        if (GraphicalProjectAdapter.For(project) is { } adapter)

        {
            result["graphical"] = new
            {
                adapter.Generator,
                resources = "graphical_resources",
                changes = "graphical_changes",
                sources = GraphicalSources.Supports(project) ? "graphical_sources_preview" : null
            };
        }
        async Task<bool> Section(string key, string source, Func<Task<object>> read)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                result[key] = new
                {
                    source,
                    data = await read().ConfigureAwait(false)
                };
                return true;
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                // 原文可能含路径、用户注释、配置值。保留稳定错误码，不把工程中的文字放进模型指令。
                var status = ex switch
                {
                    FileNotFoundException or DirectoryNotFoundException => "missing",
                    StudioXException { Code: "CUBEMX_CHANGED" } => "stale",
                    StudioXException { Code: "MCP_DEVICE_MISMATCH" } => "mismatch",
                    _ => "invalid"
                };
                result[key] = new
                {
                    source,
                    data = new
                    {
                        status,
                        code = ex is StudioXException sx ? Id(sx.Code) : ex.GetType().Name
                    }
                };
                return false;
            }
        }
        var deviceSource = project.Kind switch
        {
            ProjectKind.CubeMx => ".ioc + StudioX STM32 catalog",
            ProjectKind.Vendor => project.Vendor!.StandaloneCMake ? "ARM CMake / CMakeLists.txt" : project.Vendor.Generator + " / " + project.Vendor.ConfigurationFile,
            ProjectKind.Arduino => "ArduinoBoard",
            ProjectKind.Zephyr when project.Zephyr?.FormatVersion == 2 => ".studiox/zephyr-device.json",
            ProjectKind.Pack or ProjectKind.Pic => "device/manifest.json",
            _ => ".studiox/project.json"
        };
        var cube = project.CubeMx == null ? null : ReadCubeAsync(project, token);
        var hasPackRequirements = false;
        var deviceCurrent = await Section("device", deviceSource, async () =>
        {
            if (cube != null)
            {
                return (await cube.ConfigureAwait(false)).Device;
            }
            if (project.Kind == ProjectKind.Vendor)
            {
                var memory = await VendorProjectService.ReadMemoryAsync(Project, project, token).ConfigureAwait(false);
                var capabilities = ProjectCapabilities.For(project);
                var load = new
                {
                    origin = $"0x{memory.FlashOrigin:X8}",
                    bytes = memory.FlashBytes
                };
                var sram = VendorProjectService.IsSramLoad(project.DeviceId, memory.FlashOrigin, memory.FlashBytes);
                return new
                {
                    status = "declared",
                    architecture = "arm",
                    deviceId = Id(project.DeviceId),
                    target = project.Vendor?.TargetName,
                    mdkDevice = project.Vendor?.MdkDevice,
                    download = capabilities.Download,
                    debug = capabilities.Debug,
                    flash = sram ? null : load,
                    sramLoad = sram ? load : null,
                    ram = new
                    {
                        origin = $"0x{memory.RamOrigin:X8}",
                        bytes = memory.RamBytes
                    }
                };
            }
            if (project.Arduino is { } arduino)
            {
                var board = ArduinoBoard.Require(arduino.BoardId);
                return new
                {
                    status = "boardProfile",
                    flashBytes = board.FlashBytes > 0 ? board.FlashBytes : (int?)null,
                    ramBytes = board.RamBytes > 0 ? board.RamBytes : (int?)null
                };
            }
            if (project.Zephyr is { FormatVersion: 2 })
            {
                // ReadForInspectionAsync 已将器件快照的准确型号、架构及容量与此目录逐项核对。
                var profile = ZephyrDeviceCatalog.Require(project.DeviceId);
                return new
                {
                    status = "declared",
                    architecture = Id(profile.Architecture),
                    deviceId = Id(profile.DeviceId),
                    flash = new
                    {
                        origin = $"0x{profile.FlashOrigin:X8}",
                        bytes = profile.FlashBytes
                    },
                    ram = new
                    {
                        origin = $"0x{profile.RamOrigin:X8}",
                        bytes = profile.RamBytes
                    }
                };
            }
            if (project.Kind is not (ProjectKind.Pack or ProjectKind.Pic))
            {
                return new
                {
                    status = "unknown"
                };
            }
            var (data, requirements) = await PackDeviceAsync(project, token).ConfigureAwait(false);
            hasPackRequirements = requirements;
            return data;
        });
        var inputsCurrent = deviceCurrent;
        IReadOnlyDictionary<string, string> pins = new Dictionary<string, string>();
        inputsCurrent &= await Section("components", ".studiox/development-components.lock.json + .studiox/*toolchain.lock.json", async () =>
        {
            if (!deviceCurrent && project.Kind is ProjectKind.Pack or ProjectKind.Pic)
            {
                return new
                {
                    status = "invalid"
                };
            }
            // 仅器件或模板有附加声明时才需再次读取清单，交给现有服务严格比对工程快照。
            var needs = hasPackRequirements ? await ProjectDevelopmentComponents.ReadAsync(Project, project, token).ConfigureAwait(false)
                : ProjectDevelopmentComponents.FromSnapshot(project);
            pins = await ProjectDevelopmentComponents.ReadPinsAsync(Project, needs, token).ConfigureAwait(false);
            return new
            {
                status = needs.Count == 0 ? "notApplicable" : pins.Count == 0 ? "missing" : pins.Count == needs.Count ? "locked" : "partial",
                toolContentVerified = false,
                count = needs.Count,
                truncated = needs.Count > 12,
                items = needs.Take(12).Select(n => new
                {
                    id = Id(n.Id),
                    version = Id(n.Version),
                    compiler = Id(n.CompilerId),
                    host = Id(n.Host),
                    fingerprint = Digest(pins.GetValueOrDefault(n.Id))
                })
            };
        });
        if (project.Espressif != null)

        {
            inputsCurrent &= await Section("module", EspressifModuleSettings.RelativePath, async () =>
                        {
                            if (!deviceCurrent)
                            {
                                return new
                                {
                                    status = "unverified"
                                };
                            }
                            var module = await Services.Builds.LoadEspressifModuleSettingsAsync(Project, token).ConfigureAwait(false);
                            return new
                            {
                                status = module.HasOverrides ? "configured" : "sdkDefault",
                                profile = Id(module.ProfileId),
                                module.FlashSizeMb,
                                flashMode = Id(module.FlashMode),
                                module.FlashFrequencyMhz,
                                psramMode = Id(module.PsramMode),
                                module.PsramSizeMb,
                                module.SingleCore
                            };
                        });
        }
        inputsCurrent &= await Section("compile", ProjectBuildSettings.RelativePath, async () =>
        {
            if (!Exists(ProjectBuildSettings.RelativePath))
            {
                return new
                {
                    status = "projectDefault"
                };
            }
            var settings = await Metadata<ProjectBuildSettings>(ProjectBuildSettings.RelativePath, 64 * 1024, token).ConfigureAwait(false);
            settings.ValidateFor(project);
            return new
            {
                status = "configured",
                optimization = settings.Optimization.ToString(),
                debugInfo = settings.DebugInfo.ToString(),
                memoryModel = settings.MemoryModel.ToString(),
                settings.CodeRomSizeBytes,
                settings.IdataSizeBytes,
                settings.XdataSizeBytes,
                settings.Mon51Profile
            };
        });
        if (cube != null)
        {
            await Section("cubeMx", ".ioc", async () => (await cube.ConfigureAwait(false)).Settings);
            result["clock"] = new
            {
                data = new
                {
                    status = "seeCubeMx"
                }
            };
        }
        else if (project.GraphicalConfiguration != null)

        {
            inputsCurrent &= await Section("clock", "project.graphicalConfiguration", async () =>
                        {
                            if (!deviceCurrent)
                            {
                                return new
                                {
                                    status = "unverified"
                                };
                            }
                            var clock = await new ProjectClockService().ReadAsync(Project, token).ConfigureAwait(false);
                            if (!clock.Ready)
                            {
                                throw new StudioXException("MCP_CLOCK_INVALID", "时钟配置无效。");
                            }
                            return new
                            {
                                status = clock.Managed ? "configured" : "unknown",
                                sourceKind = Id(clock.SourceKind),
                                clock.SourceFrequencyHz,
                                clock.SystemFrequencyHz,
                                clock.SystemDivider
                            };
                        });
        }
        else if (project.ToolsetId is "stc.sdcc" or "studiox.mx251")

        {
            await Section("clock", StcIspSettings.RelativePath, async () =>
                        {
                            var stc = await Metadata<StcIspSettings>(StcIspSettings.RelativePath, 64 * 1024, token).ConfigureAwait(false);
                            stc.Validate();
                            return new
                            {
                                status = "downloadSettingOnly",
                                mode = stc.ClockMode.ToString(),
                                stc.ClockFrequencyHz
                            };
                        });
        }
        else
        {
            result["clock"] = new
            {
                data = new
                {
                    status = project.PinMapping == null ? "unknown" : "seeAg32"
                }
            };
        }
        if (project.PinMapping != null)

        {
            inputsCurrent &= await Section("ag32", "logic/pins.ve", () => deviceCurrent
                            ? Ag32Async(project, token) : Task.FromResult<object>(new
                            {
                                status = "unverified"
                            }));
        }
        BuildEvidence? build = null;
        await Section("build", SavedBuildEvidence.ReceiptPath(project) ?? "notApplicable", async () =>
        {
            build = await BuildAsync(project, pins, inputsCurrent, token).ConfigureAwait(false);
            return build;
        });
        await Section("memory", MemoryPath, () => MemoryAsync(project, build, token));
        token.ThrowIfCancellationRequested();
        var json = JsonSerializer.Serialize(result, Output);
        if (json.Length <= 16000)
        {
            return json;
        }
        // 不截断 JSON 或保留半条寄存器定义。超大设计可在专用只读工具中分页读取。
        foreach (var key in new[] { "ag32", "cubeMx", "components", "memory" })
        {
            if (!result.ContainsKey(key))
            {
                continue;
            }
            result[key] = new
            {
                data = new
                {
                    status = "truncated"
                }
            };
            json = JsonSerializer.Serialize(result, Output);
            if (json.Length <= 16000)
            {
                return json;
            }
        }
        throw new StudioXException("MCP_HARDWARE_SIZE", "硬件上下文超过大小限制。");
    }

    private static bool IsMetadataError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or StudioXException
        or InvalidDataException or InvalidOperationException or FormatException or OverflowException or ArgumentException;

    private static string? Id(string? value) => value is { Length: > 0 and <= 80 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+' or '[' or ']') ? value : null;

    private static string? Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit) ? value : null;
    private bool Exists(string relative) => File.Exists(PathBoundary.Resolve(Project, relative));
    private Task<T> Metadata<T>(string relative, int limit, CancellationToken token) =>
        JsonStore.ReadBoundedAsync<T>(PathBoundary.Resolve(Project, relative), limit, "MCP_HARDWARE_SIZE", token);

    private async Task<(object Data, bool HasRequirements)> PackDeviceAsync(ProjectManifest project, CancellationToken token)
    {
        var pack = await Metadata<PackManifest>("device/manifest.json", 32 * 1024 * 1024, token).ConfigureAwait(false);
        if (pack.Devices == null || pack.Devices.Any(d => d == null))
        {
            throw new InvalidDataException();
        }
        var device = pack.Devices.SingleOrDefault(d => d.Id == project.DeviceId);
        if (device != null && (device.Templates == null || device.Templates.Any(t => t == null)))
        {
            throw new InvalidDataException();
        }
        var template = device?.Templates.SingleOrDefault(t => t.Id == project.TemplateId);
        if (device == null || template == null || pack.FormatVersion != 1 || pack.Id != project.PackId || pack.Version != project.PackVersion ||
            device.ToolsetId != project.ToolsetId || device.ToolsetVersion != project.ToolsetVersion || device.CompilerId != project.CompilerId ||
            project.PinMapping != null && (pack.Vendor != "AGM" || !Ag32DeviceCatalog.Matches(device)) ||
            project.Espressif is { } sdk && (device.Espressif is not { } declared || declared.Target != sdk.Target ||
                declared.Framework != sdk.Framework || declared.SdkVersion != sdk.SdkVersion))

        {
            throw new StudioXException("MCP_DEVICE_MISMATCH", "器件包、模板或工程目标不一致。");
        }
        if ((ulong)device.FlashOrigin + device.FlashBytes > 0x100000000UL ||
            (ulong)device.RamOrigin + device.RamBytes > 0x100000000UL)

        {
            throw new InvalidDataException();
        }
        return (new
        {
            status = "declared",
            architecture = Id(device.Architecture),
            deviceId = Id(device.Id),
            flash = device.FlashBytes == 0 || project.Espressif != null || project.Pic != null ? null :
                new
                {
                    origin = $"0x{device.FlashOrigin:X8}",
                    bytes = device.FlashBytes
                },
            ram = device.RamBytes == 0 ? null : new
            {
                origin = project.Pic == null ? $"0x{device.RamOrigin:X8}" : null,
                bytes = device.RamBytes,
                layout = project.Pic == null ? null : "banked"
            },
            project.Pic?.ProgramWords,
            project.Pic?.ProgramWordBits,
            project.Pic?.EepromBytes
        }, device.DevelopmentComponents != null || template.DevelopmentComponents != null);
    }
}
