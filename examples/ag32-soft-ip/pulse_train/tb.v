module tb_ip;
    localparam WIDTH = {{WIDTH}};
    reg clk=0, resetn=0;
    always #2.5 clk=~clk;
    task tick; begin @(negedge clk); end endtask
    reg [WIDTH-1:0] length=1;
    reg post=0;
    wire done,pulse;
    wire [1:0] state;
    sx_open_pulse_train #(.WIDTH(WIDTH)) dut(clk,resetn,pulse,done,length,post,state);
    initial begin
        tick; tick; if (state!==0) $fatal(1,"reset");
        resetn=1; tick;
        repeat(2) begin
            post=1; tick; post=0;
            if (state!==1) $fatal(1,"busy");
            tick; if (pulse!==1) $fatal(1,"pulse");
            tick; if (pulse!==0 || done!==1 || state!==2) $fatal(1,"done");
        end
        length=0; post=1; tick; post=0; tick;
        if (state!==0 || pulse!==0) $fatal(1,"stop");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
