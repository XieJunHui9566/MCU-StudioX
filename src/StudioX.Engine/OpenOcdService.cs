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
    /// <summary>选型、工程、自动化共用。普冉官方容量组只用内置校验脚本，其他包优先使用显式配置。</summary>
    public static DownloadConfiguration? ResolvePackConfiguration(string packId, DeviceDefinition device)
    {
        if (Py32PackTarget.Matches(packId, device.Id))

        {
            return Py32PackTarget.Find(device);
        }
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

    public static string UnavailableMessage(ProjectManifest project) => project.Kind == ProjectKind.Vendor
        ? project.Vendor?.CMakeTarget is { } image && VendorProjectService.IsSramLoad(project.DeviceId, image.FlashOrigin, image.FlashBytes)
            ? $"{project.DeviceId} · {LegacyMdkHardware.SramRestriction}"
        : project.Vendor is { MdkBuildOnly: true }
            ? $"{project.DeviceId} 仅开放编辑和构建。请在工程健康检查中核对 MDK 器件、启动文件与存储分区。"
        : VendorHardware.Supports(project)
            ? $"无法核对 {project.DeviceId} 的厂商配置、编译目标或存储布局，已暂停下载和调试。请重新生成并打开工程。"
            : $"{project.DeviceId} 有限支持。可打开工程并按导出配置编译，尚未核实 Flash 驱动或器件身份。下载和调试请使用厂商工具。"
        : project.Kind == ProjectKind.CubeMx
        ? Stm32DownloadCatalog.FindProfile(project.DeviceId) is null
            ? CubeMxIdentity.DescribeTarget(project.DeviceId)
            : $"无法确认当前 .ioc 与导入的 {project.DeviceId} 一致，已暂停下载和调试。请用「文件 → 打开工程」重新选择该目录。"
        : $"{project.DeviceId}（{project.PackId} {project.PackVersion}）缺少匹配的 Flash 驱动或芯片身份校验配置，未连接烧录器。可编译后使用厂商工具下载。";

    public async Task<DownloadConfiguration?> ConfigurationAsync(string projectDirectory, CancellationToken token = default)
    {
        var project = await ProjectService.ReadAsync(projectDirectory, token);
        return await ConfigurationAsync(projectDirectory, project, token);
    }

    private async Task<DownloadConfiguration?> ConfigurationAsync(string projectDirectory, ProjectManifest project, CancellationToken token,
        DownloadOptions? requestedOptions = null)
    {
        if (project.Kind is ProjectKind.Zephyr or ProjectKind.MicroPython or ProjectKind.Arduino or ProjectKind.Pic)
        {
            return null;
        }
        DownloadConfiguration configuration;
        if (project.Kind == ProjectKind.Vendor)
        {
            if (!VendorHardware.Supports(project))
            {
                return null;
            }
            try
            {
                var plan = await VendorProjectService.EnsureCurrentAsync(projectDirectory, project, token);
                configuration = VendorHardware.Resolve(project, plan, catalog.UserDataDirectory);
            }
            catch (Exception error) when (requestedOptions is null &&
                error is StudioXException or IOException or UnauthorizedAccessException)
            {
                // 外部生成中仍可进入编辑器。实际准备下载时保留原始错误，绝不使用陈旧器件。
                return null;
            }
        }
        else if (project.Kind == ProjectKind.CubeMx)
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
            if (ResolvePackConfiguration(pack.Id, packDevice) is not { } resolved ||
                resolved.IsPy32Pack && !Py32PackTarget.Supports(project))
            {
                return null;
            }
            configuration = resolved;
        }
        var device = configuration.Device;
        if (device.ToolsetId != project.ToolsetId || device.ToolsetVersion != project.ToolsetVersion || device.CompilerId != project.CompilerId)
        {
            throw new StudioXException("DOWNLOAD_TOOLSET", "工程与器件的下载开发环境组件不一致。");
        }
        var settings = OptionsFile(projectDirectory, project);
        // 预览、保存和执行必须校验同一组选项。显式更正配置时，失效的旧选项不能阻止保存。
        var options = requestedOptions ?? (File.Exists(settings) ? await JsonStore.ReadAsync<DownloadOptions>(settings, token) : configuration.Options);
        if (configuration.RequiresBoardBinding)
        {
            var binding = new VendorBoardBinding(catalog.UserDataDirectory, projectDirectory, project.DeviceId);
            var selected = await binding.LoadSelectionAsync(token);
            if (configuration.IsPy32Pack)

            {
                configuration = Py32PackTarget.Select(configuration, selected?.Model, catalog.UserDataDirectory);
            }
            if (configuration.VendorDriver?.UsesCygwin == true && options.Serial?.Any(c => !char.IsAscii(c)) == true)

            {
                throw new StudioXException("DOWNLOAD_OPTIONS", "普冉驱动仅支持 ASCII 探针序列号，无法可靠选择该探针。");
            }
            configuration = configuration with
            {
                BoardBinding = binding,
                BoundBoardModel = selected?.Model
            };
            options = options with
            {
                BoardFingerprint = selected?.Fingerprint
            };
        }
        configuration = configuration with
        {
            Options = Ag32ProbeConfiguration.NormalizeOptions(device, options)
        };
        var probe = Validate(configuration.OpenOcd, configuration.Options);
        _ = Stm32SwdPolicy.InterfaceScript(configuration, probe);
        return configuration;
    }

    public async Task SaveOptionsAsync(string projectDirectory, DownloadOptions options, CancellationToken token = default)
    {
        var project = await ProjectService.ReadAsync(projectDirectory, token);
        if (project.Kind == ProjectKind.Zephyr)
        {
            throw ZephyrProjectService.RuntimeUnavailable();
        }
        var configuration = await ConfigurationAsync(projectDirectory, project, token, options) ?? throw Unsupported(project);
        await JsonStore.WriteAsync(OptionsFile(projectDirectory, project), configuration.Options, token);
    }

    // 同一个 MDK 文件可以同时包含 STM32 和其他厂商目标。不要跨 Target 携带探针、序列号和 HLA 选项。
    private static string OptionsFile(string root, ProjectManifest project)
    {
        if (project.Vendor is not { Generator: LegacyMdkService.Generator, TargetName: { } target } settings)

        {
            return PathBoundary.Resolve(root, ".studiox/download.json");
        }
        var identity = string.Join('\0', settings.ConfigurationFile, target, project.DeviceId);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return PathBoundary.Resolve(root, $".studiox/mdk/download-{key}.json");
    }

    /// <summary>只准备并验证当前构建快照，不启动 OpenOCD、不访问烧录器。</summary>
    public Task<DownloadPreparation> PrepareAsync(string projectDirectory, DownloadOptions options, CancellationToken token = default)
        => Task.Run(() => PrepareCoreAsync(projectDirectory, options, token), token);

    /// <summary>只读检查当前构建产物；不创建下载快照，也不访问烧录器。</summary>
    public async Task<DownloadPreview> PreviewAsync(string projectDirectory, DownloadOptions options, CancellationToken token = default)
    {
        var validated = await ValidateImageAsync(projectDirectory, options, token);
        return new(validated.Configuration, validated.Configuration.Options, validated.SourceImage, validated.Format,
            validated.Sha256, validated.Bytes.LongLength)
        {
            Images = validated.Images
        };
    }

    private sealed record ValidatedImage(DownloadConfiguration Configuration, ResolvedToolset Tools,
        string SourceImage, string Format, string Sha256, byte[] Bytes, ulong ImageByteCount,
        IReadOnlyList<DownloadImagePreview> Images, byte[]? MappingBytes, ImportedBuildGuard? BuildGuard);

    private async Task<ValidatedImage> ValidateImageAsync(string projectDirectory, DownloadOptions options, CancellationToken token,
        bool unapprovedWrite = false)
    {
        var root = Path.GetFullPath(projectDirectory);
        var project = await ProjectService.ReadAsync(root, token);
        // 同组芯片不能总靠硬件寄存器区分。写入必须明确核对料号与本次固件，离线预览和调试附加不写入。
        if (unapprovedWrite && (project.Kind == ProjectKind.Vendor || Py32PackTarget.Supports(project)))

        {
            throw new StudioXException("DOWNLOAD_APPROVAL", "请先核对实物丝印、完整料号和本次固件 SHA-256，再确认下载。");
        }
        if (project.Kind is ProjectKind.Zephyr or ProjectKind.MicroPython or ProjectKind.Arduino)
        {
            throw ZephyrProjectService.RuntimeUnavailable();
        }
        var configuration = await ConfigurationAsync(root, project, token, options) ?? throw Unsupported(project);
        if (configuration.NeedsBoardBinding || configuration.Options.BoardFingerprint != options.BoardFingerprint)

        {
            throw new StudioXException(configuration.BoardBinding?.Code("BINDING") ?? "VENDOR_BINDING", "芯片尚未绑定或已更换，请在下载设置中核对并绑定实物后重试。");
        }
        using var driverLease = configuration.VendorDriver?.Acquire();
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
        if (configuration.IsPy32Pack)

        {
            configuration = configuration with
            {
                Partition = await Py32PackTarget.ApplicationAsync(root, device, receipt, token)
            };
        }
        if (project.Kind == ProjectKind.Vendor && source.Format != "elf")

        {
            throw new StudioXException("DOWNLOAD_IMAGE", "厂商图形配置工程必须使用已校验地址的 ELF 映像。");
        }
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
        var imageByteCount = FirmwareImage.Validate(bytes, source.Format, configuration.ImageDevice, out var dualBank,
            strictArmLayout: project.Vendor?.TargetName != null || configuration.IsPy32Pack, ramPools: configuration.RamPools);
        if (project.Kind == ProjectKind.CubeMx || project.Vendor?.Generator == LegacyMdkService.Generator)
        {
            configuration = CubeMxDeviceCatalog.BindImage(configuration, dualBank);
        }
        if (project.PinMapping is null && project.Logic is null && Ag32DeviceCatalog.Find(device.Id) is { } profile)
        {
            _ = Ag32PinMappingTargetScript.RequireCompatible(root, profile, configuration.OpenOcd.TargetScript);
        }
        var application = new DownloadImagePreview(source.RelativePath, source.Format, source.Sha256,
            bytes.LongLength, configuration.ImageDevice.FlashOrigin, "application");
        var mapping = await ValidatePinMappingImageAsync(root, project, configuration, token);
        IReadOnlyList<DownloadImagePreview> images = mapping is null ? [application] : [application, mapping.Value.Preview];
        var guard = project.Kind is ProjectKind.CubeMx or ProjectKind.Vendor || configuration.IsPy32Pack
            ? new ImportedBuildGuard(project, receipt.SourceStamp, expected, source, bytes.LongLength,
                configuration.IsPy32Pack ? receipt.AnalysisInputs![Py32PackTarget.LinkMap] : null) : null;
        return new(configuration, tools, sourceImage, source.Format, source.Sha256, bytes, imageByteCount,
            images, mapping?.Bytes, guard);
    }

    private async Task<DownloadPreparation> PrepareCoreAsync(string projectDirectory, DownloadOptions options, CancellationToken token,
        string? expectedDeviceId = null, string? expectedImageSha256 = null, bool forDownload = false)
    {
        var root = Path.GetFullPath(projectDirectory);
        var validated = await ValidateImageAsync(root, options, token,
            unapprovedWrite: forDownload && (expectedDeviceId is null || expectedImageSha256 is null));
        options = validated.Configuration.Options;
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
            BuildGuard = validated.BuildGuard,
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
            var prepared = await PrepareCoreAsync(root, options, token, expectedDeviceId, expectedImageSha256, forDownload: true);
            options = prepared.Options;
            using var ownership = ProbeLease.Acquire();
            var probe = Validate(prepared.Configuration.OpenOcd, options);
            var log = new StringBuilder();
            var capture = new DownloadOutput(log, output);
            var speed = Stm32SwdPolicy.SpeedKhz(prepared.Configuration);
            var requested = speed == options.SpeedKhz ? "" : $"（设置 {options.SpeedKhz} kHz）";
            var mode = options.UseStLinkHla ? "（HLA）" : "";
            capture.Report($"{prepared.Configuration.Device.Id} · {probe.DisplayName}{mode} · {speed} kHz{requested}\n固件：{prepared.SourceImage}\n下载日志：{prepared.LogPath}\n");
            foreach (var snapshot in prepared.Images)
            {
                capture.Report($"映像：{snapshot.Preview.Role} · {snapshot.Preview.RelativePath} · 0x{snapshot.Preview.Address:x8} · {snapshot.Preview.Bytes} 字节 · SHA-256 {snapshot.Preview.Sha256}\n");
            }
            try
            {
                using var workspace = await StageImageAsync(prepared.Configuration, prepared.Image, prepared.Images[0].Preview.Sha256, token);
                var workingDirectory = workspace?.DirectoryPath ?? prepared.Configuration.OpenOcdWorkingDirectory(root);
                var timeout = Stm32SwdPolicy.TransferTimeout(prepared.Configuration, prepared.ImageByteCount, minimumMinutes: 5);
                using var driverLease = prepared.Configuration.VendorDriver?.Acquire();
                using var boardLease = await VerifyBoardAsync(prepared.Configuration, prepared.Tools, workspace, token);
                var openOcd = prepared.Configuration.OpenOcdExecutable(prepared.Tools);
                async Task<ProcessResult> RunAttemptAsync()
                {
                    using var imageLease = prepared.BuildGuard is { } guard
                        ? await guard.AcquireAsync(root, prepared.Image, workspace, token) : null;
                    return await new ProcessRunner().RunAsync(new(openOcd, prepared.Arguments, workingDirectory, timeout,
                        ToolsetEnvironment.Create(prepared.Tools), RemoveEnvironment: ToolsetEnvironment.AmbientVariables, Output: capture)
                    {
                        RequiresDeviceAccess = true
                    }, token);
                }
                var result = await RunAttemptAsync();
                capture.Report($"\nexit={result.ExitCode}, timeout={result.TimedOut}, truncated={result.OutputTruncated}\n");
                if (OpenOcdDownloadDiagnostics.CanRetryConnection(prepared, result))
                {
                    capture.Report("\n连接阶段失败，尚未开始写入；等待 USB 释放后按相同序列号、速度和映像重连一次。\n");
                    await Task.Delay(750, token);
                    // 只重试已退出的连接失败，不循环下载；取消、超时和写入阶段均不能到达这里。
                    result = await RunAttemptAsync();
                    capture.Report($"\n重连结果：exit={result.ExitCode}, timeout={result.TimedOut}, truncated={result.OutputTruncated}\n");
                }
                var transcript = result.StandardOutput + "\n" + result.StandardError;
                var success = result.Success && transcript.Contains("STUDIOX_DOWNLOAD_VERIFIED", StringComparison.Ordinal);
                var verificationFailed = false;
                if (success)
                {
                    try
                    {
                        if (prepared.Images.Count > 1)
                        {
                            Ag32PinMappingDownloadEvidence.Require(transcript,
                                prepared.Images, prepared.LogPath, result.OutputTruncated);
                        }
                        else
                        {
                            FirmwareVerificationEvidence.Require(transcript,
                                prepared.ImageByteCount, prepared.LogPath, result.OutputTruncated);
                        }
                    }
                    catch (StudioXException ex)
                    {
                        capture.Report("\n" + ex + "\n");
                        verificationFailed = true;
                        success = false;
                    }
                }
                var failureReason = success ? null : OpenOcdDownloadDiagnostics.FailureSummary(prepared.Configuration, transcript,
                    result.TimedOut, verificationFailed);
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
        configuration = configuration with
        {
            Options = options
        };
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
        var script = Stm32SwdPolicy.InterfaceScript(configuration, probe);
        var interfaceFile = PathBoundary.Resolve(scripts, script);
        // 厂商接口也可随包提供纯 Tcl 配置，开发环境组件本身保持版本不可变。
        if (!File.Exists(interfaceFile) && configuration.TargetScriptText is null &&
            !Stm32SwdPolicy.Applies(configuration) && VendorHardware.DebugTarget(configuration.Device) is null)
        {
            interfaceFile = PathBoundary.Resolve(projectDirectory, "device/" + script);
        }
        var targetFile = configuration.TargetScriptText is null ? PathBoundary.Resolve(projectDirectory, "device/" + configuration.OpenOcd.TargetScript) : null;
        if (!File.Exists(interfaceFile) || targetFile is not null && !File.Exists(targetFile))
        {
            throw new StudioXException("DOWNLOAD_CONFIG", "缺少烧录器或目标下载配置。");
        }
        // Windows OpenOCD 会丢失本地代码页之外的字符。原生 STM32 以工程根目录运行，使用已校验的相对路径。
        // CubeMX 使用内嵌目标脚本及单独暂存目录，不能按工程目录推算。
        if (targetFile is not null && Stm32SwdPolicy.Applies(configuration) && !Ascii.IsValid(targetFile))
        {
            targetFile = Path.GetRelativePath(projectDirectory, targetFile).Replace('\\', '/');
            if (Path.IsPathFullyQualified(image))
            {
                image = Path.GetRelativePath(projectDirectory, image);
            }
        }
        if (format is not ("bin" or "elf"))
        {
            throw new StudioXException("DOWNLOAD_IMAGE", "不支持的下载格式。");
        }
        // ELF 使用自己的绝对装载地址；BIN 才需要器件的 Flash 基地址。
        var address = format == "elf" ? "0" : "0x" + configuration.Device.FlashOrigin.ToString("x8", CultureInfo.InvariantCulture);
        // Cygwin 版本不解析 Windows 的脚本路径。只使用内置接口和目标命令。
        var cygwin = configuration.VendorDriver?.UsesCygwin == true;
        var legacy = probe.Transport == "sdi" || cygwin;
        List<string> arguments = cygwin ? [] : ["-s", scripts];
        arguments.AddRange(["-c", legacy ? "gdb_port disabled" : "gdb port disabled", "-c", legacy ? "tcl_port disabled" : "tcl port disabled",
            "-c", legacy ? "telnet_port disabled" : "telnet port disabled", cygwin ? "-c" : "-f", cygwin ? "adapter driver cmsis-dap" : interfaceFile,
            "-c", "transport select " + probe.Transport]);
        if (!string.IsNullOrWhiteSpace(options.Serial))
        {
            arguments.Add("-c");
            arguments.Add("adapter serial " + TclString(options.Serial));
        }
        arguments.AddRange(targetFile is not null ? ["-f", targetFile] : ["-c", configuration.TargetScriptText!]);
        arguments.AddRange(["-c", "adapter speed " + Stm32SwdPolicy.SpeedKhz(configuration).ToString(CultureInfo.InvariantCulture)]);
        // 先核对硅片系列和容量，再按映像范围擦写；不执行全片擦除、解锁或选项字节写入。
        // WCH 0.11 的 reset run 在实板上仍停在复位入口；明确复位后 resume 才会执行用户程序。
        var restart = probe.Transport == "sdi" ? "reset halt; resume" : "reset run";
        var quotedImage = TclString(image.Replace('\\', '/'));
        var operation = $"reset halt; studiox_check_target; {CubeMxDeviceCatalog.FlashPreparation(configuration)}" +
            $"echo [flash write_image erase {quotedImage} {address} {format}]; echo [verify_image {quotedImage} {address} {format}]; {restart}; echo STUDIOX_DOWNLOAD_VERIFIED";
        arguments.AddRange(["-c", probe.Transport == "sdi"
            ? "init; set failed [catch {" + operation + "} detail]; if {$failed} {catch {resume}; echo $detail}; shutdown; if {$failed} {error $detail}"
            : (configuration.RequiresBoardBinding ? "init; studiox_check_board; " : "init; ") + operation + "; shutdown"]);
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
