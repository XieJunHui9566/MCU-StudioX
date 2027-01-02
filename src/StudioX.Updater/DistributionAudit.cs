namespace StudioX.Updater;

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Resources;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using static UpdateFiles;

/// <summary>签发前检查公开归档。只读 PE 元数据，不加载、反射执行或解压补丁里的程序。</summary>
internal static class DistributionAudit
{
    internal static void Verify(string root, Stream archive, UpdatePayload content)
    {
        var plan = content.Plan;
        if (plan.Format != 2 || !Version.TryParse(plan.Version, out var version) ||
            version.Revision < 0 || version.ToString() != plan.Version)

        {
            throw new InvalidDataException("在线补丁的格式或产品版本不正确。");
        }
        // 已验证的计划和内容是唯一允许的信息。重建比对同时排除 ZIP 未引用区段、
        // 本地头与中央目录差异、额外字段、条目注释以及非规范的清单 JSON。
        UpdatePackage.VerifyDistributionEncoding(archive, content);
        var seen = new Dictionary<string, (string Module, HashSet<ResourceKey> Resources)>(StringComparer.Ordinal);
        foreach (var file in plan.Files)
        {
            if (!CanReplace(file.Path) || !file.Path.EndsWith(".dll", StringComparison.Ordinal))

            {
                throw new InvalidDataException("在线包只能包含已允许的第一方程序模块。");
            }
            var name = Path.GetFileName(file.Path);
            if (!seen.TryGetValue(file.After, out var next))
            {
                var bytes = content.Blobs[file.After];
                if (bytes.Length is < 512 or > MaxFile || Hash(bytes) != file.After)

                {
                    throw new InvalidDataException($"在线模块大小或内容摘要不符。{name}");
                }
                using var input = new MemoryStream(bytes, writable: false);
                using var pe = new PEReader(input);
                CheckImage(pe, bytes, name);
                CheckAssembly(pe.GetMetadataReader(), name, version);
                next = (name, Resources(pe, publishing: true));
                CheckSensitiveData(bytes, name);
                seen.Add(file.After, next);
            }
            if (name != next.Module)
            {
                throw new InvalidDataException("同一程序集不能作为不同的模块发布。");
            }
            // 同一目标模块可能被多个宿主复用，每个宿主的原件都要独立核对。
            var before = Read(At(root, file.Path));
            if (Hash(before) != file.Before)
            {
                throw new InvalidDataException($"签发基线模块内容不符。{file.Path}");
            }
            using var original = new PEReader(new MemoryStream(before, writable: false));
            if (!Resources(original, publishing: false).IsSubsetOf(next.Resources))

            {
                throw new InvalidDataException($"新模块缺少原有嵌入资源或 WPF 资源键，拒绝签发。{file.Path}");
            }
        }
        if (seen.Count != content.Blobs.Count)
        {
            throw new InvalidDataException("在线包存在未被引用的内容。");
        }
    }

    private readonly record struct ResourceKey(string Name, string? Entry);

    private static HashSet<ResourceKey> Resources(PEReader pe, bool publishing)
    {
        var names = new HashSet<ResourceKey>();
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.ManifestResources)
        {
            var resource = metadata.GetManifestResource(handle);
            var name = metadata.GetString(resource.Name);
            Add(name, null);
            if (!name.EndsWith(".g.resources", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var directory = pe.PEHeaders.CorHeader!.ResourcesDirectory;
            var offset = checked((int)resource.Offset);
            if (!resource.Implementation.IsNil || offset < 0 || offset > directory.Size - sizeof(int))

            {
                throw new InvalidDataException("WPF 资源位置无效。");
            }
            var block = pe.GetSectionData(directory.RelativeVirtualAddress).GetReader(offset, directory.Size - offset);
            var size = block.ReadInt32();
            if (size <= 0 || size > block.RemainingBytes)
            {
                throw new InvalidDataException("WPF 资源长度无效。");
            }
            using var stream = new MemoryStream(block.ReadBytes(size), writable: false);
            using var reader = new ResourceReader(stream);
            var entries = reader.GetEnumerator();
            // 只访问字符串键。读取 Current、Entry 或 Value 可能触发用户类型反序列化。
            while (entries.MoveNext())
            {
                Add(name, (string)entries.Key);
            }
        }
        return names;

        void Add(string name, string? key)
        {
            var part = key ?? name;
            if (part.Length is 0 or > 1024 || names.Count >= 8192 || !names.Add(new(name, key)))

            {
                throw new InvalidDataException("模块的资源名称或数量异常。");
            }
            if (publishing && (part.EndsWith("hram_ip.vx", StringComparison.OrdinalIgnoreCase) ||
                part.EndsWith("hram_ip.sdc", StringComparison.OrdinalIgnoreCase)))

            {
                throw new InvalidDataException("禁止将本机 HRAM 资源 hram_ip.vx 或 hram_ip.sdc 放入在线模块。");
            }
        }
    }

    private static void CheckImage(PEReader pe, byte[] bytes, string name)
    {
        var headers = pe.PEHeaders;
        var coff = headers.CoffHeader;
        var entry = Hosts.Any(h => name == h.Entry + ".dll");
        if (!pe.HasMetadata || coff.Machine != Machine.Amd64 || coff.PointerToSymbolTable != 0 ||
            coff.NumberOfSymbols != 0 || coff.Characteristics.HasFlag(Characteristics.Dll) == entry ||
            headers.PEHeader is not { Magic: PEMagic.PE32Plus, CertificateTableDirectory.Size: 0, FileAlignment: 512 } image ||
            headers.CorHeader is not { Flags: CorFlags.ILOnly } cor ||
            (cor.EntryPointTokenOrRelativeVirtualAddress != 0) != entry ||
            headers.SectionHeaders is not [{ Name: ".text" }, { Name: ".rsrc" }] ||
            headers.SectionHeaders[0].SizeOfRawData != image.SizeOfCode ||
            headers.SectionHeaders[1].VirtualSize != image.ResourceTableDirectory.Size ||
            pe.ReadDebugDirectory() is not [{ Type: DebugDirectoryEntryType.Reproducible, DataSize: 0 }])

        {
            throw new InvalidDataException($"只接受无调试信息的 win-x64 自包含发布模块。{name}");
        }

        // 不接受可追加数据的尾部、节间空洞或使用对齐填充存放的额外内容。
        var cursor = checked(headers.PEHeaderStartOffset + coff.SizeOfOptionalHeader + 40 * coff.NumberOfSections);
        if (cursor > image.SizeOfHeaders || image.SizeOfHeaders > bytes.Length ||
            bytes.AsSpan(cursor, image.SizeOfHeaders - cursor).ContainsAnyExcept((byte)0))

        {
            throw new InvalidDataException($"模块头部填充不规范。{name}");
        }
        cursor = image.SizeOfHeaders;
        foreach (var section in headers.SectionHeaders)
        {
            if (section.PointerToRawData != cursor || section.VirtualSize <= 0 ||
                section.VirtualSize > section.SizeOfRawData || section.SizeOfRawData > bytes.Length - cursor ||
                section.SizeOfRawData % image.FileAlignment != 0 || section.SizeOfRawData - section.VirtualSize >= image.FileAlignment ||
                bytes.AsSpan(cursor + section.VirtualSize, section.SizeOfRawData - section.VirtualSize).ContainsAnyExcept((byte)0))

            {
                throw new InvalidDataException($"模块含非规范区段或附加数据。{name}");
            }
            cursor += section.SizeOfRawData;
        }
        if (cursor != bytes.Length)
        {
            throw new InvalidDataException($"模块末尾含附加数据。{name}");
        }
    }

    private static void CheckAssembly(MetadataReader metadata, string name, Version version)
    {
        var identity = Path.GetFileNameWithoutExtension(name);
        if (!metadata.IsAssembly || metadata.AssemblyFiles.Count != 0 ||
            metadata.GetString(metadata.GetModuleDefinition().Name) != name)

        {
            throw new InvalidDataException($"模块不是独立程序集或文件名不符。{name}");
        }
        var assembly = metadata.GetAssemblyDefinition();
        if (metadata.GetString(assembly.Name) != identity || assembly.Version != version || !assembly.Culture.IsNil)

        {
            throw new InvalidDataException($"程序集标识或目标版本不符。{name}");
        }
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AssemblyTitleAttribute"] = identity,
            ["AssemblyCompanyAttribute"] = identity,
            ["AssemblyProductAttribute"] = identity,
            ["AssemblyConfigurationAttribute"] = "Release",
            ["AssemblyFileVersionAttribute"] = version.ToString(),
            ["AssemblyInformationalVersionAttribute"] = version.ToString(),
            ["AssemblyMetadataAttribute"] = version.ToString()
        };
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference ||
                metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent is not
                { Kind: HandleKind.TypeReference } type)

            {
                throw new InvalidDataException($"程序集包含自定义元数据。{name}");
            }
            var reference = metadata.GetTypeReference((TypeReferenceHandle)type);
            var key = metadata.GetString(reference.Name);
            var scope = metadata.GetString(reference.Namespace);
            if (scope != "System.Reflection")
            {
                if (AllowedFrameworkAttribute(scope, key, metadata.GetBlobReader(attribute.Value)))
                {
                    continue;
                }
                throw new InvalidDataException($"程序集含未允许的元数据类型。{name}");
            }
            var data = metadata.GetBlobReader(attribute.Value);
            if (!expected.Remove(key, out var value) || data.ReadUInt16() != 1 ||
                key == "AssemblyMetadataAttribute" && data.ReadSerializedString() != "StudioXProductVersion" ||
                data.ReadSerializedString() != value || data.ReadUInt16() != 0 || data.RemainingBytes != 0)

            {
                throw new InvalidDataException($"程序集的发行元数据与模块或目标版本不符。{name}");
            }
        }
        if (expected.Count != 0)
        {
            throw new InvalidDataException($"程序集缺少发行元数据。{name}");
        }
        foreach (var handle in metadata.ManifestResources)
        {
            var resource = metadata.GetManifestResource(handle);
            var path = metadata.GetString(resource.Name);
            if (!resource.Implementation.IsNil || !AllowedResource(identity, path))

            {
                throw new InvalidDataException($"模块含未允许的嵌入资源或外部文件。{name}");
            }
        }
    }

    private static bool AllowedFrameworkAttribute(string scope, string key, BlobReader data)
    {
        if (data.ReadUInt16() != 1)
        {
            return false;
        }
        // 对编译器生成的框架标签只允许其既有形状，防止把额外字符串夹在参数末尾。
        var allowed = (scope, key) switch
        {
            ("System.Runtime.CompilerServices", "CompilationRelaxationsAttribute") => data.ReadInt32() == 8,
            ("System.Runtime.CompilerServices", "ExtensionAttribute") => true,
            ("System.Diagnostics", "DebuggableAttribute") => data.ReadInt32() == 2,
            ("System.Runtime.CompilerServices", "InternalsVisibleToAttribute") =>
                data.ReadSerializedString() is { } friend && friend.StartsWith("StudioX.", StringComparison.Ordinal) &&
                friend.Length <= 96 && friend.All(c => char.IsAsciiLetterOrDigit(c) || c == '.'),
            ("System.Windows.Resources", "AssemblyAssociatedContentFileAttribute") =>
                data.ReadSerializedString() is { Length: > 0 and <= 128 } file &&
                file.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'),
            ("System.Runtime.Versioning", "TargetPlatformAttribute" or "SupportedOSPlatformAttribute") =>
                data.ReadSerializedString() == "Windows7.0",
            ("System.Runtime.Versioning", "TargetFrameworkAttribute") =>
                data.ReadSerializedString() == ".NETCoreApp,Version=v10.0",
            ("System.Runtime.CompilerServices", "RuntimeCompatibilityAttribute") => true,
            _ => false
        };
        if (!allowed)
        {
            return false;
        }
        return key switch
        {
            "RuntimeCompatibilityAttribute" => data.ReadUInt16() == 1 && data.ReadByte() == 0x54 &&
                data.ReadByte() == 0x02 && data.ReadSerializedString() == "WrapNonExceptionThrows" &&
                data.ReadByte() == 1 && data.RemainingBytes == 0,
            "TargetFrameworkAttribute" => data.ReadUInt16() == 1 && data.ReadByte() == 0x54 &&
                data.ReadByte() == 0x0e && data.ReadSerializedString() == "FrameworkDisplayName" &&
                data.ReadSerializedString() == ".NET 10.0" && data.RemainingBytes == 0,
            _ => data.ReadUInt16() == 0 && data.RemainingBytes == 0
        };
    }

    private static bool AllowedResource(string identity, string path) => identity switch
    {
        "MCU StudioX" => path == "MCU StudioX.g.resources",
        "StudioX.Application" => path is "StudioX.Application.Help.index.json" or "StudioX.DevelopmentCatalog.Publisher.pem" ||
            path.StartsWith("StudioX.Application.Help.Articles.", StringComparison.Ordinal) && path.EndsWith(".md", StringComparison.Ordinal),
        "StudioX.Packages" => path is "StudioX.Packages.Pic16Catalog.json" or "StudioX.Packages.ZephyrDeviceCatalog.json",
        "StudioX.Engine" => (path.StartsWith("StudioX.Engine.", StringComparison.Ordinal) ||
            path.StartsWith("StudioX.Ag32.", StringComparison.Ordinal)) &&
            Path.GetExtension(path) is ".asf" or ".c" or ".cfg" or ".cmake" or ".h" or ".in" or ".json" or
                ".md" or ".ps1" or ".py" or ".sdc" or ".txt" or ".v" or ".vx",
        _ => false
    };

    // 桌面诊断样例包含通用测试盘符，重点拦截用户目录、开发工作区与明确的凭据格式。
    // 命中时只报已允许的模块名，避免在发行日志中再次输出敏感值。
    private static readonly Regex Sensitive = new(
        @"[\\/]{1,4}(?:users|home|documents and settings)[\\/]{1,4}|[a-z]:[\\/]{1,4}(?:stvapp|mcu|work)[\\/]" +
        @"|-----BEGIN (?:RSA |EC |DSA |ENCRYPTED |OPENSSH |PGP )?PRIVATE KEY(?: BLOCK)?-----|<InverseQ>|PuTTY-User-Key-File-" +
        @"|(?:gh[pousr]_|github_pat_|sk-)[a-z0-9_-]{20,}|(?:AKIA|ASIA)[0-9A-Z]{16}" +
        @"|(?:api[_ -]?key|access[_ -]?token|password|secret)[""']?\s*[:=]\s*[""']?[a-z0-9_+./=-]{16,}",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static void CheckSensitiveData(ReadOnlySpan<byte> bytes, string name)
    {
        // UTF-8 中的 ASCII 标记可按字节查找。CLR 用户字符串的 UTF-16 起点可能是奇数偏移。
        const int window = 64 * 1024;
        while (!bytes.IsEmpty)
        {
            var block = bytes[..Math.Min(window + 512, bytes.Length)];
            if (Sensitive.IsMatch(Encoding.Latin1.GetString(block)) ||
                Sensitive.IsMatch(MemoryMarshal.Cast<byte, char>(block)) ||
                Sensitive.IsMatch(MemoryMarshal.Cast<byte, char>(block[1..])))

            {
                throw new InvalidDataException($"在线模块疑似含本机用户路径、私钥或访问凭据，请先审查源码。{name}");
            }
            if (bytes.Length <= window + 512)
            {
                break;
            }
            bytes = bytes[window..];
        }
    }
}
