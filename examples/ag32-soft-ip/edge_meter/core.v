module sx_open_edge_meter #(parameter WIDTH = 8) (
    input wire clk, input wire resetn,
    input wire signal_in, output reg overflow,
    input wire clear_control, input wire clear_post, output reg [WIDTH-1:0] count_result
);
    reg previous;
    // Local synchronous reset keeps the system reset off counter enables.
    reg active;
    always @(posedge clk) active <= resetn;
    always @(posedge clk) begin
        previous <= active && signal_in;
        if (!active || (clear_post && clear_control)) begin
            overflow <= 0;
            count_result <= 0;
        end else if (signal_in && !previous) begin
            if (&count_result) overflow <= 1;
            count_result <= count_result + 1'b1;
        end
    end
endmodule
