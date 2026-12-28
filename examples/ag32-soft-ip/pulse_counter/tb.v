module tb_ip;
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    localparam N={{VALUE}};
    reg din=0, counter_post=0;
    reg [N-1:0] counter_control=0;
    wire [N-1:0] counter_result;
    wire dout;
    sx_open_pulse_counter #(.VALUE(N)) dut(.*);
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        counter_control='1; counter_post=1; din=1; @(negedge clk); counter_post=0;
        @(negedge clk);
        if (counter_result !== counter_control || dout!==0) $fatal(1,"load priority");
        din=0; @(negedge clk); din=1; repeat(3) @(negedge clk);
        if (counter_result !== 0) $fatal(1,"wrap");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
