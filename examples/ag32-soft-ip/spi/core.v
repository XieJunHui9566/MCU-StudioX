// Four-wire SPI master. ACTIVE counts SCK away from CPOL, IDLE at CPOL.
// RX samples at the selected SYSCLK edge and commits two cycles later.
module sx_ip_spi #(parameter BITS=9, MODE=0, LSB=0, INVERT=0,
    ACTIVE=8, IDLE=12, LEAD=16, TAIL=10, WIDTH=4) (
    input wire clk, resetn, miso, post,
    input wire [31:0] command,
    output wire [31:0] result,
    output reg mosi, sck, cs,
    output wire busy,
    output reg valid, fault, done
);
    localparam CPHA=MODE & 1, CPOL=(MODE>>1) & 1;
    (* keep *) reg local_resetn=0;
    (* keep *) always @(posedge clk) local_resetn <= resetn;
    // Keep shifting in one direction. Bit order changes only wiring.
    reg [BITS-1:0] tx_data=0, rx_data=0;
    wire [BITS-1:0] outgoing, incoming;
    genvar i;
    generate for (i=0; i<BITS; i=i+1) begin: order
        assign outgoing[i] = command[LSB ? BITS-1-i : i];
        assign incoming[i] = rx_data[LSB ? BITS-1-i : i];
    end endgenerate
    reg tail=0, launched=0, hold_cs=0;
    reg [WIDTH-1:0] timer, reload;
    localparam COUNT_BITS = $clog2(BITS+1);
    reg [COUNT_BITS-1:0] left;
    reg finishing=0, running=0;
    assign busy = finishing || running;
    wire ready = !busy && !valid;
    wire submit = post && command[31];
    wire ack = post && command[30];
    wire start = submit && !busy && (!valid || command[30]);
    reg expire=0;
    wire edge_now = running && !tail && expire;
    reg final_edge, shift_phase, shift_due=0;
    reg active=0;
    // A running transfer owns CS. Only the idle level needs storage,
    // keeping the tail counter out of the command arbitration logic.
    wire selected = running || hold_cs;
    wire sample_now = edge_now && active==CPHA;
    wire asserted = (!cs) ^ INVERT;
    assign result = {busy,valid,ready,3'b0,fault,asserted,{(24-BITS){1'b0}},incoming};
    initial begin valid=0; fault=0; done=0; sck=CPOL; cs=!INVERT; mosi=0; end

    // Start the engine one cycle ahead of the pads. No pin register
    // feeds the counter or phase decoder. Keep the three outputs, MISO
    // sampling strobe and completion on the same external time line.
    always @(posedge clk) begin
        // Hold pins idle until the local state has also seen reset.
        sck <= resetn && local_resetn ? (active ^ CPOL) : CPOL;
        cs <= resetn && local_resetn ? (!selected ^ INVERT) : !INVERT;
        if (!local_resetn) mosi <= 0;
        else if (running) mosi <= CPHA ? launched : tx_data[BITS-1];
    end

    // Delay the sample enable with MISO, so the pin is sampled at the
    // requested edge rather than a synchronizer delay before that edge.
    (* async_reg = "true" *) reg meta, synced;
    reg [2:0] sample_pipe=0;
    always @(posedge clk) begin
        meta <= miso;
        synced <= meta;
        sample_pipe <= resetn ? {sample_pipe[1:0],sample_now} : 0;
        if (sample_pipe[2]) rx_data <= (rx_data << 1) | synced;
    end

    always @(posedge clk) begin
        // Each SCK phase lasts at least four clocks. Predecode the next
        // pulse length separately from the down-counter carry chain.
        final_edge <= active && left==1;
        shift_phase <= running && !tail && !final_edge && active!=CPHA;
        // LEAD, ACTIVE and IDLE span at least four clocks. The phase
        // decision is stable at timer==1, one edge before shifting.
        shift_due <= running && timer==1 && shift_phase;
        // Idle and reset preload the lead count before the start strobe.
        // Use one parallel load mux on the counter carry path.
        reload <= !running || !local_resetn ? LEAD-1 :
                  final_edge ? TAIL-1 : active ? IDLE-1 : ACTIVE-1;
        if (!running) left <= BITS;
        else if (expire && active) left <= left - 1'b1;
        if (!running || expire) timer <= reload;
        else timer <= timer - 1'b1;
        expire <= running && timer==1;
    end
    // The shifter has a single local enable. Keep the SCK phase decoder
    // off the high-fanout data path, including the last (hold) interval.
    always @(posedge clk) begin
        if (!local_resetn) launched <= 0;
        else if (shift_due) launched <= tx_data[BITS-1];
        if (!running) tx_data <= outgoing;
        else if (shift_due) tx_data <= tx_data << 1;
    end
    always @(posedge clk) begin
        done <= 0;
        finishing <= 0;
        if (!local_resetn) begin
            running <= 0;
            valid <= 0;
            fault <= 0;
            hold_cs <= 0;
            active <= 0;
            tail <= 0;
        end else begin
            if (ack) valid <= 0;
            if (post && command[29]) fault <= 0;
            if (submit && !start) fault <= 1;
            if (finishing) begin
                valid <= 1;
                done <= 1;
            end
            if (post && command[27] && !busy) hold_cs <= 0;
            if (start) begin
                running <= 1;
                hold_cs <= command[28];
            end else if (running && expire) begin
                if (tail) begin
                    running <= 0;
                    tail <= 0;
                    finishing <= 1;
                end else begin
                    active <= !active;
                    if (final_edge) tail <= 1;
                end
            end
        end
    end
endmodule
