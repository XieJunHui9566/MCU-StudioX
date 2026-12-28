namespace StudioX.Engine;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using StudioX.Engine.Debugging;
using StudioX.Foundation;
using StudioX.Packages;

/// <summary>OpenOCD 单次下载会话；用户明确启动后才接触硬件。</summary>
public sealed partial class OpenOcdService(ToolsetCatalog catalog)
{
    private const long MaximumImageBytes = 64 * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1, 1);
    /// <summary>选型、工程、自动化共用。器件包显式提供的配置优先，空探针列表不由 IDE 补开。</summary>
    public static DownloadConfiguration? ResolvePackConfiguration(string packId, DeviceDefinition device)
    {
        if (device.OpenOcd is not { } definition)
        {
            return DapTargetCatalog.Find(packId, device);
        }
        if (definition.Probes.Count == 0)
        {
            return null;
        }
        definition = definition with
        {
            Probes = definition.Probes.Select(p => p.Id == "cmsis-dap" ? p with { DisplayName = "DAP-Link (CMSIS-DAP)" } : p).ToArray()
        };
        var first = definition.Probes[0];
        return Ag32ProbeConfiguration.Normalize(new(device, definition, new(first.Id, first.DefaultSpeedKhz)));
    }

    public static string UnavailableMessage(ProjectManifest project) => project.Kind == ProjectKind.CubeMx
        ? Stm32DownloadCatalog.FindProfile(project.DeviceId) is null
            ? CubeMxIdentity.DescribeTarget(project.DeviceId)
            : $"无法确认当前 .ioc 与导入的 {project.DeviceId} 一致，已暂停下载和调试。请在「文件」中重新导入 CubeMX 工程。"
        : $"{project.DeviceId}（{project.PackId} {project.PackVersion}）缺少匹配的 Flash 驱动或芯片身份校验配置，未连接烧录器。可编译后使用厂商工具下载。";

    public async Task<DownloadConfiguration?> ConfigurationAsync(string projectDirectory, CancellationToken token = default)
    {
        var project = await ProjectService.ReadAsync(projectDirectory, token);
        return await ConfigurationAsync(projectDirectory, project, token);
    }

    private static async Task<DownloadConfiguration?> ConfigurationAsync(string projectDirectory, ProjectManifest project, CancellationToken token)
    {
        if (project.Kind is ProjectKind.Zephyr or ProjectKind.MicroPython or ProjectKind.Arduino or ProjectKind.Pic)
        {
            return null;
        }
        DownloadConfiguration configuration;
        if (project.Kind == ProjectKind.CubeMx)
        {
            var imported = Stm32DownloadCatalog.Find(project);
            if (imported is null)
            {
                return null;
            }
            try
            {
                await CubeMxImportService.EnsureCurrentAsync(projectDirectory, project, token);
            }
            catch (Exception error) when (error is StudioXException or IOException or UnauthorizedAccessException)
            {
                // 外部工具可能正在替换 .ioc。仍允许打开、编辑和重新导入，健康检查显示具体诊断。
                return null;
            }
            configuration = imported;
        }
        else
        {
            var pack = await JsonStore.ReadAsync<PackManifest>(PathBoundary.Resolve(projectDirectory, "device/manifest.json"), token);
            if (pack.Id != project.PackId || pack.Version != project.PackVersion ||
                pack.Devices.SingleOrDefault(d => d.Id == project.DeviceId) is not { } packDevice)
            {
                throw new StudioXException("DOWNLOAD_DEVICE", $"工程锁定的 {project.PackId} {project.PackVersion} / {project.DeviceId} 与器件清单不一致。");
            }
            if (ResolvePackConfiguration(pack.Id, packDevice) is not { } resolved)
            {
                return null;
            }
            configuration = resolved;
        }
        var device = configuration.Device;
        var definition = configuration.OpenOcd;
        if (device.ToolsetId != project.ToolsetId || device.ToolsetVersion != project.ToolsetVersion || device.CompilerId != project.CompilerId)
        {
            throw new StudioXException("DOWNLOAD_TOOLSET", "工程与器件的下载开发环境组件不一致。");
        }
        var settings = PathBoundary.Resolve(projectDirectory, ".studiox/download.json");
        var options = File.Exists(settings) ? await JsonStore.ReadAsync<DownloadOptions>(settings, token) : configuration.Options;
        options = Ag32ProbeConfiguration.NormalizeOptions(device, options);
        Validate(definition, options);
        return configuration with
        {
            Options = options
        };
    }

    public async Task SaveOptionsAsync(string projectDirectory, DownloadOptions options, CancellationToken token = default)
    {
        var project = await ProjectService.ReadAsync(projectDirectory, token);
        if (project.Kind == ProjectKind.Zephyr)
        {
            throw ZephyrProjectService.RuntimeUnavailable();
        }
        var configuration = await ConfigurationAsync(projectDirectory, project, token) ?? throw Unsupported(project);
        options = Ag32ProbeConfiguration.NormalizeOptions(configuration.Device, options);
        Validate(configuration.OpenOcd, options);
        await JsonStore.WriteAsync(PathBoundary.Resolve(projectDirectory, ".studiox/download.json"), options, token);
    }

    /// <summary>只准备并验证当前构建快照，不启动 OpenOCD、不访问烧录器。</summary>
    public Task<DownloadPreparation> PrepareAsync(string projectDirectory, DownloadOptions options, CancellationToken token = default)
        => Task.Run(() => PrepareCoreAsync(projectDirectory, options, token), token);

    /// <summary>只读检查当前构建产物；不创建下载快照，也不访问烧录器。</summary>
    public async Task<DownloadPreview> PreviewAsync(string projectDirectory, DownloadOptions options, CancellationToken token = default)
    {
        var validated = await ValidateImageAsync(projectDirectory, options, token);
        options = Ag32ProbeConfiguration.NormalizeOptions(validated.Configuration.Device, options);
        return new(validated.Configuration, options, validated.SourceImage, validated.Format,
            validated.Sha256, validated.Bytes.LongLength)
        {
            Images = validated.Images
        };
    }

    private sealed record ValidatedImage(DownloadConfiguration Configuration, ResolvedToolset Tools,
        string SourceImage, string Format, string Sha256, byte[] Bytes, ulong ImageByteCount,
        IReadOnlyList<DownloadImagePreview> Images, byte[]? MappingBytes);

    private async Task<ValidatedImage> ValidateImageAsync(string projectDirectory, DownloadOptions options, CancellationToken token)
    {
        var root = Path.GetFullPath(projectDirectory);
        var project = await ProjectService.ReadAsync(root, token);
        if (project.Kind is ProjectKind.Zephyr or ProjectKind.MicroPython or ProjectKind.Arduino)
        {
            throw ZephyrProjectService.RuntimeUnavailable();
        }
        var configuration = await ConfigurationAsync(root, project, token) ?? throw Unsupported(project);
        options = Ag32ProbeConfiguration.NormalizeOptions(configuration.Device, options);
        Validate(configuration.OpenOcd, options);
        var device = configuration.Device;
        var tools = await catalog.ResolveAsync(device.ToolsetId, device.ToolsetVersion, device.CompilerId, token);
        var expected = new ToolchainLock(1, device.ToolsetId, device.ToolsetVersion, tools.Fingerprint);
        var lockPath = PathBoundary.Resolve(root, ".studiox/toolchain.lock.json");
        var receiptPath = PathBoundary.Resolve(root, BuildReceipt.RelativePath);
        if (!File.Exists(lockPath) || await JsonStore.ReadAsync<ToolchainLock>(lockPath, token) != expected || !File.Exists(receiptPath))
        {
            throw new StudioXException("DOWNLOAD_BUILD", "请先使用当前开发环境组件成功编译工程。");
        }
        var receipt = await JsonStore.ReadAsync<BuildReceipt>(receiptPath, token);
        if (receipt.Project != project || receipt.ToolFingerprint != tools.Fingerprint || receipt.Images.Length == 0 ||
            receipt.SourceStamp is null ||
            receipt.SourceStamp != await DebugSourceStamp.ComputeAsync(root, token))
        {
            throw new StudioXException("DOWNLOAD_BUILD", "源码或工程配置已变化，请重新编译后下载。");
        }
        if (receipt.Images.Length != 1)
        {
            throw new StudioXException("DOWNLOAD_TARGET", "工程包含多个可执行固件目标，无法自动确定下载对象；请保留一个应用固件目标后重试。");
        }
        if (project.Kind == ProjectKind.CubeMx)
        {
            await CubeMxImportService.EnsureCurrentAsync(root, project, token);
        }
        var source = receipt.Images[0];
        var sourceImage = PathBoundary.Resolve(root, source.RelativePath);
        if (!File.Exists(sourceImage) || new FileInfo(sourceImage).Length > MaximumImageBytes)
        {
            throw new StudioXException("DOWNLOAD_IMAGE", "固件不存在或超过 64 MiB，请重新编译。");
        }
        var bytes = await File.ReadAllBytesAsync(sourceImage, token);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), source.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioXException("DOWNLOAD_CHANGED", "编译后的固件已被替换或修改，请重新编译后下载。");
        }
        var imageByteCount = FirmwareImage.Validate(bytes, source.Format, device, out var dualBank);
        if (project.Kind == ProjectKind.CubeMx)
        {
            configuration = CubeMxDeviceCatalog.BindImage(configuration, dualBank);
        }
        if (project.PinMapping is null && project.Logic is null && Ag32DeviceCatalog.Find(device.Id) is { } profile)
        {
            _ = Ag32PinMappingTargetScript.RequireCompatible(root, profile, configuration.OpenOcd.TargetScript);
        }
        var application = new DownloadImagePreview(source.RelativePath, source.Format, source.Sha256,
            bytes.LongLength, device.FlashOrigin, "application");
        var mapping = await ValidatePinMappingImageAsync(root, project, configuration, token);
        IReadOnlyList<DownloadImagePreview> images = mapping is null ? [application] : [application, mapping.Value.Preview];
        return new(configuration, tools, sourceImage, source.Format, source.Sha256, bytes, imageByteCount,
            images, mapping?.Bytes);
    }

    private async Task<DownloadPreparation> PrepareCoreAsync(string projectDirectory, DownloadOptions options, CancellationToken token,
        string? expectedDeviceId = null, string? expectedImageSha256 = null)
    {
        var root = Path.GetFullPath(projectDirectory);
        var validated = await ValidateImageAsync(root, options, token);
        options = Ag32ProbeConfiguration.NormalizeOptions(validated.Configuration.Device, options);
        if (expectedDeviceId is not null && !string.Equals(validated.Configuration.Device.Id, expectedDeviceId, StringComparison.Ordinal) ||
            expectedImageSha256 is not null && !string.Equals(DownloadImageLayout.ApprovalSha256(validated.Images), expectedImageSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioXException("DOWNLOAD_APPROVAL_CHANGED", "审批后的芯片型号或固件哈希已变化，请重新预览并授权。");
        }
        // 使用构建产物快照，避免用户之后修改产物影响实际写入内容。
        var session = PathBoundary.Resolve(root, ".build/download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        var image = Path.Combine(session, "firmware." + validated.Format);
        await File.WriteAllBytesAsync(image, validated.Bytes, token);
        List<DownloadImageSnapshot> snapshots = [new(validated.Images[0], image, validated.ImageByteCount)];
        if (validated.MappingBytes is { } mappingBytes)
        {
            var mappingImage = PathBoundary.Resolve(session, "pin-mapping.bin");
            await File.WriteAllBytesAsync(mappingImage, mappingBytes, token);
            snapshots.Add(new(validated.Images[1], mappingImage, (ulong)mappingBytes.LongLength));
        }
        var commandImage = validated.Configuration.RequiresPrivateImageDirectory(image) ? Path.GetFileName(image) : image;
        var arguments = snapshots.Count == 1
            ? CreateArguments(root, validated.Configuration, options, validated.Tools, commandImage, validated.Format)
            : CreatePinMappingArguments(root, validated.Configuration, options, validated.Tools, snapshots);
        return new(validated.Configuration, options, validated.Tools, validated.SourceImage, image, arguments, Path.Combine(session, "openocd.log"))
        {
            ImageByteCount = validated.ImageByteCount,
            Images = snapshots
        };
    }

    // 下载和调试只使用本次校验后的副本。工程快照与日志留在原位置，私有工作目录随进程会话释放。
    internal static async Task<ToolWorkspace?> StageImageAsync(DownloadConfiguration configuration, string source,
        string expectedSha256, CancellationToken token)
    {
        if (!configuration.RequiresPrivateImageDirectory(source))
        {
            return null;
        }
        token.ThrowIfCancellationRequested();
        var workspace = new ToolWorkspace();
        try
        {
            var path = PathBoundary.Resolve(workspace.DirectoryPath, Path.GetFileName(source));
            await using var input = File.OpenRead(source);
            await using var copy = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
            if (input.Length > MaximumImageBytes)
            {
                throw new StudioXException("DOWNLOAD_CHANGED", "固件快照超过 64 MiB，请重新编译。");
            }
            await input.CopyToAsync(copy, token);
            copy.Position = 0;
            if (!Convert.ToHexString(await SHA256.HashDataAsync(copy, token)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new StudioXException("DOWNLOAD_CHANGED", "固件快照内容已变化，请重新编译。");
            }
            return workspace;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    public Task<DownloadReport> DownloadAsync(string projectDirectory, DownloadOptions options, IProgress<string>? output = null, CancellationToken token = default)
        => Task.Run(() => DownloadCoreAsync(projectDirectory, options, output, token, null, null), token);

    /// <summary>供逐次授权的调用方使用；执行前再次核对审批中的芯片与固件散列。</summary>
    public Task<DownloadReport> DownloadApprovedAsync(string projectDirectory, DownloadOptions options,
        string expectedDeviceId, string expectedImageSha256, IProgress<string>? output = null, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(expectedDeviceId) || expectedImageSha256 is null ||
            expectedImageSha256.Length != 64 || !expectedImageSha256.All(Uri.IsHexDigit))
        {
            throw new StudioXException("DOWNLOAD_APPROVAL", "需要明确的芯片型号和完整固件 SHA-256。");
        }
        return Task.Run(() => DownloadCoreAsync(projectDirectory, options, output, token,
            expectedDeviceId, expectedImageSha256), token);
    }

    private async Task<DownloadReport> DownloadCoreAsync(string projectDirectory, DownloadOptions options, IProgress<string>? output,
        CancellationToken token, string? expectedDeviceId, string? expectedImageSha256)
    {
        if (!await gate.WaitAsync(0, token))
        {
            throw new StudioXException("DOWNLOAD_BUSY", "烧录器正在使用中。");
        }
        try
        {
            var root = Path.GetFullPath(projectDirectory);
            output?.Report("准备下载：检查当前构建产物与下载范围…\n");
            var prepared = await PrepareCoreAsync(root, options, token, expectedDeviceId, expectedImageSha256);
            options = prepared.Options;
            using var ownership = ProbeLease.Acquire();
            var probe = Validate(prepared.Configuration.OpenOcd, options);
            var log = new StringBuilder();
            var capture = new DownloadOutput(log, output);
            capture.Report($"{prepared.Configuration.Device.Id} · {probe.DisplayName} · {options.SpeedKhz} kHz\n固件：{prepared.SourceImage}\n下载日志：{prepared.LogPath}\n");
            foreach (var snapshot in prepared.Images)
            {
                capture.Report($"映像：{snapshot.Preview.Role} · {snapshot.Preview.RelativePath} · 0x{snapshot.Preview.Address:x8} · {snapshot.Preview.Bytes} 字节 · SHA-256 {snapshot.Preview.Sha256}\n");
            }
            try
            {
                using var workspace = await StageImageAsync(prepared.Configuration, prepared.Image, prepared.Images[0].Preview.Sha256, token);
                var workingDirectory = workspace?.DirectoryPath ?? prepared.Configuration.OpenOcdWorkingDirectory(root);
                var result = await new ProcessRunner().RunAsync(new(prepared.Tools.Tool("openocd"), prepared.Arguments, workingDirectory, TimeSpan.FromMinutes(5),
                    ToolsetEnvironment.Create(prepared.Tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables, Output: capture)
                {
                    RequiresDeviceAccess = true
                }, token);
                capture.Report($"\nexit={result.ExitCode}, timeout={result.TimedOut}, truncated={result.OutputTruncated}\n");
                if (OpenOcdDownloadDiagnostics.CanRetryConnection(prepared, result))
                {
                    capture.Report("\n连接阶段失败，尚未开始写入；等待 USB 释放后按相同序列号、速度和映像重连一次。\n");
                    await Task.Delay(750, token);
                    // 只重试已退出的连接失败，不循环下载；取消、超时和写入阶段均不能到达这里。
                    result = await new ProcessRunner().RunAsync(new(prepared.Tools.Tool("openocd"), prepared.Arguments, workingDirectory, TimeSpan.FromMinutes(5),
                        ToolsetEnvironment.Create(prepared.Tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables, Output: capture)
                    {
                        RequiresDeviceAccess = true
                    }, token);
                    capture.Report($"\n重连结果：exit={result.ExitCode}, timeout={result.TimedOut}, truncated={result.OutputTruncated}\n");
                }
                var success = result.Success && (result.StandardOutput + result.StandardError).Contains("STUDIOX_DOWNLOAD_VERIFIED", StringComparison.Ordinal);
                if (success)
                {
                    try
                    {
                        if (prepared.Images.Count > 1)
                        {
                            Ag32PinMappingDownloadEvidence.Require(result.StandardOutput + "\n" + result.StandardError,
                                prepared.Images, prepared.LogPath, result.OutputTruncated);
                        }
                        else
                        {
                            FirmwareVerificationEvidence.Require(result.StandardOutput + "\n" + result.StandardError,
                                prepared.ImageByteCount, prepared.LogPath, result.OutputTruncated);
                        }
                    }
                    catch (StudioXException ex)
                    {
                        capture.Report("\n" + ex + "\n");
                        success = false;
                    }
                }
                var failureReason = success ? null : OpenOcdDownloadDiagnostics.FailureSummary(result.StandardOutput + "\n" + result.StandardError);
                if (failureReason is not null)
                {
                    capture.Report("\n下载诊断：" + failureReason + "。\n");
                }
                return new(success, capture.Text, prepared.LogPath, result.ExitCode, result.TimedOut)
                {
                    FailureReason = failureReason
                };
            }
            catch (OperationCanceledException)
            {
                capture.Report("\n下载已停止，未确认写入完成；请重新下载。\n");
                throw;
            }
            catch (Exception ex)
            {
                capture.Report("\n" + ex + "\n");
                throw;
            }
            finally
            {
                await File.WriteAllTextAsync(prepared.LogPath, capture.Text, CancellationToken.None);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public static string[] CreateArguments(string projectDirectory, DownloadConfiguration configuration, DownloadOptions options, ResolvedToolset tools, string image, string format = "bin")
    {
        configuration = Ag32ProbeConfiguration.Normalize(configuration);
        options = Ag32ProbeConfiguration.NormalizeOptions(configuration.Device, options);
        if (Ag32DeviceCatalog.Find(configuration.Device.Id) is not null)
        {
            var profile = RequirePinMappingTarget(configuration);
            configuration = configuration with
            {
                TargetScriptText = Ag32PinMappingTargetScript.RequireCompatible(projectDirectory, profile, configuration.OpenOcd.TargetScript)
            };
        }
        return CreateArgumentsCore(projectDirectory, configuration, options, tools, image, format);
    }

    private static string[] CreateArgumentsCore(string projectDirectory, DownloadConfiguration configuration, DownloadOptions options,
        ResolvedToolset tools, string image, string format)
    {
        var probe = Validate(configuration.OpenOcd, options);
        // CH592 应用区为 448 KiB；CH595 的物理 Flash 为 256 KiB，但程序区仅前 240 KiB。
        // 在启动 OpenOCD 前核对包与下载配置，避免越过程序区或错用其他芯片脚本。
        var wirelessApplicationBytes = configuration.Device.Id.StartsWith("CH592", StringComparison.Ordinal) ? 448 * 1024 :
            configuration.Device.Id.StartsWith("CH595", StringComparison.Ordinal) ? 240 * 1024 : (int?)null;
        if (wirelessApplicationBytes is { } applicationBytes &&
            (WchDebugTarget.Find(configuration.Device) is null || configuration.TargetScriptText is not null ||
             configuration.OpenOcd.TargetScript != configuration.Device.OpenOcd!.TargetScript ||
             configuration.OpenOcd.ApplicationFlashBytes != applicationBytes || configuration.OpenOcd.Probes.Count != 1 ||
             probe.Id != "wch-link" || probe.Transport != "sdi" || probe.InterfaceScript != "interface/wch-link.cfg"))
        {
            throw new StudioXException("DOWNLOAD_TARGET", "CH592/CH595 下载需要匹配的器件包、应用 Flash 范围及 WCH-Link SDI 配置。");
        }
        var scripts = tools.ResourceDirectory("openocdScripts");
        var interfaceFile = PathBoundary.Resolve(scripts, probe.InterfaceScript);
        // 厂商接口也可随包提供纯 Tcl 配置，开发环境组件本身保持版本不可变。
        if (!File.Exists(interfaceFile))
        {
            interfaceFile = PathBoundary.Resolve(projectDirectory, "device/" + probe.InterfaceScript);
        }
        var targetFile = configuration.TargetScriptText is null ? PathBoundary.Resolve(projectDirectory, "device/" + configuration.OpenOcd.TargetScript) : null;
        if (!File.Exists(interfaceFile) || targetFile is not null && !File.Exists(targetFile))
        {
            throw new StudioXException("DOWNLOAD_CONFIG", "缺少烧录器或目标下载配置。");
        }
        if (format is not ("bin" or "elf"))
        {
            throw new StudioXException("DOWNLOAD_IMAGE", "不支持的下载格式。");
        }
        // ELF 使用自己的绝对装载地址；BIN 才需要器件的 Flash 基地址。
        var address = format == "elf" ? "0" : "0x" + configuration.Device.FlashOrigin.ToString("x8", CultureInfo.InvariantCulture);
        // 沁恒分支基于 0.11，保留下划线形式的服务端口命令。
        var legacy = probe.Transport == "sdi";
        List<string> arguments = ["-s", scripts, "-c", legacy ? "gdb_port disabled" : "gdb port disabled", "-c", legacy ? "tcl_port disabled" : "tcl port disabled", "-c", legacy ? "telnet_port disabled" : "telnet port disabled",
            "-f", interfaceFile, "-c", "transport select " + probe.Transport];
        if (!string.IsNullOrWhiteSpace(options.Serial))
        {
            arguments.Add("-c");
            arguments.Add("adapter serial " + TclString(options.Serial));
        }
        arguments.AddRange(targetFile is not null ? ["-f", targetFile] : ["-c", configuration.TargetScriptText!]);
        arguments.AddRange(["-c", "adapter speed " + options.SpeedKhz.ToString(CultureInfo.InvariantCulture)]);
        // 先核对硅片系列和容量，再按映像范围擦写；不执行全片擦除、解锁或选项字节写入。
        // WCH 0.11 的 reset run 在实板上仍停在复位入口；明确复位后 resume 才会执行用户程序。
        var restart = legacy ? "reset halt; resume" : "reset run";
        var operation = $"reset halt; studiox_check_target; echo [flash write_image erase {TclString(image.Replace('\\', '/'))} {address} {format}]; echo [verify_image {TclString(image.Replace('\\', '/'))} {address} {format}]; {restart}; echo STUDIOX_DOWNLOAD_VERIFIED";
        arguments.AddRange(["-c", probe.Transport == "sdi"
            ? "init; set failed [catch {" + operation + "} detail]; if {$failed} {catch {resume}; echo $detail}; shutdown; if {$failed} {error $detail}"
            : "init; " + operation + "; shutdown"]);
        return arguments.ToArray();
    }

    private static DebugProbeDefinition Validate(OpenOcdDefinition definition, DownloadOptions options)
    {
        var probe = definition.Probes.SingleOrDefault(p => p.Id == options.ProbeId) ?? throw new StudioXException("DOWNLOAD_PROBE", "请选择当前器件支持的烧录器。");
        if (options.SpeedKhz is < 100 or > 15000 || options.Serial?.Length > 100 || options.Serial?.Any(char.IsControl) == true ||
            probe.Transport is not ("swd" or "jtag" or "hla_swd" or "dapdirect_swd" or "sdi"))
        {
            throw new StudioXException("DOWNLOAD_OPTIONS", "速度范围为 100–15000 kHz，序列号不能包含控制字符。");
        }
        if (probe.Transport == "sdi" && (probe.Id != "wch-link" || options.SpeedKhz is not (400 or 4000 or 6000) || !string.IsNullOrWhiteSpace(options.Serial)))
        {
            throw new StudioXException("DOWNLOAD_OPTIONS", "WCH-Link 支持 400、4000、6000 kHz；当前仅支持单台连接，请留空序列号。");
        }
        return probe;
    }

    private static string TclString(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("[", "\\[").Replace("]", "\\]") + "\"";

    private static StudioXException Unsupported(ProjectManifest project) => new("DOWNLOAD_UNSUPPORTED", UnavailableMessage(project));
    private sealed class DownloadOutput(StringBuilder log, IProgress<string>? forward) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (log)
            {
                if (log.Length < 5 * 1024 * 1024)
                {
                    log.Append(value);
                }
            }
            forward?.Report(value);
        }
        public string Text
        {
            get
            {
                lock (log)
                {
                    return log.ToString();
                }
            }
        }
    }
}
