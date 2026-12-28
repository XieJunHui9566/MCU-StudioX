`timescale 1ns/1ps
module tb_author;
`ifdef TEST_AUTHOR
    localparam BASE=32'h60010300;
`else
    localparam BASE=32'h60010000;
`endif
    reg clk=0, resetn=0, req=1, take=1;
    always #2.5 clk=~clk;
    reg [1:0] trans=0;
    reg wr=0;
    reg [2:0] size=2;
    reg [31:0] addr=0, data=0;
    wire [31:0] rd;
    wire ready,err,ack,pulse,armed;
    wire [3:0] a,b,irq;
    integer i,count=0;
    always @(posedge clk) if (pulse) count=count+1;
    user_logic dut(.sys_clock(clk), .resetn(resetn), .stop(1'b0), .bus_clock(clk),
`ifdef TEST_HANDSHAKE
        .ip_request_in(req), .ip_rx_ready(take), .ip_rx_ack(ack), .ip_rx_armed(armed), .local_int(irq),
`elsif TEST_AUTHOR
        .ip_sync1_in(req), .ip_rx_ready(take), .ip_rx_ack(ack), .ip_rx_pulse(pulse), .ip_rx_armed(armed),
        .ip_io_in0(4'd13), .ip_io_out0(a), .ip_io_out1(b),
`endif
        .mem_ahb_htrans(trans), .mem_ahb_hwrite(wr), .mem_ahb_haddr(addr),
        .mem_ahb_hready(ready), .mem_ahb_hsize(size), .mem_ahb_hwdata(data),
        .mem_ahb_hrdata(rd), .mem_ahb_hreadyout(ready), .mem_ahb_hresp(err));
    task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
    task transfer;
        input write_en;
        input [31:0] offset, value;
        input illegal;
        begin
            if (ready !== 1) $fatal(1,"ready before address");
            addr=BASE+offset; wr=write_en; trans=2; data=~value; tick(1);
            addr=0; trans=0; wr=0; data=value;
            if (ready !== 0) $fatal(1,"wait cycle");
            tick(3);
            if ({ready,err} !== {1'b0,illegal}) $fatal(1,"first error response at %h",offset);
            tick(1);
            if ({ready,err} !== {1'b1,illegal}) $fatal(1,"completion");
            if (!write_en && !illegal && rd !== value) $fatal(1,"offset=%h exp=%h got=%h",offset,value,rd);
        end
    endtask
    initial begin
`ifdef TEST_FULL
        tick(5); resetn=1; tick(5);
        for (i=0; i<8; i=i+1) transfer(1,256+i*4,32'ha5a58000+i,0);
        for (i=0; i<8; i=i+1) begin
            transfer(0,256+i*4,32'ha5a58000+i,i>=4);
            transfer(1,512+i*4,0,1);
            transfer(0,512+i*4,32'ha5a58000+i,0);
        end
        transfer(1,288,0,1);
        transfer(1,0,0,1);
        resetn=0; tick(3); resetn=1; tick(5);
        for (i=0; i<8; i=i+1) transfer(0,512+i*4,0,0);
`elsif TEST_HANDSHAKE
        tick(5); resetn=1; tick(12);
        if ({armed,ack,irq} !== 0) $fatal(1,"stale request");
        for (i=0;i<4;i=i+1) begin
            req=0; take=0; tick(8);
            if ({armed,ack,irq} !== 6'b100000) $fatal(1,"idle");
            #(0.5+i) req=1; tick(8);
            transfer(0,16,0,0);
            if ({ack,irq} !== 0) $fatal(1,"blocked");
            take=1; tick(6);
            if ({ack,irq} !== 5'b10001) $fatal(1,"missing ack or interrupt");
            transfer(0,16,1,0);
            transfer(1,16,1,0); tick(3);
            transfer(0,16,0,0);
            if ({ack,irq} !== 5'b10000) $fatal(1,"clear or repeat");
        end
        resetn=0; tick(3); resetn=1; tick(10);
        if ({ack,armed,irq} !== 0) $fatal(1,"replayed after reset");
`else
        tick(5); resetn=1; tick(12);
        if ({armed,ack,pulse} !== 0 || count !== 0) $fatal(1,"held request");
        for(i=0;i<6;i=i+1) begin
            #1 req=0; tick(6);
            if ({armed,ack} !== 2'b10) $fatal(1,"no idle");
            take=0; #(0.4+i*0.65) req=1; tick(10);
            if (count!==i || ack!==0) $fatal(1,"back pressure");
            take=1; tick(1);
            if ({ack,pulse}!==2'b11) $fatal(1,"pulse");
            tick(8);
            if ({ack,pulse}!==2'b10 || count!==i+1) $fatal(1,"duplicate");
        end
        transfer(1,0,5,0); transfer(1,4,8,0);
        transfer(0,0,5,0); transfer(0,4,0,1);
        transfer(0,8,13,0); transfer(1,8,1,1); transfer(0,12,0,0);
        transfer(1,16,0,1); transfer(1,2,0,1); transfer(1,4096,0,1);
        size=1; transfer(1,0,0,1); size=2;
        if ({a,b} !== 8'h58) $fatal(1,"control changed");
        resetn=0; tick(3); resetn=1; tick(10);
        if ({a,b,ack,armed,pulse} !== 0 || count!==6) $fatal(1,"reset or replay");
        transfer(0,0,0,0);
`endif
        $display("AUTHOR_OK");
        $finish;
    end
endmodule
