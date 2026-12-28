module sx_open_pulse_train #(parameter WIDTH = 12) (
    input wire clk, input wire resetn,
    output reg pulse, output reg done,
    input wire [WIDTH-1:0] length_control, input wire length_post, output wire [1:0] state_result
);
    reg [WIDTH-1:0] remaining;
    assign state_result = {done, |remaining};
    // Local synchronous reset keeps the system reset off counter enables.
    reg active;
    always @(posedge clk) active <= resetn;
    always @(posedge clk) begin
        if (!active || length_post) begin
            remaining <= active ? length_control : 0;
            pulse <= 0;
            done <= 0;
        end else if (pulse) begin
            pulse <= 0;
            remaining <= remaining - 1'b1;
            if (remaining == 1) done <= 1;
        end else if (|remaining) pulse <= 1;
    end
endmodule
