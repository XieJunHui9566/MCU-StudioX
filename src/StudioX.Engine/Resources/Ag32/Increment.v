// 只变换加一的组合部分。每段独立计算原值和加一值，低位全 1 时才接收进位。
// Yosys 已将源端口归一为最低有效位在 0 的向量，兼容两种 Verilog 下标方向。
(* techmap_celltype = "$add" *)
module sx_inc(A, B, Y);
    parameter A_WIDTH = 1, B_WIDTH = 1, Y_WIDTH = 1;
    parameter A_SIGNED = 0, B_SIGNED = 0;
    parameter [A_WIDTH-1:0] _TECHMAP_CONSTMSK_A_ = 0, _TECHMAP_CONSTVAL_A_ = 0;
    parameter [B_WIDTH-1:0] _TECHMAP_CONSTMSK_B_ = 0, _TECHMAP_CONSTVAL_B_ = 0;
    input [A_WIDTH-1:0] A;
    input [B_WIDTH-1:0] B;
    output [Y_WIDTH-1:0] Y;

    // 两端均有符号时，单比特 1 会扩展为 -1。未知位、非等宽以及普通加法沿用厂商映射。
    localparam SIGNED_ADD = A_SIGNED && B_SIGNED;
    localparam INC_A = A_WIDTH == Y_WIDTH && (&_TECHMAP_CONSTMSK_B_) &&
                       (_TECHMAP_CONSTVAL_B_ === 1) && !(SIGNED_ADD && B_WIDTH == 1);
    localparam INC_B = B_WIDTH == Y_WIDTH && (&_TECHMAP_CONSTMSK_A_) &&
                       (_TECHMAP_CONSTVAL_A_ === 1) && !(SIGNED_ADD && A_WIDTH == 1);
    localparam MATCH = (INC_A || INC_B) && Y_WIDTH >= 24 && Y_WIDTH <= 64;
    wire _TECHMAP_FAIL_ = !MATCH;
    // 子加法宽度低于匹配门槛，继续映射到原生短进位链，不递归拆分。
    localparam S = 16;
    genvar i;
    generate if (MATCH) begin
        wire [Y_WIDTH-1:0] value = INC_A ? A : B;
        for (i = 0; i < Y_WIDTH; i = i + S) begin : bank
            localparam W = i + S > Y_WIDTH ? Y_WIDTH - i : S;
            wire [W-1:0] q = value[i+:W];
            wire [W-1:0] inc = q + 1'b1;
            if (i == 0) assign Y[i+:W] = inc;
            else assign Y[i+:W] = (&value[i-1:0]) ? inc : q;
        end
    end endgenerate
endmodule
