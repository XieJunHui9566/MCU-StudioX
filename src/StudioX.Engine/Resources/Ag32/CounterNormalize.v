// wreduce 后常量可能在任一端，也可能只剩有效位。只规范化已知的无符号常量，
// 新生成的表达式不会再次匹配，截断加法、带符号扩展及 X/Z 语义保留给原流程。
(* techmap_celltype = "$eq $add" *)
module sx_normalize(A, B, Y);
    parameter A_WIDTH = 1, B_WIDTH = 1, Y_WIDTH = 1, A_SIGNED = 0, B_SIGNED = 0;
    parameter _TECHMAP_CELLTYPE_ = "";
    parameter [A_WIDTH-1:0] _TECHMAP_CONSTMSK_A_ = 0, _TECHMAP_CONSTVAL_A_ = 0;
    parameter [B_WIDTH-1:0] _TECHMAP_CONSTMSK_B_ = 0, _TECHMAP_CONSTVAL_B_ = 0;
    input [A_WIDTH-1:0] A;
    input [B_WIDTH-1:0] B;
    output [Y_WIDTH-1:0] Y;

    localparam LEFT = (&_TECHMAP_CONSTMSK_A_) && !(&_TECHMAP_CONSTMSK_B_);
    localparam RIGHT = (&_TECHMAP_CONSTMSK_B_) && !(&_TECHMAP_CONSTMSK_A_);
    localparam W = LEFT ? B_WIDTH : A_WIDTH;
    localparam C = LEFT ? A_WIDTH : B_WIDTH;
    localparam [C-1:0] VALUE = LEFT ? _TECHMAP_CONSTVAL_A_ : _TECHMAP_CONSTVAL_B_;
    localparam COMPARE = _TECHMAP_CELLTYPE_ == "$eq";
    localparam CHANGE = COMPARE ? (Y_WIDTH == 1 && C <= W && (LEFT || C < W) && (^VALUE !== 1'bx))
                               : (Y_WIDTH == W && (LEFT || C != 1) && (VALUE === 1));
    wire _TECHMAP_FAIL_ = !((LEFT || RIGHT) && !A_SIGNED && !B_SIGNED && W >= 24 && W <= 64 && CHANGE);
    wire [W-1:0] value = LEFT ? B : A;
    localparam [W-1:0] constant_value = VALUE;
    generate
        if (COMPARE) assign Y = value == constant_value;
        else assign Y = value + 1'b1;
    endgenerate
endmodule
