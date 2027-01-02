namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using StudioX.Foundation;

/// <summary>由用户核对的单颗芯片。工程文件不能声明绑定关系，也不能把一颗芯片改认成另一型号。</summary>
internal sealed class VendorBoardBinding(string data, string project, string device)
{
    internal sealed record Selection(string Model, string Fingerprint);
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static bool Gd(string id) => id.StartsWith("GD32", StringComparison.OrdinalIgnoreCase);
    private static string Canonical(string id) => Gd(id) ? id.ToUpperInvariant() : VendorPyHardware.Model(id);
    internal string ProjectDevice => device;
    private readonly string directory = PathBoundary.Resolve(data, Gd(device) ? "device-bindings/gd32" : "device-bindings/py32");
    internal string Code(string suffix) => (Gd(device) ? "GD32_" : "PY32_") + suffix;
    internal static string CheckScript(string deviceId) => $$"""
        proc studiox_check_board {} {
            set uid [studiox_identity]
            set fd [open "studiox-board.id" r]
            set expected [read $fd]
            close $fd
            if {$uid ne $expected} {error "STUDIOX_TARGET_MISMATCH {{deviceId}} UID"}
        }
        """;

    private readonly string key = Hash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)).ToUpperInvariant());
    private string SelectionPath => PathBoundary.Resolve(directory, "project-" + key + ".json");
    private string ChipPath(string fingerprint) => PathBoundary.Resolve(directory, "chip-" + fingerprint + ".json");

    internal async Task<string?> LoadAsync(CancellationToken token) => (await LoadSelectionAsync(token))?.Fingerprint;

    internal async Task<Selection?> LoadSelectionAsync(CancellationToken token)
    {
        if (!File.Exists(SelectionPath))
        {
            return null;
        }
        var selected = await JsonStore.ReadBoundedAsync<Selection>(SelectionPath, 1024, Code("BINDING"), token);
        if (!Matches(device, selected.Model) || selected.Fingerprint is not { Length: 64 } fingerprint ||
            !fingerprint.All(Uri.IsHexDigit) || !File.Exists(ChipPath(fingerprint)))
        {
            return null;
        }
        var chip = await JsonStore.ReadBoundedAsync<Selection>(ChipPath(fingerprint), 1024, Code("BINDING"), token);
        return chip == selected ? selected : null;
    }

    internal static string[] ModelsFor(string device)
    {
        var catalog = Gd(device) ? VendorGdTarget.Models : VendorPyHardware.Models;
        return catalog.Where(part => Matches(device, part)).Order(StringComparer.Ordinal).ToArray();
    }

    private static bool Matches(string device, string? marking)
    {
        if (string.IsNullOrWhiteSpace(marking))
        {
            return false;
        }
        // 仅允许已知完整型号。不能把容量宏本身当作丝印，也不能重复移除 TR/TU。
        if (Py32PackTarget.IsGroup(device))

        {
            return marking == Canonical(marking) && VendorPyHardware.CapacityGroup(marking) == device;
        }
        // 短 Dname 不能代替用户核实的完整订货号。只保存目录中与短名、启动组均一致的实物型号。
        var model = Canonical(device);
        if (VendorGdTarget.FindMdk(model) is { } group)

        {
            return marking.StartsWith(model, StringComparison.Ordinal) && VendorGdTarget.Find(marking) == group;
        }
        return marking == model;
    }

    internal void CheckMarking(string marking)
    {
        if (string.IsNullOrWhiteSpace(marking) || !Matches(device, Canonical(marking.Trim())))

        {
            throw new StudioXException(Code("MARKING"), $"实物料号与工程 {device} 不一致，未绑定芯片。请核对封装、容量和版本后缀。");
        }
    }

    internal async Task<string> BindAsync(string marking, string identity, CancellationToken token)
    {
        CheckMarking(marking);
        var fingerprint = Fingerprint(identity);
        var selected = new Selection(Canonical(marking.Trim()), fingerprint);
        var path = ChipPath(fingerprint);
        // 调用方持有跨进程探针租约。先登记单颗芯片，再原子切换工程选择。
        if (File.Exists(path))
        {
            var known = await JsonStore.ReadBoundedAsync<Selection>(path, 1024, Code("BINDING"), token);
            if (known != selected)

            {
                throw new StudioXException(Code("ID_CONFLICT"), "这颗芯片已绑定其他料号，不能覆盖。请核对实物丝印和工程目标。");
            }
        }
        else

        {
            await JsonStore.WriteAsync(path, selected, token);
        }
        await JsonStore.WriteAsync(SelectionPath, selected, token);
        return fingerprint;
    }

    internal string Fingerprint(string identity)
    {
        identity = identity.ToUpperInvariant();
        // GD32F30x 的 96 位 UID 无普冉的固定字节，不能只比对前缀或把错误读数登记成芯片。
        var valid = Gd(device)
            ? identity.Length == 24 && !identity.All(c => c == '0') && !identity.All(c => c == 'F')
            : identity.Length == 32 && identity[..8] is not ("00000000" or "FFFFFFFF") && identity.EndsWith("78", StringComparison.Ordinal);
        if (!valid || !identity.All(Uri.IsHexDigit))

        {
            throw new StudioXException(Code("IDENTITY"), "芯片 UID 无效，未连接下载或调试会话。");
        }
        return Hash(identity);
    }
}
