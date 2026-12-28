// Four-phase receiver. Feed request through Sync first. Synchronize ack
// back at the sender. Hold request through ack and wait for ack to clear.
module sx_open_event_bridge (
    input wire clk, input wire resetn,
    input wire request, input wire ready,
    output reg ack, output reg pulse, output reg armed
);
    // Let the 2/3-stage synchronizer fill. Require an observed idle level
    // after reset, so a previously accepted high request cannot be replayed.
    reg [3:0] warm;
    always @(posedge clk) begin
        if (!resetn) begin
            warm <= 0;
            armed <= 0;
            pulse <= 0;
            ack <= 0;
        end else begin
            warm <= {warm[2:0], 1'b1};
            pulse <= 0;
            if (!request) begin
                armed <= warm[3];
                ack <= 0;
            end else if (armed && ready) begin
                armed <= 0;
                ack <= 1;
                pulse <= 1;
            end
        end
    end
endmodule
