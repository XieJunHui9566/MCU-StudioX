// One sample pair on each rising valid. Write limit to restart counting.
module sx_open_peak_monitor #(parameter WIDTH = 8, parameter BITS = 10) (
    input wire clk, input wire resetn,
    input wire [WIDTH-1:0] a, input wire [WIDTH-1:0] b, input wire valid,
    output reg [WIDTH-1:0] peak, output reg alarm,
    input wire [WIDTH-1:0] limit_control, input wire limit_post,
    input wire [WIDTH-1:0] mask_control, input wire mask_post,
    output wire [WIDTH-1:0] mask_result, output reg [BITS-1:0] hits_result
);
    reg running = 0, previous = 0, captured = 0, compared = 0;
    localparam HALF = (WIDTH + 1) / 2;
    reg take_left, selected = 0, above_hi, same_hi, above_lo, checked_sample = 0;
    reg [WIDTH-1:0] left, right;
    assign mask_result = mask_control;
    always @(posedge clk) begin
        running <= resetn;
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
        take_left <= left > right;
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
        if (!running || limit_post) hits_result <= 0;
        else if (alarm) hits_result <= hits_result + 1'b1;
    end
endmodule
