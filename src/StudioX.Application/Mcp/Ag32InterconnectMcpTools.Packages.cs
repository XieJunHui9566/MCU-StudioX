namespace StudioX.Application.Mcp;

using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using StudioX.Engine;
using StudioX.Foundation;

internal sealed partial class Ag32InterconnectMcpTools
{
    // 包句柄只引用导入时的内容。后续检查、版本保存与挂载不再打开原目录。
    private sealed class Candidate(Ag32IpPackage package, string digest)
    {
        public string Handle { get; } = Guid.NewGuid().ToString("N");
        public Ag32IpPackage Package { get; } = package;
        public string Digest { get; } = digest;
        public string Label => $"{Package.Descriptor.Id} v{Package.Descriptor.Version} · SHA-256 {Digest}";
        private readonly HashSet<string> profiles = [];

        private IEnumerable<string> Configurations(Ag32SoftIp[] design)
        {
            yield return string.Join(",", Package.Layout!.Defaults().Values);
            foreach (var ip in design)

            {
                if (ip.Package == Package && ip.Settings != null)
                {
                    yield return string.Join(",", ip.Settings.Values);
                }
            }
        }
        public bool Checked(Ag32SoftIp[] design)
        {
            lock (profiles)
            {
                return Configurations(design).All(profiles.Contains);
            }
        }
        public void Record(Ag32SoftIp[] design)
        {
            lock (profiles)
            {
                profiles.UnionWith(Configurations(design));
            }
        }
    }

    private readonly Dictionary<string, Candidate> candidates = new(StringComparer.Ordinal);
    private Ag32IpLibraryService Library => Services.Ag32PinPlanning.IpLibrary ?? throw Invalid("当前宿主未提供个人 IP 库。");

    private Candidate GetCandidate(string handle)
    {
        lock (candidates)

        {
            return !string.IsNullOrWhiteSpace(handle) && candidates.TryGetValue(handle, out var item) ?
                            item : throw Invalid("软 IP 包句柄不属于当前会话，请重新导入、制作或按版本读取。");
        }
    }

    private Candidate Stage(Ag32IpPackage package)
    {
        var digest = Ag32IpVersions.Fingerprint(package);
        Candidate candidate;
        lock (candidates)
        {
            candidate = candidates.Values.FirstOrDefault(c => c.Digest == digest) ?? new(package, digest);
            if (candidates.Count >= 32 && !candidates.ContainsKey(candidate.Handle))

            {
                throw Invalid("本会话已暂存 32 个不同的包，请开启新的会话。");
            }
            candidates[candidate.Handle] = candidate;
        }
        return candidate;
    }

    private string Remember(Ag32IpPackage package)
    {
        var candidate = Stage(package);
        var layout = package.Layout!;
        return Json(new
        {
            packageId = candidate.Handle,
            layout.Id,
            layout.Version,
            sha256 = candidate.Digest,
            checkedDefaults = candidate.Checked([]),
            manifest = JsonSerializer.Deserialize<JsonElement>(Ag32IpLibraryService.Manifest(layout)),
            next = "将 packageId 放入 upsert 的新实例，或用 switchVersion 单独预览全体同核实例的版本切换。对预览调用 ag32_ip_check，再申请应用。"
        });
    }

    [McpServerTool(Name = "ag32_ip_create")]
    [Description("在内存制作自定义IP核，不写文件。template 为 ag32_ip_catalog 中无 binding 的开放包 id 或 register_bank，parameters_json 是按名称覆盖的整数对象。register_bank 使用 WIDTH、RW、WO、RO，默认 8、1、0、1。也可用 template=revision 和 source_package_id 为现有包派生新版本，保留 id 和源码，只更改版本号及标题。返回 packageId。")]
    public async Task<string> CreatePackageAsync(string template, string id, string title, string version,
        string parameters_json = "{}", string? source_package_id = null, CancellationToken cancellationToken = default)
    {
        await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(title) ||
            string.IsNullOrWhiteSpace(parameters_json) || parameters_json.Length > 4096)

        {
            throw Invalid("需要包标识、显示名、版本和不超过 4096 字符的参数对象。");
        }
        Dictionary<string, int> values;
        try
        {
            values = JsonSerializer.Deserialize<Dictionary<string, int>>(parameters_json,
                new JsonSerializerOptions { AllowDuplicateProperties = false }) ?? throw Invalid("模板参数不能为空。");
        }
        catch (JsonException ex)
        {
            throw Invalid("模板参数须为不重复的整数键值对。" + ex.Message);
        }
        if (template == "revision")
        {
            if (source_package_id == null || values.Count != 0)
            {
                throw Invalid("派生版本需提供 source_package_id，不能改写参数。");
            }
            var source = GetCandidate(source_package_id).Package;
            if (id != source.Descriptor.Id)
            {
                throw Invalid("派生版本须沿用原包标识。");
            }
            return Remember(Ag32IpAuthoring.Revise(source, title, version));
        }
        if (source_package_id != null)
        {
            throw Invalid("仅派生新版本时使用 source_package_id。");
        }
        int Get(string name, int fallback) => values.Remove(name, out var value) ? value : fallback;
        var bank = template == "register_bank";
        var defaults = bank ? [Get("WIDTH", 8), Get("RW", 1), Get("WO", 0), Get("RO", 1)] :
            (Ag32IpLibraryService.Templates().SingleOrDefault(p => p.Id == template) ?? throw Invalid("请选择开放包模板或 register_bank。"))
                .Parameters.Select(p => Get(p.Name, p.DefaultValue)).ToArray();
        if (values.Count != 0)
        {
            throw Invalid("未知模板参数 " + values.Keys.First());
        }
        return Remember(Ag32IpLibraryService.Create(bank ? null : template, id, title, version, defaults));
    }

    [McpServerTool(Name = "ag32_ip_import")]
    [Description("静态导入自定义IP核格式 3 开放包。directory 是工程内包目录相对路径；从已授权 external_project_open 目录读取时传 root_id，目录本身为包时 directory 填 .。固定读取 ip.json、core.v、tb.v 和可选 driver.h.in，返回本会话 packageId。不执行、不保存。")]
    public async Task<string> ImportPackageAsync(string directory, string? root_id = null, CancellationToken cancellationToken = default)
    {
        await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        await RequireSavedDocumentsAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw Invalid("请指定包目录。");
        }
        var relative = McpWorkspacePathPolicy.NormalizeRelativePath(directory);
        string folder;
        if (root_id != null)
        {
            var root = await RequireExternalRootAsync(root_id, cancellationToken).ConfigureAwait(false);
            folder = ExternalProjectPathPolicy.ResolveExternalPath(root, relative, allowRoot: true);
        }
        else if (relative.Length == 0)
        {
            folder = Project;
        }
        else
        {
            RequireWorkspaceSourceDirectory(relative);
            folder = PathBoundary.Resolve(Project, relative);
        }
        var manifest = PathBoundary.Resolve(folder, "ip.json");
        var package = await Ag32PinPlanningService.ImportSoftIpAsync(manifest, cancellationToken).ConfigureAwait(false);
        if (root_id != null)
        {
            Context.ExternalProjects.RequireCurrent(root_id);
        }
        return Remember(package);
    }

    [McpServerTool(Name = "ag32_ip_versions")]
    [Description("自定义IP核版本管理。无参数分页列出个人库，id 可筛选，offset 续页。传 id 和 version 校验并暂存精确版本。或单独传 instance 提取当前工程已挂载的开放包。返回 packageId 后可用 switchVersion 升级或回退。")]
    public async Task<string> VersionsAsync(string? id = null, string? version = null, string? instance = null,
        int offset = 0, CancellationToken cancellationToken = default)
    {
        if (instance != null)
        {
            if (id != null || version != null || offset != 0)
            {
                throw Invalid("提取工程包时只传 instance。");
            }
            var board = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
            var ip = board.Snapshot.Interconnect!.Ips.SingleOrDefault(p => p.Name == instance);
            return Remember(ip?.Package ?? throw Invalid("该实例没有已挂载的开放包。"));
        }
        await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        if (offset < 0 || version != null && (string.IsNullOrWhiteSpace(id) || offset != 0))

        {
            throw Invalid("请用 id 和 version 读取精确版本，或用非负 offset 分页。");
        }
        if (id != null)
        {
            Ag32IpAuthoring.CheckIdentity(id, version ?? "0.0.0");
        }
        await RequireApprovalAsync("ag32_ip_versions", version == null ? "读取 StudioX 个人软 IP 库的标识和版本列表。" :
            $"校验并读取个人软 IP 库的 {id} v{version}，不修改工程。", StudioXMcpPermission.IpLibraryRead, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            if (version != null)
            {
                return Remember(await Library.ReadAsync(id!, version, cancellationToken).ConfigureAwait(false));
            }
            var page = Library.List().Where(p => id == null || p.Id == id).Skip(offset).Take(33).ToArray();
            return Json(new
            {
                items = page.Take(32).Select(p => new { p.Id, p.Version }),
                nextOffset = page.Length > 32 ? offset + 32 : (int?)null
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Invalid("无法读取个人库版本。" + ex.Message);
        }
    }

    [McpServerTool(Name = "ag32_ip_check")]
    [Description("按构建权限隔离自检本会话的自定义IP核包，覆盖默认值和边界。传 preview_id 时同时验证该草案实际使用的参数组合，之后可用 ag32_interconnect_apply。不会写入工程或个人库。")]
    public async Task<string> CheckPackageAsync(string package_id, string? preview_id = null, CancellationToken cancellationToken = default)
    {
        var candidate = GetCandidate(package_id);
        var board = await ReadBoardAsync(cancellationToken).ConfigureAwait(false);
        var draft = preview_id == null ? null : Pending(preview_id, board);
        var design = draft?.Instances ?? board.Snapshot.Interconnect!.Ips;
        if (draft != null && !design.Any(ip => ip.Package == candidate.Package))

        {
            throw Invalid("指定的包未出现在这份预览中。");
        }
        await RequireApprovalAsync("ag32_ip_check", $"隔离运行 {candidate.Label} 的参数边界及实例自检。",
            StudioXMcpPermission.Build, cancellationToken).ConfigureAwait(false);
        if ((await ReadBoardAsync(cancellationToken).ConfigureAwait(false)).Revision != board.Revision ||
            draft != null && !ReferenceEquals(draft, Volatile.Read(ref pending)))
        {
            throw Stale();
        }
        using var operation = Context.Operations.Start("ag32_ip_check", TimeSpan.FromMinutes(10), cancellationToken);
        try
        {
            var count = await Services.Ag32PinPlanning.CheckPackageAsync(Project, candidate.Package, operation.Progress,
                operation.Token, design).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            candidate.Record(design);
            operation.Complete(true, 0, null, false);
            return Json(new
            {
                packageId = package_id,
                previewId = preview_id,
                passed = true,
                configurations = count,
                sha256 = candidate.Digest,
                scope = "仅核与驱动接口自检，整机需要应用后联合编译。"
            });
        }
        catch (OperationCanceledException ex) when (operation.Token.IsCancellationRequested)
        {
            var error = operation.Interrupted(ex);
            if (ReferenceEquals(error, ex))
            {
                throw;
            }
            throw error;
        }
    }

    [McpServerTool(Name = "ag32_ip_publish")]
    [Description("按文件写入权限保存自定义IP核。target=library 将通过 ag32_ip_check 的包收录到个人库。target=project 需提供工程内已有可写目录 parent，在其中新建以包 id 命名的源码目录。均不覆盖旧内容、不挂载、不上传。")]
    public async Task<string> PublishPackageAsync(string package_id, string target, string? parent = null,
        CancellationToken cancellationToken = default)
    {
        var candidate = GetCandidate(package_id);
        await RequireWorkspaceProjectAsync(cancellationToken).ConfigureAwait(false);
        await RequireSavedDocumentsAsync().ConfigureAwait(false);
        if (target is not ("library" or "project") || (target == "project") != (parent != null))

        {
            throw Invalid("请选择 library，或选择 project 并提供 parent 目录。");
        }
        if (target == "library" && !candidate.Checked([]))
        {
            throw Unchecked();
        }
        string Folder()
        {
            RequireWorkspaceWritableSourceDirectory(parent!);
            RequireWorkspaceWritableSourceDirectory($"{parent}/{candidate.Package.Descriptor.Id}");
            var path = PathBoundary.Resolve(Project, parent!);
            if (!Directory.Exists(path))
            {
                throw Invalid("请先创建导出父目录。");
            }
            return path;
        }
        var destination = parent == null ? "个人 IP 库" : Path.Combine(Folder(), candidate.Package.Descriptor.Id);
        await RequireApprovalAsync("ag32_ip_publish", $"将 {candidate.Label} 保存到 {destination}。不会替换现有文件。",
            parent == null ? StudioXMcpPermission.IpLibraryWrite : StudioXMcpPermission.FileWrite, cancellationToken).ConfigureAwait(false);
        await RequireSavedDocumentsAsync().ConfigureAwait(false);
        if (parent == null)
        {
            await Library.StoreAsync(candidate.Package, cancellationToken).ConfigureAwait(false);
            return Json(new
            {
                stored = true,
                packageId = package_id,
                sha256 = candidate.Digest
            });
        }
        var file = await Ag32IpLibraryService.ExportAsync(candidate.Package, Folder(), cancellationToken).ConfigureAwait(false);
        return Json(new
        {
            created = true,
            path = Path.GetRelativePath(Project, Path.GetDirectoryName(file)!).Replace('\\', '/'),
            packageId = package_id,
            sha256 = candidate.Digest
        });
    }

    private static StudioXException Unchecked() => new("AG32_IP_UNCHECKED",
        "请先用 ag32_ip_check 对应的 package_id 自检。已有预览时同时传 preview_id 以覆盖实际参数。");
}
