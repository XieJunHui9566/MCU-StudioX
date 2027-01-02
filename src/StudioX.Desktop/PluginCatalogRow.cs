namespace StudioX.Desktop;

using StudioX.Application.Plugins;

/// <summary>把已校验目录信息转换为可显示状态，不持有插件程序集。</summary>
internal sealed class PluginCatalogRow(PluginCatalogEntry entry, bool busy, bool settings = false, bool debug = false, bool running = false, bool panels = false)
{
    public PluginCatalogEntry Entry { get; } = entry;
    public string DisplayName => Entry.DisplayName;
    public string VersionText => Entry.DisplayVersion is [>= '0' and <= '9', ..] ? "v" + Entry.DisplayVersion : Entry.DisplayVersion;
    public string ApiText => Entry.Manifest is { } manifest ? $"API {manifest.ApiVersion}" : "API 未知";
    public string IdentityText => $"{Entry.Id}  ·  {Entry.DisplayVersion}  ·  {ApiText}";
    public string SourceLabel => Entry.IsBundled ? "内置" : "用户安装";
    public string GroupTitle => Entry.IsBundled ? "内置" : "已安装";
    public string ScopeLabel => Entry.Manifest?.Scope switch { "application" => "应用级", "project" => "工程级", _ => "未知" };
    public string CapabilityNames => Entry.Capabilities.Length > 0 ? string.Join("、", Entry.Capabilities.Select(CapabilityName)) : "未知";
    public string CapabilityText => "声明能力：" + CapabilityNames;
    public IEnumerable<string> CapabilityLabels => Entry.Capabilities.Select(CapabilityName);
    public string HostToolsText => Entry.Manifest?.HostTools is { Length: > 0 } tools ? string.Join("、", tools)
        : Entry.Manifest is null ? "未知" : "未声明";
    public string Description => Entry.Manifest is null ? "无法读取插件清单，请查看诊断。"
        : string.IsNullOrWhiteSpace(Entry.Manifest.Description) ? $"提供{CapabilityNames}功能。" : Entry.Manifest.Description.Trim();
    public string Summary
    {
        get
        {
            var text = Description;
            int end = text.IndexOfAny(['。', '！', '？', '\r', '\n']);
            return end < 0 ? text : text[..(end + 1)].TrimEnd();
        }
    }

    // 启用仅表示授权。宿主建立会话后才能把插件标为运行中并打开其页面。
    public bool HasDiagnostic => Entry.Manifest is null || !string.IsNullOrWhiteSpace(Entry.Diagnostic);
    public bool IsRunning => running && Entry.Enabled && !HasDiagnostic;
    public bool CanOpen => !busy && IsRunning && (Entry.Manifest?.Activity is not null || panels);
    public string StatusLabel => HasDiagnostic ? "异常" : IsRunning ? "运行中" : Entry.Enabled ? "已启用" : "已停用";
    public string StateText => Entry.Diagnostic ?? $"{StatusLabel} · {ScopeLabel}";
    public string ToggleText => Entry.Enabled ? "停用" : "启用并允许运行";
    public bool CanToggle => !busy && (Entry.Enabled || Entry.CanEnable);
    public bool CanUninstall => !busy && !Entry.IsBundled;
    public bool HasSettings => Entry.Capabilities.Contains("settings");
    public bool HasDebug => Entry.Capabilities.Contains("debugAdapters");
    public bool CanSettings => !busy && settings;
    public bool CanDebug => !busy && debug;
    public string OriginText => Entry.IsBundled ? "来源：IDE 内置" : "来源：用户安装";
    internal static string CapabilityName(string capability) => capability switch
    {
        "commands" => "命令",
        "panels" => "面板",
        "agentTools" => "Agent 工具",
        "settings" => "设置",
        "events" => "工程/文档事件",
        "languages" => "语言补全",
        "debugAdapters" => "调试快照",
        "decode" => "数据解码",
        "panelWindows" => "独立窗口",
        "programmerCalculator" => "程序员计算器",
        "calculatorRealtime" => "实时计算",
        "mcuConfigurationPreview" => "器件配置预览",
        "projectMatching" => "工程匹配",
        "projectClockV1" => "工程时钟管理",
        "mcuClockDiagramV1" => "时钟图",
        "mcuCodeGenerationV1" => "代码生成",
        "mcuConfigurationSaveV1" => "器件配置保存",
        "mcuClockFieldsV1" => "时钟参数",
        "mcuPinActionsV1" => "引脚操作",
        _ => capability
    };
}
