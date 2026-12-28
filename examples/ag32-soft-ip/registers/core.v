// One outstanding AHB-Lite word transfer. Address/control and write data
// are captured in distinct phases. Wait cycles allow a registered return path.
module sx_ip_registers #(parameter WORDS = 2, parameter [31:0] BASE = 32'h60010000) (
    input wire clk, resetn,/*STORE_PORT*/
    input wire [1:0] htrans,
    input wire hready, hwrite,
    input wire [31:0] haddr, hwdata,
    input wire [2:0] hsize,
    output reg hreadyout, hresp,
    output reg [31:0] hrdata,
    input wire [31:0] status,
    output wire [31:0] clear,
    output wire [WORDS*32-1:0] words/*SERIAL_PORTS*//*IRQ_PORT*/
);
    reg [31:0] addr, data_q;
    reg [2:0] size_q;
    reg wr_q;
    reg [3:1] phase = 0;
    reg ready_q = 0, transfer_q = 0;
    wire address_q = ready_q && transfer_q;
/*LOCAL_WAIT*/    // Reserve one LUT4 for the RV32 return path. Only local state feeds
    // the other LUT, including any extra cycles spent waiting for M9K.
    (* keep *) wire waiting = address_q || (|phase[2:1]);
/*END_LOCAL_WAIT*/    reg [/*MATCH_MSB*/:0] match_q;
    reg [WORDS-1:0] word_q;
    reg flag_q/*VALID_FLAG*/;
    reg [WORDS-1:0] selected;
    reg status_q, write_q, error_q/*MISS_REGS*/;/*COMMIT*/
    reg [31:0] read_q;
    wire [31:0] read_word [0:WORDS-1];
    // Keep RV32 reset off the high-fanout word enables. The bus pipeline
    // is flushed immediately, before a new transaction can reach the bank.
    /*RESET_ATTR*/reg bank_resetn = 0;
    /*RESET_ATTR*/always @(posedge clk) bank_resetn <= resetn;
/*IRQ_LOGIC*/    genvar k;
    generate for (k = 0; k < WORDS; k = k + 1) begin: bank
/*STORAGE*/        reg [31:0] value = 0;
        always @(posedge clk) begin
            if (!bank_resetn) value <= 0;
            else if (/*WORD_ENABLE*/) value <= data_q/*PWM_WORD_MASK*/;
        end
/*END_STORAGE*/        assign words[32*k+:32] = value;
        assign read_word[k] = selected[k] ? /*SERIAL_READ*/value : 32'b0;
    end endgenerate
/*CLEAR_PATH*//*SERIAL_POST*/

    integer i, j;
    /*MUX*/
    initial begin hreadyout = 1; hresp = 0; hrdata = 0; end
    always @(posedge clk) begin
        // Decode the complete address within the AG32 external memory window.
        addr <= haddr;
        size_q <= hsize;
        wr_q <= hwrite;
        // The core feeds HREADYOUT back to HREADY. Capture HREADY and
        // HTRANS separately to keep the return LUT local to HREADYOUT.
        ready_q <= hready;
        transfer_q <= resetn && htrans[1];
        /*DATA_PHASE*/
/*DECODE*/            match_q[0] <= addr[28:21] == BASE[28:21];
            match_q[1] <= addr[20:13] == BASE[20:13];
            match_q[2] <= addr[12:5] == BASE[12:5];
            // Predecode the low address in parallel with the three page
            // comparisons so that each final select fits a single LUT4.
            for (j = 0; j < WORDS; j = j + 1)
                word_q[j] <= size_q == 3'd2 && addr[4:0] == (j * 4);
            flag_q <= size_q == 3'd2 && addr[4:0] == 16;
            valid_q <= size_q == 3'd2 && addr[1:0] == 0 && (addr[4:2] < WORDS || addr[4:2] == 4);
/*END_DECODE*/            write_q <= wr_q;
        end
        if (phase[1]) begin
            for (j = 0; j < WORDS; j = j + 1)
                selected[j] <= (&match_q) && word_q[j];
            status_q <= (&match_q) && flag_q;
            error_q <= !(&match_q)/*MISS_CAPTURE*/;
        end
        /*RETURN*/
        phase <= /*ADVANCE*/;
        // ERROR takes two cycles, with READY low then high.
        hresp <= resetn && (phase[2] || phase[3]) && /*HRESP_ERROR*/;
        hreadyout <= !resetn || !((hready && htrans[1]) || /*WAIT_TERM*/);
    end
endmodule
// @section store
    // Only unowned RW words use this port. The 200 MHz AHB and external
    // controls stay on clk. Only the memory and request receiver use store_clk.
    localparam [WORDS-1:0] STORED = /*MASK*/;
    reg [WORDS-1:0] initialized = 0;
    reg store_hit, issued = 0/*PUBLISH_DECL*/;/*VALID_DECL*/
    reg request = 0, reply_meta = 0, reply = 0;
    reg request_meta = 0, request_sync = 0, accepted = 0;
    reg [/*HIGH_BIT*/:0] row, row_q;
    reg [31:0] payload;
    reg writing;
    wire busy = request != reply;/*LOCAL_LAUNCH*/
    wire store_we = (request_sync != accepted) && writing;
    wire [7:0] store_addr = /*ADDR*/;
    wire [31:0] store_q;

    // Hold the entire bundle through both synchronizers. A reset aborts the
    // AHB transaction but never toggles either endpoint. Drain an old request
    // before reusing the bundle, even after a single-cycle reset.
    always @(posedge clk) begin
        reply_meta <= accepted;
        reply <= reply_meta;
        /*INDEX*/
        /*WAIT_DECODE*/
        if (!phase[2]) issued <= 0;
        else if (/*LAUNCH*/ && resetn) begin
            issued <= 1;
            request <= !request;
        end
        // Freeze the bundle only while in flight. Keep the RV32 reset and
        // the request decoder off the high-fanout data clock enable.
        if (/*BUNDLE_ENABLE*/) begin
            writing <= write_q;
            payload <= data_q;
            row <= row_q;
        end
        /*VALID_READ*/
        if (!bank_resetn) initialized <= 0;
        else /*STORE_COMPLETE*/
    end

    // The registered read port prefetches the held row. At acceptance
    // the row has already been stable for two memory clocks.
    always @(posedge store_clk) begin
        request_meta <= request;
        request_sync <= request_meta;
        accepted <= request_sync;
    end
`ifdef STUDIOX_AG32_NATIVE
    alta_ram9k #(
        .DATA_WIDTH_A(32), .ADDR_WIDTH_A(8), .BYTE_WIDTH_A(4),
        .DATA_WIDTH_B(32), .ADDR_WIDTH_B(8), .BYTE_WIDTH_B(4),
        .OPERATION_MODE("psuedo_dual_port"), .CLKMODE("read_write"),
        .PORTA_OUTREG("yes"), .PORTB_OUTREG("yes")
    ) storage (
        .Clk0(store_clk), .Clk1(store_clk), .ClkEn0(1'b1), .ClkEn1(1'b1),
        .AsyncReset0(1'b0), .AsyncReset1(1'b0),
        .AddressStallA(1'b0), .AddressStallB(1'b0),
        .AddressA(store_addr), .AddressB(store_addr),
        .WeA(store_we), .ReA(1'b0), .WeB(1'b0), .ReB(!store_we),
        .ByteEnA(4'hf), .ByteEnB(4'h0), .DataInA(payload), .DataInB(32'b0),
        .DataOutA(), .DataOutB(store_q)
    );
`else
    reg [31:0] storage [0:/*LAST_ROW*/];
    reg [31:0] store_read, store_output;
    always @(posedge store_clk) begin
        if (store_we) storage[row] <= payload;
        else store_read <= storage[row];
        store_output <= store_read;
    end
    assign store_q = store_output;
`endif
