// Standard-speed 1-Wire master. The top-level tri-state has no high drive.
module sx_ip_onewire #(parameter MHZ=200, SAMPLE=14) (
    input wire clk, resetn, dq, post,
    input wire [31:0] command,
    output wire [31:0] result,
    output reg drive_low, level, present, valid, done,
    output wire busy, fault/*POWER_PORTS*/
);
    localparam RESET=0, WRITE_BYTE=1, READ_BYTE=2, WRITE_BIT=3, READ_BIT=4;
    wire [2:0] op = command[10:8];
    wire ack = post && command[30];
    wire submit = post && command[31];
    wire request_ok = !busy && (!valid || command[30]) && op<=READ_BIT;
    reg accept=0, complete=0, running=0, step=0, reset_request=0;
    assign busy = running || accept;
    reg attempted=0, sticky=0, line_error=0, absent=0;
    // Compare two local flops. Report refusal on the original cycle,
    // including a failed submit coincident with clearing a prior error.
    wire rejected = sticky || (attempted && !accept);
    reg init=0, resetting=0, reading=0, single_bit=0;
    reg byte_request, read_request, bit_request;
    reg [2:0] left;
    reg [7:0] bits;
    reg [9:0] elapsed;
    reg [7:0] divider=0;
    reg tick=0, capture_presence=0, check_line=0;
    wire step_due = resetn && running && tick;
    (* async_reg = "true" *) reg meta;
    initial begin drive_low=0; level=0; present=0; valid=0; done=0; end
    // Stage the result away from the AHB return mux. The final sample
    // precedes completion by more than 60 us, even at the slowest clock.
    reg [7:0] data=0;
    always @(posedge clk) data <= !reading ? 8'b0 : single_bit ? {7'b0,bits[7]} : bits;
    assign fault = rejected || line_error || absent;
    assign result = {busy,valid,!busy && !valid,line_error,absent,level,rejected,present,16'b0,data};

    // Free-running clock enable. Starting only on a tick keeps the first
    // pulse full length regardless of the AHB write phase.
    always @(posedge clk) begin
        meta <= dq;
        level <= meta;
        divider <= tick ? 0 : divider + 1'b1;
        tick <= divider == MHZ-2;
        step <= step_due;
    end

    // 'elapsed' is zero during the first microsecond of each slot.
    // Decode before tick, even at 8 MHz. A reset clears running and
    // invalidates an in-flight strobe without adding reset to its LUT.
    reg release_due, sample_due, shift_due, check_rise, presence_due, end_due;
    reg reset_release, read_release, short_release, long_release, last;
    // Share the upper decode between the data slots and the power strobe.
    // Capture the low bits on the same edge. Even at 8 MHz there are eight
    // clocks per step, and init ignores the previous slot's decode.
    reg first_block, last_block, reset_block, presence_block;
    // Zero-based ticks: a reset lasts 1000 us, a data slot 75 us.
    // Up to three elapsed bits and the mode fit in one four-input LUT.
    // Register the partial matches, then reduce without a mode mux.
    wire [9:0] terminal = resetting ? 10'd999 : 10'd74;
    reg [3:0] match;
    reg [3:0] slot_low;
    always @(posedge clk) begin
        first_block <= elapsed[9:4]==0;
        last_block <= elapsed[9:4]==4;
        reset_block <= elapsed[9:4]==31;
        presence_block <= elapsed[9:4]==35;
        match[0] <= elapsed[1:0]==terminal[1:0];
        match[1] <= elapsed[3:2]==terminal[3:2];
        match[2] <= elapsed[6:4]==terminal[6:4];
        match[3] <= elapsed[9:7]==terminal[9:7];
        slot_low <= elapsed[3:0];
        reset_release <= reset_block && slot_low==3;
        read_release <= first_block && slot_low==2;
        short_release <= first_block && slot_low==5;
        long_release <= last_block && slot_low==0;
        release_due <= resetting ? reset_release : reading ? read_release :
                       bits[0] ? short_release : long_release;
        last <= left==0;
        sample_due <= reading && first_block && slot_low==SAMPLE-1;
        shift_due <= !reading && !resetting && last_block && slot_low==3;
        check_rise <= resetting && reset_block && slot_low==13;
        presence_due <= resetting && presence_block && slot_low==9;
        capture_presence <= running && tick && !init && presence_due;
        end_due <= &match;
        // Give the line monitor its own strobe. It samples synchronized
        // DQ on the same step without routing the shared step to the flag.
        check_line <= step_due && (init || end_due || check_rise);
    end

    wire boundary = init || end_due;
    wire finish = boundary && (!level || (!init && last));
    // Capture DQ with its strobe. Only the registered enable reaches all
    // eight shifter bits. No counter borrow is needed on the pad path.
    reg advance=0, move_bit=0, sampled, pull_due, update_pad;
    always @(posedge clk) begin
        // Decode one clock early. The earliest first step is two clocks
        // after acceptance, and each subsequent microsecond has >=8 clocks.
        pull_due <= init || (end_due && !last);
        // Register the pad enable in parallel with step. On the edge
        // itself the synchronized DQ still decides whether we may pull.
        update_pad <= step_due && (init || release_due || end_due);
        advance <= step && !init && end_due;
        move_bit <= step && !init && (shift_due || sample_due);
        sampled <= level;
    end
    always @(posedge clk) begin
        if (!resetn) drive_low <= 0;
        else if (update_pad) drive_low <= pull_due && level;
        if (step) elapsed <= boundary ? 0 : elapsed + 1'b1;
    end
    always @(posedge clk) begin
        if (accept) begin
            bits <= command[7:0];
            resetting <= reset_request;
            reading <= read_request;
            single_bit <= bit_request;
            left <= byte_request ? 7 : 0;
        end else begin
            if (advance) left <= left - 1'b1;
            if (move_bit) bits <= {sampled,bits[7:1]};
        end
    end

    always @(posedge clk) begin
        done <= 0;
        attempted <= resetn && submit;
        accept <= resetn && submit && request_ok;
        // Decode the operation on the post edge, alongside accept.
        // The counter only sees local flags, including Convert T as a byte.
        reset_request <= op==RESET;
        byte_request <= op==READ_BYTE || op==WRITE_BYTE;
        read_request <= op==READ_BYTE || op==READ_BIT;
        bit_request <= op==READ_BIT;
        complete <= resetn && step && finish;
        if (!resetn) begin
            init <= 0;
            running <= 0;
            valid <= 0;
            present <= 0;
            sticky <= 0;
            line_error <= 0;
            absent <= 0;
        end else begin
            if (post && command[29]) begin
                line_error <= 0;
                absent <= 0;
            end
            sticky <= rejected && !(post && command[29]);
            if (ack) valid <= 0;
            if (accept) begin
                running <= 1;
                init <= 1;
                if (reset_request) present <= 0;
            end
            if (step) init <= 0;
            if (check_line && !level) line_error <= 1;
            if (running && capture_presence) begin
                present <= !level;
                if (level) absent <= 1;
            end
            if (complete) begin
                running <= 0;
                valid <= 1;
                done <= 1;
            end
        end
    end
/*POWER_TAPS*/endmodule
// @section power_taps
    reg window_due, window_strobe;
    always @(posedge clk) begin
        window_due <= last && last_block && slot_low==5;
        window_strobe <= step && !init && window_due;
    end
    assign us_tick = tick;
    assign power_window = window_strobe;
    assign accepted = accept;
    // Mirror the open-drain decision at the switch, not the pad output.
    // The switch also checks the synchronized level of the external line.
    reg released_q=1;
    always @(posedge clk) begin
        if (!resetn) released_q <= 1;
        else if (update_pad) released_q <= !pull_due || !level;
    end
    assign released = released_q;
// @section power
// Optional active-high enable for a separate, normally off pull-up switch.
// Opcode 5 is atomic: write 44h, hold power, release, then publish one result.
module sx_ip_onewire_power #(parameter MHZ=200, SAMPLE=14) (
    input wire clk, resetn, dq, post,
    input wire [31:0] command,
    output wire [31:0] result,
    output wire drive_low, level, present, valid, done, busy, fault,
    output reg spu
);
    wire us_tick, power_window, accepted, released, core_valid, core_done, core_busy, core_fault;
    wire [31:0] raw;
    wire convert = command[10:8]==5;
    // Capture the payload alongside the master's accept strobe, before
    // loading the bit shifter. Keep the opcode on the original post cycle.
    reg [7:0] payload;
    reg convert_q;
    always @(posedge clk) begin
        payload <= convert ? 8'h44 : command[7:0];
        convert_q <= convert;
    end
    wire [31:0] request = {command[31:11],convert ? 3'd1 : command[10:8],payload};
    reg [1:0] guard_us=0;
    wire locked = guard_us!=0;
    reg armed=0, failed=0, refused=0, published=0;
    initial spu=0;

    sx_ip_onewire #(.MHZ(MHZ), .SAMPLE(SAMPLE)) master (
        .clk(clk), .resetn(resetn), .dq(dq), .post(post && !locked),
        .command(request), .result(raw), .drive_low(drive_low), .level(level),
        .present(present), .valid(core_valid), .done(core_done),
        .busy(core_busy), .fault(core_fault), .us_tick(us_tick), .power_window(power_window),
        .accepted(accepted), .released(released));

    // The last bit of 44h is zero. Sample five microseconds after releasing DQ.
    // Never drive the switch into a line that failed to rise.
    wire attempt = armed && power_window;
    wire safe_dq = level && released;
    wire enable = attempt && safe_dq;
    wire trip = (attempt || spu) && !safe_dq;
    always @(posedge clk) begin
        if (!resetn) begin
            armed <= 0;
            failed <= 0;
            refused <= 0;
        end else begin
            if (core_done || attempt) armed <= 0;
            // Bind power to the accepted byte. No duplicate command
            // decoder on the switch path, even for simultaneous ACK.
            if (accepted) armed <= convert_q;
            if (post && !locked && command[29]) begin
                failed <= 0;
                refused <= 0;
            end
            if (trip) failed <= 1;
            if (post && locked && command[31]) refused <= 1;
        end
    end

    // 48 x 128 x 128 us. Pipeline the carries so no 20-bit increment or
    // terminal comparison lies on the 200 MHz output path.
    reg [6:0] lo=0, mid=0;
    reg [5:0] hi=0;
    reg carry_lo=0, carry_mid=0, expired=0, counting=0;
    always @(posedge clk) begin
        // The first tick is several clocks after enabling the switch.
        // Keep its pad register off the counter clear and carry paths.
        counting <= spu;
        carry_lo <= us_tick && (&lo);
        carry_mid <= carry_lo && (&mid);
        expired <= carry_mid && hi==47;
        if (!counting) begin
            lo <= 0;
            mid <= 0;
            hi <= 0;
        end else begin
            if (us_tick) lo <= lo + 1'b1;
            if (carry_lo) mid <= mid + 1'b1;
            if (carry_mid) hi <= hi + 1'b1;
        end
    end

    // A low readback trips independently of MCU progress. Keep the bus
    // locked for at least two more microseconds after the switch turns off.
    always @(posedge clk) begin
        published <= 0;
        if (!resetn) begin
            spu <= 0;
            guard_us <= 0;
        end else begin
            // Apply the same live DQ check to both turn-on and hold.
            spu <= safe_dq && (attempt || (spu && !expired));
            if (enable || spu) guard_us <= 3;
            else if (locked && us_tick) guard_us <= guard_us - 1'b1;
            published <= us_tick && guard_us==1 && core_valid;
        end
    end

    assign busy = locked || core_busy;
    assign valid = !locked && core_valid;
    assign done = !locked && (core_done || published);
    assign fault = core_fault || failed || refused;
    assign result = {busy,valid,!busy && !valid,raw[28] || failed,raw[27:26],
                     raw[25] || refused,present,spu,raw[22:0]};
endmodule
