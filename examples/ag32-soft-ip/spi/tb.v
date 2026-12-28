module tb_ip;
    // record resetn post command busy sck cs mosi miso result done valid fault
    reg clk=0, resetn=0;
    always #2.5 clk = ~clk;
    localparam N={{BITS}}, M={{MODE}}, I={{INVERT}};
    reg post=0;
    reg [31:0] command=32'h80a55aa5;
    wire [31:0] result;
    wire mosi, sck, cs, busy, valid, fault, done;
    wire miso=mosi;
    integer edges=0, bit_index;
    always @(sck) if(resetn && cs==I) edges=edges+1;
    sx_ip_spi #(.BITS(N),.MODE(M),.LSB({{LSB}}),.INVERT(I),.WIDTH({{WIDTH}}),
        .ACTIVE({{ACTIVE}}),.IDLE({{IDLE}}),.LEAD({{LEAD}}),.TAIL({{TAIL}})) dut(.*);
    initial begin
        repeat (5) @(negedge clk); resetn=1; repeat (6) @(negedge clk);
        post=1; @(negedge clk); post=0;
        wait(cs===I); @(negedge clk);
        for (bit_index=0; bit_index<N; bit_index=bit_index+1) begin
            repeat(bit_index==0 ? {{LEAD}} : {{IDLE}}) begin
                if (cs!==I || sck!==(M>=2)) $fatal(1,"SPI lead or idle length");
                @(negedge clk);
            end
            repeat({{ACTIVE}}) begin
                if (cs!==I || sck!==(M<2)) $fatal(1,"SPI active length");
                @(negedge clk);
            end
        end
        repeat({{TAIL}}) begin
            if (cs!==I || sck!==(M>=2)) $fatal(1,"SPI hold length");
            @(negedge clk);
        end
        if (cs!==!I || done!==1) $fatal(1,"SPI release");
        wait(done); repeat(3) @(negedge clk);
        if (edges!=2*N || busy!==0 || fault!==0 || valid!==1 || cs!==!I || sck!==(M>=2)) $fatal(1,"SPI framing");
        if (result[N-1:0] !== command[N-1:0]) $fatal(1,"SPI loopback");
        // ACK and restart with KEEP. A release while busy must be ignored.
        command=32'hd0a55aa5; post=1; @(negedge clk);
        command=32'h08000000; @(negedge clk); post=0;
        wait(done); repeat(2) @(negedge clk);
        if (cs!==I || edges!=4*N || valid!==1) $fatal(1,"CS hold");
        post=1; @(negedge clk); post=0; @(negedge clk);
        if (cs!==!I || valid!==1) $fatal(1,"CS release");
        $display("STUDIOX_IP_PASS");
        $finish;
    end
endmodule
