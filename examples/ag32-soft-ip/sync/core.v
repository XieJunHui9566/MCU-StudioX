// Single-bit level only. Only the last stage may drive the destination logic.
module sx_ip_sync #(parameter STAGES = 2) (
    input wire clk, resetn, din,
    output wire level
);
    (* async_reg = "true" *) reg [STAGES-1:0] pipe = 0;
    always @(posedge clk)
        if (!resetn) pipe <= 0;
        else pipe <= {pipe[STAGES-2:0], din};
    assign level = pipe[STAGES-1];
endmodule
