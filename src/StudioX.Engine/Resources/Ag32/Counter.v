// 此模块既描述待匹配的反馈环，也实现对应的替换。位宽、触发沿和复位/使能极性来自实际 FF。
module sx_counter(
    input clk, rst,
`ifdef SX_ENABLE
    input en,
`endif
    input [`SX_WIDTH-1:0] K,
    output [`SX_WIDTH-1:0] Q,
    output hit
);
    localparam WIDTH = `SX_WIDTH;
`ifdef SX_ENABLE
    wire run = `SX_ENABLE ? en : !en;
`else
    wire run = 1'b1;
`endif
`ifdef SX_NEGEDGE
`define SX_CLOCK negedge clk
`else
`define SX_CLOCK posedge clk
`endif
`ifdef SX_HIGH
`define SX_RESET posedge rst
`define SX_CLEAR rst
`else
`define SX_RESET negedge rst
`define SX_CLEAR !rst
`endif
`ifdef SX_PATTERN
    localparam MATCH = 0;
`else
    parameter [WIDTH-1:0] _TECHMAP_CONSTMSK_K_ = 0, _TECHMAP_CONSTVAL_K_ = 0;
    localparam [WIDTH-1:0] LIMIT = _TECHMAP_CONSTVAL_K_;
    localparam [WIDTH-1:0] PRE = LIMIT - 1'b1;
    localparam MATCH = (&_TECHMAP_CONSTMSK_K_) && ((^LIMIT) !== 1'bx) && LIMIT > 0;
`endif
    generate
`ifndef SX_PATTERN
    if (MATCH) begin
        // 平衡各加法段的长度，限制最长一段为 11 位。终值比较每 16 位一组。
        localparam BANKS = (WIDTH + 10) / 11;
        localparam S = (WIDTH + BANKS - 1) / BANKS;
        localparam GROUPS = (WIDTH + 15) / 16;
        (* sx_lookahead = 1 *) reg [GROUPS-1:0] match;
        genvar i;
        // 非零终值 K 在下一拍被命中，当且仅当本拍是 K-1。暂停时所有辅助状态也暂停。
        for (i = 0; i < WIDTH; i = i + 16) begin : compare
            localparam V = i + 16 > WIDTH ? WIDTH - i : 16;
            always @(`SX_CLOCK or `SX_RESET)
                if (`SX_CLEAR) match[i/16] <= 0;
                else if (run) match[i/16] <= Q[i+:V] == PRE[i+:V];
        end
        assign hit = &match;

        for (i = 0; i < WIDTH; i = i + S) begin : bank
            localparam W = i + S > WIDTH ? WIDTH - i : S;
            reg [W-1:0] q;
            wire carry;
            if (i == 0) assign carry = 1'b1;
            else begin
                // 下一拍低 i 位全 1 等价于本拍低 i 位为 2^i-2 且未清零。
                reg enable;
                always @(`SX_CLOCK or `SX_RESET)
                    if (`SX_CLEAR) enable <= 0;
                    else if (run) enable <= (Q[i-1:0] == ({i{1'b1}} - 1'b1)) && !hit;
                assign carry = enable;
            end
            always @(`SX_CLOCK or `SX_RESET)
                if (`SX_CLEAR) q <= 0;
                else if (run) begin
                    if (hit) q <= 0;
                    else q <= q + carry;
                end
            assign Q[i+:W] = q;
        end
    end else
`endif
    begin : original
        // 变量、未知值或零终值保留原行为，仍可参与后续的组合加一映射。
        reg [WIDTH-1:0] counter;
        always @(`SX_CLOCK or `SX_RESET)
            if (`SX_CLEAR) counter <= 0;
            else if (run) begin
                if (hit) counter <= 0;
                else counter <= counter + 1'b1;
            end
        assign Q = counter;
        assign hit = Q == K;
    end
    endgenerate
endmodule
