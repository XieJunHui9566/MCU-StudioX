namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using static Ag32SoftIpKind;

/// <summary>历史模板仅用于旧生成区的完整性检查。只认已发行的固定模块，不能将用户编辑当作旧版。</summary>
internal static class Ag32SoftIpLegacy
{
    private const string UnsafePwm = "CB489DB7066AC69771B42129D287FA473089D0FB3E4B61D3945BC31F066BEF89";
    private const string PriorPwm = "82B6D9D76D581F08AA89D904D96ECB3757E0FD1BF086A5199D7590480D526623";
    private const string SegmentedPwm = "ECE764630168CE55AC0AF081125C715BBF2A088BD3818E59BD72C50DFB01E653";
    private const string GatedBlankPwm = "79987FA1CAC66E6C29979580C7EF346F32277D7B981F044D14554DA43ABEA0FD";
    private const string PriorEncoderFilter = "7DD73E54905BDBB3E1FFF76E1AFA04EDB56FE00A5C0EEEBE022C0C3783355697";
    private const string PriorPwmDrive = "1654E8E8B90C0EA52175EC1F7D7AEE8DB9BA8CFC6DFE9CE14D86D51CEF39D1CA";
    private const string SharedResetPwm = "413D8D580B2C89737C2CC0AEBD7385F1DBC33DDB8C2F0046A1C79D6E58F00B3E";
    private const string PriorSlotDecode = "780ED20E94227493FABBB32CD9DBB2E185C9C121E5289674F3217EEFF1CEE3CC";
    private const string PriorPoweredSlotDecode = "D3E305BCDA5C9B99DC5C9E2E7912159EE07A8AE88D4415A0862E935E5DFBD575";
    private const string PriorLineCheck = "1A8A72E6AF0D057E1B5BA0B7C82B56A934BAE871DA5DF84041621A783CD8040F";
    private const string PriorPoweredLineCheck = "C9EF1462C45C8ADDE14E4BA8F8A243F1246C483F3D072F504F3D7562688B0F5D";
    private const string PriorPresence = "80BF7FE505C614D89401C2B1DB88450C9A5A07895489608CBA30E4FB968171F2";
    private const string PriorPoweredPresence = "ABD0769CC5EAE054FB0F0938723808E8F32FBDD7EE170648B7A8C5D87186295A";
    private const string SharedUartDe = "CBDC5F06670622A7BD6A08866FB5BD31E999CA7A282665B9E3C280F131607448";
    private const string PriorUartTx = "627D84B3FCA1CF38B5C466761E1A8F505792A390E6115D30213E1A8B9E661F47";
    private const string GatedUartTx = "479E122B87C4A0DB2D7AFF6CE4C41E2B55FFF4A52661DECD27005806A4261C0A";
    private const string PriorWire = "0A2F6FF60965DA967A70A3226C5142AECBE5A13BFC2C653A8D8D419960F10968";
    private const string PriorPoweredWire = "271C9E9B03B63715FB8D3100759FBF05DADE54AEF333D5DC1404A56842848D93";
    private const string PriorUart = "54F500B254AE832144C39D6EBCAE05BC060C0CD568ECAA9C9F8FD446CB754B37";
    private const string PriorSpi = "120C8CDE9904D30B41D40ABAE4E73CFAD512F202BDA360776BFCCB86E426A1A5";

    // 在同一版端口和寄存器布局内逐个核对完整模块，兼容混挂和独立实例。
    internal static string RestorePreviousModules(string source, string library, Ag32SoftIp[] ips)
    {
        if (ips.Any(p => p.Kind == Ag32SoftIpKind.Encoder))

        {
            library = ReplaceKnown(source, library, "// Pair-wise stability filter", "module sx_ip_encoder #", PriorEncoderFilter);
        }
        if (ips.Any(p => p.Kind == Pwm))

        {
            library = ReplaceKnown(source, library, "// One counter per period", "module sx_ip_pwm #",
                            PriorPwmDrive, SharedResetPwm, GatedBlankPwm, SegmentedPwm);
        }
        if (ips.Any(p => p.Kind == Uart485))

        {
            library = ReplaceKnown(source, library, "// Half duplex.", "module sx_ip_uart485 #", GatedUartTx, PriorUartTx, SharedUartDe);
        }
        if (!ips.Any(p => p.Kind == OneWire))
        {
            return library;
        }
        // 寄生供电版连同开关保护模块一起核对，不能只匹配主机而放过另一段修改。
        var powered = ips.Any(p => p.StrongPullup);
        return ReplaceKnown(source, library, "// Standard-speed 1-Wire master.",
            powered ? "module sx_ip_onewire_power #" : "module sx_ip_onewire #",
            powered ? PriorPoweredSlotDecode : PriorSlotDecode,
            powered ? PriorPoweredLineCheck : PriorLineCheck, powered ? PriorPoweredPresence : PriorPresence);
    }

    // 旧工程未保存专用核的完整快照。只接受与当时的端口、控制协议对应的完整模块，
    // 即使找到匹配，仍由 TryStrip 逐字核对整段连线、实例和寄存器组。
    internal static string RestoreKnownModule(string source, string library, Ag32SoftIpKind kind,
        Ag32SoftIpGenerator.Revision revision)
    {
        var recent = revision is Ag32SoftIpGenerator.Revision.PriorSerial or Ag32SoftIpGenerator.Revision.PriorStoreHit;
        if (kind == Ag32SoftIpKind.Encoder)

        {
            Accept("// Pair-wise stability filter", "module sx_ip_quad_channel #",
                            "CB5ED68D9E228F3D7A548A76E66438C83BB06394DC545B0E67A5CE93BFD3DE30");
        }
        if (kind == OneWire)
        {
            var powered = library.Contains("module sx_ip_onewire_power #");
            var control = Ag32SoftIpGenerator.UsesPriorControl(revision);
            var expected = (powered, recent, control) switch
            {
                (true, true, _) => "20633DB4AE62E716EF218F297663F567983FD9AF25DF8383FBE050F80C1FA5C3",
                (true, false, false) => "433389E48F0A2C19214C60B490815EBC1BFAEDBCCCA1430EC31C3101E70E2323",
                (true, false, true) => "7CBC74E2A4B5060497F611F99071E86F85237B391CE06EB1A5D56AF75A67331B",
                (false, _, true) => "26937ABD8532F5E3991C170EB3A827BFD20B8E336E4ED31CFCE4A7770C2170D1",
                _ => "366BB4EE3D53AE46CCCCE895B1D45AFC7381AA6C329F2B1A1E0516B399A72897"
            };
            Accept("// Standard-speed 1-Wire master.", "module sx_ip_onewire #", expected);
            if (powered)

            {
                Accept("// Optional active-high", "module sx_ip_onewire_power #", recent ?
                                    "22E4E78961D95F8779F243C1C12BD4E23106B271A3E7C590F8CB172F32B11931" :
                                    "23D5CFC9592E08DEB39B3B36D46091539F0BFCE4004CF250FC1055E47CA3C236");
            }
        }
        if (kind == Uart485)

        {
            Accept("// Half duplex.", "module sx_ip_uart485 #", recent ?
                            "1BABEE9DBC20D66778670801D87B43E46C9774D1A47F22D0350F74BD1621EA51" :
                            "987F9EF87BFF9D6E1FCD8C43421A95C3D37D08F81FDD17C580D268DE2AA30832");
        }
        if (kind == Pwm)

        {
            Accept("// One counter per period", "module sx_ip_pwm #", recent ?
                            "084283FA7A0311622A729545408FC95713720BE0A4DA197602F448620A9B08A3" :
                            "EE23FB77EB7A97855B3CE5D678B1A85A285316CB32266C62CB68A566044A7D9C");
        }
        if (kind == Spi)

        {
            Accept("// Four-wire SPI master.", "module sx_ip_spi #", recent ?
                            "3AC069EC7890FAF5600371CD35B45382796A7A04FCF7930669C8D87F92BF8A3A" :
                            "75F205818667B1C67B3A36EF0BC006E5F435148D3C8AC43DB0370B905FA4C6F6");
        }
        return library;

        void Accept(string start, string module, string expected) =>
            library = ReplaceKnown(source, library, start, module, expected);
    }

    internal static string Match(string source, string library, Ag32SoftIp[] ips, out bool unsafePwm)
    {
        unsafePwm = false;
        if (ips.Any(p => p.Kind == Pwm))
        {
            var prior = Extract(source, "// Complementary PWM. SPAN", "module sx_ip_pwm #");
            var digest = Digest(prior);
            if (digest is PriorPwm or UnsafePwm)
            {
                var current = Extract(library, "// One counter per period", "module sx_ip_pwm #");
                if (current.Length > 0)
                {
                    library = library.Replace(current, prior, StringComparison.Ordinal);
                }
                unsafePwm = digest == UnsafePwm;
            }
        }
        if (ips.Any(p => p.Kind == OneWire))

        {
            Accept("// Standard-speed 1-Wire master.", "module sx_ip_onewire #", ips.Any(p => p.StrongPullup) ? PriorPoweredWire : PriorWire);
        }
        if (ips.Any(p => p.Kind == Uart485))

        {
            Accept("// Half duplex.", "module sx_ip_uart485 #", PriorUart);
        }
        if (ips.Any(p => p.Kind == Spi))

        {
            Accept("// Four-wire SPI master.", "module sx_ip_spi #", PriorSpi);
        }
        return library;

        void Accept(string start, string module, string expected) =>
            library = ReplaceKnown(source, library, start, module, expected);
    }

    private static string ReplaceKnown(string source, string library, string start, string module, params ReadOnlySpan<string> expected)
    {
        var prior = Extract(source, start, module);
        if (!expected.Contains(Digest(prior)))
        {
            return library;
        }
        var current = Extract(library, start, module);
        return current.Length == 0 ? library : library.Replace(current, prior, StringComparison.Ordinal);
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Extract(string text, string start, string module)
    {
        var pos = text.IndexOf(start, StringComparison.Ordinal);
        var decl = pos < 0 ? -1 : text.IndexOf(module, pos, StringComparison.Ordinal);
        var end = decl < 0 ? -1 : text.IndexOf("endmodule", decl, StringComparison.Ordinal);
        return end < 0 ? "" : text[pos..(end + "endmodule".Length)].ReplaceLineEndings("\n");
    }
}
