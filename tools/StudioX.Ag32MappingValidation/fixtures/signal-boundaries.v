// Compare the generated cores against simple edge-by-edge reference models.
module signal_boundary #(parameter N=65, STAGES=2, MODE=1)(input wire clk, output reg done);
    reg resetn=0, din=0, clear=0;
    wire synced, level, pulse, pending;
    sx_ip_sync #(.STAGES(STAGES)) crossing(.clk(clk),.resetn(resetn),.din(din),.level(synced));
    sx_ip_debounce #(.SAMPLES(N),.WIDTH(N<2 ? 1 : $clog2(N))) filter(
        .clk(clk),.resetn(resetn),.din(din),.level(level));
    sx_ip_edge #(.MODE(MODE)) capture(.clk(clk),.resetn(resetn),.din(din),.clear(clear),
        .pulse(pulse),.pending(pending));
    reg [STAGES-1:0] delay_line=0;
    reg stable=0, previous=0, hit=0, sticky=0;
    integer count=0, collisions=0;
    task sample(input value, input ack, input enable);
        begin
            din=value; clear=ack; resetn=enable;
            @(negedge clk);
            delay_line = enable ? (delay_line << 1) | value : 0;
            if (!enable) stable=0;
            count = !enable || value==stable ? 0 : count+1;
            if (count==N) begin stable=value; count=0; end
            hit = enable && value!=previous && (MODE==3 || MODE==(value ? 1 : 2));
            if (hit && ack) collisions=collisions+1;
            sticky = enable && (hit || (sticky && !ack));
            previous = enable && value;
            if ({synced,level,pulse,pending} !== {delay_line[STAGES-1],stable,hit,sticky})
                $fatal(1,"N=%d MODE=%d STAGES=%d at %t",N,MODE,STAGES,$time);
        end
    endtask
    initial begin
        done=0;
        @(negedge clk);
        sample(1,0,0);
        repeat(N-1) sample(1,0,1);
        sample(0,1,1);
        repeat(N-1) sample(1,0,1);
        sample(1,1,0);
        repeat(N) sample(1,1,1);
        repeat(N-1) sample(0,0,1);
        sample(1,1,1);
        repeat(N) sample(0,1,1);
        repeat(12) begin sample(1,1,1); sample(0,1,1); end
        sample(0,0,1);
        sample(0,1,1);
        sample(1,0,0);
        repeat(STAGES+1) sample(0,0,1);
        if (!collisions) $fatal(1,"no edge/clear collision");
        done=1;
    end
endmodule
