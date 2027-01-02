using StudioX.Engine;
using StudioX.Foundation;

internal static class VendorPyChecks
{
    // 按数据手册的两张选型表核对，避免把末尾的温度代码误作容量宏。
    internal static void Verify(ProjectManifest manifest, string data)
    {
        var plan = new VendorBuildPlan("main.c", "firmware.ld", [], [], ["PY32F031x8"], ["-mcpu=cortex-m0plus", "-mthumb"],
            0x08000000, 65536, 0x20000000, 8192);
        foreach (var part in new[] { "C18T6", "C18U6", "C28U6", "H18U6", "K18T6", "K18U6", "F18P6", "L18D6",
                                     "C18T7", "K28U7", "F28L7" })
        {
            var id = "PY32F031" + part;
            var target = manifest with
            {
                DeviceId = id
            };
            var config = VendorHardware.Resolve(target, plan, data);
            if (!config.NeedsBoardBinding || config.TargetScriptText is not { } script ||
                !script.Contains("flash bank py32f031.flash py32f031 ") || !script.Contains("($density & 3) + 1) * 16 != 64") ||
                !VendorPyHardware.SameKnownModel(id, id + "TR") || VendorHardware.Supports(target with
                {
                    DeviceId = id + "-E"
                }))

            {
                throw new InvalidOperationException("Invalid PY32F031 profile " + id);
            }
        }

        var project = manifest with
        {
            DeviceId = "PY32F031F18P6"
        };
        Reject(plan with
        {
            Defines = ["PY32F030x8"]
        }, "VENDOR_CONFLICT");
        Reject(plan with
        {
            Defines = ["PY32F031x6"]
        }, "VENDOR_CONFLICT");
        Reject(plan with
        {
            Defines = ["PY32F031x8", "PY32F003x8"]
        }, "VENDOR_CONFLICT");
        Reject(plan with
        {
            FlashBytes = 32768
        }, "VENDOR_TARGET");
        Reject(plan with
        {
            RamBytes = 4096
        }, "VENDOR_TARGET");
        Console.WriteLine("PASS PY32F031 11 parts, driver, density encoding, macro and memory guards");

        void Reject(VendorBuildPlan input, string code)
        {
            try
            {
                VendorHardware.Resolve(project, input, data);
            }
            catch (StudioXException error) when (error.Code == code)
            {
                return;
            }
            throw new InvalidOperationException("Expected PY32F031 rejection " + code);
        }
    }
}
