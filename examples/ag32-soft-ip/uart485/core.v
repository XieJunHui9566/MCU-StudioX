// Half duplex. MODE: 0=8N1, 1=8E1, 2=8O1, 3=8N2. No generated clocks.
module sx_ip_uart485 #(parameter TICKS=1736, MODE=0, LEAD=40, TAIL=40,
    INVERT=0, WIDTH=11) (
    input wire clk, resetn, rx, post,
    input wire [31:0] command,
    output wire [31:0] result,
    output reg tx, valid, done,
    output wire de, busy, fault
);
    localparam PARITY = MODE==1 || MODE==2;
    wire submit = post && command[31];
    wire ack = post && command[30];
    wire clear = post && command[29];
    // This reset register belongs to the receiver and transmitter.
    // Sharing it across unrelated IPs creates a chip-wide enable net.
    (* keep *) reg local_resetn=0;
    (* keep *) always @(posedge clk) local_resetn <= resetn;

    // One byte can be queued during a frame. Consume it on the exact
    // stop boundary to continue driving the bus without a DE glitch.
    reg pending=0, driving=0, leading=0, trailing=0;
    reg [8:0] queued;
    reg [9:0] shift;
    reg [3:0] left;
    reg [WIDTH-1:0] timer, limit;
    reg rejected=0;
    reg expire=0, last=0;
    // Entering the tail clears both leading and last. A byte queued in
    // that interval is consumed on the next lead boundary, not at DE release.
    wire consume = expire && (leading || last);
    // Qualify the same penultimate count as expire, before the tail ends.
    // Idle and the last tail clock both re-arm LEAD. A queued byte wins.
    reg tail_end = 0;
    always @(posedge clk)
        tail_end <= trailing && timer == limit;
    wire arm_lead = !driving || tail_end;
    // Keep the pin off the internal shifter, timer and echo fanout. Register
    // the next direction in parallel with driving so even LEAD=1 is exact.
    reg de_pad = INVERT;
    always @(posedge clk)
        de_pad <= INVERT ^ (local_resetn && (pending || !arm_lead));
    assign de = de_pad;
    assign busy = driving || pending;
    initial begin tx=1; valid=0; done=0; end

    // A constant-size enable drives the shifter. Its contents are unused
    // after the stop bit unless another byte is queued.
    always @(posedge clk) begin
        if (driving && expire && !trailing) begin
            if (leading || last) begin
                shift <= {1'b1, queued};
                left <= MODE==0 ? 9 : 10;
                last <= 0;
            end else begin
                shift <= {1'b1,shift[9:1]};
                left <= left - 1'b1;
                last <= left == 1;
            end
        end
    end

    // Stage the data between bit strobes. arm_lead primes a zero even for
    // LEAD=1. On the final stop bit the shifter has filled with ones, so
    // only a byte already pending at the boundary can start the next frame.
    reg tx_bit = 0;
    always @(posedge clk) begin
        tx_bit <= !arm_lead && !leading && shift[0];
        if (!local_resetn) tx <= 1;
        // Update on every expiry. The tail always selects mark, leaving
        // the tail decode off the output register's load control.
        else if (expire) tx <= trailing || (tx_bit && !(last && pending));
    end
    always @(posedge clk) begin
        // A zero reload lets the carry chain feed the counter directly.
        // Detect the penultimate tick for the registered expiry strobe.
        if (!driving || expire) timer <= 0;
        else timer <= timer + 1'b1;
        if (arm_lead) limit <= LEAD-2;
        else if (expire) limit <= !leading && last && !pending ? TAIL-2 : TICKS-2;
    end
    always @(posedge clk) begin
        // Preload the free slot continuously. Only pending takes ownership
        // on submit, so the queued byte cannot change until it is consumed.
        if (!pending) queued <= {PARITY ? ((^command[7:0]) ^ (MODE==2)) : 1'b1, command[7:0]};
        done <= 0;
        if (!local_resetn) begin
            pending <= 0;
            rejected <= 0;
            driving <= 0;
            leading <= 0;
            trailing <= 0;
            expire <= 0;
        end else begin
            if (clear) rejected <= 0;
            pending <= pending ? !consume : submit;
            if (submit && pending) rejected <= 1;
            if (arm_lead) begin
                trailing <= 0;
                driving <= pending;
                leading <= pending;
                expire <= pending && LEAD==1;
                done <= trailing && !pending;
            end else if (!expire) begin
                expire <= timer == limit;
            end else begin
                expire <= 0;
                leading <= 0;
                trailing <= !leading && last && !pending;
            end
        end
    end

    // Ignore local echo, including samples already travelling through
    // the synchronizer. Qualify the start bit at its midpoint.
    (* async_reg = "true" *) reg meta, synced;
    reg previous=1, receiving=0;
    reg echo=0, muted=0;
    reg [WIDTH-1:0] rx_timer;
    reg [3:0] index;
    reg [7:0] serial, data=0;
    reg store_byte=0, sample_data=0, bit_q, mid=0, payload;
    // Aborting a frame drops receiving. The following idle cycle clears
    // both counters before a new start bit, even when DE interrupts a sample.
    // Keep the echo mask and fault priority off both carry chains.
    always @(posedge clk) begin
        if (!receiving || mid) rx_timer <= 0;
        else rx_timer <= rx_timer + 1'b1;
        if (!receiving) index <= 0;
        else if (mid) index <= index + 1'b1;
    end
    reg occupied=0;
    wire commit = store_byte && !occupied;
    reg start_slot, parity_slot, stop_slot, final_slot, expected_parity;
    // Separate sampling, frame validation and mailbox commit. The receiver
    // cannot reach another data bit for at least sixteen clocks.
    always @(posedge clk) begin
        bit_q <= synced;
        payload <= (|index[2:0] && !index[3]) || index==8;
        start_slot <= index==0;
        parity_slot <= index==9 && PARITY;
        stop_slot <= index==10 || (index==9 && !PARITY);
        final_slot <= index==10 || (index==9 && MODE==0);
        expected_parity <= (^serial) ^ (MODE==2);
        sample_data <= mid && payload;
        if (sample_data) serial <= {bit_q,serial[7:1]};
        // Decide ownership at the stop sample, even if ACK changes on
        // the following commit cycle.
        occupied <= valid && !ack;
        if (commit) data <= serial;
    end
    reg bad_frame=0, bad_parity=0, overrun=0;
    // Predict DE at the next edge so the receiver has a local qualifier.
    // Include both synchronizer cycles after the driver releases the line.
    // The final tail edge always follows a driven cycle, so echo
    // already covers DE falling. No timer or tail decode is needed.
    // mid can only be armed while receiving. The final slot is always
    // a stop bit, so committing it does not depend on the parity decoder.
    (* keep *) wire sample_rx = mid && !muted;
    wire parity_error = parity_slot && synced != expected_parity;
    wire stop_error = stop_slot && !synced;
    assign fault = overrun || bad_frame || bad_parity || rejected;
    assign result = {busy,valid,!pending,overrun,bad_frame,bad_parity,rejected,1'b0,16'b0,data};
    always @(posedge clk) begin
        meta <= rx;
        synced <= meta;
        echo <= driving;
        muted <= echo || (local_resetn && (pending || driving));
        previous <= synced;
        store_byte <= local_resetn && sample_rx && final_slot && synced;
        if (!local_resetn) begin
            receiving <= 0;
            mid <= 0;
            valid <= 0;
            bad_frame <= 0;
            bad_parity <= 0;
            overrun <= 0;
        end else begin
            if (ack) valid <= 0;
            if (commit) valid <= 1;
            if (store_byte && occupied) overrun <= 1;
            if (clear) begin
                bad_frame <= 0;
                bad_parity <= 0;
                overrun <= 0;
            end
            mid <= 0;
            // A fresh fault wins over clear on the same sampling edge.
            if (sample_rx && parity_error) bad_parity <= 1;
            if (sample_rx && stop_error) bad_frame <= 1;
            if (muted) receiving <= 0;
            else if (!receiving) begin
                receiving <= previous && !synced;
            end else if (!mid) begin
                mid <= start_slot ? rx_timer==TICKS/2-2 : rx_timer==TICKS-2;
            end
            else begin
                receiving <= !(final_slot || (start_slot && synced) || parity_error || stop_error);
            end
        end
    end
endmodule
