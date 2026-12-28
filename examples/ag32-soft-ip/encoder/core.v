// Pair-wise stability filter followed by a full x4 Gray-code decoder.
// Only the second synchronizer stage is used by the filter.
module sx_ip_quad_channel #(parameter SAMPLES = 8, WIDTH = 3) (
    input wire clk, resetn, sample, clear_error,
    input wire [1:0] ab,
    output reg [15:0] position,
    output reg valid, reverse, error, step
);
    (* async_reg = "true" *) reg [1:0] meta, synced;
    reg [1:0] previous, candidate, stable;
    // The first sample counts as one. Bias the counter so its natural
    // wrap confirms the pair, including non-power-of-two sample counts.
    localparam [WIDTH-1:0] RELOAD = 1-SAMPLES;
    reg [WIDTH-1:0] dwell;
    reg seen, sampled, equal_pair, accept;
    initial begin
        seen = 0; accept = 0; valid = 0; reverse = 0; error = 0; step = 0;
        position = 0; dwell = RELOAD; candidate = 0; stable = 0;
        previous = 0; sampled = 0; equal_pair = 0;
    end
    always @(posedge clk) begin
        meta <= ab;
        synced <= meta;
        // Register the two-bit comparison before the counter. The first
        // sample seeds previous and contributes one tick without a compare.
        if (sample) previous <= synced;
        equal_pair <= previous == synced;
        seen <= resetn && (seen || sample);
        sampled <= resetn && sample && seen;
        candidate <= previous;
        accept <= 0;
        // Stay at zero until a different sampled pair starts a new run.
        if (!resetn || (sampled && !equal_pair)) dwell <= RELOAD;
        else if (sampled && dwell != 0) begin
            accept <= &dwell;
            dwell <= dwell + 1'b1;
        end
    end

    // candidate and accept refer to the same pair even at DIV_BITS=0.
    // Accepted pairs are at least two clocks apart. The previous stable
    // update is visible when the next candidate and its delta are sampled.
    reg [1:0] change;
    always @(posedge clk) change <= previous ^ stable;
    reg decrement;
    // 00 -> 01 -> 11 -> 10 -> 00 increments. Rebase on illegal jumps.
    always @(posedge clk) begin
        step <= resetn && accept && valid && (^change);
        // Only a committed step consumes this direction. Keeping it
        // unconditional removes the Gray-code decoder from the enable path.
        decrement <= stable[0] ^ candidate[1];
        if (!resetn) begin
            valid <= 0;
            reverse <= 0;
            error <= 0;
        end else begin
            if (step) reverse <= decrement;
            if (clear_error) error <= 0;
            if (accept) begin
                valid <= 1;
                stable <= candidate;
                if (valid && (&change)) error <= 1;
            end
        end
    end

    // No new step can arrive within two samples. Each nibble has its
    // own carry enable, so there is no 16-bit up/down adder in the loop.
    wire [3:0] move;
    wire [3:0] down;
    assign move[0] = step;
    assign down[0] = decrement;
    genvar k;
    generate for (k = 0; k < 4; k = k + 1) begin: digit
        wire [3:0] value = position[4*k+:4];
        if (k > 0) begin: carry
            // SAMPLES >= 2 guarantees a full tick to refresh these flags
            // after a count before the next legal transition can commit.
            reg borrow_q = 1, carry_q = 0;
            always @(posedge clk) begin
                carry_q <= &position[4*k-1:0];
                borrow_q <= ~|position[4*k-1:0];
            end
            // A high digit only moves when all low bits are zero (borrow) or one (carry).
            // Use that local direction only on a committed carry or borrow.
            assign down[k] = !position[4*k-1];
            assign move[k] = step && (decrement ? borrow_q : carry_q);
        end
        always @(posedge clk)
            if (!resetn) position[4*k+:4] <= 0;
            // A single 4-bit adder does both directions (1 or -1 modulo 16).
            else if (move[k]) position[4*k+:4] <= value + {{3{down[k]}}, 1'b1};
    end endgenerate
endmodule

module sx_ip_encoder #(parameter CHANNELS = 2, SAMPLES = 8, WIDTH = 3, DIV_BITS = 0) (
    input wire clk, resetn,
    input wire [CHANNELS*2-1:0] ab,
    input wire [7:0] command,
    output wire [CHANNELS-1:0] step, error, reverse,
    output reg [22:0] status
);
    reg [2:0] warm = 0;
    always @(posedge clk) warm <= {warm[1:0], 1'b1} & {3{resetn}};
    wire sample;
    generate if (DIV_BITS == 0) begin: fast
        assign sample = warm[2];
    end else begin: divided
        reg [DIV_BITS-1:0] divider = 0;
        reg tick = 0;
        always @(posedge clk) begin
            divider <= warm[2] ? divider + 1'b1 : 0;
            tick <= &divider;
        end
        assign sample = tick;
    end endgenerate

    wire [CHANNELS-1:0] valid;
    // Keep the one-hot command decoder off the bank's write-data path.
    reg [7:0] command_q = 0;
    // The bank flushes outstanding transfers on reset. Use the local reset
    // stage to block stale command bits before accepting a new transaction.
    always @(posedge clk) command_q <= warm[0] ? command : 0;
    reg [3:0] select_q = 0;
    wire [18:0] data [0:3];
    genvar i;
    generate for (i = 0; i < CHANNELS; i = i + 1) begin: channel
        wire [15:0] position;
        sx_ip_quad_channel #(.SAMPLES(SAMPLES), .WIDTH(WIDTH)) decoder(
            .clk(clk), .resetn(warm[1]), .sample(sample), .ab(ab[2*i+:2]),
            .clear_error(command_q[4+i]), .position(position), .valid(valid[i]),
            .reverse(reverse[i]), .error(error[i]), .step(step[i]));
        assign data[i] = select_q[i] ? {reverse[i], error[i], valid[i], position} : 19'b0;
    end endgenerate

    // Combine each pair in one LUT4. Delay the one-hot tag with the
    // position so polling cannot report a new channel with old data.
    generate for (i = CHANNELS; i < 4; i = i + 1) begin: unused
        assign data[i] = 0;
    end endgenerate
    reg [18:0] pair0, pair1;
    reg [3:0] tag;
    wire [18:0] selected = pair0 | pair1;
    initial status = 0;
    always @(posedge clk) begin
        if (!warm[0]) select_q <= 0;
        else case (command_q[3:0])
            1,2,4,8: select_q <= command_q[3:0];
            default: select_q <= select_q;
        endcase
        pair0 <= data[0] | data[1];
        pair1 <= data[2] | data[3];
        tag <= select_q;
        status <= resetn ? {selected[18:16], tag, selected[15:0]} : 0;
    end
endmodule
