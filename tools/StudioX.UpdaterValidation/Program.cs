namespace StudioX.UpdaterValidation;

using System.Diagnostics;
using System.IO.Compression;
using StudioX.Foundation;
using StudioX.Updater;
using static StudioX.Updater.UpdateFiles;

internal static class Program
{
    private const int Interrupted = 73;
    private const string Sample = "sample.mcupdate";
    private static readonly string[] Sentinels =
        ["runtime/toolsets/validation.txt", "device-packs/validation.txt", "projects/用户工程/src/main.c"];

    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--interrupt", var nonce] && Guid.TryParseExact(nonce, "N", out var id))

            {
                Interrupt(id);
            }
            else if (args is [var installation, var package, var destination])

            {
                Validate(Root(installation), Path.GetFullPath(package), destination);
            }
            else

            {
                throw new ArgumentException("用法：StudioX.UpdaterValidation <安装绝对目录> <真实补丁.mcupdate> <新建测试绝对目录>");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Validate(string installation, string package, string destination)
    {
        if (Path.Exists(At(installation, Pending)))
        {
            throw new IOException("安装目录存在未完成的更新。");
        }
        var baseline = new ReleaseBaseline(installation);
        var payload = UpdatePackage.Read(package);
        _ = baseline.Validate(payload);
        var plan = payload.Plan;
        var area = CreateArea(installation, destination);
        var sample = At(area, Sample);
        File.Copy(package, sample);
        RequireHash(sample, HashFile(package));
        var id = Guid.NewGuid();
        var fixture = Fixture(area, id);
        Directory.CreateDirectory(fixture);
        // 只复制清单内三个自包含宿主的顶层程序、依赖、配置及可更新文档。完整清单不做裁剪。
        foreach (var file in baseline.Manifest.Paths.Append(UpdateFiles.Index))
        {
            var path = At(fixture, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(At(installation, file), path);
            RequireHash(path, file == UpdateFiles.Index ? plan.BaseHash : baseline.Manifest.Digest(file));
        }
        foreach (var name in Sentinels)
        {
            var path = At(fixture, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteNew(path, id.ToByteArray());
        }
        Check(fixture, id, plan, updated: false, pending: false);
        Console.WriteLine($"隔离副本就绪。{fixture}");

        var transaction = new UpdateTransaction((_, _) => throw new InvalidOperationException("拒绝用例意外进入启动验证。"));
        using (InstallationActivity.EnterUpdate(fixture))

        {
            Reject<IOException>("更新锁冲突", () => transaction.Apply(fixture, sample));
        }
        CheckInvalidPackages(area, sample, fixture, transaction, baseline.Manifest, plan);
        Check(fixture, id, plan, updated: false, pending: false);

        // 允许读取备份但阻止最后一步清单替换，覆盖已有多项写入、尚未进入启动检查的失败路径。
        using (File.OpenRead(At(fixture, UpdateFiles.Index)))
        {
            try
            {
                transaction.Apply(fixture, sample);
                throw new InvalidOperationException("未拒绝被占用的发行清单。");
            }
            catch (IOException error) when (error.InnerException is IOException or UnauthorizedAccessException)
            {
            }
        }
        Check(fixture, id, plan, updated: false, pending: false);
        Console.WriteLine("通过 · 多个模块已替换后清单被占用，所有内容自动回滚");

        var injected = new InvalidOperationException("模拟桌面启动失败。");
        var failing = new UpdateTransaction((root, _) =>
        {
            Check(root, id, plan, updated: true, pending: true);
            throw injected;
        });
        try
        {
            failing.Apply(fixture, sample);
            throw new InvalidOperationException("未报告启动验证失败。");
        }
        catch (IOException error) when (ReferenceEquals(error.InnerException, injected))
        {
        }
        Check(fixture, id, plan, updated: false, pending: false);
        Console.WriteLine("通过 · 启动失败后自动回滚");

        RunInterruptedChild(area, id);
        Check(fixture, id, plan, updated: true, pending: true);
        transaction.Recover(fixture);
        Check(fixture, id, plan, updated: false, pending: false);
        Console.WriteLine("通过 · 进程强退后恢复");

        bool started = false;
        new UpdateTransaction((root, scratch) =>
        {
            Check(root, id, plan, updated: true, pending: true);
            StartupProbe.Run(root, scratch);
            started = true;
        }).Apply(fixture, sample);
        if (!started)
        {
            throw new InvalidOperationException("未执行实际桌面启动验证。");
        }
        Check(fixture, id, plan, updated: true, pending: false);
        Reject<InvalidDataException>("已应用补丁重复执行", () => transaction.Apply(fixture, sample));
        var current = new ReleaseBaseline(fixture);
        if (current.Create(fixture, At(fixture, "docs"), new string('0', 40), false) != null)

        {
            throw new InvalidOperationException("内容未变化时不应生成新补丁。");
        }
        Console.WriteLine("通过 · 相同内容不生成补丁");
        Check(fixture, id, plan, updated: true, pending: false);
        VerifyFiles(installation, plan, updated: false);
        Console.WriteLine($"通过 · 真实启动、深浅主题、完整清单和哨兵，安装原件未变。修订 {plan.Revision}");
    }

    private static string CreateArea(string installation, string destination)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (!Path.IsPathFullyQualified(destination) || Path.Exists(path) || Path.GetDirectoryName(path) is not { } parent)

        {
            throw new IOException("请指定尚不存在的独立测试目录。");
        }
        var directory = Root(parent);
        for (var current = directory; current != null; current = Path.GetDirectoryName(current))

        {
            if (current.Equals(installation, StringComparison.OrdinalIgnoreCase) ||
                            File.Exists(At(current, UpdateFiles.Index)) || File.Exists(At(current, ".studiox/project.json")))

            {
                throw new IOException("测试目录不能位于安装或用户工程目录中。");
            }
        }
        return Root(Directory.CreateDirectory(At(directory, Path.GetFileName(path))).FullName);
    }

    private static string Fixture(string area, Guid id) => At(area, $"fixture-{id:N}");

    private static void VerifyFiles(string root, UpdatePlan plan, bool updated)
    {
        RequireHash(At(root, UpdateFiles.Index), updated ? plan.TargetHash : plan.BaseHash);
        foreach (var file in plan.Files)
        {
            RequireHash(At(root, file.Path), updated ? file.After : file.Before);
        }
    }

    private static void Check(string root, Guid id, UpdatePlan plan, bool updated, bool pending)
    {
        if (Path.Exists(At(root, Pending)) != pending)
        {
            throw new IOException("恢复标记状态与预期不符。");
        }
        foreach (var name in Sentinels)
        {
            RequireHash(At(root, name), Hash(id.ToByteArray()));
        }
        VerifyFiles(root, plan, updated);
    }

    private static void CheckInvalidPackages(string area, string sample, string root, UpdateTransaction transaction,
        ReleaseIndex manifest, UpdatePlan plan)
    {
        var missing = At(area, "missing-key");
        Reject<FileNotFoundException>("缺少验签密钥", () => UpdatePackage.Read(sample, new LocalUpdateKey(missing)));
        if (Path.Exists(missing))
        {
            throw new IOException("验签时不应创建密钥目录。");
        }

        void Modify(string name, Action<ZipArchive> edit)
        {
            var changed = At(area, name + ".mcupdate");
            File.Copy(sample, changed);
            using (var archive = ZipFile.Open(changed, ZipArchiveMode.Update))
            {
                edit(archive);
            }
            Reject<InvalidDataException>(name, () => transaction.Apply(root, changed));
        }

        static void Flip(ZipArchiveEntry entry)
        {
            using var data = entry.Open();
            var value = data.ReadByte();
            if (value < 0)
            {
                throw new InvalidDataException("验证样本为空。");
            }
            data.Position = 0;
            data.WriteByte((byte)(value ^ 1));
        }

        Modify("签名缺失", archive => archive.GetEntry("signature.bin")!.Delete());
        Modify("签名篡改", archive => Flip(archive.GetEntry("signature.bin")!));
        Modify("内容篡改", archive => Flip(archive.GetEntry("blobs/" + plan.Files.Single(f => f.Path == Release).After)!));
        Modify("目录越界", archive => archive.CreateEntry("../outside.txt"));
        Modify("重复条目", archive => archive.CreateEntry("plan.json"));
        if (Path.Exists(At(area, "outside.txt")))
        {
            throw new IOException("补丁写出了隔离目录。");
        }
        var item = plan.Files.First(f => f.Path != Release);
        Reject<InvalidDataException>("非白名单文件", () => manifest.Patch([.. plan.Files, item with { Path = Sentinels[0] }]));
        Reject<InvalidDataException>("重复更新目标", () => manifest.Patch([.. plan.Files, item]));
    }

    private static void Reject<T>(string test, Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T error)
        {
            Console.WriteLine($"通过 · {test} 已拒绝。{error.Message}");
            return;
        }
        throw new InvalidOperationException($"未拒绝{test}。");
    }

    private static void RunInterruptedChild(string area, Guid id)
    {
        var executable = Environment.ProcessPath ?? throw new IOException("无法定位验证程序。");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = area,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))

        {
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        }
        start.ArgumentList.Add("--interrupt");
        start.ArgumentList.Add(id.ToString("N"));
        using var process = Process.Start(start) ?? throw new IOException("无法启动中断验证进程。");
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("中断验证进程超时。");
        }
        if (process.ExitCode != Interrupted)
        {
            throw new IOException($"未在预期阶段强退。退出码 {process.ExitCode}");
        }
    }

    // 子进程没有安装路径参数，只认可工作目录下名称及三个哨兵均匹配本次随机标记的副本。
    private static void Interrupt(Guid id)
    {
        var area = Root(Environment.CurrentDirectory);
        var fixture = Root(Fixture(area, id));
        var sample = At(area, Sample);
        var plan = UpdatePackage.Read(sample).Plan;
        Check(fixture, id, plan, updated: false, pending: false);
        new UpdateTransaction((root, _) =>
        {
            Check(root, id, plan, updated: true, pending: true);
            Environment.Exit(Interrupted);
        }).Apply(fixture, sample);
        throw new InvalidOperationException("未进入模拟中断阶段。");
    }
}
