// 动态位选仅在地址完整覆盖输入且不会越界时等价于二进制选择器。
(* techmap_celltype = "$shiftx" *)
module sx_index(A, B, Y);
    parameter A_WIDTH = 1, B_WIDTH = 1, Y_WIDTH = 1, A_SIGNED = 0, B_SIGNED = 0;
    input [A_WIDTH-1:0] A;
    input [B_WIDTH-1:0] B;
    output [Y_WIDTH-1:0] Y;
    localparam MATCH = B_WIDTH >= 3 && B_WIDTH <= 6 && (1 << B_WIDTH) == A_WIDTH && !B_SIGNED && Y_WIDTH == 1;
    wire _TECHMAP_FAIL_ = !MATCH;
    generate if (MATCH) begin
        \$bmux #(.WIDTH(1), .S_WIDTH(B_WIDTH)) pick (.A(A), .S(B), .Y(Y));
    end endgenerate
endmodule

// 按地址高低位并行译码，各组数据经掩码后归并，不串接逐级二选一。
(* techmap_celltype = "$bmux" *)
module sx_selector(A, S, Y);
    parameter WIDTH = 1, S_WIDTH = 1;
    localparam N = 1 << S_WIDTH;
    input [WIDTH*N-1:0] A;
    input [S_WIDTH-1:0] S;
    output [WIDTH-1:0] Y;
    localparam MATCH = S_WIDTH >= 3 && S_WIDTH <= 6 && WIDTH >= 1 && WIDTH <= 16;
    wire _TECHMAP_FAIL_ = !MATCH;
    genvar i, j;
    generate if (MATCH) begin
        localparam L = S_WIDTH / 2;
        localparam H = S_WIDTH - L;
        wire [(1<<L)-1:0] low;
        wire [(1<<H)-1:0] high;
        for (i = 0; i < (1<<L); i = i + 1) assign low[i] = S[L-1:0] == i;
        for (i = 0; i < (1<<H); i = i + 1) assign high[i] = S[S_WIDTH-1:L] == i;
        for (j = 0; j < WIDTH; j = j + 1) begin : lane
            wire [N-1:0] masked;
            for (i = 0; i < N; i = i + 1)
                assign masked[i] = A[i*WIDTH+j] & low[i%(1<<L)] & high[i>>L];
            assign Y[j] = |masked;
        end
    end endgenerate
endmodule

// 从大跨度到小跨度映射桶形移位。移位量的高位先处理，末级仅需连接相邻数据。
(* techmap_celltype = "$shl $shr $sshl $sshr" *)
module sx_barrel(A, B, Y);
    parameter A_WIDTH = 1, B_WIDTH = 1, Y_WIDTH = 1, A_SIGNED = 0, B_SIGNED = 0;
    parameter _TECHMAP_CELLTYPE_ = "";
    input [A_WIDTH-1:0] A;
    input [B_WIDTH-1:0] B;
    output [Y_WIDTH-1:0] Y;
    localparam LEFT = _TECHMAP_CELLTYPE_ == "$shl" || _TECHMAP_CELLTYPE_ == "$sshl";
    localparam EXTEND = _TECHMAP_CELLTYPE_ == "$sshr" && A_SIGNED;
    localparam MATCH = A_WIDTH >= 8 && A_WIDTH <= 32 && A_WIDTH == Y_WIDTH &&
                       B_WIDTH >= 3 && B_WIDTH <= 6 && !B_SIGNED;
    wire _TECHMAP_FAIL_ = !MATCH;
    genvar i, j;
    generate if (MATCH) begin
        wire [A_WIDTH-1:0] stage [0:B_WIDTH];
        assign stage[0] = A;
        for (i = 0; i < B_WIDTH; i = i + 1) begin : step
            localparam K = B_WIDTH - 1 - i;
            localparam D = 1 << K;
            for (j = 0; j < A_WIDTH; j = j + 1) begin : lane
                wire next_bit;
                if (LEFT && j >= D) assign next_bit = stage[i][j-D];
                else if (!LEFT && j+D < A_WIDTH) assign next_bit = stage[i][j+D];
                else assign next_bit = EXTEND ? A[A_WIDTH-1] : 1'b0;
                assign stage[i+1][j] = B[K] ? next_bit : stage[i][j];
            end
        end
        assign Y = stage[B_WIDTH];
    end endgenerate
endmodule
