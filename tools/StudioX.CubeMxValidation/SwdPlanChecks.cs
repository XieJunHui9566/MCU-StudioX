using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Engine.Debugging;
using StudioX.Foundation;

internal static class SwdPlanChecks
{
    private sealed class Deny : IStudioXMcpAuthorizer
    {
        public List<StudioXMcpApprovalRequest> Requests { get; } = [];
        public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
        {
            Requests.Add(request);
            return Task.FromResult(false);
        }
    }

    public static async Task CheckApprovalsAsync(WorkbenchService services, HardwareDebugPreparation prepared)
    {
        var project = prepared.ProjectDirectory;
        var config = prepared.Configuration;
        prepared.CheckSelection(config);
        try
        {
            prepared.CheckSelection(config with
            {
                Options = config.Options with
                {
                    Serial = "another-probe"
                }
            });
            throw new InvalidOperationException("Accepted a different probe after approval.");
        }
        catch (StudioXException error) when (error.Code == "DEBUG_STALE")
        {
        }
        var deny = new Deny();
        await services.Downloads.SaveOptionsAsync(project, config.Options with
        {
            UseStLinkHla = true
        });
        await using var mcp = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, project, deny, includePlugins: false));
        async Task<JsonElement> Call(string tool, object args)
        {
            var response = await mcp.CallToolAsync(tool, JsonSerializer.Serialize(args));
            using var json = JsonDocument.Parse(response);
            return json.RootElement.Clone();
        }
        var plan = await Call("firmware_download_plan", new
        {
        });
        var dap = await Call("firmware_download_plan", new
        {
            probeId = "cmsis-dap"
        });
        if (plan.GetProperty("speedKhz").GetInt32() != 500 || plan.GetProperty("requestedSpeedKhz").GetInt32() != 2000 ||
            !plan.GetProperty("useStLinkHla").GetBoolean() || plan.GetProperty("serial").GetString() != config.Options.Serial ||
            dap.GetProperty("serial").ValueKind != JsonValueKind.Null || dap.GetProperty("useStLinkHla").GetBoolean() ||
            dap.GetProperty("speedKhz").GetInt32() != 500 || deny.Requests.Count != 0)

        {
            throw new InvalidOperationException("Incorrect STM32 MCP plans.");
        }
        var args = new
        {
            deviceId = config.Device.Id,
            imageSha256 = plan.GetProperty("imageSha256").GetString(),
            probeId = "stlink",
            speedKhz = 500,
            serial = config.Options.Serial,
            useStLinkHla = true
        };
        var stale = await Call("firmware_download", args with
        {
            speedKhz = 2000
        });
        var download = await Call("firmware_download", args);
        var debug = await Call("debug_start_hardware", new
        {
            useStLinkHla = true
        });
        if (stale.GetProperty("code").GetString() != "DOWNLOAD_APPROVAL_CHANGED" ||
            download.GetProperty("code").GetString() != "MCP_APPROVAL_DENIED" ||
            debug.GetProperty("code").GetString() != "MCP_APPROVAL_DENIED" || deny.Requests.Count != 2 ||
            deny.Requests.Any(item => !item.Summary.Contains("500 kHz") || !item.Summary.Contains("HLA") ||
                !item.Summary.Contains(config.Options.Serial!)))

        {
            throw new InvalidOperationException($"Wrong MCP approval: {stale} / {download} / {debug}");
        }
        await services.Downloads.SaveOptionsAsync(project, config.Options);
        Console.WriteLine("PASS STM32 SWD MCP plans and denied approvals, changed probe blocked.");
    }

    // 只创建命令，不执行。按独立核对过的随包目标脚本初值检查两条路径，避免同时出错却互相吻合。
    public static void CheckCatalog(string directory, ProjectManifest project, ResolvedToolset tools)
    {
        int enabled = 0, blocked = 0;
        foreach (var catalog in new[] { "stm32-download", "stm32-cubemx" })
        {
            using var stream = typeof(OpenOcdService).Assembly.GetManifestResourceStream($"StudioX.Engine.Resources.{catalog}.json")!;
            using var data = JsonDocument.Parse(stream);
            foreach (var row in data.RootElement.GetProperty("devices").EnumerateArray())
            {
                var part = (row.TryGetProperty("part", out var order) ? order : row.GetProperty("id")).GetString()!;
                var config = Stm32DownloadCatalog.Find(project with
                {
                    DeviceId = part
                });
                if (row.TryGetProperty("block", out _))
                {
                    if (config is not null)
                    {
                        throw new InvalidOperationException("Unexpected SWD access " + part);
                    }
                    blocked++;
                    continue;
                }
                if (config is null)
                {
                    throw new InvalidOperationException("Missing SWD access " + part);
                }
                var expected = part.Substring(5, 2) switch
                {
                    "L0" or "L1" => 300,
                    "L4" or "L5" or "U3" or "U5" => 500,
                    "F0" or "F1" or "F2" or "F3" => 1000,
                    "H7" => 1800,
                    "C0" or "F4" or "F7" or "G0" or "G4" or "U0" => 2000,
                    _ => throw new InvalidOperationException("Check OpenOCD startup speed for " + part)
                };
                foreach (var driver in new[] { "stlink", "stlink-hla", "cmsis-dap" })
                {
                    var hla = driver == "stlink-hla";
                    var options = new DownloadOptions(hla ? "stlink" : driver, 4000, "A123") { UseStLinkHla = hla };
                    var selected = config with
                    {
                        Options = options
                    };
                    var download = OpenOcdService.CreateArguments(directory, config, options, tools, "board.elf", "elf");
                    var debug = OpenOcdDebugPlanner.Create(directory, selected, tools, Path.Combine(directory, "debug.elf"), useStLinkHla: hla);
                    foreach (var args in new[] { download, debug.OpenOcdArguments })
                    {
                        if (!args.Contains("adapter speed " + expected) || !args.Contains("adapter serial \"A123\"") ||
                            !args.Contains("transport select swd") || !args.Any(arg => Path.GetFileName(arg) == driver + ".cfg"))

                        {
                            throw new InvalidOperationException($"Wrong SWD plan {part} / {driver}");
                        }
                    }
                    if (Stm32SwdPolicy.SupportsReset(selected) != (driver != "cmsis-dap" && !part.StartsWith("STM32H7", StringComparison.Ordinal)) ||
                        debug.OpenOcdArguments.Any(arg => arg.Contains("connect_assert_srst", StringComparison.Ordinal)) ||
                        hla && debug.OpenOcdArguments.Any(arg => arg.Contains("cortex_m vector_catch", StringComparison.Ordinal)))

                    {
                        throw new InvalidOperationException($"Wrong reset or detach plan {part} / {driver}");
                    }
                }
                enabled++;
            }
        }
        if (enabled != 2037 || blocked != 313)
        {
            throw new InvalidOperationException("Unexpected STM32 catalog size.");
        }
        Console.WriteLine($"PASS {enabled} entries x 3 drivers, download and attach plans, {blocked} blocked.");
    }
}
