`timescale 1ns/1ps
module tb_user_logic;
    // CONFIG
    localparam CPOL=MODE>>1, CPHA=MODE&1, MASK=(1<<BITS)-1;
    localparam START=32'h80000000, ACK=32'h40000000, CLEAR=32'h20000000;
    reg clk=0, resetn=0, rx=1, miso=0;
    always #2.5 clk=~clk;
    reg [1:0] trans=0;
    reg wr=0;
    reg [31:0] addr=0, data=0;
    wire [31:0] rd;
    wire tx, de, mosi, sck, cs, ready, err;
    user_logic dut(.sys_clock(clk), .resetn(resetn), .bus_clock(clk), .stop(1'b0),
        .ip_line_rx(rx), .ip_line_tx(tx), .ip_line_de(de),
        .ip_bus_miso(miso), .ip_bus_mosi(mosi), .ip_bus_sck(sck), .ip_bus_cs(cs),
        .mem_ahb_htrans(trans), .mem_ahb_hready(ready), .mem_ahb_hwrite(wr),
        .mem_ahb_haddr(addr), .mem_ahb_hsize(3'd2), .mem_ahb_hwdata(data),
        .mem_ahb_hreadyout(ready), .mem_ahb_hresp(err), .mem_ahb_hrdata(rd));

    task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
    task transfer; input write_en; input [4:0] offset; input [31:0] value;
        begin
            addr=32'h60010000+offset; trans=2; wr=write_en; data=~value; tick(1);
            wr=0; trans=0; data=value; tick(4);
            if ({ready,err} !== 2'b10) $fatal(1,"AHB transfer");
        end
    endtask
    task drive_rx; input [7:0] octet; input bad_parity, bad_stop;
        integer k;
        begin
            rx=0; tick(BIT_TICKS);
            for(k=0;k<8;k=k+1) begin rx=octet[k]; tick(BIT_TICKS); end
            if(FMT==1 || FMT==2) begin rx=(^octet)^(FMT==2)^bad_parity; tick(BIT_TICKS); end
            if(FMT==3) begin rx=1; tick(BIT_TICKS); end
            rx=!bad_stop; tick(BIT_TICKS); rx=1; tick(5);
        end
    endtask
    task expect_tx; input level; input integer cycles;
        integer k;
        begin
            for(k=0;k<cycles;k=k+1) begin
                if(tx!==level || de==INV || de===1'bx) $fatal(1,"TX timing or DE glitch at %t",$time);
                rx=tx; tick(1);
            end
        end
    endtask
    task expect_frame; input [7:0] octet;
        integer k;
        begin
            expect_tx(0,BIT_TICKS);
            for(k=0;k<8;k=k+1) expect_tx(octet[k],BIT_TICKS);
            if(FMT==1 || FMT==2) expect_tx((^octet)^(FMT==2),BIT_TICKS);
            expect_tx(1,FMT==3 ? BIT_TICKS*2 : BIT_TICKS);
        end
    endtask
    task phase; input level; input integer cycles;
        integer k;
        begin
            for(k=0;k<cycles;k=k+1) begin
                if(sck!==level || cs!==CSINV[0]) $fatal(1,"SCK or CS timing at %t",$time);
                tick(1);
            end
        end
    endtask
    task spi_frame; input [23:0] out_data, in_data; input keep;
        integer k, pos;
        begin
            transfer(1,4,START | (keep ? 32'h10000000 : 0) | (out_data & MASK));
            tick(2);
            for(k=0;k<BITS;k=k+1) begin
                pos=LSB ? k : BITS-1-k;
                if(!CPHA) miso=in_data[pos];
                phase(CPOL,k==0 ? SETUP : IDLE);
                if(CPHA) miso=in_data[pos];
                if(mosi!==out_data[pos]) $fatal(1,"MOSI order at bit %d",k);
                phase(!CPOL,ACTIVE);
                if(CPHA && mosi!==out_data[pos]) $fatal(1,"MOSI hold");
            end
            phase(CPOL,HOLD);
            if(cs!==(keep ? CSINV[0] : !CSINV) || sck!==CPOL[0] || !dut.sx_ip_bus_done)
                $fatal(1,"SPI hold or completion");
            transfer(0,4,0);
            if(rd[31:29]!==3'b010 || (rd & MASK)!==(in_data & MASK) || rd[24]!==keep)
                $fatal(1,"SPI result %h",rd);
        end
    endtask
    initial begin
        tick(6); resetn=1; tick(5);
        if(tx!==1 || de!==INV[0] || sck!==CPOL[0] || cs!==!CSINV) $fatal(1,"idle");
        // First frames share CS. An unread result cannot be overwritten.
        spi_frame(24'hb1215a,24'h5e63a9,1);
        transfer(1,4,START); transfer(0,4,0);
        if(!rd[25] || (rd & MASK)!==(24'h5e63a9 & MASK) || cs!==CSINV[0]) $fatal(1,"unread");
        transfer(1,4,ACK|CLEAR);
        spi_frame(24'h78de31,24'h9a00bc,0);
        transfer(1,4,ACK); transfer(0,16,0);
        if(!rd[0]) $fatal(1,"SPI done to edge capture");
        transfer(1,16,1); transfer(0,16,0);
        if(rd[0]) $fatal(1,"event clear");
        spi_frame(24'h112233,24'h44aadd,1);
        transfer(1,4,ACK|32'h08000000); tick(2);
        if(cs!==!CSINV) $fatal(1,"explicit CS release");
        if(MIXED) begin
            transfer(1,8,32'hfffe0000); transfer(0,8,0);
            if(rd!==0) $fatal(1,"PWM mask");
            transfer(1,12,32'hcd123456); transfer(0,12,0);
            if(rd!==32'hcd123456) $fatal(1,"generic word");
        end
        transfer(1,0,START|8'ha6);
        tick(2);
        fork
            begin
                expect_tx(1,PRE);
                expect_frame(8'ha6); expect_frame(8'h59);
                expect_tx(1,POST-1);
                // A falling edge sampled on the final DE cycle still
                // belongs to the transmitter after synchronization.
                if(de!==!INV[0] || tx!==1) $fatal(1,"last DE cycle");
                rx=0; tick(1);
                if(de!==INV[0] || !dut.sx_ip_line_done) $fatal(1,"DE hold");
            end
            begin
                tick(PRE+1);
                transfer(1,0,START|8'h59);
                transfer(1,0,START|8'h77);
                transfer(0,0,0);
                if(rd[31:29]!==3'b100 || !rd[25]) $fatal(1,"TX overflow %h",rd);
                transfer(1,0,CLEAR);
            end
        join
        rx=1; tick(2);
        if(dut.sx_ip_u_line.receiving!==0) $fatal(1,"stale echo started RX");
        tick(4); transfer(0,0,0);
        if(rd[31:25]!==7'b0010000) $fatal(1,"local echo or busy %h",rd);
        rx=0; tick(3); rx=1; tick(BIT_TICKS);
        drive_rx(8'h53,0,0); drive_rx(8'h14,0,0);
        transfer(0,0,0);
        if(rd[30]!==1 || !rd[28] || rd[7:0]!==8'h53) $fatal(1,"RX overrun %h",rd);
        transfer(1,0,ACK|CLEAR);
        drive_rx(8'h62,0,1); transfer(0,0,0);
        if(rd[30] || !rd[27] || rd[28]) $fatal(1,"stop bit %h",rd);
        transfer(1,0,CLEAR);
        if(FMT==1 || FMT==2) begin
            drive_rx(8'h36,1,0); transfer(0,0,0);
            if(rd[30] || !rd[26] || rd[27]) $fatal(1,"parity");
            transfer(1,0,CLEAR);
        end
        drive_rx(8'hfe,0,0); transfer(0,0,0);
        if(!rd[30] || rd[28:25]!==0 || rd[7:0]!==8'hfe) $fatal(1,"recovery");
        transfer(1,0,START|8'h33); tick(PRE+3);
        transfer(1,4,START|1); tick(2);
        resetn=0; tick(1);
        if(cs!==!CSINV || sck!==CPOL[0]) $fatal(1,"pin reset");
        resetn=1; tick(1);
        if(tx!==1 || de!==INV[0] || cs!==!CSINV || sck!==CPOL[0]) $fatal(1,"reset");
        tick(4);
        if(cs!==!CSINV || sck!==CPOL[0] || dut.sx_ip_bus_done) $fatal(1,"stale transfer");
        $display("SERIAL_IP_OK"); $finish;
    end
endmodule
