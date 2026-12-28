`timescale 1ns/1ps
// Functional replay with the actual routed slices, clock enables and I/O.
// Drive only the MCU boundary. Analog clock startup and pad delays are not modeled.
module tb_routed;
    reg clk=0, resetn=0, wr=0;
    reg [1:0] trans=0;
    reg [31:0] addr=0, data=0;
    always #2.5 clk=~clk;
    wire a,b;
`ifdef SERIAL
    wire cs,sck,mosi;
    pins dut(.ip_line_tx(a),.ip_line_de(b),.ip_line_rx(1'b1),
        .ip_bus_sck(sck),.ip_bus_cs(cs),.ip_bus_mosi(mosi),.ip_bus_miso(1'b1));
`else
    wire h2,l2,h3,l3;
    pins dut(.ip_drive_high(a),.ip_drive_low(b),
`ifdef TEST_THREE
        .ip_drive2_high(h2),.ip_drive2_low(l2),.ip_drive3_high(h3),.ip_drive3_low(l3),
`endif
        .ip_axis_a0(1'b0),.ip_axis_b0(1'b0),.ip_axis_a1(1'b0),.ip_axis_b1(1'b0),
        .ip_axis_a2(1'b0),.ip_axis_b2(1'b0),.ip_axis_a3(1'b0),.ip_axis_b3(1'b0));
`endif
    wire [31:0] rd=dut.rv32.mem_ahb_hrdata;
    wire ready=dut.rv32.mem_ahb_hreadyout;
    initial begin
        force dut.gclksw_gclk.outclk=clk;
        force dut.rv32.resetn_out=resetn;
        force dut.rv32.mem_ahb_haddr=addr;
        force dut.rv32.mem_ahb_hwrite=wr;
        force dut.rv32.mem_ahb_htrans=trans;
        force dut.rv32.mem_ahb_hwdata=data;
        force dut.rv32.mem_ahb_hready=ready;
        force dut.rv32.mem_ahb_hsize=3'd2;
    end
    task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
    task transfer; input write_en; input [4:0] offset; input [31:0] value;
        begin
            addr=32'h60010000+offset; trans=2; wr=write_en; data=~value; tick(1);
            wr=0; trans=0; data=value; tick(4);
            if ({ready,dut.rv32.mem_ahb_hresp} !== 2'b10) $fatal(1,"AHB");
        end
    endtask
    integer i,j,h,l,idle;
`ifdef TEST_THREE
    integer count_h2=0, count_l2=0, count_h3=0, count_l3=0;
`endif
    reg [9:0] frame=10'b1_10100110_0;
    reg [8:0] spi=9'h155;
    reg prev_a=0,prev_b=0;
    initial begin
        tick(10); resetn=1; tick(20);
`ifdef SERIAL
        if ({a,b,cs,sck}!==4'b1010) $fatal(1,"idle");
        transfer(1,4,32'h80000155); tick(2);
        for(i=8;i>=0;i=i-1) begin
            for(j=0;j<(i==8 ? 16 : 12);j=j+1) begin
                if({cs,sck,mosi}!=={2'b00,spi[i]}) $fatal(1,"SPI setup %d",i);
                tick(1);
            end
            repeat(8) begin
                if({cs,sck,mosi}!=={2'b01,spi[i]}) $fatal(1,"SPI active %d",i);
                tick(1);
            end
        end
        repeat(10) begin if({cs,sck}!==2'b00) $fatal(1,"CS hold"); tick(1); end
        if(cs!==1) $fatal(1,"CS release");
        transfer(0,4,0);
        if(rd!==32'h400001ff) $fatal(1,"SPI read %h",rd);
        transfer(1,0,32'h800000a6); tick(2);
        repeat(40) begin if({a,b}!==2'b11) $fatal(1,"DE lead"); tick(1); end
        for(i=0;i<10;i=i+1) repeat(1736) begin
            if({a,b}!=={frame[i],1'b1}) $fatal(1,"UART bit %d",i);
            tick(1);
        end
        repeat(40) begin if({a,b}!==2'b11) $fatal(1,"DE hold"); tick(1); end
        if({a,b}!==2'b10) $fatal(1,"DE release");
`else
        if ({a,b}!==2'b00) $fatal(1,"unsafe PWM idle");
        transfer(1,0,32'h10000+2500);
`ifdef TEST_THREE
        transfer(1,4,32'h10000+1250);
        transfer(1,8,32'h10000+3750);
`endif
        h=0; l=0; idle=0;
        for(i=0;i<22000;i=i+1) begin
            if ({a,b}!==2'b00 && {a,b}!==2'b10 && {a,b}!==2'b01) $fatal(1,"overlap or undefined output");
            if ((a && prev_b || b && prev_a) && idle<20) $fatal(1,"short dead time");
            if (a || b) begin prev_a=a; prev_b=b; idle=0; end
            else idle=idle+1;
            if(i>=12000) begin h=h+a; l=l+b; end
`ifdef TEST_THREE
            if (h2 && l2 || h3 && l3) $fatal(1,"overlap on shared timer");
            if (i>=12000) begin
                count_h2=count_h2+h2; count_l2=count_l2+l2;
                count_h3=count_h3+h3; count_l3=count_l3+l3;
            end
`endif
            tick(1);
        end
        if(h!=4980 || l!=4980) $fatal(1,"duty %d %d",h,l);
`ifdef TEST_THREE
        if (count_h2!==2480 || count_l2!==7480 || count_h3!==7480 || count_l3!==2480)
            $fatal(1,"shared timer duty %d/%d %d/%d",count_h2,count_l2,count_h3,count_l3);
`endif
        resetn=0; tick(1);
`ifdef TEST_THREE
        if({h2,l2,h3,l3}!==4'b0000) $fatal(1,"shared timer reset");
`endif
        if({a,b}!==2'b00) $fatal(1,"unsafe PWM reset");
`endif
        $display("ROUTED_IP_OK"); $finish;
    end
endmodule
