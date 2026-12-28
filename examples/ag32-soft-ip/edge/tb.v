module tb_ip;
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    reg din=0, clear=0;
    wire pulse,pending;
    localparam M={{MODE}};
    sx_ip_edge #(.MODE(M)) dut(.*);
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        din=1; @(negedge clk);
        if (pulse !== (M!=2) || pending !== pulse) $fatal(1,"rising");
        @(negedge clk);
        if (pulse !== 0 || pending !== (M!=2)) $fatal(1,"hold");
        clear=1; din=0; @(negedge clk);
        if (pulse !== (M!=1) || pending !== pulse) $fatal(1,"falling vs clear");
        @(negedge clk);
        if (pending !== 0 || pulse !== 0) $fatal(1,"clear");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
