module tb_ip;
    // record resetn post command de tx busy fault done
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    localparam N={{TICKS}}, M={{MODE}}, I={{INVERT}};
    reg rx=1, post=0;
    reg [31:0] command=32'h800000a5;
    wire [31:0] result;
    wire tx, de, busy, valid, fault, done;
    sx_ip_uart485 #(.TICKS(N),.MODE(M),.INVERT(I),.LEAD({{LEAD}}),.TAIL({{TAIL}}),.WIDTH({{WIDTH}})) dut(.*);
    // The physical direction must follow the internal echo mask source
    // on the very same clock, including reset and queued restarts.
    always @(negedge clk)
        if (de !== (dut.driving ^ I[0])) $fatal(1,"DE skew");
    task check_tx(input level, input integer cycles);
        begin
            repeat(cycles) begin
                if (tx!==level || de!==!I || done!==0) $fatal(1,"TX timing at %t",$time);
                @(negedge clk);
            end
        end
    endtask
    // Leave the final stop bit to the caller to exercise both sides of
    // the queue deadline. In 8N2 the first stop bit is part of the body.
    task check_body(input [7:0] octet);
        integer i;
        begin
            check_tx(0,N);
            for(i=0;i<8;i=i+1) check_tx(octet[i],N);
            if (M==1 || M==2) check_tx((^octet)^(M==2),N);
            if (M==3) check_tx(1,N);
        end
    endtask
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        if(de !== I || tx !== 1) $fatal(1,"idle");
        post=1; @(negedge clk); post=0;
        wait(de!=I); @(negedge clk);
        check_tx(1,{{LEAD}});
        check_body(8'ha5);
        // Accepted one clock before the stop boundary: start immediately.
        check_tx(1,N-2);
        command=32'h80000000; post=1; check_tx(1,1); post=0;
        check_tx(1,1);
        check_body(8'h00);
        // Accepted on the boundary: keep DE asserted through tail and lead.
        check_tx(1,N-1);
        command=32'h80000080; post=1; check_tx(1,1); post=0;
        check_tx(1,{{TAIL}}+{{LEAD}});
        check_body(8'h80);
        // A submit during the tail follows the same restart rule.
        check_tx(1,N);
        command=32'h8000003c; post=1; check_tx(1,1); post=0;
        check_tx(1,{{TAIL}}-1+{{LEAD}});
        check_body(8'h3c);
        check_tx(1,N+{{TAIL}});
        if(tx!==1 || de!==I || done!==1 || busy!==0 || valid!==0 || fault!==0) $fatal(1,"DE release");

        // Abort a start bit with a queued byte. Reset is registered locally.
        post=1; @(negedge clk); post=0;
        wait(tx===0); @(negedge clk);
        post=1; @(negedge clk); post=0;
        resetn=0; @(negedge clk); resetn=1;
        if (de!==!I || tx!==0) $fatal(1,"early reset");
        repeat(4) begin
            @(negedge clk);
            if (de!==I || tx!==1 || busy!==0 || done!==0) $fatal(1,"stale TX after reset");
        end
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
