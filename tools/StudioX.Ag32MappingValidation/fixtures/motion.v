`timescale 1ns/1ps
module tb_user_logic;
    reg clk=0, resetn=0;
    always #2.5 clk=~clk;
    reg [7:0] ab=8'b11000000;
    reg [1:0] trans=0;
    reg wr=0;
    reg [31:0] addr=0, data=0;
    wire [31:0] rd;
`ifdef TEST_GPIO
    localparam SCALE=2;
`else
    localparam SCALE=1;
`endif
    wire ready, err, high, low;
    wire [4:0] sweep_ok;
    pwm_sweep #(8, 0, 0) edge8(clk, resetn, sweep_ok[0]);
    pwm_sweep #(9, 0, 1) edge9(clk, resetn, sweep_ok[1]);
    pwm_sweep #(8, 1, 1) center8(clk, resetn, sweep_ok[2]);
    pwm_sweep #(17, 1, 2) center17(clk, resetn, sweep_ok[3]);
    pwm_sweep #(33, 1, 7) center33(clk, resetn, sweep_ok[4]);
    user_logic dut(.sys_clock(clk), .resetn(resetn), .bus_clock(clk), .stop(1'b0),
`ifdef TEST_GPIO
        .ip_axis_ab0(ab[1:0]), .ip_axis_ab1(ab[3:2]),
`else
        .ip_axis_a0(ab[1]), .ip_axis_b0(ab[0]), .ip_axis_a1(ab[3]), .ip_axis_b1(ab[2]),
        .ip_axis_a2(ab[5]), .ip_axis_b2(ab[4]), .ip_axis_a3(ab[7]), .ip_axis_b3(ab[6]),
`endif
        .ip_drive_high(high), .ip_drive_low(low),
        .mem_ahb_htrans(trans), .mem_ahb_hready(ready), .mem_ahb_hwrite(wr),
        .mem_ahb_haddr(addr), .mem_ahb_hsize(3'd2), .mem_ahb_hwdata(data),
        .mem_ahb_hreadyout(ready), .mem_ahb_hresp(err), .mem_ahb_hrdata(rd));

    task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
    task transfer; input write_en; input [4:0] offset; input [31:0] value;
        begin
            addr=32'h60010000+offset; trans=2; wr=write_en; data=~value; tick(1);
            wr=0; trans=0; data=value; tick(4);
            if ({ready,err} !== 2'b10) $fatal(1,"AHB transfer");
        end
    endtask
    task position; input integer n; input [15:0] expected; input reverse, invalid;
        begin
            transfer(1,16,1<<n); transfer(0,16,0);
            if (rd[22:0] !== {reverse,invalid,1'b1,4'b0001<<n,expected})
                $fatal(1,"ch=%d expected=%h status=%h",n,expected,rd);
        end
    endtask

    wire edge_h, edge_l, edge_cycle;
    wire filter_ok;
    encoder_filter_check filter_check(clk, resetn, filter_ok);
    // Minimum legal dwell. Cross every nibble carry and reverse through zero.
    reg [1:0] fast_ab=0;
    wire [22:0] fast_status;
    sx_ip_encoder #(.CHANNELS(1), .SAMPLES(2), .WIDTH(1), .DIV_BITS(0)) fast(
        .clk(clk), .resetn(resetn), .ab(fast_ab), .command(8'd1),
        .status(fast_status), .step(), .error(), .reverse());
    integer k;
    reg checked=0;
    initial begin
        wait(resetn); tick(15);
        for (k=1; k<=4096; k=k+1) begin
            fast_ab={k[1], k[0]^k[1]}; tick(2);
        end
        tick(12);
        if (fast_status[15:0] !== 16'h1000 || fast_status[22:20] !== 3'b001) $fatal(1,"fast forward");
        for (k=4095; k>=-1; k=k-1) begin
            fast_ab={k[1], k[0]^k[1]}; tick(2);
        end
        tick(12);
        if (fast_status[15:0] !== 16'hffff || fast_status[22:20] !== 3'b101) $fatal(1,"fast reverse");
        // Alternate full-width carry and borrow with no idle samples.
        repeat (8) begin
            fast_ab=2'b00; tick(2);
            fast_ab=2'b10; tick(2);
        end
        fast_ab=2'b00; tick(12);
        if (fast_status[15:0] !== 0 || fast_status[22:20] !== 3'b001) $fatal(1,"fast turnaround");
        checked=1;
    end
    reg [15:0] edge_duty=5;
    sx_ip_pwm #(.SPAN(16), .CENTER(0), .DEAD(0), .WIDTH(4), .TIMER_BITS(1)) edge_check(
        .clk(clk), .resetn(resetn), .enable(1'b1), .brake(1'b0), .duty(edge_duty),
        .high(edge_h), .low(edge_l), .fault(), .cycle(edge_cycle));

    integer i, h, l, idle;
    task cycle_check; input integer expected_h, expected_l;
        begin
            while(!dut.sx_ip_drive_cycle) tick(1);
            h=0; l=0;
            for(i=0; i<10000; i=i+1) begin
                if(dut.sx_ip_drive_cycle !== (i==0)) $fatal(1,"PWM period");
                h=h+high; l=l+low; tick(1);
            end
            if(h!==expected_h || l!==expected_l || !dut.sx_ip_drive_cycle)
                $fatal(1,"duty high=%d low=%d",h,l);
        end
    endtask
    reg prev_h=0, prev_l=0;
    always @(negedge clk) begin
        if (high && low) $fatal(1,"overlap");
        if (high || low) begin
            if (((prev_h && low) || (prev_l && high)) && idle<20) $fatal(1,"dead time");
            idle=0; prev_h=high; prev_l=low;
        end else idle=idle+1;
    end

    initial begin
        tick(5); resetn=1; tick(200);
        if(SCALE==1) position(3,0,0,0); // starting at 11 must not count
        ab[1:0]=1; tick(60); ab[1:0]=0; tick(180); position(0,0,0,0);
        ab[3:0]=4'b1001; tick(160); ab[3:0]=4'b1111; tick(160);
        ab[3:0]=4'b0110; tick(160); ab[3:0]=0; tick(160);
        position(0,4,0,0); position(1,16'hfffc,1,0);
        if(SCALE==1) position(2,0,0,0);
        ab[3:0]=4'b0110; tick(160);
        position(0,3,1,0); position(1,16'hfffd,0,0);
        while(!edge_cycle) tick(1);
        for(i=0;i<16;i=i+1) begin
            if(i==2) edge_duty=10;
            if(edge_h !== (i<5) || edge_l !== (i>=5)) $fatal(1,"mid-cycle change");
            tick(1);
        end
        if(!edge_cycle) $fatal(1,"edge period");
        for(i=0;i<16;i=i+1) begin
            if(edge_h !== (i<10)) $fatal(1,"edge update");
            tick(1);
        end
`ifdef TEST_THREE
        // An oversized duty must saturate high rather than wrap to zero.
        transfer(1,4,32'h18000); transfer(1,8,32'h10000);
        transfer(0,8,0); if(rd!==32'h10000) $fatal(1,"third register");
`endif
        transfer(1,0,32'hfffe0000); transfer(0,0,0);
        if(rd!==0) $fatal(1,"unused PWM bits must read zero");
        transfer(1,0,32'h10000+2000*SCALE);
        while(!dut.sx_ip_drive_cycle) tick(1);
        tick(10000); cycle_check(3980,5980);
`ifdef TEST_THREE
        if({dut.ip_drive2_high,dut.ip_drive2_low,dut.ip_drive3_high,dut.ip_drive3_low} !== 4'b1001)
            $fatal(1,"independent duty words");
`endif
        transfer(1,0,32'h10000); tick(20000); cycle_check(0,10000);
        transfer(1,0,32'h10000+5000*SCALE); tick(20000); cycle_check(10000,0);
        ab[1:0]=1; tick(180); // 10 -> 01, two bits changed
        position(0,3,1,1);
        if(!rd[28] || high || low) $fatal(1,"brake");
`ifdef TEST_THREE
        if(rd[30:28]!==3'b111 || dut.ip_drive2_high || dut.ip_drive2_low || dut.ip_drive3_high || dut.ip_drive3_low)
            $fatal(1,"common brake");
`endif
        transfer(1,16,16); position(0,3,1,0); tick(11000);
        if(high || low || !dut.sx_ip_drive_fault) $fatal(1,"fault must latch");
        transfer(1,0,0); tick(4);
        if(high || low || dut.sx_ip_drive_fault) $fatal(1,"disable");
        transfer(1,0,32'h10000+2500*SCALE); tick(21000);
        cycle_check(4980,4980);
        resetn=0; tick(1);
        if (high || low) $fatal(1,"reset");
        if (!checked) $fatal(1,"minimum dwell check incomplete");
        if (filter_ok!==1) $fatal(1,"sampled filter check incomplete");
        if (sweep_ok!==5'b11111) $fatal(1,"PWM duty sweep incomplete");
        $display("MOTION_IP_OK"); $finish;
    end
endmodule

// Five consecutive samples, not five raw clock edges. An unsampled
// excursion must not restart the count. A sampled reversal must do so.
module encoder_filter_check(input wire clk, resetn, output reg complete);
    reg sample=0;
    reg [1:0] ab=0;
    wire [15:0] position;
    wire valid, reverse, error, step;
    sx_ip_quad_channel #(.SAMPLES(5), .WIDTH(3)) dut(
        .clk(clk), .resetn(resetn), .sample(sample), .clear_error(1'b0), .ab(ab),
        .position(position), .valid(valid), .reverse(reverse), .error(error), .step(step));
    task observe(input [1:0] pair, input expected_valid, input expected_step);
        begin
            ab=pair;
            repeat(3) @(negedge clk);
            sample=1; @(negedge clk); sample=0;
            @(negedge clk);
            if (step!==0) $fatal(1,"early encoder step");
            @(negedge clk);
            if ({valid,step,error}!=={expected_valid,expected_step,1'b0})
                $fatal(1,"encoder acceptance edge");
        end
    endtask
    initial begin
        complete=0;
        wait(resetn); @(negedge clk);
        repeat(4) observe(0,0,0);
        observe(0,1,0);
        repeat(4) observe(1,1,0);
        observe(0,1,0);
        repeat(2) observe(1,1,0);
        ab=3; repeat(4) @(negedge clk);
        repeat(2) observe(1,1,0);
        observe(1,1,1);
        repeat(6) observe(1,1,0);
        if (position!==1 || reverse!==0) $fatal(1,"encoder repeated a stable pair");
        complete=1;
    end
endmodule

// Reference only the externally visible period. Sweep all thresholds,
// including both repeated endpoints, saturation and pulses shorter than DEAD.
module pwm_sweep #(parameter SPAN=8, CENTER=1, DEAD=0)(
    input wire clk, resetn, output reg complete
);
    localparam PERIOD=SPAN*(CENTER+1);
    reg [15:0] duty=0;
    wire high, low, cycle;
    sx_ip_pwm #(.SPAN(SPAN),.CENTER(CENTER),.WIDTH($clog2(SPAN)),
        .DEAD(DEAD),.TIMER_BITS(DEAD<2 ? 1 : $clog2(DEAD))) dut(
        .clk(clk),.resetn(resetn),.enable(1'b1),.brake(1'b0),.duty(duty),
        .base_ramp(16'd0),.base_boundary(1'b0),.base_mark(1'b0),
        .high(high),.low(low),.fault(),.cycle(cycle));
    integer v, t, ramp, blank, active;
    reg demand, previous;
    reg [1:0] expected;
    initial begin
        complete=0;
        wait(resetn);
        while (cycle!==1) @(negedge clk);
        repeat(PERIOD) @(negedge clk);
        previous=0; blank=0;
        for (v=0;v<=SPAN+3;v=v+1) begin
            active=duty;
            for (t=0;t<PERIOD;t=t+1) begin
                // Change the next duty after the current cycle has begun.
                if (t==1) duty=v==SPAN+1 ? 16'hffff : v>=SPAN+2 ? 0 : v+1;
                ramp=t<SPAN ? t : PERIOD-1-t;
                demand=ramp<active;
                if (demand!=previous) blank=DEAD;
                expected=blank>0 ? 2'b00 : demand ? 2'b10 : 2'b01;
                if (cycle!==(t==0) || {high,low}!==expected)
                    $fatal(1,"PWM span %d center %d dead %d duty %d tick %d got %b expected %b",
                        SPAN,CENTER,DEAD,active,t,{high,low},expected);
                if (blank>0) blank=blank-1;
                previous=demand;
                @(negedge clk);
            end
        end
        complete=1;
    end
endmodule
