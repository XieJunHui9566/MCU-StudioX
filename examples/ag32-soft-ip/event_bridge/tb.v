module tb_ip;
    reg clk=0, resetn=0, request=1, ready=1;
    wire ack, pulse, armed;
    always #2.5 clk=~clk;
    sx_open_event_bridge dut(.*);
    integer i;
    initial begin
        repeat (2) @(negedge clk);
        resetn=1;
        repeat (10) begin
            @(negedge clk);
            if ({ack,pulse,armed} !== 3'b000) $fatal(1,"stale request");
        end
        for (i=0; i<6; i=i+1) begin
            request=0; ready=0;
            @(negedge clk);
            if ({ack,pulse,armed} !== 3'b001) $fatal(1,"return to idle");
            request=1;
            repeat (i) begin
                @(negedge clk);
                if ({ack,pulse,armed} !== 3'b001) $fatal(1,"back pressure");
            end
            ready=1; @(negedge clk);
            if ({ack,pulse,armed} !== 3'b110) $fatal(1,"accept");
            repeat (8) begin
                ready=~ready; @(negedge clk);
                if ({ack,pulse,armed} !== 3'b100) $fatal(1,"duplicate or early release");
            end
        end
        resetn=0; @(negedge clk);
        if ({ack,pulse,armed} !== 3'b000) $fatal(1,"active reset");
        resetn=1; repeat (10) @(negedge clk);
        if ({ack,pulse,armed} !== 3'b000) $fatal(1,"replay after reset");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
