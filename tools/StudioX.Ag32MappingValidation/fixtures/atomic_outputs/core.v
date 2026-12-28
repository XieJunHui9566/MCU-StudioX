// Stage channels 0..6 first. Writing stage7 latches the whole frame on the following clock.
module sx_open_atomic_outputs #(parameter WIDTH = 8) (
    input wire clk, input wire resetn,
    output wire [WIDTH-1:0] out0,
    output wire [WIDTH-1:0] out1,
    output wire [WIDTH-1:0] out2,
    output wire [WIDTH-1:0] out3,
    output wire [WIDTH-1:0] out4,
    output wire [WIDTH-1:0] out5,
    output wire [WIDTH-1:0] out6,
    output wire [WIDTH-1:0] out7,
    input wire [WIDTH-1:0] stage0_control, input wire stage0_post,
    input wire [WIDTH-1:0] stage1_control, input wire stage1_post,
    input wire [WIDTH-1:0] stage2_control, input wire stage2_post,
    input wire [WIDTH-1:0] stage3_control, input wire stage3_post,
    input wire [WIDTH-1:0] stage4_control, input wire stage4_post,
    input wire [WIDTH-1:0] stage5_control, input wire stage5_post,
    input wire [WIDTH-1:0] stage6_control, input wire stage6_post,
    input wire [WIDTH-1:0] stage7_control, input wire stage7_post,
    output reg [WIDTH-1:0] live0_result,
    output reg [WIDTH-1:0] live1_result,
    output reg [WIDTH-1:0] live2_result,
    output reg [WIDTH-1:0] live3_result,
    output reg [WIDTH-1:0] live4_result,
    output reg [WIDTH-1:0] live5_result,
    output reg [WIDTH-1:0] live6_result,
    output reg [WIDTH-1:0] live7_result
);
    // Local reset prevents the MCU reset path from driving all output enables.
    reg running = 0;
    always @(posedge clk) begin
        running <= resetn;
        if (!running) begin
            live0_result <= 0;
            live1_result <= 0;
            live2_result <= 0;
            live3_result <= 0;
            live4_result <= 0;
            live5_result <= 0;
            live6_result <= 0;
            live7_result <= 0;
        end else if (stage7_post) begin
            live0_result <= stage0_control;
            live1_result <= stage1_control;
            live2_result <= stage2_control;
            live3_result <= stage3_control;
            live4_result <= stage4_control;
            live5_result <= stage5_control;
            live6_result <= stage6_control;
            live7_result <= stage7_control;
        end
    end
    assign out0 = live0_result;
    assign out1 = live1_result;
    assign out2 = live2_result;
    assign out3 = live3_result;
    assign out4 = live4_result;
    assign out5 = live5_result;
    assign out6 = live6_result;
    assign out7 = live7_result;
endmodule
