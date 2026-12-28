    // Only unowned RW words use the shared read port. Parallel control
    // taps remain on words[]; synthesis trims each unconnected tap.
    localparam [WORDS-1:0] STORED = /*MASK*/;
    reg [WORDS-1:0] initialized = 0;
    reg store_we = 0, store_hit;
    wire [31:0] store_q;
/*INDEX*/
    always @(posedge clk) begin
        store_we <= phase[2] && write_q && |(selected & STORED);
        store_hit <= |(selected & initialized & STORED);
        // Invalidate on reset without writing or clearing the memory array.
        if (!bank_resetn) initialized <= 0;
        else initialized <= initialized | (commit & STORED);
    end
`ifdef STUDIOX_AG32_NATIVE
    // Registered output uses the second existing read stage.
    alta_ram9k #(
        .DATA_WIDTH_A(32), .ADDR_WIDTH_A(8), .BYTE_WIDTH_A(4),
        .DATA_WIDTH_B(32), .ADDR_WIDTH_B(8), .BYTE_WIDTH_B(4),
        .OPERATION_MODE("psuedo_dual_port"), .CLKMODE("read_write"),
        .PORTA_OUTREG("yes"), .PORTB_OUTREG("yes")
    ) storage (
        .Clk0(clk), .Clk1(clk), .ClkEn0(1'b1), .ClkEn1(1'b1),
        .AsyncReset0(1'b0), .AsyncReset1(1'b0),
        .AddressStallA(1'b0), .AddressStallB(1'b0),
        .AddressA(store_addr), .AddressB(store_addr),
        .WeA(store_we), .ReA(1'b0), .WeB(1'b0), .ReB(!store_we),
        .ByteEnA(4'hf), .ByteEnB(4'h0), .DataInA(data_q), .DataInB(32'b0),
        .DataOutA(), .DataOutB(store_q)
    );
`else
    reg [31:0] storage [0:/*LAST_ROW*/];
    reg [31:0] store_read, store_output;
    always @(posedge clk) begin
        if (store_we) storage[/*ROW*/] <= data_q;
        else store_read <= storage[/*ROW*/];
        store_output <= store_read;
    end
    assign store_q = store_output;
`endif
