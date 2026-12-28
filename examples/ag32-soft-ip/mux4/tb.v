module tb_ip;
    localparam W = {{WIDTH}};
    reg clk=0, resetn=0, enable=1;
    reg [1:0] sel=0;
    reg [W-1:0] a, b, c, d, previous;
    wire [W-1:0] y;
    integer i, j;
    always #2.5 clk=~clk;
    sx_open_mux4 #(.WIDTH(W)) dut(.*);
    initial begin
        a='1; b='1; c='1; d='1;
        repeat (3) @(negedge clk);
        if (y !== 0) $fatal(1, "reset");
        resetn=1;
        for (i=0; i<4; i=i+1) begin
            a=(i==0) ? '1 : 0;
            b=(i==1) ? '1 : 0;
            c=(i==2) ? '1 : 0;
            d=(i==3) ? '1 : 0;
            for (j=0; j<4; j=j+1) begin
                previous=y; sel=j;
                #1;
                if (y !== previous) $fatal(1, "output changed between clocks");
                @(negedge clk);
                if (y !== ((i==j) ? '1 : '0)) $fatal(1, "selection %d", j);
            end
        end
        enable=0; @(negedge clk);
        if (y !== 0) $fatal(1, "disable");
        enable=1; d=8'hA5; @(negedge clk);
        if (y !== d) $fatal(1, "resume");
        resetn=0; @(negedge clk);
        if (y !== 0) $fatal(1, "active reset");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
