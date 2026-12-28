// Sample a one-hot destination only during idle. An inhibited frame cannot
// resume on another channel. All serial outputs have one cycle of latency.
module sx_open_frame_router #(parameter CHANNELS = 4, parameter ACTIVE_HIGH = 0, parameter CPOL = 0) (
    input wire clk, input wire resetn, input wire [2:0] channel,
    input wire enable, input wire inhibit, input wire frame,
    input wire data_in, input wire sck_in,
    output reg [CHANNELS-1:0] selects, output reg [CHANNELS-1:0] tx,
    output reg data_out, output reg sck_out, output reg blocked
);
    localparam [CHANNELS-1:0] OFF = ACTIVE_HIGH ? 0 : {CHANNELS{1'b1}};
    reg [CHANNELS-1:0] held;
    reg armed;
    wire active = frame == ACTIVE_HIGH;
    wire allow = enable && !inhibit;
    // Only armed needs reset to invalidate the whole held selection.
    // Keep the fan-out of the late MCU reset off the forwarding decode.
    (* keep *) wire next_armed = allow && (active ? armed : channel < CHANNELS);
    (* keep *) wire forward = active && allow && armed;
    // Keep per-bit data at the registers instead of a shared wide sync-load.
    (* keep *) wire [CHANNELS-1:0] route_bits = held & {CHANNELS{forward}};
    always @(posedge clk) begin
        if (!active) held <= 1'b1 << channel;
        armed <= resetn && next_armed;
        selects <= (route_bits & {CHANNELS{resetn}}) ^ OFF;
        tx <= ~route_bits | {CHANNELS{!resetn || data_in}};
        blocked <= resetn && active && !forward;
        data_out <= resetn && forward && data_in;
        sck_out <= (resetn && forward) ? sck_in : CPOL;
    end
endmodule
