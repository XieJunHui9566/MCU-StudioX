module tb_ip;
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    reg din=0;
    wire level;
    localparam N={{STAGES}};
    sx_ip_sync #(.STAGES(N)) dut(.*);
    integer i;
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        for (i=0; i<2; i=i+1) begin
            din=~din;
            repeat(N-1) @(negedge clk);
            if (level !== !din) $fatal(1, "early propagation");
            @(negedge clk);
            if (level !== din) $fatal(1, "late propagation");
        end
        // An in-flight edge must not escape after a synchronous reset.
        #1 din=1;
        repeat(N-1) @(negedge clk);
        resetn=0; @(negedge clk);
        if (level !== 0) $fatal(1,"reset flush");
        din=0; resetn=1;
        repeat(N+1) begin
            @(negedge clk);
            if (level !== 0) $fatal(1,"stale edge");
        end
        // Move relative to the sample edge. These are digital latency checks.
        #3 din=1;
        repeat(N) begin
            @(negedge clk);
            if (level !== 0) $fatal(1,"early phase");
        end
        @(negedge clk);
        if (level !== 1) $fatal(1,"late phase");
        resetn=0; @(negedge clk);
        if (level !== 0) $fatal(1,"high reset");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
