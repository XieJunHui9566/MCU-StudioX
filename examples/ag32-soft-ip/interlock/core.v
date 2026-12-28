// Synchronous interlock. Synchronize each independent external stop first.
// Faults latch. A held rearm cannot start the outputs on reset or recovery.
module sx_open_interlock #(parameter DEAD = 4) (
    input wire clk, input wire resetn,
    input wire stop0, input wire stop1, input wire stop2, input wire stop3,
    input wire req_a, input wire req_b, input wire rearm,
    output reg drive_a, output reg drive_b, output reg fault
);
    localparam BITS = $clog2(DEAD+1);
    reg [BITS-1:0] gap;
    reg [3:0] warm;
    reg arm_low;
    wire idle = !(req_a || req_b);
    wire trip = stop0 || stop1 || stop2 || stop3 || (req_a && req_b);
    wire falling = (drive_a && !req_a) || (drive_b && !req_b);

    always @(posedge clk) begin
        if (!resetn) begin
            warm <= 0;
            arm_low <= 0;
            fault <= 1;
        end else begin
            warm <= {warm[2:0], 1'b1};
            arm_low <= warm[3] && !trip && idle && !rearm;
            if (trip) fault <= 1;
            else if (arm_low && idle && rearm) fault <= 0;
        end
    end

    // Count the first all-off interval on the falling edge itself.
    // Preserve the remaining gap even if a fault clears before it expires.
    always @(posedge clk) begin
        if (!resetn || trip || falling) gap <= DEAD-1;
        else if (gap != 0) gap <= gap-1'b1;
        if (!resetn || trip || fault || falling || gap != 0) begin
            drive_a <= 0;
            drive_b <= 0;
        end else begin
            drive_a <= req_a;
            drive_b <= req_b;
        end
    end
endmodule
