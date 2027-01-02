# 只从锁定的工具中读取参数化网表。工程中的模块、信号名及文本不进入 Tcl 命令。
proc sx_has {args} {
    expr {[string length [yosys tee -q -s result.string select -list {*}$args]] > 0}
}
proc sx_map_counter {width edge reset enable} {
    set defs [list -D SX_WIDTH=$width]
    if {!$edge} { lappend defs -D SX_NEGEDGE }
    if {$reset} { lappend defs -D SX_HIGH }
    if {$enable >= 0} { lappend defs -D SX_ENABLE=$enable }
    # 用同一个行为描述生成匹配模板，分别允许普通复位线和被厂商顶层保留的复位线。
    design -push
    read_verilog -D SX_PATTERN {*}$defs Counter.v
    yosys proc
    opt
    design -save sx_plain
    setattr -set keep 1 sx_counter/rst
    design -stash sx_kept_reset
    design -pop
    extract -map %sx_plain -constports -nodefaultswaps -wire_attr init -wire_attr keep -cell_attr keep
    extract -map %sx_kept_reset -constports -nodefaultswaps -wire_attr init -wire_attr keep -cell_attr keep
    if {[sx_has t:sx_counter]} {
        select -set sx_existing a:sx_lookahead
        techmap -autoproc {*}$defs -map Counter.v t:sx_counter
        select -assert-none t:sx_counter
        if {[sx_has a:sx_lookahead @sx_existing %d]} {
            yosys log "SX_COUNTER_LOOKAHEAD width=$width edge=$edge reset=$reset enable=$enable"
        }
        select -unset sx_existing
    }
}
proc sx_counters {} {
    if {[sx_has t:sx_counter]} { return }
    techmap -map CounterNormalize.v {t:$eq} {t:$add} %u a:keep %d
    # 同一极性值在普通触发器与带使能触发器上可能是 1 位或 32 位参数。
    for {set w 24} {$w <= 64} {incr w} {
        set width [list {t:$adff} {t:$adffe} %u r:WIDTH=$w %i]
        if {![sx_has {*}$width]} { continue }
        foreach edge {0 1} {
            foreach reset {0 1} {
                set ff [list {*}$width r:CLK_POLARITY=$edge r:CLK_POLARITY=1'$edge %u %i r:ARST_POLARITY=$reset r:ARST_POLARITY=1'$reset %u %i]
                if {[sx_has {*}$ff {t:$adff} %i]} { sx_map_counter $w $edge $reset -1 }
                foreach en {0 1} {
                    if {[sx_has {*}$ff {t:$adffe} %i r:EN_POLARITY=$en r:EN_POLARITY=1'$en %u %i]} { sx_map_counter $w $edge $reset $en }
                }
            }
        }
    }
}
sx_counters
