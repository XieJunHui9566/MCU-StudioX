// Change level on the Nth consecutive sample different from the current level.
module sx_ip_debounce #(parameter SAMPLES = 4, WIDTH = 2) (
    input wire clk, resetn, din,
    output reg level
);
    wire different = din != level;
    wire last;
    initial level = 0;
    generate if (WIDTH <= 6) begin: short_window
        reg [WIDTH-1:0] count = 0;
        assign last = count == SAMPLES - 1;
        always @(posedge clk)
            if (!resetn || !different || last) count <= 0;
            else count <= count + 1'b1;
    end else begin: long_window
        // Qualify the first sample locally before driving the counter.
        // Digits compare on sample N-1, with N-3 increments already counted.
        localparam DIGITS = (WIDTH + 3) / 4;
        localparam [DIGITS*4-1:0] PREVIOUS = SAMPLES - 3;
        reg running = 0;
        wire [DIGITS:0] advance;
        wire [DIGITS-1:0] hit, full;
        assign advance[0] = 1'b1;
        assign last = running && (&hit);
        always @(posedge clk) running <= resetn && different && !last;
        genvar k;
        for (k = 0; k < DIGITS; k = k + 1) begin: digit
            reg [3:0] value = 0;
            reg carry = 0, matched = 0;
            assign full[k] = carry;
            assign advance[k+1] = &full[k:0];
            assign hit[k] = matched;
            always @(posedge clk) begin
                if (!running) begin
                    value <= 0;
                    carry <= 0;
                    matched <= 0;
                end else begin
                    matched <= value == PREVIOUS[4*k+:4];
                    if (advance[k]) begin
                        value <= value + 1'b1;
                        carry <= value == 4'd14;
                    end
                end
            end
        end
    end endgenerate
    always @(posedge clk) begin
        if (!resetn) level <= 0;
        else if (different && last) level <= din;
    end
endmodule
