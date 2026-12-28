`timescale 1ns/1ps
module tb_fabric;
    reg clk=0, rst=0, key=0, wr=0, rx=1;
    reg [1:0] trans=0;
    reg [31:0] addr=0, data=0;
    wire [31:0] rd;
    wire ready, err, high, low, de, tx, sck, cs, spu;
    tri1 dq;
`ifdef FABRIC_STORE
    reg device_low=0;
    assign dq=device_low ? 1'b0 : 1'bz;
`endif
    wire line_rx = de ? tx : rx;
    always #2.5 clk=~clk;
    reg bus_clk=0;
    always #5 bus_clk=~bus_clk;
`ifdef ROUTED
    wire [7:0] keys={7'b0,key};
    assign rd=dut.rv32.mem_ahb_hrdata;
    assign ready=dut.rv32.mem_ahb_hreadyout;
    assign err=dut.rv32.mem_ahb_hresp;
    initial begin
        force dut.gclksw_gclk.outclk=clk;
`ifdef FABRIC_STORE
        force dut.bus_clk_gclk.outclk=bus_clk;
`endif
        force dut.rv32.resetn_out=rst;
        force dut.rv32.mem_ahb_haddr=addr;
        force dut.rv32.mem_ahb_hwrite=wr;
        force dut.rv32.mem_ahb_htrans=trans;
        force dut.rv32.mem_ahb_hwdata=data;
        force dut.rv32.mem_ahb_hready=ready;
        force dut.rv32.mem_ahb_hsize=3'd2;
        force dut.rv32.gpio4_io_out_data=keys;
        force dut.rv32.gpio4_io_out_en=8'b1;
    end
    pins dut(
`else
    user_logic dut(.sys_clock(clk),.resetn(rst),.stop(1'b0),.bus_clock(bus_clk),
        .ip_key_in(key),
        .mem_ahb_htrans(trans),.mem_ahb_hwrite(wr),.mem_ahb_haddr(addr),
        .mem_ahb_hready(ready),.mem_ahb_hsize(3'd2),.mem_ahb_hwdata(data),
        .mem_ahb_hrdata(rd),.mem_ahb_hreadyout(ready),.mem_ahb_hresp(err),
`endif
        .ip_drive_high(high),.ip_drive_low(low),
        .ip_axis_a0(1'b0),.ip_axis_b0(1'b0),.ip_axis_a1(1'b0),.ip_axis_b1(1'b0),
        .ip_axis_a2(1'b0),.ip_axis_b2(1'b0),.ip_axis_a3(1'b0),.ip_axis_b3(1'b0),
        .ip_line_tx(tx),.ip_line_rx(line_rx),.ip_line_de(de),
        .ip_bus_sck(sck),.ip_bus_cs(cs),.ip_bus_miso(1'b1),
        .ip_sensor_dq(dq),.ip_sensor_spu(spu));
    task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
    task transfer; input write_en; input [11:0] offset; input [31:0] payload;
        integer waits;
        begin
            addr=32'h60010000+offset; trans=2; wr=write_en; data=~payload; tick(1);
            trans=0; wr=0; data=payload;
            tick(3);
            if({ready,err}!==2'b00) $fatal(1,"early response");
            tick(1);
`ifdef FABRIC_STORE
            if (offset>16) begin
                if (ready!==0) $fatal(1,"missing M9K wait");
                waits=0;
                while (ready===0 && waits<20) begin
                    if (err!==0) $fatal(1,"M9K error during wait");
                    tick(1); waits=waits+1;
                end
            end
`endif
            if({ready,err}!==2'b10) $fatal(1,"transfer");
        end
    endtask
    task idle;
        begin
            if({high,low,spu,de,tx,cs,sck,dq}!==8'b00001111) $fatal(1,"unsafe idle");
        end
    endtask
`ifdef FABRIC_STORE
`ifndef ROUTED
    // An AHB reset may discard the response but cannot retract a BUSCLK request.
    reg held = 0;
    reg [40:0] bundle;
    wire [40:0] current_bundle = {dut.sx_ip_u_regs.writing, dut.sx_ip_u_regs.row, dut.sx_ip_u_regs.payload};
    always @(negedge clk) begin
        if (held && current_bundle !== bundle) $fatal(1,"M9K request changed before reply");
        held <= dut.sx_ip_u_regs.busy;
        bundle <= current_bundle;
    end
`endif
    // A reset issued over AHB must sample the open-drain pad 70 us after
    // release, even while the shared bank is servicing memory transfers.
    task check_presence;
        realtime start;
        begin
            transfer(1,20,32'hcafe1234);
            transfer(1,12,32'h80000000);
            @(negedge dq); start=$realtime;
            @(posedge dq);
            if ($realtime-start!=500000 || spu!==0) $fatal(1,"reset pulse");
            tick(4800); device_low=1;
            tick(9000); transfer(0,12,0);
            if (rd!==32'h80000000) $fatal(1,"early presence %h",rd);
            transfer(0,20,0);
            if (rd!==32'hcafe1234) $fatal(1,"M9K during presence");
            tick(270); transfer(0,12,0);
            if (rd!==32'h81000000) $fatal(1,"missed presence %h",rd);
            tick(14000); device_low=0;
            tick(72000); transfer(0,12,0);
            if (rd!==32'h45000000 || spu!==0) $fatal(1,"presence result %h",rd);
        end
    endtask
    // Reset for exactly one SYSCLK, including when the memory request is
    // still crossing BUSCLK. The very next transfer must see an empty bank.
    integer reset_delay;
    task reset_store(input integer delay_ticks);
        begin
            addr=32'h60010014; wr=1; trans=2; tick(1);
            wr=0; trans=0; data=32'hcafe0000+delay_ticks; tick(delay_ticks);
            rst=0; data=~data; tick(1);
            if ({ready,err}!==2'b10) $fatal(1,"reset response at tick %d",delay_ticks);
            rst=1;
            transfer(0,20,0);
            if (rd!==0) $fatal(1,"stale completion at tick %d",delay_ticks);
            transfer(1,20,32'habcd0000+delay_ticks);
            transfer(0,20,0);
            if (rd!==32'habcd0000+delay_ticks) $fatal(1,"lost new write at tick %d",delay_ticks);
            transfer(0,24,0);
            if (rd!==0) $fatal(1,"adjacent word became valid at tick %d",delay_ticks);
        end
    endtask
    task reject_access(input write_en, input [31:0] offset);
        begin
            addr=32'h60010000+offset; wr=write_en; trans=2; tick(1);
            addr=0; wr=0; trans=0; data=32'hffffffff; tick(3);
            if ({ready,err}!==2'b01) $fatal(1,"missing first ERROR %h",offset);
            tick(1);
            if ({ready,err}!==2'b11) $fatal(1,"missing final ERROR %h",offset);
        end
    endtask
`ifndef WIDE
    realtime released;
    always @(posedge dq) released = $realtime;
    // Observe the pins while AHB services SPI, 1-Wire and both M9K words.
    // Check every clock of the 8E1 frame, including both DE margins.
    reg frame_checked=0, burst_checked=0;
    task check_line(input level, input integer cycles);
        begin
            repeat(cycles) begin
                if ({de,tx}!=={1'b1,level}) $fatal(1,"UART DE/TX at %t",$time);
                tick(1);
            end
        end
    endtask
    task check_frame(input [7:0] value);
        integer k;
        reg [10:0] frame;
        begin
            frame={1'b1,^value,value,1'b0};
            for(k=0;k<11;k=k+1) check_line(frame[k],1736);
        end
    endtask
    initial begin : check_direction
        wait(rst===1); @(posedge de); tick(1);
        check_line(1,40);
        check_frame(8'ha5);
        check_line(1,40);
        if ({de,tx}!==2'b01) $fatal(1,"late DE release");
        frame_checked=1;
        // No gap or second lead when the next byte is already queued.
        @(posedge de); tick(1);
        check_line(1,40);
        check_frame(8'h55);
        check_frame(8'h80);
        check_line(1,40);
        if ({de,tx}!==2'b01) $fatal(1,"late DE release after burst");
        burst_checked=1;
    end
    // Exercise real pad outputs for a complete center-aligned period.
    // Count both 20-clock dead intervals, independent of the start phase.
    task check_pwm(input integer duty);
        integer h, l, gap;
        begin
            transfer(1,0,32'h10000+duty);
            tick(20000);
            transfer(0,64,0); if(rd!==32'h80123456) $fatal(1,"M9K while PWM active");
            h=0; l=0; gap=0;
            repeat(10000) begin
                case ({high,low})
                    2'b10: h=h+1;
                    2'b01: l=l+1;
                    2'b00: gap=gap+1;
                    default: $fatal(1,"overlap or unknown PWM");
                endcase
                tick(1);
            end
            if (h!=2*duty-20 || l!=2*(5000-duty)-20 || gap!=40)
                $fatal(1,"PWM duty %d high %d low %d blank %d",duty,h,l,gap);
        end
    endtask
    task receive_byte(input [7:0] value);
        integer k;
        begin
            rx=0; tick(1736);
            for(k=0;k<8;k=k+1) begin rx=value[k]; tick(1736); end
            rx=^value; tick(1736);
            rx=1; tick(1736);
        end
    endtask
`endif
`endif
`ifdef WIDE
`ifndef ROUTED
    // Check both turns and a non-power-of-two 16-bit reload.
    wire [15:0] test_ramp;
    sx_ip_pwm_timebase #(.SPAN(32769),.WIDTH(16),.CENTER(1)) test_timer(
        .clk(clk),.resetn(rst),.ramp(test_ramp),.boundary(),.mark());
    integer n;
`endif
`endif
    initial begin
        tick(6); rst=1; tick(12); idle();
`ifdef FABRIC_STORE
        transfer(1,20,32'hdeadbeef);
        transfer(1,64,32'h80123456);
        reject_access(1,68);
        // Same low five word address bits as PWM, UART, STATUS and M9K.
        reject_access(1,32'h80);
        reject_access(1,32'h84);
        reject_access(1,32'h90);
        reject_access(1,32'h94);
        reject_access(0,32'h94);
        reject_access(1,32'h1014);
        reject_access(1,21);
        transfer(0,0,0); if(rd!==0) $fatal(1,"rejected write aliased PWM");
        transfer(0,16,0); if(rd[19:16]!==0) $fatal(1,"rejected write aliased STATUS");
        transfer(0,20,0); if(rd!==32'hdeadbeef) $fatal(1,"rejected write aliased M9K");
        transfer(0,24,0); if(rd!==0) $fatal(1,"unwritten M9K");
        idle();
`endif
        transfer(1,0,32'hfffe0123);
        transfer(1,16,1);
        transfer(0,0,0); if(rd!==32'h123) $fatal(1,"control mask");
        transfer(0,4,0); if(rd[31:29]!==3'b001) $fatal(1,"UART idle");
        transfer(0,8,0); if(rd[31:29]!==3'b001) $fatal(1,"SPI idle");
        transfer(0,12,0); if(rd[31:26]!==6'b001001) $fatal(1,"DQ idle");
        key=1; tick(75);
        transfer(0,16,0);
        if(rd[19:16]!==4'b0001) $fatal(1,"encoder selection");
`ifndef WIDE
        if(rd[24:23]!==3) $fatal(1,"65-cycle filter");
        transfer(1,16,32'h01000000);
        transfer(0,16,0);
        if(rd[24:23]!==1 || rd[19:16]!==1) $fatal(1,"W1C collision");
`ifdef FABRIC_STORE
        // Interrupt an incoming frame at a nonzero bit index. Echo the
        // transmitted frame and then receive a fresh 8E1 byte.
        rx=0; tick(2*1736);
        rx=1;
`endif
`endif
        transfer(1,4,32'h800000a5);
        transfer(1,8,32'h80981234);
        transfer(1,12,32'h80000500);
`ifdef FABRIC_STORE
        transfer(0,20,0); if(rd!==32'hdeadbeef) $fatal(1,"first M9K word");
        transfer(0,64,0); if(rd!==32'h80123456) $fatal(1,"last M9K word");
`endif
        transfer(0,4,0); if(rd[31]!==1 || de!==1) $fatal(1,"TX");
        transfer(0,8,0); if(rd[31]!==1 || cs!==0) $fatal(1,"SPI");
        transfer(0,12,0); if(rd[31]!==1 || spu!==0) $fatal(1,"1-Wire");
        transfer(0,0,0); if(rd!==32'h123) $fatal(1,"overwrote adjacent word");
`ifdef FABRIC_STORE
`ifndef WIDE
        wait(de===0); tick(6);
        if (!frame_checked) $fatal(1,"incomplete DE window");
        transfer(0,4,0); if(rd[31:25]!==7'b0010000) $fatal(1,"echo or aborted RX %h",rd);
        receive_byte(8'h97);
        transfer(0,4,0); if(rd!==32'h60000097) $fatal(1,"RX restart %h",rd);
        transfer(1,4,32'h40000000);
        transfer(0,64,0); if(rd!==32'h80123456) $fatal(1,"RX corrupted M9K");
        transfer(1,4,32'h80000055);
        // The first byte owns the queue until the start bit is launched.
        transfer(0,4,0); if(rd[31:29]!==3'b100) $fatal(1,"missing TX lead");
        @(negedge tx); tick(1);
        transfer(0,4,0); if(rd[31:29]!==3'b101) $fatal(1,"TX queue not ready");
        transfer(1,4,32'h80000080);
        check_pwm(1250);
        check_pwm(4097);
        if (!burst_checked) $fatal(1,"incomplete TX burst");
        transfer(0,4,0); if(rd[31:25]!==7'b0010000) $fatal(1,"burst status %h",rd);
        @(posedge spu);
        if(dq!==1 || $realtime-released!=5005) $fatal(1,"power window");
        tick(2);
        transfer(0,12,0); if(!rd[31] || !rd[23]) $fatal(1,"power status");
        transfer(0,20,0); if(rd!==32'hdeadbeef || spu!==1) $fatal(1,"powered M9K read");
`endif
`endif
        // Reset while a control transfer is pending. No delayed write may survive.
        trans=2; wr=1; addr=32'h60010000; tick(1); trans=0; data=32'h10001; tick(2);
        rst=0; tick(4); idle(); rst=1; key=0; tick(12);
        transfer(0,0,0); if(rd!==0) $fatal(1,"reset write");
`ifdef FABRIC_STORE
        transfer(0,20,0); if(rd!==0) $fatal(1,"stale M9K word");
        for (reset_delay=1; reset_delay<=15; reset_delay=reset_delay+1)
            reset_store(reset_delay);
        check_presence();
`endif
        idle();
`ifdef WIDE
`ifndef ROUTED
        while(test_ramp!==0) tick(1);
        while(test_ramp===0) tick(1);
        for(n=1;n<65538;n=n+1) begin
            if(test_ramp!==(n<32769 ? n : 65537-n)) $fatal(1,"wide phase %d",n);
            tick(1);
        end
        if(test_ramp!==0) $fatal(1,"wide reload");
        tick(1);
        if(test_ramp!==1) $fatal(1,"wide repeat");
`endif
`endif
        $display("FABRIC_OK"); $finish;
    end
endmodule
