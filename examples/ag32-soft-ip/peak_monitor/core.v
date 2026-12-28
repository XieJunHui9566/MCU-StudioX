// One sample pair on each rising valid. Write limit to restart counting.
module sx_open_peak_monitor #(parameter WIDTH = 8, parameter BITS = 10) (
    input wire clk, input wire resetn,
    input wire [WIDTH-1:0] a, input wire [WIDTH-1:0] b, input wire valid,
    output reg [WIDTH-1:0] peak, output reg alarm,
    input wire [WIDTH-1:0] limit_control, input wire limit_post,
    input wire [WIDTH-1:0] mask_control, input wire mask_post,
    output wire [WIDTH-1:0] mask_result, output reg [BITS-1:0] hits_result
);
    (* keep *) reg running = 0;
    (* keep *) always @(posedge clk) running <= resetn;
    reg previous = 0, captured = 0, compared = 0;
    localparam HALF = (WIDTH + 1) / 2;
    reg left_hi, equal_hi, left_lo, selected = 0, above_hi, same_hi, above_lo, checked_sample = 0;
    wire take_left = left_hi || (equal_hi && left_lo);
    reg [WIDTH-1:0] left, right;
    assign mask_result = mask_control;
    always @(posedge clk) begin
        previous <= resetn && valid;
        // Capture both channels and the mask together before comparing.
        captured <= running && valid && !previous && !limit_post;
        if (valid && !previous) begin
            left <= a & mask_control;
            right <= b & mask_control;
        end
        compared <= running && captured && !limit_post;
        // The next rising edge is at least two clocks away. At the
        // selection edge left/right still hold the preceding capture.
        left_hi <= (left >> HALF) > (right >> HALF);
        equal_hi <= (left >> HALF) == (right >> HALF);
        left_lo <= left[HALF-1:0] > right[HALF-1:0];
        if (!running) peak <= 0;
        else if (compared) peak <= take_left ? left : right;
        selected <= running && compared && !limit_post;
        // Compare short halves in parallel. The shift is constant and
        // also works when WIDTH is one and the upper part is empty.
        above_hi <= (peak >> HALF) > (limit_control >> HALF);
        same_hi <= (peak >> HALF) == (limit_control >> HALF);
        above_lo <= peak[HALF-1:0] > limit_control[HALF-1:0];
        checked_sample <= running && selected && !limit_post;
        alarm <= running && checked_sample && !limit_post && (above_hi || (same_hi && above_lo));
        // Feed the event into the adder. Do not combine the shared AHB
        // write strobe and the local alarm on the counter clock enable.
        if (!running || limit_post) hits_result <= 0;
        else hits_result <= hits_result + alarm;
    end
endmodule
