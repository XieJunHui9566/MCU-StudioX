`timescale 1ns/1ps
module tb_interlock;
`ifdef EIGHT
    localparam N=8;
`else
    localparam N=4;
`endif
    reg clk=0, resetn=0, wr=0;
    always #2.5 clk=~clk;
    reg [1:0] trans=0;
    reg [31:0] addr=0, data=0;
    reg [3:0] stops=0;
    wire [31:0] rd;
    wire ready,err,a,b,mosi,sck;
    wire [N-1:0] cs;
    wire [N-1:0] selected=~cs;
`ifdef ROUTED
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
    pins dut(
`else
    user_logic dut(.sys_clock(clk), .resetn(resetn), .bus_clock(clk), .stop(1'b0),
        .mem_ahb_htrans(trans), .mem_ahb_hready(ready), .mem_ahb_hwrite(wr),
        .mem_ahb_haddr(addr), .mem_ahb_hsize(3'd2), .mem_ahb_hwdata(data),
        .mem_ahb_hreadyout(ready), .mem_ahb_hresp(err), .mem_ahb_hrdata(rd),
`endif
        .ip_stop0_in(stops[0]),.ip_stop1_in(stops[1]),.ip_stop2_in(stops[2]),.ip_stop3_in(stops[3]),
        .ip_guard_drive_a_pad0(a),.ip_guard_drive_b_pad0(b),
        .ip_route_selects_pad0(cs[0]),.ip_route_selects_pad1(cs[1]),
        .ip_route_selects_pad2(cs[2]),.ip_route_selects_pad3(cs[3]),
`ifdef EIGHT
        .ip_route_selects_pad4(cs[4]),.ip_route_selects_pad5(cs[5]),
        .ip_route_selects_pad6(cs[6]),.ip_route_selects_pad7(cs[7]),
`endif
        .ip_route_sck_out_pad0(sck),.ip_route_data_out_pad0(mosi),.ip_bus_miso(mosi));
    task tick(input integer n); repeat(n) @(negedge clk); endtask
    task transfer(input w, input [4:0] offset, input [31:0] value);
        begin
            addr=32'h60010000+offset; trans=2; wr=w; data=~value; tick(1);
            wr=0; trans=0; data=value; tick(4);
            if ({ready,err} !== 2'b10 || (!w && offset==16 && rd!==value))
                $fatal(1,"AHB offset=%d rd=%h expected=%h",offset,rd,value);
        end
    endtask
    task arm;
        begin
            transfer(1,0,0); transfer(1,0,64); transfer(1,0,0);
            transfer(0,16,0);
        end
    endtask
    always @(negedge clk) if(resetn) begin
        if ((a && b)!==0 || (selected & (selected-1'b1))!==0) $fatal(1,"not one-hot");
    end
    integer i,edges=0;
    reg [7:0] serial=0;
    always @(posedge sck) if(resetn) begin
        edges=edges+1;
        serial={serial[6:0],mosi};
    end
    initial begin
        tick(5); resetn=1; tick(10);
        transfer(1,0,16); tick(2);
        if ({a,b,selected}!==0) $fatal(1,"power-up");
        transfer(0,16,1);
        arm();
        transfer(1,0,16); tick(2);
        if ({a,b}!==2'b10) $fatal(1,"A");
        transfer(1,0,32);
        repeat(4) begin tick(1); if ({a,b}!==0) $fatal(1,"dead time"); end
        tick(1); if ({a,b}!==2'b01) $fatal(1,"B");
        transfer(1,0,48); tick(1); if ({a,b}!==0) $fatal(1,"conflicting requests");
        transfer(0,16,1);
        for(i=0;i<4;i=i+1) begin
            arm(); transfer(1,0,16); tick(3);
            #1 stops=1<<i; tick(2); if(a!==1) $fatal(1,"early stop");
            tick(1); if(a!==0) $fatal(1,"late stop");
            transfer(1,0,64); stops=0; tick(8);
            transfer(0,16,1);
        end
        arm();
        transfer(1,0,8+N-1);
        transfer(1,4,32'h800000a5); tick(10);
        if(selected!==(1<<(N-1))) $fatal(1,"wrong device");
        transfer(1,0,8);
        repeat(200) begin
            tick(1);
            if (selected!==(1<<(N-1))) $fatal(1,"rerouted mid-frame");
        end
        tick(110);
        if (edges!==8 || serial!==8'ha5 || selected!==0) $fatal(1,"serial output");
        transfer(0,4,0);
        if (rd[30]!==1 || rd[7:0]!==8'ha5) $fatal(1,"MISO loopback");
        transfer(1,4,32'h40000000); tick(5);
        transfer(1,4,32'h80000055); tick(20);
        if (selected!==1) $fatal(1,"new selection");
        stops=1; tick(4);
        if ({selected,sck}!==0) $fatal(1,"trip during frame");
        transfer(0,16,3);
        stops=0;
        transfer(1,0,72); transfer(1,0,8);
        repeat(100) begin tick(1); if (selected!==0) $fatal(1,"resume in damaged frame"); end
        resetn=0; tick(3);
        if ({a,b,selected,sck}!==0) $fatal(1,"reset");
        $display("INTERLOCK_OK");
        $finish;
    end
endmodule
