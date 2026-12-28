module tb_ip;
    // record resetn post command dq drive_low device_low level present result busy fault done valid spu
    reg clk=0, resetn=0;
    always #(500.0/{{MHZ}}) clk = ~clk;
    reg post=0;
    reg [31:0] command=32'h80000400;
    wire drive_low, level, present, valid, done, busy, fault, spu;
    wire [31:0] result;
    reg device_low=0;
    wire dq=!(drive_low || device_low);
    {{MODULE}} #(.MHZ({{MHZ}}),.SAMPLE({{SAMPLE}})) dut(.*);
    always @(negedge clk) if(spu && drive_low) $fatal(1,"power conflict");
    // The result is published one clock after the last full microsecond.
    // Check both edges so a shortened slot cannot pass by returning early.
    task expect_completion(input integer remaining_us);
        begin
            repeat (remaining_us*{{MHZ}}) @(negedge clk);
            if ({busy,valid,done}!==3'b100) $fatal(1,"early slot completion");
            @(negedge clk);
            if ({busy,valid,done}!==3'b011) $fatal(1,"late slot completion");
        end
    endtask
    // Count actual clocks from the falling edge following release. The DQ
    // synchronizer runs continuously. Only the 70 us sample may publish.
    task probe(input responds, input integer abort_lead);
        begin
            command=32'he0000000; post=1; @(negedge clk); post=0;
            wait(drive_low); @(negedge clk);
            if (present!==0 || fault!==0) $fatal(1,"stale reset status");
            repeat (500*{{MHZ}}-1) @(negedge clk);
            if (!drive_low) $fatal(1,"short reset");
            @(negedge clk);
            if (drive_low || fault || present) $fatal(1,"release");
            repeat (24*{{MHZ}}) @(negedge clk);
            device_low=responds;
            // A single-cycle reset may coincide with arming the strobe
            // or with sampling DQ. Neither may leak into the next request.
            repeat (46*{{MHZ}}-1-(abort_lead==2)) @(negedge clk);
            if ({present,fault,level}!=={2'b00,!responds}) $fatal(1,"early sample");
            if (abort_lead!=0) begin
                resetn=0; device_low=0; @(negedge clk); resetn=1;
                if ({busy,valid,done,present,fault}!==0) $fatal(1,"aborted presence");
                @(negedge clk);
                if ({busy,valid,done,present,fault}!==0) $fatal(1,"stale strobe");
            end else begin
                @(negedge clk);
                if ({present,result[27],fault}!=={responds,!responds,!responds}) $fatal(1,"sample edge");
                repeat (60*{{MHZ}}) @(negedge clk); device_low=0;
                expect_completion(1000-570-60);
                if (result!==(responds ? 32'h45000000 : 32'h4c000000)) $fatal(1,"presence result");
            end
        end
    endtask
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        post=1; @(negedge clk); post=0;
        wait(drive_low); @(negedge clk);
        expect_completion(75);
        if (valid!==1 || fault!==0 || result[0]!==1 || drive_low!==0) $fatal(1,"read slot");
        // No acknowledgement: a second command must not discard the unread result.
        command=32'ha0000400; post=1; @(negedge clk); post=0;
        if (result[25]!==1 || fault!==1 || valid!==1 || busy!==0) $fatal(1,"refusal vs clear");
        repeat(3) @(negedge clk);
        if (result[25]!==1) $fatal(1,"refusal not sticky");
        command=32'h20000000; post=1; @(negedge clk); post=0;
        if (fault!==0 || valid!==1) $fatal(1,"clear refusal only");
        // Hold DQ low across release. The rise check is exactly 10 us
        // later, and a new fault must win over a simultaneous clear.
        command=32'he0000000; post=1; @(negedge clk); post=0;
        wait(drive_low); device_low=1; wait(!drive_low); @(negedge clk);
        repeat (10*{{MHZ}}-1) @(negedge clk);
        if (fault!==0 || level!==0) $fatal(1,"early rise check");
        command=32'h20000000; post=1; @(negedge clk); post=0;
        if (fault!==1 || result[28]!==1) $fatal(1,"missing stuck-low fault");
        device_low=0; resetn=0; @(negedge clk); resetn=1;
        if (fault!==0 || busy!==0) $fatal(1,"stale line check");
        repeat(3) @(negedge clk);
        probe(1,2);
        probe(1,1);
        probe(0,0);
        probe(1,0);
        if ({{POWER}}) begin
            command=32'hc0000500; post=1; @(negedge clk); post=0;
            wait(spu); repeat(4*{{MHZ}}) @(negedge clk);
            if (spu!==1 || busy!==1 || valid!==0) $fatal(1,"power latch");
            resetn=0; repeat(4) @(negedge clk);
            if (spu!==0 || drive_low!==0) $fatal(1,"release on reset");
        end
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
