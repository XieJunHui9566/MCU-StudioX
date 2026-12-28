module tb_ip;
    // record resetn enable brake high low fault cycle
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    localparam N={{SPAN}}, D={{DEAD}}, C={{CENTER}};
    reg enable=0, brake=0;
    wire [15:0] duty=N;
    wire high, low, fault, cycle;
    integer t;
    sx_ip_pwm #(.SPAN(N),.DEAD(D),.CENTER(C),.WIDTH($clog2(N)),.TIMER_BITS(D<2 ? 1 : $clog2(D)))
        dut(.clk(clk),.resetn(resetn),.enable(enable),.brake(brake),.duty(duty),
            .high(high),.low(low),.fault(fault),.cycle(cycle),.base_ramp(16'd0),.base_boundary(1'b0),.base_mark(1'b0));
    always @(negedge clk) if (high && low) $fatal(1,"overlap");
    initial begin
        repeat (5) @(negedge clk); resetn=1;
        // Interrupt the turn prediction with a single reset clock. After
        // the local reset and ramp registers settle, check both endpoints.
        repeat(N-2) @(negedge clk);
        resetn=0; @(negedge clk); resetn=1;
        repeat(2) @(negedge clk);
        for(t=0;t<N*(C+1);t=t+1) begin
            if (dut.ramp!==(t<N ? t : 2*N-1-t)) $fatal(1,"phase after reset %d",t);
            @(negedge clk);
        end
        if (dut.ramp!==0) $fatal(1,"phase wrap");
        enable=1;
        repeat(2*N*(C+1)+D+20) @(negedge clk);
        if (high !== 1 || low !== 0) $fatal(1,"did not arm");
        enable=0; @(negedge clk);
        if (high!==0 || low!==0) $fatal(1,"late disable");
        enable=1;
        repeat(3) begin
            @(negedge clk);
            if (high!==0 || low!==0) $fatal(1,"stale pulse after disable");
        end
        repeat(2*N*(C+1)+D+20) @(negedge clk);
        if (high!==1 || low!==0) $fatal(1,"did not restart");
        brake=1; @(negedge clk); brake=0;
        repeat(3) begin
            if (high !== 0 || low !== 0 || fault !== 1) $fatal(1,"brake latch");
            @(negedge clk);
        end
        enable=0; @(negedge clk);
        if (fault !== 0) $fatal(1,"rearm");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
