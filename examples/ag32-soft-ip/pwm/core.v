// One counter per period and alignment. Duty, dead time, braking, and
// the rearm state remain private to each complementary output pair.
module sx_ip_pwm_timebase #(parameter SPAN = 5000, CENTER = 1, WIDTH = 13) (
    input wire clk, resetn,
    output reg [15:0] ramp,
    output wire boundary, mark
);
    localparam [WIDTH-1:0] BIAS = -SPAN;
    reg [WIDTH-1:0] phase = 0;
    reg down = 0, last = 0;
    // Compare one count earlier, then reduce the registered groups. The
    // down ramp ends at the all-ones value of WIDTH, not of the padded bus.
    localparam [WIDTH-1:0] DOWN_END = -3;
    wire [15:0] position = phase;
    wire [15:0] target = down ? DOWN_END : SPAN-3;
    reg [2:0] match = 0;
    // Keep the timebase reset local. Merging this flop into the UART reset
    // puts a cross-fabric route on the PWM boundary and rearm path.
    (* keep *) reg clock_ready = 0;
    (* keep *) always @(posedge clk) clock_ready <= resetn;
    reg [4:0] sync = 0;
    assign boundary = clock_ready && last && (!CENTER || down);
    assign mark = sync[4];
    wire turn = CENTER && !down;
    always @(posedge clk) begin
        // Only the counter uses delayed reset. Output shutdown is direct.
        if (!clock_ready) begin
            phase <= 0;
            match <= 0;
            down <= 0;
            last <= 0;
        end else begin
            match[0] <= position[4:0] == target[4:0];
            match[1] <= position[9:5] == target[9:5];
            match[2] <= position[15:10] == target[15:10];
            last <= &match;
            if (last) begin
                down <= turn;
                phase <= turn ? BIAS : 0;
            end else phase <= phase + 1'b1;
        end
        ramp <= phase ^ {WIDTH{down}};
        sync <= clock_ready ? {sync[3:0], boundary} : 0;
    end
endmodule

module sx_ip_pwm #(parameter SPAN = 5000, CENTER = 1, DEAD = 20, WIDTH = 13, TIMER_BITS = 5, SHARED = 0) (
    input wire clk, resetn, enable, brake,
    input wire [15:0] duty,
    output reg high, low, fault, cycle,
    input wire [15:0] base_ramp,
    input wire base_boundary, base_mark
);
    wire [15:0] ramp;
    wire boundary, mark;
    generate if (SHARED) begin: shared_timer
        assign ramp = base_ramp;
        assign boundary = base_boundary;
        assign mark = base_mark;
    end else begin: private_timer
        sx_ip_pwm_timebase #(.SPAN(SPAN), .CENTER(CENTER), .WIDTH(WIDTH)) timer(
            .clk(clk), .resetn(resetn), .ramp(ramp), .boundary(boundary), .mark(mark));
    end endgenerate

    // All duty values above the counter width compare greater than any
    // ramp value. Reduce these upper bits to one flag before storing them.
    localparam [15:0] MASK = 16'hffff >> (16-WIDTH);
    wire [15:0] limit = (duty & MASK) | ((|(duty >> WIDTH)) << WIDTH);
    reg [15:0] sampled_duty;
    reg load_threshold = 0;
    reg armed = 0;
    wire run = enable && !brake && !fault;
    initial begin high = 0; low = 0; fault = 0; cycle = 0; end
    always @(posedge clk) begin
        if (!resetn || !enable) fault <= 0;
        else if (brake) fault <= 1;
        if (!resetn || !run) armed <= 0;
        else if (boundary) armed <= 1;
        // Match the duty sample to its boundary before enabling the wide register.
        sampled_duty <= limit;
        load_threshold <= boundary;
    end

    reg [15:0] threshold = 0;
    // The ramp moves one count per clock and repeats both endpoints in
    // center mode. Equality clears the output on the way up. On the way
    // down the first count below an equal sample sets it again.
    reg [3:0] same;
    reg [1:0] prior;
    reg falling, was_equal, first, restart, request = 0;
    reg [2:0] valid = 0;
    wire equal = &same;
    always @(posedge clk) begin
        if (load_threshold) threshold <= sampled_duty;
        first <= load_threshold;
        restart <= first;
        prior <= ramp[1:0];
        falling <= CENTER && (prior == ramp[1:0] + 2'd1);
        same[0] <= ramp[3:0] == threshold[3:0];
        same[1] <= ramp[7:4] == threshold[7:4];
        same[2] <= ramp[11:8] == threshold[11:8];
        same[3] <= ramp[15:12] == threshold[15:12];
        was_equal <= equal;
        if (restart) request <= !equal;
        else if (equal) request <= 0;
        else if (falling && was_equal) request <= 1;
        valid <= resetn && run ? {valid[1:0], armed} : 0;
        cycle <= resetn && mark && run && valid[2];
    end

    // Turn off first. Restart blanking on each reversal, so even pulses
    // shorter than DEAD cannot switch on the opposite leg prematurely.
    reg previous = 0, started = 0, permit = 0;
    // A reversal itself consumes one blank tick. The extra counter bit
    // latches underflow without a terminal comparison on the pad path.
    reg [TIMER_BITS:0] blank = {TIMER_BITS+1{1'b1}};
    wire changed = !started || request != previous;
    wire drive = run && valid[2];
    wire blank_done = blank[TIMER_BITS];
    wire allowed = DEAD == 0 || (!changed && blank_done);
    always @(posedge clk) begin
        previous <= request;
        // Re-arming must restart the full dead time in either direction.
        started <= drive;
        if (changed) blank <= DEAD - 2;
        else if (blank_done) blank <= {TIMER_BITS+1{1'b1}};
        else blank <= blank - 1'b1;
        // Share the registered permission and reuse the sampled direction.
        // Reset or disable gates the pads immediately and clears valid on
        // that edge, blocking any stale permission on a one-tick shutdown.
        permit <= valid[2] && allowed;
        high <= resetn && drive && permit && previous;
        low <= resetn && drive && permit && !previous;
    end
endmodule
