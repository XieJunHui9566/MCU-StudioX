namespace StudioX.Updater;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

/// <summary>本机补丁仅由同一 Windows 用户签发。验证只使用本机已有密钥。</summary>
internal sealed class LocalUpdateKey : IUpdateSignatureVerifier
{
    private readonly string path;
    private const int KeyLimit = 16 * 1024;
    private const uint NoUi = 1;
    private const DSASignatureFormat SignatureFormat = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    internal LocalUpdateKey() : this(DefaultDirectory())
    {
    }

    // 隔离验收使用独立目录，正式命令行不接收密钥路径。
    internal LocalUpdateKey(string directory)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("本机补丁需要 Windows 用户密钥。");
        }
        var root = Path.GetFullPath(directory);
        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new IOException("补丁密钥目录必须位于本机。");
        }
        path = Path.Combine(root, "local-ecdsa-p256-v1.dpapi");
    }

    private static string DefaultDirectory()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(user))
        {
            throw new IOException("无法定位当前用户的本地应用数据目录。");
        }
        return Path.Combine(user, "MCUStudioX", "updates");
    }

    internal byte[] Sign(byte[] plan)
    {
        using var key = Open(create: true);
        return key.SignData(plan, HashAlgorithmName.SHA256, SignatureFormat);
    }

    public void Verify(byte[] plan, byte[] signature)
    {
        using var key = Open(create: false);
        if (!key.VerifyData(plan, signature, HashAlgorithmName.SHA256, SignatureFormat))

        {
            throw new InvalidDataException("补丁签名验证失败，文件已变化或签发密钥与当前用户不符。");
        }
    }

    private void RejectLinks()
    {
        // 即使密钥和最末级目录尚不存在，也要向上检查每一级已有目录。
        for (var item = path; item != null; item = Path.GetDirectoryName(item))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(item);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)

            {
                throw new IOException("本机补丁密钥路径含链接，已停止操作。" + item);
            }
        }
    }

    private ECDsa Open(bool create)
    {
        RejectLinks();
        if (!File.Exists(path))
        {
            if (!create)
            {
                throw new FileNotFoundException("当前用户没有本机补丁验证密钥，未创建新密钥。", path);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            RejectLinks();
            using var generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var plaintext = generated.ExportPkcs8PrivateKey();
            try
            {
                var encrypted = Transform(plaintext, protect: true);
                try
                {
                    NewUpdateFile.Write(path, stream => stream.Write(encrypted));
                }
                catch (IOException) when (File.Exists(path))
                {
                    // 首次签发并发时仅采用已发布的那一把，下面重新读取并验证。
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
            RejectLinks();
        }

        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > KeyLimit)
        {
            throw new InvalidDataException("本机补丁密钥文件长度异常。");
        }
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        var secret = Transform(data, protect: false);
        try
        {
            var key = ECDsa.Create();
            try
            {
                key.ImportPkcs8PrivateKey(secret, out var consumed);
                if (consumed != secret.Length || key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)

                {
                    throw new CryptographicException("本机补丁密钥格式无效，要求 ECDSA P-256。");
                }
                return key;
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    // DPAPI 默认限定当前用户。禁用交互，不设置 LOCAL_MACHINE，私钥明文不落盘。
    private static byte[] Transform(byte[] bytes, bool protect)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        DataBlob output = default;
        try
        {
            var input = new DataBlob { Length = bytes.Length, Pointer = handle.AddrOfPinnedObject() };
            var ok = protect
                ? CryptProtectData(ref input, "MCU StudioX local update v1", 0, 0, 0, NoUi, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, NoUi, out output);
            if (!ok)
            {
                var cause = new Win32Exception(Marshal.GetLastWin32Error());
                throw new CryptographicException("Windows 无法处理当前用户的补丁密钥。" + cause.Message, cause);
            }
            var result = new byte[output.Length];
            Marshal.Copy(output.Pointer, result, 0, output.Length);
            return result;
        }
        finally
        {
            handle.Free();
            if (output.Pointer != 0)
            {
                if (!protect)
                {
                    Marshal.Copy(new byte[output.Length], 0, output.Pointer, output.Length);
                }
                LocalFree(output.Pointer);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public nint Pointer;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("Crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, nint entropy, nint reserved,
        nint prompt, uint flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("Crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, nint description, nint entropy, nint reserved,
        nint prompt, uint flags, out DataBlob output);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("Kernel32.dll", ExactSpelling = true)]
    private static extern nint LocalFree(nint pointer);
}
