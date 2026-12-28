module tb_ip;
    // record resetn ab command step reverse error status
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    localparam C={{CHANNELS}}, N={{SAMPLES}}, D={{DIVIDER}}, HOLD=(N+2)*D+18;
    reg [2*C-1:0] ab=0;
    reg [7:0] command=0;
    wire [C-1:0] step, error, reverse;
    wire [22:0] status;
    sx_ip_encoder #(.CHANNELS(C), .SAMPLES(N), .DIV_BITS($clog2(D)), .WIDTH($clog2(N))) dut(.*);
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        command=1<<(C-1); @(negedge clk); command=0;
        repeat(HOLD) @(negedge clk);
        if (status[20] !== 1 || status[15:0] !== 0) $fatal(1,"invalid reference");
        ab[2*C-2]=1; @(negedge clk); ab=0; repeat(2*D+15) @(negedge clk);
        if (status[15:0] !== 0 || error !== 0) $fatal(1,"noise");
        ab[2*C-2]=1; repeat(HOLD) @(negedge clk);
        if (status[15:0] !== 1 || reverse !== 0) $fatal(1,"forward");
        ab[2*C-1-:2]=2'b10; repeat(HOLD) @(negedge clk);
        if (status[21] !== 1 || status[15:0] !== 1) $fatal(1,"illegal transition");
        command=16<<(C-1); repeat(8) @(negedge clk);
        if (error !== 0) $fatal(1,"clear");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
