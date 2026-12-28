`timescale 1ns/1ps
// Run every tick, without preloading the timer or forcing internal signals.
module tb_hold;
    reg clk=0, resetn=0, post=0, clamp=0;
    always #62.5 clk=~clk;
    wire drive_low, busy, valid, done, spu, fault;
    wire [31:0] result;
    wire dq = !drive_low && !clamp;
    sx_ip_onewire_power #(.MHZ(8)) bus (
        .clk(clk),.resetn(resetn),.post(post),.dq(dq),.command(32'he0000500),
        .result(result),.drive_low(drive_low),.busy(busy),.valid(valid),
        .done(done),.spu(spu),.fault(fault));
    task start;
        begin
            @(negedge clk); post=1;
            @(negedge clk); post=0;
            @(negedge dq);
        end
    endtask
    integer events=0;
    realtime t;
    // Check after the registers have settled, including launch and release.
    always @(negedge clk) if (bus.released !== !drive_low) $fatal(1,"pad/guard mismatch");
    always @(posedge done) events=events+1;
    always @(posedge spu) if (clamp || drive_low) $fatal(1,"switch enabled while low");
    // Only the master must stay released. The fixture may clamp DQ to
    // test the cutoff while the power switch is active.
    always @(negedge busy or posedge valid or posedge done or posedge drive_low)
        if (spu===1) $fatal(1,"bus not reserved for conversion");
    initial begin
        repeat(10) @(negedge clk);
        resetn=1;
        start();
        @(posedge spu); t=$realtime;
        @(negedge spu);
        if ($realtime-t<786431000 || $realtime-t>786433000) $fatal(1,"hold %t", $realtime-t);
        t=$realtime;
        @(posedge done); @(negedge clk);
        if ($realtime-t<2000 || $realtime-t>4000 || valid!==1 || busy!==0 || fault!==0 || events!=1)
            $fatal(1,"guard or result");
        start();
        #589000; clamp=1;
        @(posedge done); @(negedge clk);
        if (events!=2 || result[28]!==1 || fault!==1 || spu!==0) $fatal(1,"failed rise");
        // Trip an active switch. Submit + clear on the first clock that
        // sees the synchronized low. A locked bus must report both faults.
        clamp=0; repeat(4) @(negedge clk);
        start();
        @(posedge spu); @(negedge clk);
        if (fault!==0) $fatal(1,"prior fault not cleared");
        clamp=1;
        repeat(2) @(negedge clk);
        if (spu!==1) $fatal(1,"bypassed DQ synchronizer");
        post=1; @(negedge clk); post=0;
        if (spu!==0 || busy!==1 || fault!==1 || result[28]!==1 || result[25]!==1)
            $fatal(1,"late cutoff or lost locked fault %h",result);
        clamp=0;
        @(posedge done); @(negedge clk);
        if (events!=3 || busy!==0 || fault!==1 || spu!==0) $fatal(1,"trip recovery");
        $display("FULL_HOLD_OK"); $finish;
    end
    initial begin #799000000; $fatal(1,"hold timeout"); end
endmodule
