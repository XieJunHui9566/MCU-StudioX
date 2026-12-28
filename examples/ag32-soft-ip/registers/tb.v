module tb_ip;
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    localparam N={{WORDS}};
    reg [1:0] htrans=0;
    reg [2:0] size=2;
    reg hwrite=0, store_clk=0;
    always #5 store_clk=~store_clk;
    reg [31:0] haddr=0, hwdata=0;
    wire hreadyout,hresp;
    reg stall=0;
    wire [31:0] hrdata,clear;
    wire [N*32-1:0] words;
    wire [N-1:0] posted;
    wire irq;
    sx_ip_registers #(.WORDS(N), .BASE(32'h{{BASE}})) dut(
        .clk(clk),.resetn(resetn),.htrans(htrans),.hwrite(hwrite),.hready(hreadyout && !stall),.haddr(haddr),
        .hsize(size),.hwdata(hwdata),.hrdata(hrdata),.hresp(hresp),.hreadyout(hreadyout),
        .clear(clear),.words(words),.status(32'h53ac0101){{PORTS}});
    localparam [N-1:0] MAILBOX={{MAILBOX}};
    task access_word(input [11:0] offset,input wr,input fail,input [31:0] value,input [N-1:0] expected_post);
        integer cycles;
        reg first_error;
        begin
            htrans=2; hwrite=wr; haddr=32'h{{BASE}}+offset; hwdata=~value;
            @(negedge clk); htrans=0; haddr=0; hwrite=0; hwdata=wr ? value : 32'b0;
            cycles=0; first_error=0;
            while (hreadyout===0 && cycles<128) begin
                if(first_error || (posted & MAILBOX)!==0) $fatal(1,"early post or long ERROR at %h",offset);
                first_error=hresp;
                cycles=cycles+1;
                @(negedge clk);
            end
            if(!cycles || hreadyout!==1 || first_error!==fail || hresp!==fail || (!wr && !fail && hrdata!==value))
                $fatal(1,"offset %h write %b error %b data %h expected %h",offset,wr,hresp,hrdata,value);
            if((posted & MAILBOX)!==expected_post) $fatal(1,"incorrect write strobe at %h",offset);
            repeat(2) begin
                @(negedge clk);
                if(hresp!==0 || (posted & MAILBOX)!==0) $fatal(1,"stale response at %h",offset);
            end
        end
    endtask
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        // A stalled address is not accepted until global HREADY rises.
        stall=1; htrans=2; haddr=32'h{{BASE}}+12'h{{STATUS}};
        repeat(3) begin
            @(negedge clk);
            if (hreadyout!==1 || hresp!==0) $fatal(1,"stalled address accepted");
        end
        stall=0;
        access_word(12'h{{STATUS}},0,0,32'h53ac0101,0);
        access_word(12'h003,0,1,0,0);
        {{CHECKS}}
        // Interrupt a write before commit. No delayed command after reset.
        htrans=2; hwrite=1; haddr=32'h{{BASE}}+12'h{{ABORT}};
        @(negedge clk); htrans=0; hwdata='1;
        @(negedge clk); resetn=0;
        repeat(2) @(negedge clk);
        resetn=1;
        repeat(12) begin
            @(negedge clk);
            if(hreadyout!==1 || hresp!==0 || clear!==0 || (posted & MAILBOX)!==0)
                $fatal(1,"stale transfer after reset");
        end
        {{RESET_CHECKS}}
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
