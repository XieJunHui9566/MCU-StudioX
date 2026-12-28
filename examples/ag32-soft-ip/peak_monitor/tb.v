module tb_ip;
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    localparam W={{WIDTH}}, B={{BITS}};
    reg [W-1:0] a=0,b=1,limit_control=0,mask_control=0;
    reg valid=0,limit_post=0,mask_post=0;
    wire alarm;
    wire [W-1:0] peak,mask_result;
    wire [B-1:0] hits_result;
    sx_open_peak_monitor #(.WIDTH(W),.BITS(B)) dut(.*);
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        valid=1; repeat(8) @(negedge clk);
        if (hits_result!==0 || peak!==0) $fatal(1,"mask");
        valid=0; mask_control='1; mask_post=1; @(negedge clk); mask_post=0;
        valid=1; repeat(9) @(negedge clk);
        if (peak!==1 || hits_result!==1 || alarm!==0) $fatal(1,"rising valid");
        limit_post=1; @(negedge clk);
        if (hits_result!==0) $fatal(1,"clear");
        // Two adjacent rising edges. First decide by the high half,
        // then by the low half with equal high bits, also for W=1.
        valid=0; limit_post=0; @(negedge clk);
        a=1<<(W-1); b=a-1; valid=1; @(negedge clk);
        valid=0; @(negedge clk);
        a=0; b=1; valid=1; @(negedge clk);
        if (peak!==(1<<(W-1))) $fatal(1,"upper compare");
        valid=0; repeat(2) @(negedge clk);
        if (peak!==1) $fatal(1,"lower compare");
        repeat(4) @(negedge clk);
        if (hits_result!==2) $fatal(1,"overlapped samples");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
