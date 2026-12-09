namespace StudioX.Engine;

using StudioX.Foundation;
using StudioX.Packages;

public sealed partial class ProjectService
{
    public Task<ProjectManifest> CreateFromAg32ConfigurationAsync(InstalledPack pack, string templateId, string name,
        string destination, Ag32ConfigurationFile configuration, ToolsetCatalog tools,
        CancellationToken token = default, bool enableAg32Logic = false)
    {
        var profile = configuration.RequireDeviceProfile();
        var plan = Plan(pack, profile.DeviceId, templateId, name, enableAg32Logic);
        if (plan.Project.Kind != ProjectKind.Pack || plan.Project.PinMapping?.TargetDevice != profile.TargetDevice)

        {
            throw new StudioXException("AG32_CONFIG_PROJECT", "所选器件包或模板不支持此 AG32 外设配置。");
        }

        // 在发布目录前执行与引脚分配相同的校验、转换和生成，失败继续使用工程创建的暂存清理流程。
        return CreateCoreAsync(pack, profile.DeviceId, templateId, name, destination, token, enableAg32Logic,
            async (staging, cancellationToken) =>
            {
                var pinPlan = new Ag32PinPlanService(tools);
                var snapshot = await pinPlan.ReadAsync(staging, cancellationToken);
                var values = configuration.PlanFor(snapshot, includeVerilog: false);
                var result = await pinPlan.ApplyAsync(staging, snapshot, values.Pins, values.Clocks, values.Analog,
                    values.Uarts, values.Buses, values.Timers, values.System, cancellationToken);
                var saved = Ag32ConfigurationFile.Capture(name, result.Snapshot, Ag32PinPlanValues.FromSnapshot(result.Snapshot));
                var fileName = Ag32ConfigurationFile.FileName(name, profile.DeviceId);
                await saved.WriteAsync(PathBoundary.Resolve(staging, fileName), cancellationToken);
            });
    }
}
