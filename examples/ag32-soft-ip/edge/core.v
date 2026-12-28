// MODE: 1 rising, 2 falling, 3 either. A new edge wins over clear.
module sx_ip_edge #(parameter MODE = 1) (
    input wire clk, resetn, din, clear,
    output reg pulse, pending
);
    reg previous;
    wire hit = (MODE != 2 && din && !previous) || (MODE != 1 && !din && previous);
    initial begin previous = 0; pulse = 0; pending = 0; end
    always @(posedge clk) begin
        previous <= resetn && din;
        pulse <= resetn && hit;
        pending <= resetn && (hit || (pending && !clear));
    end
endmodule
