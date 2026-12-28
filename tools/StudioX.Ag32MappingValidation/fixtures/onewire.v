`timescale 1ns/1ps
// Standard speed. The device model can pull down, never drive high.
module tb_wire;
    reg clk=0, resetn=0, wr=0, device_low=0;
    always #2.5 clk=~clk;
    reg [1:0] trans=0;
    reg [31:0] addr=0, data=0;
    tri1 dq;
    assign dq = device_low ? 1'b0 : 1'bz;
    wire [31:0] rd;
    wire ready,err;
`ifdef POWER
    wire spu;
`endif
`ifdef ROUTED
`ifdef POWER
    pins dut(.ip_sensor_dq(dq),.ip_sensor_spu(spu));
`else
    pins dut(.ip_sensor_dq(dq));
`endif
    assign rd=dut.rv32.mem_ahb_hrdata;
    assign ready=dut.rv32.mem_ahb_hreadyout;
    assign err=dut.rv32.mem_ahb_hresp;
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
`else
`ifdef DUAL
    tri1 probe;
`endif
    user_logic dut(.sys_clock(clk),.bus_clock(clk),.resetn(resetn),.stop(1'b0),
        .ip_sensor_dq(dq),
`ifdef POWER
        .ip_sensor_spu(spu),
`endif
`ifdef DUAL
        .ip_probe_dq(probe),
`endif
`ifdef MIXED
        .ip_line_rx(1'b1),.ip_bus_miso(1'b0),
`endif
        .mem_ahb_htrans(trans),.mem_ahb_hready(ready),.mem_ahb_hwrite(wr),
        .mem_ahb_haddr(addr),.mem_ahb_hsize(3'd2),.mem_ahb_hwdata(data),
        .mem_ahb_hreadyout(ready),.mem_ahb_hresp(err),.mem_ahb_hrdata(rd));
`endif
    localparam START=32'h80000000, ACK=32'h40000000, CLEAR=32'h20000000;
    task tick; input integer n; begin repeat(n) @(negedge clk); end endtask
    task transfer; input write_en; input [4:0] offset; input [31:0] value;
        begin
            // DQ/SPU events can occur in a delta cycle after a rising edge.
            // Start the AHB address phase on a falling edge in both models.
            tick(1);
            addr=32'h60010000+offset; trans=2; wr=write_en; data=~value; tick(1);
            wr=0; trans=0; data=value; tick(4);
            if ({ready,err} !== 2'b10) $fatal(1,"AHB");
        end
    endtask
    task submit; input [2:0] op; input [7:0] value;
        begin transfer(1,0,START | {op,value}); @(negedge dq); end
    endtask
    task pulse; input integer width;
        realtime start;
        begin
            start=$realtime;
            @(posedge dq);
            if ($realtime-start!=width*1000) $fatal(1,"low pulse %t ns", $realtime-start);
        end
    endtask
    task result; input [7:0] expected_status; input [7:0] expected_value;
        begin
            tick(8); transfer(0,0,0);
            if (rd!=={expected_status,16'b0,expected_value}) $fatal(1,"result %h expected %h %h", rd,expected_status,expected_value);
        end
    endtask
    task consume;
        begin transfer(1,0,ACK | CLEAR); end
    endtask
    task reset_bus; input responds;
        begin
            submit(0,0); pulse(500);
            #24000; device_low=responds;
            #120000;
            if (dq!==!responds) $fatal(1,"open drain contention");
            device_low=0; #356000;
            result(responds ? 8'h45 : 8'h4c,0);
        end
    endtask
    integer i;
    reg [7:0] value;
    realtime first;
`ifdef POWER
    task convert;
        integer j;
        realtime released;
        begin
            submit(5,8'hff);
            for(j=0;j<8;j=j+1) begin
                if(j!=0) @(negedge dq);
                if(spu!==0) $fatal(1,"premature power");
                pulse((j==2 || j==6) ? 6 : 65);
            end
            released=$realtime;
            @(posedge spu);
            if ($realtime-released!=5005 || dq!==1) $fatal(1,"power timing");
            #12000;
            transfer(0,0,0);
            if(rd[31:29]!==3'b100 || rd[23]!==1 || spu!==1) $fatal(1,"power lock %h",rd);
        end
    endtask
`endif
    initial begin
        tick(10); resetn=1; tick(15);
        if (dq!==1) $fatal(1,"not released at reset");
        reset_bus(1);
        transfer(0,16,0); if(!rd[0]) $fatal(1,"done event");
        transfer(1,16,1); transfer(0,16,0); if(rd[0]) $fatal(1,"W1C");
        consume();
        value=8'ha6; submit(1,value);
        first=$realtime;
        for(i=0;i<8;i=i+1) begin
            if(i!=0) @(negedge dq);
            if($realtime-first!=75000*i) $fatal(1,"slot width");
            pulse(value[i] ? 6 : 65);
        end
        #(600000-($realtime-first)); result(8'h45,0); consume();
        value=8'h96; submit(2,0);
        for(i=0;i<8;i=i+1) begin
            if(i!=0) @(negedge dq);
            pulse(3); #1000; device_low=!value[i];
            #40000; if(dq!==value[i]) $fatal(1,"line conflict");
            device_low=0; #30000;
        end
        #1000; result(8'h45,value);
`ifdef POWER
        consume();
        convert();
`ifdef DUAL
        transfer(1,4,START|32'h400); @(negedge probe);
        if (dq!==1 || spu!==1) $fatal(1,"independent power");
        #76000; transfer(0,4,0);
        if (rd!==32'h44000001 || spu!==1) $fatal(1,"read second port while powered %h",rd);
`endif
        transfer(1,0,START | ACK);
        if(spu!==1 || dq!==1) $fatal(1,"command disturbed pull-up");
        device_low=1; tick(6);
        if(spu!==0) $fatal(1,"feedback trip");
        device_low=0; #5000;
        result(8'h57,0); consume();
        convert();
        resetn=0; tick(3);
        if(spu!==0 || dq!==1) $fatal(1,"reset did not disable switch");
`ifndef ROUTED
        resetn=1; tick(10);
        convert();
        // Skip the long hold in this waveform test, exercise both carries.
        @(negedge clk);
        dut.sx_ip_u_sensor.hi=47;
        dut.sx_ip_u_sensor.mid=127;
        dut.sx_ip_u_sensor.lo=125;
        @(negedge spu);
        transfer(0,0,0);
        if (rd[31:29]!==3'b100) $fatal(1,"missing release guard");
        #5000; result(8'h44,0); consume();
        reset_bus(1); consume();
`endif
`else
`ifndef ROUTED
        transfer(1,0,START); result(8'h47,value); consume();
        submit(4,0); pulse(3); #72000; result(8'h45,1); consume();
        submit(3,0);
        fork
            begin pulse(65); #10000; end
            begin tick(2); transfer(1,0,START); end
        join
        result(8'h47,0); consume();
        reset_bus(0); consume();
        device_low=1; tick(6); transfer(1,0,START); #2000;
        result(8'h50,0); consume();
        device_low=0; tick(5);
        transfer(1,0,START|32'h700); result(8'h26,0); consume();
`ifdef DUAL
        transfer(1,4,START|32'h400); @(negedge probe);
        if (dq!==1) $fatal(1,"independent ports");
        #76000; transfer(0,4,0);
        if (rd!==32'h44000001) $fatal(1,"second port %h",rd);
`endif
        submit(0,0); tick(20); resetn=0; tick(2);
        if(dq!==1) $fatal(1,"reset release");
`endif
`endif
        $display("WIRE_IP_OK"); $finish;
    end
`ifdef POWER
    initial begin #6500000; $fatal(1,"SPU timeout"); end
`else
    initial begin #4000000; $fatal(1,"1-Wire timeout"); end
`endif
endmodule
