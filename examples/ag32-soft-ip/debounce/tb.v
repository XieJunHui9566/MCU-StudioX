module tb_ip;
    // record resetn din level
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    reg din=0;
    wire level;
    localparam N={{SAMPLES}};
    sx_ip_debounce #(.SAMPLES(N), .WIDTH(N<2 ? 1 : $clog2(N))) dut(.*);
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        if (N>1) begin
            din=1; @(negedge clk); din=0; repeat(3) @(negedge clk);
            if (level !== 0) $fatal(1,"glitch leaked");
        end
        din=1;
        repeat (N-1) @(negedge clk);
        if (level !== 0) $fatal(1, "short window");
        @(negedge clk);
        if (level !== 1) $fatal(1, "missed threshold");
        resetn=0; @(negedge clk);
        if (level !== 0) $fatal(1,"reset");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
