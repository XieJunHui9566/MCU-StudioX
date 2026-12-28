module tb_ip;
    localparam WIDTH = {{WIDTH}};
    reg clk=0, resetn=0;
    always #2.5 clk=~clk;
    task tick; begin @(negedge clk); end endtask
    reg [WIDTH-1:0] value=1, sample=0;
    reg post=0;
    wire [WIDTH-1:0] pins, result, sense;
    sx_open_register_port #(.WIDTH(WIDTH)) dut(clk,resetn,sample,pins,value,post,result,sense);
    initial begin
        tick; tick;
        if (result!==1 || sense!==0) $fatal(1,"reset");
        resetn=1; value=0; post=1; sample={WIDTH{1'b1}}; tick;
        if (sense!==sample || result!==0 || pins!==0) $fatal(1,"sample");
        post=0; tick; value=sample; post=1; tick;
        if (result!==value || pins!==value) $fatal(1,"write");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
