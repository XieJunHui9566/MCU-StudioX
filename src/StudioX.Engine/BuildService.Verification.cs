namespace StudioX.Engine;

using System.Security.Cryptography;
using StudioX.Engine.Arduino;
using StudioX.Foundation;

/// <summary>只核对本次报告、对应后端的当前输入及实际固件，不执行烧录、调试或端口查询。</summary>
public sealed partial class BuildService
{
    public async Task RequireCurrentArtifactsAsync(string projectDirectory, ProjectManifest expected, BuildReport report,
        CancellationToken token = default)
    {
        using var lease = AcquireMaintenance(token);
        var root = Path.GetFullPath(projectDirectory);
        if (!report.Success || report.TimedOut || report.ExitCode is not (null or 0) ||
            expected != await ProjectService.ReadAsync(root, token))

        {
            throw Stale("工程配置已变化或本次构建未成功。");
        }

        // 不能仅凭某个产物存在就放行，日志、MAP 和上轮残留的镜像也可能非空。
        var reported = report.Artifacts.ToHashSet(StringComparer.OrdinalIgnoreCase);
        switch (expected.Kind)
        {
            case ProjectKind.Pack:
            case ProjectKind.CubeMx:
            case ProjectKind.Vendor:
                var (project, receipt, _) = await BuildDetailsService.CurrentReceiptAsync(root, token);
                if (project != expected || receipt.Images is not { Length: > 0 })

                {
                    throw Stale("本次构建没有匹配当前工程的镜像凭据。");
                }
                foreach (var image in receipt.Images)
                {
                    if (image == null || string.IsNullOrEmpty(image.RelativePath))

                    {
                        throw Stale("构建镜像凭据不完整。");
                    }
                    await CheckFileAsync(image.RelativePath, image.Sha256);
                    if (image.SymbolsPath != null && image.SymbolsPath != image.RelativePath)

                    {
                        await CheckFileAsync(image.SymbolsPath, image.SymbolsSha256);
                    }
                }
                if (project.Logic != null || project.PinMapping != null && !await ProjectService.IsBlankAg32RtosAsync(root, project, token))
                {
                    var logic = project.Logic != null
                        ? await new Hdl.Ag32NativeBuildService(catalog).RequireImageAsync(root, token)
                        : await new Ag32PinMappingBuildService(catalog).ValidateBuiltAsync(root, token);
                    RequireReported(logic.Path);
                }
                break;
            case ProjectKind.Arduino:
                using (ProjectBuildStorage.Acquire(root, "arduino"))
                {
                    // 构建可以首次建立依赖锁。验证必须复用那一份，防止预览例程在锁丢失时补写。
                    var lockPath = PathBoundary.Resolve(root, ArduinoDependencyLock.RelativePath);
                    if (!File.Exists(lockPath))
                    {
                        throw Stale("Arduino 构建依赖锁丢失。");
                    }
                    using var dependency = File.OpenRead(lockPath);
                    // 复用上传预览核对依赖锁及 ESP32 多镜像，预览不访问设备。
                    var firmware = await Arduino.PreviewAsync(root, token);
                    RequireReported(firmware.HexPath);
                }
                break;
            case ProjectKind.Pic:
                using (ProjectBuildStorage.Acquire(root, "pic"))
                {
                    var firmware = await Pic.PreviewAsync(root, token);
                    RequireReported(firmware.HexPath);
                    RequireReported(firmware.ElfPath);
                }
                break;
            case ProjectKind.Zephyr:
                if (report.ZephyrEvidence is not { } evidence || evidence.Source != await Zephyr.ZephyrSourceSnapshot.HashAsync(root, token))

                {
                    throw Stale("Zephyr 源码、板级配置或构建凭据已变化。");
                }
                await CheckFileAsync(".build/zephyr/zephyr.elf", evidence.ElfSha256);
                break;
            default:
                throw Stale("当前工程没有可核对的构建凭据。");
        }

        void RequireReported(string path)
        {
            if (!reported.Contains(path) || !File.Exists(path) || new FileInfo(path).Length == 0)

            {
                throw Stale("本次报告缺少有效产物：" + Path.GetFileName(path));
            }
        }

        async Task CheckFileAsync(string relative, string? sha256)
        {
            if (!relative.StartsWith(".build/", StringComparison.Ordinal) || string.IsNullOrEmpty(sha256))

            {
                throw Stale("构建镜像路径或内容签名无效。");
            }
            var path = PathBoundary.Resolve(root, relative);
            RequireReported(path);
            await using var input = File.OpenRead(path);
            if (!Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(sha256, StringComparison.OrdinalIgnoreCase))

            {
                throw Stale("产物与构建凭据不一致：" + relative);
            }
        }

        static StudioXException Stale(string message) => new("BUILD_ARTIFACT_STALE", message);
    }
}
