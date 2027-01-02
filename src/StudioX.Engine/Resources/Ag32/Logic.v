// 保留原始的位宽与符号扩展。只有两端都有符号时，Yosys 的关系运算才使用有符号比较。
(* techmap_celltype = "$lt $le $gt $ge" *)
module sx_logic_compare(A, B, Y);
    parameter A_WIDTH = 1, B_WIDTH = 1, Y_WIDTH = 1;
    parameter A_SIGNED = 0, B_SIGNED = 0;
    parameter _TECHMAP_CELLTYPE_ = "";
    input [A_WIDTH-1:0] A;
    input [B_WIDTH-1:0] B;
    output [Y_WIDTH-1:0] Y;

    parameter [A_WIDTH-1:0] _TECHMAP_CONSTMSK_A_ = 0, _TECHMAP_CONSTVAL_A_ = 0;
    parameter [B_WIDTH-1:0] _TECHMAP_CONSTMSK_B_ = 0, _TECHMAP_CONSTVAL_B_ = 0;
    // 比较中任一常量位为 X/Z 时，不以高段决定低段未知的四态结果。
    localparam UNKNOWN = (^(_TECHMAP_CONSTMSK_A_ & _TECHMAP_CONSTVAL_A_) === 1'bx) ||
                         (^(_TECHMAP_CONSTMSK_B_ & _TECHMAP_CONSTVAL_B_) === 1'bx);
    localparam W = A_WIDTH > B_WIDTH ? A_WIDTH : B_WIDTH;
    localparam MATCH = !UNKNOWN && A_WIDTH > 0 && B_WIDTH > 0 && W >= 16 && W <= 64 && Y_WIDTH > 0;
    localparam SIGNED = A_SIGNED && B_SIGNED;
    localparam SWAP = _TECHMAP_CELLTYPE_ == "$gt" || _TECHMAP_CELLTYPE_ == "$le";
    localparam INVERT = _TECHMAP_CELLTYPE_ == "$ge" || _TECHMAP_CELLTYPE_ == "$le";
    wire _TECHMAP_FAIL_ = !MATCH;
    genvar i;
    generate if (MATCH) begin
        wire [W-1:0] a_ext = {{(W-A_WIDTH){SIGNED && A[A_WIDTH-1]}}, A};
        wire [W-1:0] b_ext = {{(W-B_WIDTH){SIGNED && B[B_WIDTH-1]}}, B};
        // 有符号数在扩展后翻转最高位，其无符号顺序即为原顺序。
        wire [W-1:0] bias = {SIGNED, {(W-1){1'b0}}};
        wire [W-1:0] x = (SWAP ? b_ext : a_ext) ^ bias;
        wire [W-1:0] y = (SWAP ? a_ext : b_ext) ^ bias;

        // 每段至多八位，低于本映射的入口宽度。高段相等时才看低段。
        // 节点 1 为根，8 到 15 为从低到高的叶子。空的高段恒等。
        wire [15:1] less, same;
        for (i = 0; i < 8; i = i + 1) begin : leaf
            if (8*i < W) begin
                localparam N = W - 8*i < 8 ? W - 8*i : 8;
                (* keep *) wire lt;
                assign lt = x[8*i+:N] < y[8*i+:N];
                assign less[i+8] = lt;
                assign same[i+8] = x[8*i+:N] == y[8*i+:N];
            end else begin
                assign less[i+8] = 1'b0;
                assign same[i+8] = 1'b1;
            end
        end
        for (i = 1; i < 8; i = i + 1) begin : merge
            assign less[i] = less[2*i+1] | (same[2*i+1] & less[2*i]);
            assign same[i] = same[2*i+1] & same[2*i];
        end
        assign Y = INVERT ? !less[1] : less[1];
    end endgenerate
endmodule

(* techmap_celltype = "$eq $ne" *)
module sx_logic_equal(A, B, Y);
    parameter A_WIDTH = 1, B_WIDTH = 1, Y_WIDTH = 1;
    parameter A_SIGNED = 0, B_SIGNED = 0;
    parameter _TECHMAP_CELLTYPE_ = "";
    parameter [A_WIDTH-1:0] _TECHMAP_CONSTMSK_A_ = 0;
    parameter [B_WIDTH-1:0] _TECHMAP_CONSTMSK_B_ = 0;
    input [A_WIDTH-1:0] A;
    input [B_WIDTH-1:0] B;
    output [Y_WIDTH-1:0] Y;

    localparam W = A_WIDTH > B_WIDTH ? A_WIDTH : B_WIDTH;
    localparam MATCH = A_WIDTH > 0 && B_WIDTH > 0 && W >= 16 && W <= 64 && Y_WIDTH > 0;
    localparam SIGNED = A_SIGNED && B_SIGNED;
    wire _TECHMAP_FAIL_ = !MATCH;
    genvar i;
    generate if (MATCH) begin
        wire [W-1:0] a_ext = {{(W-A_WIDTH){SIGNED && A[A_WIDTH-1]}}, A};
        wire [W-1:0] b_ext = {{(W-B_WIDTH){SIGNED && B[B_WIDTH-1]}}, B};
        // LUT4 可比较两对数据位，只有一端变化时可比较四位。
        localparam STEP = (&_TECHMAP_CONSTMSK_A_) || (&_TECHMAP_CONSTMSK_B_) ? 4 : 2;
        localparam LEAVES = (W + STEP - 1) / STEP;
        localparam GROUPS = (LEAVES + 3) / 4;
        wire [LEAVES*STEP-1:0] delta = a_ext ^ b_ext;
        (* keep *) wire [LEAVES-1:0] different;
        for (i = 0; i < LEAVES; i = i + 1) begin : leaf
            assign different[i] = |delta[i*STEP+:STEP];
        end
        wire [GROUPS*4-1:0] padded = different;
        wire [GROUPS-1:0] group;
        for (i = 0; i < GROUPS; i = i + 1) begin : fold
            assign group[i] = |padded[i*4+:4];
        end
        wire unequal = |group;
        assign Y = _TECHMAP_CELLTYPE_ == "$eq" ? !unequal : unequal;
    end endgenerate
endmodule

(* techmap_celltype = "$reduce_and $reduce_or $reduce_bool $reduce_xor $reduce_xnor" *)
module sx_logic_reduce(A, Y);
    parameter A_WIDTH = 1, Y_WIDTH = 1, A_SIGNED = 0;
    parameter _TECHMAP_CELLTYPE_ = "";
    input [A_WIDTH-1:0] A;
    output [Y_WIDTH-1:0] Y;

    localparam MATCH = A_WIDTH >= 16 && A_WIDTH <= 128 && Y_WIDTH > 0;
    localparam ALL = _TECHMAP_CELLTYPE_ == "$reduce_and";
    localparam INVERT = _TECHMAP_CELLTYPE_ == "$reduce_xnor";
    localparam PARITY = _TECHMAP_CELLTYPE_ == "$reduce_xor" || INVERT;
    wire _TECHMAP_FAIL_ = !MATCH;
    genvar i;
    generate if (MATCH) begin
        // 四输入归约，末组以运算的单位元补齐。XNOR 只在树根取反一次。
        localparam N1 = (A_WIDTH + 3) / 4;
        localparam N2 = (N1 + 3) / 4;
        localparam N3 = (N2 + 3) / 4;
        wire [4*N1-1:0] data = {{(4*N1-A_WIDTH){ALL}}, A};
        (* keep *) wire [N1-1:0] first;
        for (i = 0; i < N1; i = i + 1) begin : leaf
            wire [3:0] v = data[i*4+:4];
            assign first[i] = ALL ? &v : PARITY ? ^v : |v;
        end
        wire [4*N2-1:0] a1 = {{(4*N2-N1){ALL}}, first};
        wire [N2-1:0] second;
        for (i = 0; i < N2; i = i + 1) begin : fold
            wire [3:0] v = a1[i*4+:4];
            assign second[i] = ALL ? &v : PARITY ? ^v : |v;
        end
        wire [4*N3-1:0] a2 = {{(4*N3-N2){ALL}}, second};
        wire [N3-1:0] third;
        for (i = 0; i < N3; i = i + 1) begin : join_groups
            wire [3:0] v = a2[i*4+:4];
            assign third[i] = ALL ? &v : PARITY ? ^v : |v;
        end
        wire result = ALL ? &third : PARITY ? ^third : |third;
        assign Y = INVERT ? !result : result;
    end endgenerate
endmodule
