namespace StudioX.Engine.Hdl;

/// <summary>固定的厂商原生布局布线流程；工程只提供 HDL 与 SDC，不替换下载布局。</summary>
internal static class Ag32NativeScripts
{
    // 在常规时序、覆盖率报告生成之后另列实际用户路径，不改动布局器参数或约束。
    private static readonly string PathReports = $$"""
        set ta_report_auto_constraints 0
        report_timing -setup -npaths {{Ag32ConstraintGuard.PathLimit}} -nworst {{Ag32ConstraintGuard.PathLimit}} -brief -file {{Ag32ConstraintGuard.Reports[0]}}
        report_timing -hold -npaths {{Ag32ConstraintGuard.PathLimit}} -nworst {{Ag32ConstraintGuard.PathLimit}} -brief -file {{Ag32ConstraintGuard.Reports[1]}}
        """ + "\n";

    internal static string PlaceAndRoute(bool optimizeTiming, int? seed, bool singlePass = false,
        bool localReset = false, bool auditPaths = false) => $$"""
        set sh_continue_on_error false
        set sh_echo_on_source true
        set cc_critical_as_fatal true
        {{(seed.HasValue ? "set_seed_rand " + seed.Value : "")}}
        set ::alta_work alta_db
        set_global_assignment -name ON_CHIP_BITSTREAM_DECOMPRESSION OFF
        load_architect -type $DEVICE
        alta::convert_pio_settings_cmd pins.vex "" alta_db/alta0.asf alta_db/alta0.apf alta_db/alta0.aqf
        read_design_and_pack -top pins -type vqm -ve pins.vex -sdc studiox-clocks.sdc -gclk_level {{(localReset ? 1 : 2)}} pins.vqm
        set_mode -skew basic {{(optimizeTiming ? "-effort highest -fitting timing_more" : "-effort high -fitting auto")}} -fitter full
        source studiox-gpio.asf
        place_pseudo -user_io -place_io -place_pll -place_gclk -warn_io
        place_and_route_design -quiet -retry {{(singlePass ? 0 : 3)}}
        report_timing -setup -brief -file setup.rpt
        report_timing -hold -brief -file hold.rpt
        report_timing -fmax -file fmax.rpt
        set ta_dump_uncovered 1
        report_timing -verbose 1 -coverage -file coverage.rpt
        set ta_dump_uncovered -1
        {{(auditPaths ? PathReports : "")}}write_routed_design pins_routed.v
        bitgen normal -bin pins.bin
        exit
        """;
}
