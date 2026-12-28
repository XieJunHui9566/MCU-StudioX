namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;

/// <summary>只解释已保存的 VE。未加载厂商复用目录，不能从缺失映射推断 GPIO 空闲。</summary>
public sealed record Ag32SavedHardware(string SourceSha256, Ag32PinClockSettings Clocks,
    Ag32PinAssignment[] Assignments, int DiagnosticCount, Ag32InterconnectPlan? Interconnect,
    Ag32IpEstimate? Estimate, string? InterconnectError, string? GeneratedLogicState)
{
    public static async Task<Ag32SavedHardware> ReadAsync(string root, ProjectManifest project, CancellationToken token)
    {
        if (project.PinMapping is not { PinMapFile: "logic/pins.ve" } settings ||
            Ag32DeviceCatalog.Find(project.DeviceId) is not { CanMap: true } profile || profile.TargetDevice != settings.TargetDevice)
        {
            throw new StudioXException("AG32_PIN_PLAN_DEVICE", "引脚配置与工程器件不一致。");
        }
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, settings.PinMapFile),
            256 * 1024, "AG32_PIN_PLAN_SOURCE", token).ConfigureAwait(false);
        var document = new Ag32PinPlanDocument(bytes, project.Logic != null);
        var snapshot = new Ag32SavedHardware(Convert.ToHexString(SHA256.HashData(bytes)), document.Clocks,
            document.Assignments, document.Diagnostics.Count, null, null, null, null);
        if (project.Logic == null)
        {
            return snapshot;
        }
        // 只解析受管连线、直接 GPIO 和软 IP。别名复用校验、顶层端口求值仍由完整规划服务承担。
        try
        {
            var plan = Ag32Interconnect.Inspect(bytes, []);
            snapshot = snapshot with
            {
                Interconnect = plan,
                Estimate = Ag32IpSummary.Estimate(plan.Ips, out _)
            };
        }
        catch (StudioXException error)
        {
            return snapshot with
            {
                InterconnectError = error.Code
            };
        }
        if (snapshot.Interconnect.Ips.Length == 0)
        {
            return snapshot;
        }
        token.ThrowIfCancellationRequested();
        try
        {
            var path = PathBoundary.Resolve(root, "logic/user_logic.v");
            if (!File.Exists(path))
            {
                return snapshot with
                {
                    GeneratedLogicState = "missing"
                };
            }
            var top = await BoundedFile.ReadAllBytesAsync(path, 2 * 1024 * 1024, "AG32_LOGIC_SIZE", token).ConfigureAwait(false);
            Ag32SoftIpGenerator.Strip(Encoding.UTF8.GetString(top), snapshot.Interconnect.Ips, out var refresh, out var unsafePwm);
            return snapshot with
            {
                GeneratedLogicState = refresh || unsafePwm ? "stale" : "matched"
            };
        }
        catch (Exception error) when (error is StudioXException or IOException or UnauthorizedAccessException)
        {
            return snapshot with
            {
                GeneratedLogicState = "unverified"
            };
        }
    }
}
