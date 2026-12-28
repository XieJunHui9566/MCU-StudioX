// All inputs must be synchronous to clk. This is a data selector, not a clock switch.
module sx_open_mux4 #(parameter WIDTH = 4) (
    input wire clk,
    input wire resetn,
    input wire [WIDTH-1:0] a,
    input wire [WIDTH-1:0] b,
    input wire [WIDTH-1:0] c,
    input wire [WIDTH-1:0] d,
    input wire [1:0] sel,
    input wire enable,
    output reg [WIDTH-1:0] y
);
    always @(posedge clk) begin
        if (!resetn || !enable) y <= 0;
        else case (sel)
            2'd0: y <= a;
            2'd1: y <= b;
            2'd2: y <= c;
            2'd3: y <= d;
        endcase
    end
endmodule
