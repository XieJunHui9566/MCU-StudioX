namespace StudioX.Application.Mcp;

using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using StudioX.Engine;
using StudioX.Foundation;

/// <summary>每个会话最多保留一份内存预览。应用只接受该预览的标识，不接受第二份待写入内容。</summary>
internal sealed partial class Ag32InterconnectMcpTools(McpSessionContext context) : StudioXMcpToolProvider(context)
{
    private sealed record Board(Ag32PinPlanSnapshot Snapshot, string Revision);
    private sealed record Draft(string Id, Board Board, Ag32SoftIp[] Instances, Ag32InterconnectLink[] Requested,
        Ag32SoftIpPreview Preview, string Changes, Candidate[] Packages, Ag32IpPackage? Prior);
    private Draft? pending;
    private static readonly JsonSerializerOptions Output = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter<Ag32AhbAccess>() }
    };

    private static string Json(object value) => JsonSerializer.Serialize(value, Output);
    private static StudioXException Invalid(string message) => new("AG32_INTERCONNECT_INPUT", message);
    private static StudioXException Stale() => new("AG32_INTERCONNECT_STALE", "工程或预览已变化，请重新读取连连看并预览。");

    [McpServerTool(Name = "ag32_ip_catalog")]
    [Description("查询 AG32 连连看软IP核目录、示例和增量格式。指定 id 返回内置格式 3 清单、参数范围、端口、资源和专用接线默认值。只读。")]
    public async Task<string> CatalogAsync(string? id = null, CancellationToken cancellationToken = default)
    {
        await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        var catalog = Ag32BuiltInIp.Catalog();
        if (id == null)

        {
            return Json(new
            {
                packages = catalog.Select(p => new { p.Descriptor.Id, p.Descriptor.Title, p.Descriptor.Version, p.Layout!.Binding }),
                examples = new[] { "interlock", "interlock8", "handshake", "counter", "peak", "shared" },
                steps = "ag32_interconnect_read → ag32_interconnect_preview → 按需 ag32_ip_self_test → ag32_interconnect_apply → 重新读取 → ag32_ip_verify。",
                custom = "ag32_ip_create / ag32_ip_import / ag32_ip_versions 取得 packageId。预览后按包调用 ag32_ip_check，传 package_id 与 preview_id。ag32_ip_publish 可保存到工程或个人库。",
                changes = """
                    changes_json 是增量对象。example 仅用于空 IP 画布。upsert 按 name 修改，新增时给内置 id、packageId 或 cloneFrom 已挂载开放核实例名，三选一。remove 为实例名数组。
                    {"switchVersion":"包句柄"} 必须单独提交，按名称兼容迁移同核全部实例。应用时归档新旧版本。
                    parameters 按清单名填整数。专用核用 source、target、word，开放核用 inputs、outputs 端口字典。输入可接 MCU、实例.输出名、regs.字号.位号。开放包还可接 zero，外部单比特先用 sync 的 PAD。输出选 local、gpio、status.位号或 pads。windowOffset 为字节偏移，-1 自动。
                    外设需要一个 registers，未指定字时自动分配。寄存器组用 map，如 {"words":{"0":{"offset":32,"access":"RW"}},"statusOffset":16,"interrupt":-1,"interruptMask":0,"logicOnly":false}。
                    connect 按 port 新增或改 GPIO，gpio 可为 auto。新增顶层端口需 direction=INPUT/OUTPUT，可选 width、initial、registerWrite。disconnect 为端口名数组。由 IP 自动生成的端口请通过 IP 修改。
                    """,
                sample = new
                {
                    upsert = new object[] { new { name = "sync1", id = "sync", source = "PAD", target = "local" },
                    new { name = "key", id = "debounce", source = "sync1.out", target = "gpio", parameters = new { SAMPLES = 1000000 } } }
                }
            });
        }
        var package = catalog.SingleOrDefault(p => p.Descriptor.Id == id) ?? throw Invalid("没有该内置 IP，请核对目录。");
        var layout = package.Layout!;
        object? defaults = null;
        if (layout.Binding != null)
        {
            var (source, target) = Ag32InterconnectEdits.Defaults(Enum.Parse<Ag32SoftIpKind>(layout.Binding));
            defaults = new
            {
                source,
                target
            };
        }
        return Json(new
        {
            manifest = JsonSerializer.Deserialize<JsonElement>(Ag32IpLibraryService.Manifest(layout)),
            defaults
        });
    }

    [McpServerTool(Name = "ag32_interconnect_read")]
    [Description("只读 AG32 连连看已保存的逻辑与软IP核，返回 revision。可传 preview_id 查看本会话草案。view 为 design（实例、参数和连接）、links（GPIO）、ports（顶层）、pads（软 IP 封装脚）或 registers（寄存器与位域）。有 nextOffset 时用 offset 续页。")]
    public async Task<string> ReadAsync(string view = "design", int offset = 0, string? preview_id = null,
        CancellationToken cancellationToken = default)
    {
        var board = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        var draft = preview_id == null ? null : Pending(preview_id, board);
        var snapshot = board.Snapshot;
        var plan = snapshot.Interconnect!;
        var ips = draft?.Instances ?? plan.Ips;
        var preview = draft?.Preview ?? Ag32PinPlanningService.PreviewSoftIp(snapshot, plan.Links, ips);
        if (offset < 0)
        {
            throw Invalid("offset 不能为负。");
        }
        if (view == "registers")
        {
            var text = preview.Registers;
            if (offset > text.Length)
            {
                throw Invalid("offset 超出寄存器表。");
            }
            var end = Math.Min(text.Length, offset + 10000);
            return Json(new
            {
                board.Revision,
                previewId = draft?.Id,
                registers = text[offset..end],
                nextOffset = end < text.Length ? end : (int?)null
            });
        }
        // 按实例或端口分页，避免展开工程内的 Verilog、驱动模板和自检源码。
        var rows = view switch
        {
            "design" => ips.Select(Describe).ToArray(),
            "links" => preview.Links.Select(l => (object)new
            {
                port = l.Port.Name,
                l.Port.Direction,
                l.Gpio,
                l.Width,
                l.Initial,
                l.RegisterWrite,
                l.Function
            }).ToArray(),
            "ports" when draft == null => snapshot.VerilogPorts.Select(p => (object)new { p.Name, p.Direction, p.Left, p.Right }).ToArray(),
            "ports" => throw Invalid("ports 显示磁盘顶层，请省略 preview_id。草案请用 links 或 pads。"),
            "pads" => preview.Pads.Select(p => (object)new
            {
                p.Name,
                p.Direction,
                pin = snapshot.Assignments.FirstOrDefault(a => a.Function == p.Name)?.PinNumber
            }).ToArray(),
            _ => throw Invalid("view 需为 design、links、ports、pads 或 registers。")
        };
        if (offset > rows.Length)
        {
            throw Invalid("offset 超出当前视图。");
        }
        var page = rows.Skip(offset).Take(view == "design" ? 8 : 32).ToArray();
        return Json(new
        {
            board.Revision,
            previewId = draft?.Id,
            snapshot.DeviceId,
            snapshot.Clocks,
            snapshot.SourcePath,
            snapshot.VerilogSourcePath,
            snapshot.CanEdit,
            plan.CanDeclare,
            plan.NeedsIpRefresh,
            plan.UnsafePwm,
            view,
            offset,
            total = rows.Length,
            items = page,
            nextOffset = offset + page.Length < rows.Length ? offset + page.Length : (int?)null,
            summary = Summary(snapshot, preview)
        });
    }

    [McpServerTool(Name = "ag32_interconnect_preview")]
    [Description("预览 AG32 连连看软IP核增量，不写盘。expected_revision 取自 read。changes_json 如 {\"example\":\"interlock\"} 或 {\"upsert\":[{\"name\":\"guard\",\"parameters\":{\"DEAD\":8}}]}。先查 ag32_ip_catalog 获取完整格式。返回 GPIO、AHB、预算和未绑定脚摘要。新预览替换本会话旧预览。")]
    public async Task<string> PreviewAsync(string expected_revision, string changes_json, CancellationToken cancellationToken = default)
    {
        var edits = Ag32InterconnectEdits.Parse(changes_json);
        var board = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        if (board.Revision != expected_revision)
        {
            throw Stale();
        }
        var snapshot = board.Snapshot;
        var plan = snapshot.Interconnect!;
        if (!snapshot.CanEdit)
        {
            throw Invalid(string.Join("\n", snapshot.Diagnostics));
        }
        var used = new List<Candidate>();
        Ag32IpPackage Resolve(string handle)
        {
            var candidate = GetCandidate(handle);
            if (!used.Contains(candidate))
            {
                used.Add(candidate);
            }
            return candidate.Package;
        }
        var (ips, links) = edits.Edit(snapshot, Resolve);
        Ag32IpPackage? prior = null;
        if (edits.SwitchVersion != null)

        {
            prior = plan.Ips.First(ip => ip.Package?.Descriptor.Id == used.Single().Package.Descriptor.Id).Package;
        }
        else if (plan.Ips.Any(old => old.Package != null && ips.Any(ip =>
            ip.Package?.Descriptor.Id == old.Package.Descriptor.Id && ip.Package != old.Package)))

        {
            throw Invalid("同核版本替换请单独使用 switchVersion。");
        }
        var preview = Ag32PinPlanningService.PreviewSoftIp(snapshot, links, ips);
        if (edits.Disconnect.Any(name => preview.Links.Any(l => l.Port.Name == name)) ||
            edits.Connect.Any(w => preview.Links.All(l => l.Port.Name != w.Port)))

        {
            throw Invalid("该连线由软 IP 管理，请通过实例的输入、输出接线调整。");
        }
        if (!plan.NeedsIpRefresh && ips.SequenceEqual(plan.Ips) && preview.Links.SequenceEqual(plan.Links))

        {
            throw Invalid("画布没有发生变化。");
        }
        // 重开工程后仅改实例参数或克隆自定义核时没有显式句柄，仍需验证新参数组合。
        foreach (var ip in ips)
        {
            if (ip.Package is not { Layout.FormatVersion: 3 } package || ip.Settings == null ||
                used.Any(c => c.Package == package) ||
                plan.Ips.Any(old => old.Name == ip.Name && old.Package == package && old.Settings is { } settings &&
                    settings.Values.SequenceEqual(ip.Settings.Values)) ||
                Ag32BuiltInIp.Catalog().Contains(package))
            {
                continue;
            }
            used.Add(Stage(package));
        }
        var draft = new Draft(Guid.NewGuid().ToString("N"), board, ips, links, preview, Json(edits), [.. used], prior);
        var result = Json(new
        {
            previewId = draft.Id,
            board.Revision,
            applied = false,
            packages = used.Select(c => new
            {
                packageId = c.Handle,
                c.Package.Descriptor.Id,
                c.Package.Descriptor.Version,
                sha256 = c.Digest,
                needsCheck = !c.Checked(ips)
            }),
            previousVersion = prior?.Descriptor.Version,
            added = ips.Where(p => plan.Ips.All(old => old.Name != p.Name)).Select(p => p.Name),
            modified = ips.Where(p => plan.Ips.Any(old => old.Name == p.Name && old != p)).Select(p => p.Name),
            removed = plan.Ips.Where(p => ips.All(n => n.Name != p.Name)).Select(p => p.Name),
            addedLinks = preview.Links.Except(plan.Links).Select(l => new { l.Gpio, port = l.Port.Name, l.Width, l.RegisterWrite }),
            removedLinks = plan.Links.Except(preview.Links).Select(l => new { l.Gpio, port = l.Port.Name, l.Width, l.RegisterWrite }),
            summary = Summary(snapshot, preview),
            registerSummary = LimitOutput(preview.Registers, 5000),
            next = "传 preview_id 用 ag32_interconnect_read 核对草案。对 needsCheck 的包调用 ag32_ip_check 并传入 preview_id。资源为预估，未验证布线时序。"
        });
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Exchange(ref pending, draft);
        return result;
    }

    [McpServerTool(Name = "ag32_interconnect_apply")]
    [Description("按宿主文件写入权限应用本会话的连连看软IP核预览。仅接收 preview_id，校验保存状态、工程、VE 和 Verilog 版本，运行厂商转换并同步生成 C/RTL，不布线、不连接硬件。")]
    public async Task<string> ApplyAsync(string preview_id, CancellationToken cancellationToken = default)
    {
        var board = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        var draft = Pending(preview_id, board);
        var p = draft.Preview;
        var snapshot = board.Snapshot;
        if (draft.Packages.Any(c => !c.Checked(draft.Instances)))
        {
            throw Unchecked();
        }
        var archive = draft.Prior == null ? "" :
            $"从 v{draft.Prior.Descriptor.Version} 切换同核全部实例，保留接线与地址，并收录新旧两版到个人 IP 库。\n";
        await RequireApprovalAsync("ag32_interconnect_apply",
            $"应用 {snapshot.DeviceId} 连连看预览 {draft.Id}\n{draft.Changes}\n" +
            archive + string.Concat(draft.Packages.Select(c => c.Label + "\n")) +
            $"结果共 {draft.Instances.Length} 个软 IP、{p.Links.Length} 条 GPIO，预估 {p.Estimate.Lut} LUT、{p.Estimate.M9k} M9K，另有 {p.Estimate.Unknown} 个未估算。\n" +
            $"更新 {snapshot.SourcePath}、{snapshot.VerilogSourcePath}、系统 C 文件和约束。运行离线转换，不下载。",
            StudioXMcpPermission.FileWrite, cancellationToken).ConfigureAwait(false);
        if (draft.Prior != null)

        {
            await RequireApprovalAsync("ag32_interconnect_apply",
                            $"为预览 {draft.Id} 保留回退版本，收录以下两个包，已有内容不同则停止。\n" +
                            $"{draft.Prior.Descriptor.Id} v{draft.Prior.Descriptor.Version} · SHA-256 {Ag32IpVersions.Fingerprint(draft.Prior)}\n" +
                            draft.Packages.Single().Label, StudioXMcpPermission.IpLibraryWrite, cancellationToken).ConfigureAwait(false);
        }
        await RequireSavedDocumentsAsync().ConfigureAwait(false);
        using var lease = Context.BeginProjectWrite(cancellationToken);
        var checkedBoard = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        if (checkedBoard.Revision != board.Revision ||
            !ReferenceEquals(Interlocked.CompareExchange(ref pending, null, draft), draft))
        {
            throw Stale();
        }
        if (draft.Prior != null)
        {
            await Library.StoreAsync(draft.Prior, cancellationToken).ConfigureAwait(false);
            await Library.StoreAsync(draft.Packages.Single().Package, cancellationToken).ConfigureAwait(false);
            if ((await ReadBoardAsync(cancellationToken).ConfigureAwait(false)).Revision != board.Revision)
            {
                throw Stale();
            }
        }
        var result = await Services.Ag32PinPlanning.ApplyInterconnectAsync(Project, snapshot, draft.Requested,
            cancellationToken, draft.Instances, Context.Checkpoints.Capture("ag32_interconnect_apply")).ConfigureAwait(false);
        Context.AgentEditor?.InvalidateValidation();
        return Json(new
        {
            applied = true,
            path = snapshot.SourcePath,
            result.Snapshot.SourceSha256,
            result.UpdatedFiles,
            result.MovedFiles,
            verilog = snapshot.VerilogSourcePath,
            header = Ag32SystemSupport.HeaderPath,
            summary = Summary(snapshot, p),
            converterDiagnostics = LimitOutput(result.ConverterDiagnostics, 5000),
            hardwareConnected = false,
            next = "重新读取画布并核对封装脚。用 ag32_ip_verify 联合编译并检查三个布局的实际资源和时序。"
        });
    }

    [McpServerTool(Name = "ag32_ip_self_test")]
    [Description("按构建权限在隔离目录运行 AG32 连连看软IP核当前实例的 RTL 自检。name 是实例名。可用 preview_id 测试预览，否则测试已应用实例。不会应用设计、改工程仿真设置或操作硬件。")]
    public async Task<string> SelfTestAsync(string name, string? preview_id = null, CancellationToken cancellationToken = default)
    {
        var board = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        var draft = preview_id == null ? null : Pending(preview_id, board);
        var ips = draft?.Instances ?? board.Snapshot.Interconnect!.Ips;
        var ip = ips.SingleOrDefault(p => p.Name == name) ?? throw Invalid("找不到该实例。");
        await RequireApprovalAsync("ag32_ip_self_test", $"在隔离目录中仿真 {ip.Name} · {ip.Definition.Descriptor.Id} " +
            $"{ip.Definition.Descriptor.Version} 的自检。不会改写工程或连接硬件。", StudioXMcpPermission.Build, cancellationToken)
            .ConfigureAwait(false);
        var current = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        if (current.Revision != board.Revision || draft != null && !ReferenceEquals(draft, Volatile.Read(ref pending)))
        {
            throw Stale();
        }
        var wave = await Services.Ag32PinPlanning.SelfTestAsync(Project, ip, ips, cancellationToken).ConfigureAwait(false);
        return Json(new
        {
            passed = true,
            name,
            previewId = preview_id,
            board.Revision,
            wave.NanosecondsPerTick,
            wave.EndTick,
            signals = wave.Signals.Take(64).Select(s => new { s.Name, s.Width }),
            scope = "RTL 单核自检，未验证整机时序或实板。"
        });
    }

    private Draft Pending(string id, Board board) =>
        Volatile.Read(ref pending) is { } draft && draft.Id == id && draft.Board.Revision == board.Revision ? draft : throw Stale();

    private async Task<Board> ReadBoardAsync(CancellationToken token)
    {
        var manifest = await RequireWorkspaceProjectAsync(token).ConfigureAwait(false);
        if (manifest.Logic == null || manifest.PinMapping == null)
        {
            throw Invalid("连连看需要 AG32 自定义逻辑工程。");
        }
        await RequireSavedDocumentsAsync().ConfigureAwait(false);
        var snapshot = await Services.Ag32PinPlanning.ReadAsync(Project, token).ConfigureAwait(false);
        if (snapshot.Interconnect == null)
        {
            throw Invalid("无法读取连连看。" + string.Join("\n", snapshot.Diagnostics));
        }
        await using var stream = File.OpenRead(PathBoundary.Resolve(Project, ".studiox/project.json"));
        var hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
        var identity = Json(new
        {
            project = Convert.ToHexString(hash),
            snapshot.SourceSha256,
            snapshot.VerilogSignature,
            snapshot.SourcePath,
            snapshot.VerilogSourcePath,
            snapshot.DeviceId,
            snapshot.TargetDevice
        });
        return new(snapshot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
    }

    private static object Summary(Ag32PinPlanSnapshot snapshot, Ag32SoftIpPreview p)
    {
        var unbound = p.Pads.Where(port => !snapshot.Assignments.Any(a => a.Function == port.Name)).Select(port => port.Name).ToArray();
        return new
        {
            p.Estimate,
            lutBudget = Ag32IpEstimate.LutBudget,
            m9kBudget = Ag32IpEstimate.M9kBudget,
            gpioLinks = p.Links.Length,
            padCount = p.Pads.Length,
            unboundCount = unbound.Length,
            unbound = unbound.Take(32)
        };
    }

    private static object Describe(Ag32SoftIp ip)
    {
        var layout = ip.Definition.Layout;
        var settings = ip.Settings;
        if (layout == null)
        {
            return new
            {
                ip.Name,
                ip.Definition.Descriptor.Id,
                ip.Source,
                ip.Target,
                ip.Parameter,
                ip.Word
            };
        }
        var parameters = layout.Parameters.Index().ToDictionary(x => x.Item.Name,
            x => settings == null ? Ag32BuiltInIp.Value(ip, x.Item.Name) : settings.Values[x.Index]);
        if (settings != null)

        {
            return new
            {
                ip.Name,
                layout.Id,
                layout.Version,
                parameters,
                inputs = layout.Inputs.Index().ToDictionary(x => x.Item.Name, x => settings.Sources[x.Index]),
                outputs = layout.Outputs.Index().ToDictionary(x => x.Item.Name, x => settings.Targets[x.Index]),
                outputWidths = layout.Outputs.ToDictionary(p => p.Name, p => layout.Width(p.Width, settings)),
                settings.Words,
                settings.WindowOffset,
                settings.Locked
            };
        }
        var map = ip.Map ?? new Ag32AhbMap();
        return new
        {
            ip.Name,
            layout.Id,
            layout.Version,
            parameters,
            ip.Source,
            ip.Target,
            signals = ip.Kind == Ag32SoftIpKind.Registers ? null : ip.Signals(),
            word = ip.OwnsWord ? ip.Word : (int?)null,
            map = ip.Kind != Ag32SoftIpKind.Registers ? null :
                new
                {
                    words = Enumerable.Range(0, ip.Parameter).ToDictionary(index => index, index => map[index]),
                    map.StatusOffset,
                    map.Interrupt,
                    map.InterruptMask,
                    ip.LogicOnly
                }
        };
    }
}
