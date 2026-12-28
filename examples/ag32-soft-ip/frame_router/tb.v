module tb_ip;
    localparam N={{CHANNELS}}, HIGH={{ACTIVE_HIGH}}, IDLE={{CPOL}};
    localparam [N-1:0] OFF=HIGH ? 0 : {N{1'b1}};
    reg clk=0,resetn=0,enable=1,inhibit=0,frame=HIGH,data_in=0,sck_in=IDLE;
    reg [2:0] channel=0;
    wire [N-1:0] selects,tx;
    wire sck_out,data_out,blocked;
    integer i,j;
    always #2.5 clk=~clk;
    sx_open_frame_router #(.CHANNELS(N),.ACTIVE_HIGH(HIGH),.CPOL(IDLE)) dut(.*);
    task check(input [N-1:0] mask,input rejected);
        begin
            @(negedge clk);
            if ((selects ^ OFF) !== mask || blocked !== rejected) $fatal(1,"target %b",mask);
            if (tx !== (~mask | {N{data_in}})) $fatal(1,"UART idle or data");
            if (data_out !== (|mask && data_in) || sck_out !== (|mask ? sck_in : IDLE[0]))
                $fatal(1,"shared pins");
        end
    endtask
    initial begin
        repeat(3) check(0,0); resetn=1; check(0,1);
        for (i=0;i<8;i=i+1) begin
            frame=!HIGH; channel=i; check(0,0);
            frame=HIGH;
            for (j=0;j<8;j=j+1) begin
                channel=j; data_in=j[0]; sck_in=j[1];
                check(1<<i,i>=N);
            end
            inhibit=1; check(0,1); inhibit=0; check(0,1);
        end
        frame=!HIGH; channel=0; check(0,0);
        frame=HIGH; check(1,0); enable=0; check(0,1); enable=1; check(0,1);
        frame=!HIGH; check(0,0); frame=HIGH; check(1,0);
        resetn=0; check(0,0); resetn=1; check(0,1);
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
