module sx_open_register_port #(parameter WIDTH = 8) (
    input wire clk, input wire resetn,
    input wire [WIDTH-1:0] sample, output wire [WIDTH-1:0] pins,
    input wire [WIDTH-1:0] value_control, input wire value_post,
    output wire [WIDTH-1:0] value_result, output reg [WIDTH-1:0] sense_result
);
    assign pins = value_control;
    assign value_result = value_control;
    always @(posedge clk) sense_result <= resetn ? sample : 0;
endmodule
