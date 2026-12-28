module tb_ip;
    localparam D={{DEAD}};
    reg clk=0, resetn=0, req_a=0, req_b=0, rearm=1;
    reg [3:0] stops=0;
    wire drive_a, drive_b, fault;
    integer i;
    always #2.5 clk=~clk;
    sx_open_interlock #(.DEAD(D)) dut(.stop0(stops[0]),.stop1(stops[1]),.stop2(stops[2]),.stop3(stops[3]),.*);
    task check(input [2:0] state);
        begin
            @(negedge clk);
            if ({fault,drive_a,drive_b} !== state) $fatal(1,"expected %b at gap %d",state,dut.gap);
        end
    endtask
    task arm;
        begin
            req_a=0; req_b=0; rearm=0; check(3'b100);
            rearm=1; check(0); rearm=0;
            repeat(D) check(0);
        end
    endtask
    initial begin
        repeat(3) check(4); resetn=1; repeat(10) check(4);
        arm();
        req_a=1; check(2);
        req_a=0; req_b=1; repeat(D) check(0); check(1);
        req_a=1; check(4);
        rearm=1; req_b=0; check(4); req_a=0; check(4);
        for(i=0;i<4;i=i+1) begin
            arm(); req_b=1; check(1);
            stops=1<<i; rearm=1; check(4);
            stops=0; check(4); req_b=0; check(4);
        end
        arm(); req_a=1; check(2);
        req_a=0; stops=1; check(4);
        stops=0; check(4); rearm=1; check(0);
        req_b=1; repeat(D>3 ? D-3 : 0) check(0); check(1);
        resetn=0; check(4); resetn=1; repeat(8) check(4);
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
