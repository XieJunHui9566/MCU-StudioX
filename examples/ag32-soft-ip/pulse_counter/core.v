// One synchronous event per rising edge. A write loads the initial count.
module sx_open_pulse_counter #(parameter VALUE = 8) (
    input wire clk, input wire resetn, input wire din, output reg dout,
    input wire [VALUE-1:0] counter_control, input wire counter_post, output wire [VALUE-1:0] counter_result
);
    reg previous = 0, load = 0;
    // A local reset stage keeps parallel counters independent after flattening.
    (* keep *) reg running = 0;
    (* keep *) always @(posedge clk) running <= resetn;
    reg [VALUE-1:0] count = 0;
    assign counter_result = count;
    always @(posedge clk) begin
        previous <= resetn && din;
        dout <= resetn && din && !previous;
        // Register both requests before the counter enable. AHB holds
        // control through this cycle. A load wins over a coincident edge.
        load <= resetn && counter_post;
        // Keep the slow MCU reset output off the shared counter enable.
        // Clear on the next clock, before any new request is consumed.
        if (!running) count <= 0;
        else if (load) count <= counter_control;
        else if (dout) count <= count + 1'b1;
    end
endmodule
