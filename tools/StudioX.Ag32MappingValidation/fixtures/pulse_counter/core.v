// One synchronous event per rising edge. A write loads the initial count.
module sx_open_pulse_counter #(parameter VALUE = 8) (
    input wire clk, input wire resetn, input wire din, output reg dout,
    input wire [31:0] control, input wire post, output wire [31:0] result
);
    reg previous = 0, load = 0, running = 0;
    reg [VALUE-1:0] count = 0;
    assign result = {{(32-VALUE){1'b0}}, count};
    always @(posedge clk) begin
        previous <= resetn && din;
        dout <= resetn && din && !previous;
        // Register both requests before the counter enable. AHB holds
        // control through this cycle. A load wins over a coincident edge.
        load <= resetn && post;
        // Keep the slow MCU reset output off the shared counter enable.
        // Clear on the next clock, before any new request is consumed.
        running <= resetn;
        if (!running) count <= 0;
        else if (load) count <= control[VALUE-1:0];
        else if (dout) count <= count + 1'b1;
    end
endmodule
