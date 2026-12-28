using StudioX.EnvironmentReliabilityValidation;

if (OperatingSystem.IsWindows() && args is ["--output-close", var closeOutput])
{
    await OutputCloseChecks.RunAsync(Path.GetFullPath(closeOutput));
    return;
}
if (OperatingSystem.IsWindows() && args is ["--output-close-probe"])
{
    OutputCloseChecks.Probe();
    return;
}
if (OperatingSystem.IsWindows() && args is ["--yosys", var yRuntime, var yOut])
{
    await SandboxRuntimeChecks.YosysAsync(Path.GetFullPath(yRuntime), Path.GetFullPath(yOut));
    return;
}
if (OperatingSystem.IsWindows() && args is ["--appcontainer", var installation, var containerOutput])
{
    await SandboxRuntimeChecks.WindowsAsync(Path.GetFullPath(installation), Path.GetFullPath(containerOutput));
    return;
}
if (args is ["--sandbox-tools", var runtime, var destination, .. var components])
{
    await SandboxRuntimeChecks.RunAsync(Path.GetFullPath(runtime), Path.GetFullPath(destination), components);
    return;
}
if (args is ["--sandbox-child"])
{
    SandboxChecks.Child();
    return;
}
if (args is ["--sandbox", var evidence])
{
    await SandboxChecks.RunAsync(Path.GetFullPath(evidence));
    return;
}
if (args is ["--repair-child", var root, var archive, var checkpoint])
{
    await RecoveryChecks.ChildAsync(root, archive, checkpoint);
    return;
}
if (args is ["--download-child", var downloadRoot, var source, var length, var hash])
{
    await RecoveryChecks.DownloadChildAsync(downloadRoot, source, long.Parse(length), hash);
    return;
}
if (args is ["--boundaries", var output, var ninja])
{
    await RecoveryChecks.RunAsync(Path.GetFullPath(output), Path.GetFullPath(ninja));
    return;
}
if (args is ["--offline", var plan, var offlineOutput])
{
    await OfflineChecks.RunAsync(Path.GetFullPath(plan), Path.GetFullPath(offlineOutput));
    return;
}
if (args is ["--offline-resume", var resumePlan, var resumeOutput])
{
    await OfflineChecks.RunAsync(Path.GetFullPath(resumePlan), Path.GetFullPath(resumeOutput), resume: true);
    return;
}
throw new ArgumentException("Use --output-close <new-output>, --yosys <runtime> <new-output>, --appcontainer <runtime> <new-output>, --sandbox-tools <runtime> <new-output> <id/version>..., --sandbox <new-output>, --boundaries <new-output> <existing-ninja>, --offline <explicit-plan.json> <new-output>, or --offline-resume <same-plan.json> <existing-evidence>.");
