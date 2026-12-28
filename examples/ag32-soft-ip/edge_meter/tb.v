module tb_ip;
    localparam WIDTH = {{WIDTH}};
    reg clk=0, resetn=0;
    always #2.5 clk=~clk;
    task tick; begin @(negedge clk); end endtask
    reg signal_in=0, clear=0;
    wire overflow;
    wire [WIDTH-1:0] count;
    sx_open_edge_meter #(.WIDTH(WIDTH)) dut(clk,resetn,signal_in,overflow,1'b1,clear,count);
    initial begin
        tick; tick; if (count!==0 || overflow!==0) $fatal(1,"reset");
        resetn=1; tick; signal_in=1; tick; tick;
        if (count!==1) $fatal(1,"edge");
        signal_in=0; tick; signal_in=1; tick;
        if (WIDTH==1 && (!overflow || count!==0)) $fatal(1,"overflow");
        if (WIDTH>1 && count!==2) $fatal(1,"edge2");
        clear=1; tick;
        if (count!==0 || overflow!==0) $fatal(1,"clear");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
