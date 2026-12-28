`timescale 1ns/1ps
`ifdef FULL_BANK
`define STORE_CLOCK
`endif
`ifdef LOGIC_ONLY
`define FULL_BANK
`endif
`ifdef HYBRID_V3
`define HYBRID
`define RELOCATED
`endif
`ifdef HYBRID
`define STORE_CLOCK
`define SHARED
`endif
`ifdef CATALOG
`define MIXED
`define RELOCATED
`endif
`ifdef MIXED
`define SHARED
`endif
module tb_open;
    reg clk=0, rst=0, wr=0;
    always #2.5 clk=~clk;
    reg mem_clk = 0;
    integer half_period = 5;
    always #(half_period) mem_clk = ~mem_clk;
    reg [1:0] trans=0;
    reg [2:0] size=2;
    reg [31:0] addr=0, data=0;
    wire [31:0] rd;
    wire ready, err;
    wire [3:0] irq;
`ifdef GPIO_MULTI
    reg [7:0] a=0, b=0;
    reg valid=0;
    wire [7:0] peak;
`endif
`ifdef ROUTED
    pins dut();
    // GPIO_ROUTE
    assign rd=dut.rv32.mem_ahb_hrdata;
    assign ready=dut.rv32.mem_ahb_hreadyout;
    assign err=dut.rv32.mem_ahb_hresp;
    assign irq=dut.rv32.local_int;
    initial begin
        force dut.gclksw_gclk.outclk=clk;
`ifdef STORE_CLOCK
        force dut.bus_clk_gclk.outclk=mem_clk;
`endif
        force dut.rv32.resetn_out=rst;
        force dut.rv32.mem_ahb_haddr=addr;
        force dut.rv32.mem_ahb_hwrite=wr;
        force dut.rv32.mem_ahb_htrans=trans;
        force dut.rv32.mem_ahb_hwdata=data;
        force dut.rv32.mem_ahb_hready=ready;
        force dut.rv32.mem_ahb_hsize=size;
    end
`else
    user_logic dut(.sys_clock(clk),.bus_clock(mem_clk),.resetn(rst),.stop(1'b0),
`ifdef GPIO_MULTI
        .ip_meter_a(a), .ip_meter_b(b), .ip_meter_valid(valid), .ip_meter_peak(peak),
`endif
`ifndef NO_IRQ
        .local_int(irq),
`endif
        .mem_ahb_htrans(trans),.mem_ahb_hready(ready),.mem_ahb_haddr(addr),
        .mem_ahb_hsize(size),.mem_ahb_hwrite(wr),.mem_ahb_hwdata(data),
        .mem_ahb_hrdata(rd),.mem_ahb_hreadyout(ready),.mem_ahb_hresp(err));
`endif
`ifdef SHARED
`ifndef ROUTED
    // Score the public IP pins at the consuming edge, including repeated
    // writes. No command may leak out during another word's wait states.
    reg expect_mask=0, expect_count=0;
    reg [31:0] command;
    always @(posedge clk) begin
        if (rst) begin
            if (dut.sx_ip_u_left.mask_post !== (ready && expect_mask)) $fatal(1,"format 2 post");
            if (ready && expect_mask && dut.sx_ip_u_left.mask_control !== command[7:0]) $fatal(1,"format 2 control");
`ifdef MIXED
`ifdef CATALOG
            if (dut.sx_ip_u_count0.counter_post !== (ready && expect_count)) $fatal(1,"format 3 post");
            if (ready && expect_count && dut.sx_ip_u_count0.counter_control !== command[7:0]) $fatal(1,"format 3 control");
`else
            if (dut.sx_ip_u_count0.post !== (ready && expect_count)) $fatal(1,"format 1 post");
            if (ready && expect_count && dut.sx_ip_u_count0.control !== command) $fatal(1,"format 1 control");
`endif
`endif
        end
        if (ready || !rst) begin expect_mask<=0; expect_count<=0; end
    end
`endif
`endif
    task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
    task access_word; input write_en; input [31:0] offset, payload; input illegal;
        integer extra;
        reg stored;
        begin
            stored=0;
`ifdef STORE_CLOCK
`ifdef HYBRID
            stored=!illegal && (offset==0 || offset=='h14 || offset>='h24);
`else
            stored=!illegal && offset!='h10;
`endif
`endif
            if (ready!==1) $fatal(1,"address stall");
            addr=32'h60010000+offset;
`ifdef RELOCATED
            // Same stimulus, relocated monitor windows. Keep the original logical slots.
            if (offset>=4 && offset<=12) addr=32'h60010100+offset-4;
            if (offset>='h18 && offset<='h20) addr=32'h60010200+offset-'h18;
`endif
            wr=write_en; trans=2; data=~payload; tick(1);
`ifdef SHARED
`ifndef ROUTED
            command=payload;
            expect_mask=write_en && !illegal && offset==8;
            expect_count=write_en && !illegal && offset=='h24;
`endif
`endif
            addr=0; wr=!write_en; trans=0; data=payload; tick(3);
            if ({ready,err}!=={1'b0,illegal}) $fatal(1,"first response at %h",offset);
            tick(1);
            extra=0;
            // Allow two transfers at 4:1 only for the reset/drain test.
            while (stored && ready===0 && extra<(half_period==5 ? 10 : 32)) begin
                if (err!==0) $fatal(1,"error during wait at %h",offset);
                tick(1); extra=extra+1;
            end
            if (stored) $display("STORE %h half_period=%0d extra=%0d",offset,half_period,extra);
            if (stored && half_period==5 && (extra<7 || extra>10)) $fatal(1,"100 MHz wait %0d",extra);
            if (stored && extra<4) $fatal(1,"early store response at %h",offset);
            if ({ready,err}!=={1'b1,illegal}) $fatal(1,"completion at %h",offset);
            if (!write_en && rd!==(illegal ? 0 : payload)) $fatal(1,"offset %h read %h",offset,rd);
        end
    endtask
    integer w;
    initial begin
        tick(6); rst=1; tick(6);
`ifdef FULL_BANK
        for (w=0;w<16;w=w+1)
            access_word(1,(w<4 ? w : w+1)*4,32'hdf00800a ^ (w*32'h11111111),0);
        access_word(1,'h10,32'hffffffff,0);
        access_word(0,'h10,0,0);
        access_word(1,'h44,123,1);
        access_word(1,'h1040,123,1);
        size=1; access_word(1,'h40,123,1); size=2;
        access_word(1,'h41,123,1);
        for (w=15;w>=0;w=w-1)
            access_word(0,(w<4 ? w : w+1)*4,32'hdf00800a ^ (w*32'h11111111),0);
        rst=0; tick(5); rst=1; tick(5);
        for (w=0;w<16;w=w+1)
            access_word(0,(w<4 ? w : w+1)*4,0,0);
        access_word(1,'h40,32'hfffffeab,0);
        access_word(0,'h40,32'hfffffeab,0);
        access_word(0,0,0,0);
`ifdef STORE_CLOCK
        // Abort an outstanding write while the memory is running at 50 MHz.
        // The one-cycle reset may not coincide with a memory clock edge.
        half_period=10;
        addr=32'h60010040; wr=1; trans=2; tick(1);
        addr=0; wr=0; trans=0; data=32'hBADCAFFE; tick(3);
        if (ready!==0) $fatal(1,"store not pending");
        rst=0; tick(1); rst=1;
        access_word(1,0,32'h20304050,0);
        access_word(0,'h40,0,0);
        access_word(0,0,32'h20304050,0);
`endif
`elsif CONTRACT
        access_word(0,'h100,1,0);
        access_word(1,'h100,8'hfe,0);
        access_word(0,'h100,8'hfe,0);
        access_word(1,'h108,0,1);
        access_word(0,'h104,0,1);
        access_word(1,'h300,1,1);
        access_word(0,'h500,0,1);
        access_word(1,'h500,3,0); tick(14);
        access_word(0,'h504,2,0);
        access_word(0,'h204,3,0);
        if (irq!==4'b0100) $fatal(1,"done IRQ");
        access_word(1,'h200,1,0);
        access_word(0,'h204,0,0);
        access_word(1,'h500,0,0); tick(5);
        if (irq!==0) $fatal(1,"clear done IRQ");
        rst=0; tick(3); rst=1; tick(3);
        access_word(0,'h100,1,0);
`elsif FRAME
        for (w=0; w<7; w=w+1) access_word(1,'h40+w*4,'h80+w,0);
        access_word(0,'h60,0,0);
        access_word(1,'h80,0,1);
        access_word(0,'h5c,0,1);
        access_word(1,'h5c,'hab,0);
        for (w=0; w<7; w=w+1) access_word(0,'h60+w*4,'h80+w,0);
        access_word(1,'h7c,0,1);
        access_word(0,'h7c,'hab,0);
        access_word(1,'h40,1,0);
        access_word(0,'h60,'h80,0);
        access_word(1,'h5c,'hab,0);
        access_word(0,'h60,1,0);
        rst=0; tick(5); rst=1; tick(5);
        access_word(0,'h7c,0,0);
`elsif SPARSE
        for (w=0;w<7;w=w+1)
            access_word(1,(w<4 ? w : w+1)*4,32'habc00080+w,0);
        access_word(0,'h24,0,0);
        access_word(1,'h20,1234,1);
        access_word(0,'h800,0,1);
        access_word(1,'h800,'hab,0);
        for (w=0;w<7;w=w+1)
            access_word(0,'h24+w*4,'h80+w,0);
        access_word(1,'hffc,0,1);
        access_word(0,'hffc,'hab,0);
        access_word(1,0,1,0);
        access_word(0,'h24,'h80,0);
        access_word(1,'h800,'hab,0);
        access_word(0,'h24,1,0);
        rst=0; tick(5); rst=1; tick(5);
        access_word(0,'hffc,0,0);
`elsif SHARED
`ifdef MIXED
        access_word(1,'h24,32'h12340010,0);
        access_word(1,'h24,32'h12340010,0);
        for (w=0;w<8;w=w+1)
            access_word(1,'h24+w*4,'h10+w,0);
`endif
        access_word(1,4,8'h20,0);
        access_word(1,8,32'h123400ff,0);
        access_word(1,8,32'h123400ff,0);
        size=1; access_word(1,8,32'h56,1); size=2;
        access_word(1,8,8'hff,0);
        access_word(1,'h18,8'h30,0);
        access_word(1,'h1c,8'h77,0);
        access_word(0,'h18,0,1);
        access_word(1,'h20,32'h1234,1);
        access_word(1,0,32'h80001234,0); tick(10);
        access_word(0,12,1,0);
        access_word(0,'h20,0,0);
        access_word(0,'h10,32'h40000034,0);
        access_word(1,'h14,32'h8000f456,0); tick(10);
        access_word(0,'h10,32'hc0007434,0);
        if (irq!==4'b0100) $fatal(1,"shared IRQ");
        access_word(1,'h10,32'h40000000,0);
        access_word(0,'h10,32'h80007434,0);
        if (irq!==4'b0100) $fatal(1,"cleared peer");
        access_word(1,'h10,32'h80000000,0); tick(3);
        if (irq!==0) $fatal(1,"IRQ stuck");
        access_word(1,'h18,0,0);
        access_word(0,'h20,0,0);
        access_word(0,12,1,0);
        access_word(0,8,'hff,0);
        access_word(0,'h1c,'h77,0);
`ifdef HYBRID
        // Paired validity must distinguish an unwritten neighbour. The
        // compressed RAM row is not sufficient to authorize a transfer.
        access_word(0,'h24,0,0);
        access_word(1,'h24,32'h12345678,0);
        access_word(0,'h28,0,0);
        access_word(1,'h824,32'hdeadbeef,0);
        access_word(0,'h24,32'h12345678,0);
        access_word(0,'h1024,0,1);
        access_word(1,'h424,32'hBADDC0DE,1);
        access_word(0,'h825,0,1);
        size=1; access_word(1,'h824,32'hBADDC0DE,1); size=2;
        access_word(0,'h824,32'hdeadbeef,0);
        access_word(0,'h24,32'h12345678,0);
        access_word(0,12,1,0);
        access_word(0,'h40,0,1);
        access_word(0,0,32'h80001234,0);
        access_word(0,'h14,32'h8000f456,0);
        access_word(0,12,1,0);
        rst=0; tick(1); rst=1; tick(2);
        access_word(0,'h824,0,0);
        access_word(0,'h24,0,0);
        // Abort after launch, before the slow domain acknowledges. A
        // local register access must not reuse the abandoned RAM result.
        half_period=10;
        addr=32'h60010824; wr=1; trans=2; tick(1);
        addr=0; wr=0; trans=0; data=32'hFEEDBA5E; tick(3);
        if (ready!==0) $fatal(1,"mixed store not pending");
        rst=0; tick(1); rst=1;
        access_word(1,8,8'h63,0);
        access_word(0,8,8'h63,0);
        access_word(0,'h824,0,0);
        access_word(1,'h28,32'hdace40fe,0);
        access_word(0,'h28,32'hdace40fe,0);
        access_word(0,'h24,0,0);
`endif
`ifdef MIXED
        for (w=0;w<8;w=w+1)
            access_word(0,'h24+w*4,'h10+w+((8'h34 >> w) & 1),0);
        access_word(1,0,0,0);
        access_word(1,0,'hff,0);
        for (w=0;w<8;w=w+1)
            access_word(0,'h24+w*4,'h11+w+((8'h34 >> w) & 1),0);
        rst=0; tick(5); rst=1; tick(5);
        access_word(0,'h40,0,0);
`endif
`elsif GPIO_MULTI
        access_word(1,0,100,0);
        access_word(1,4,255,0);
        access_word(0,4,255,0);
        a=170; b=18; tick(2); valid=1; tick(10);
        if (peak!==170) $fatal(1,"channel a: %h",peak);
        access_word(0,8,1,0);
        valid=0; a=32; b=85; tick(2); valid=1; tick(10);
        if (peak!==85) $fatal(1,"channel b: %h",peak);
        access_word(0,8,1,0);
        access_word(1,4,0,0);
        valid=0; tick(2); valid=1; tick(10);
        if (peak!==0) $fatal(1,"mask: %h",peak);
`elsif MULTI
        access_word(1,'h2c,'hfffffaff,0);
        access_word(0,'h2c,'haff,0);
        access_word(1,'h44,'h900,0);
        access_word(0,'h44,0,1);
        access_word(1,'hfc,1,1);
        access_word(1,'h20,32'h8fff0055,0); tick(9);
        access_word(0,'h80,32'h80000aff,0);
        access_word(0,'hfc,1,0);
        if (irq!==4'b0100) $fatal(1,"missing alarm");
        access_word(1,'h80,32'h80000000,0); tick(3);
        if (irq!==0) $fatal(1,"clear alarm");
        access_word(1,'h20,0,0);
        access_word(1,'h20,32'h80010834,0); tick(9);
        access_word(0,'h80,32'h834,0);
        access_word(0,'hfc,1,0);
        if (irq!==0) $fatal(1,"spurious alarm");
        access_word(1,'h20,0,0);
        access_word(1,'h20,32'h80000aaa,0); tick(9);
        access_word(0,'hfc,2,0);
        access_word(1,'h44,'h900,0);
        access_word(0,'hfc,0,0);
        rst=0; tick(5); rst=1; tick(5);
        access_word(0,'h80,0,0);
        access_word(0,'h2c,0,0);
        if (irq!==0) $fatal(1,"reset alarm");
`else
        access_word(1,'h3c0,'hda7af11e,0);
        access_word(0,'h3c0,'hda7af11e,0);
        access_word(0,'h44,0,1);
        access_word(1,'hffc,'hffffffff,1);
        access_word(0,0,0,1);
        access_word(1,'h3c1,1,1);
        access_word(1,'h13c0,2,1);
        access_word(1,'h1003c0,3,1);
        size=1; access_word(1,'h3c0,4,1); size=2;
        access_word(0,'h3c0,'hda7af11e,0);
        access_word(1,'h2c,'h1234,0);
        access_word(0,'h2c,'h234,0);
        access_word(1,'h44,1,0); tick(6);
        access_word(0,'h2c,'h235,0);
        access_word(0,'hffc,32'h80000000,0);
`ifndef NO_IRQ
        if (irq!==4'b0100) $fatal(1,"interrupt route %b",irq);
`endif
        access_word(1,'h80,32'h00000001,0);
        access_word(0,'h80,32'h80000000,0);
        access_word(1,'h80,32'h80000000,0); tick(3);
        access_word(0,'h80,0,0);
`ifndef NO_IRQ
        if (irq!==0) $fatal(1,"interrupt deassert");
`endif
        access_word(1,'h44,0,0); access_word(1,'h44,1,0); tick(6);
        rst=0; tick(4); rst=1; tick(4);
        access_word(0,'h2c,0,0);
        access_word(0,'h80,0,0);
`ifndef NO_IRQ
        if (irq!==0) $fatal(1,"interrupt reset");
`endif
`endif
        $display("OPEN_IP_OK"); $finish;
    end
endmodule
