#include <stdint.h>
#include <string.h>

static uint32_t clock_hz = 200000000u, status = 1u << 29, command;
static uint32_t StudioX_SystemClockHz(void) { return clock_hz; }
static int SX_regs_Read(uint32_t word, uint32_t *value)
{
    if (word != 2u) return 0;
    *value = status;
    return 1;
}
static int SX_regs_Write(uint32_t word, uint32_t value)
{
    if (word != 2u) return 0;
    if (value & (1u << 31)) {
        command = value & 0x7ffu;
        status = 1u << 31;
    } else if (value & (1u << 30)) status = 1u << 29;
    return 1;
}
#include "driver.h"
#define CHECK(c) do { if (!(c)) return __LINE__; } while (0)

/* Model the wired AND of the ROMs still participating in each bit slot.
   The test gets the branch from the driver, never from an expected order. */
static uint8_t roms[][8] = {
    {0x28, 1, 2, 3, 4, 5, 6}, {0x28, 1, 2, 3, 4, 5, 0x86},
    {0x28, 5, 2, 3, 4, 5, 6}, {0x28, 0, 2, 3, 4, 5, 6},
    {0x10, 1, 2, 3, 4, 5, 6}
};
#define STEP(expected, answer) do { \
    CHECK(rc == SX_sensor_PENDING && status == SX_sensor_BUSY && command == (expected)); \
    status = SX_sensor_VALID | SX_sensor_PRESENT | (answer); \
    rc = SX_sensor_PollScan(&scan, ++ms); \
} while (0)
static int check_scan(uint16_t capacity)
{
    SX_sensor_Reading readings[4];
    SX_sensor_Scan scan = {0};
    uint32_t ms = UINT32_MAX - 150u;
    unsigned seen = 0;
    int rc = SX_sensor_PENDING;
    CHECK(!SX_sensor_StartScan(&scan, readings, 0, ms));
    CHECK(SX_sensor_StartScan(&scan, readings, capacity, ms));
    CHECK(!SX_sensor_StartScan(&scan, readings, capacity, ms));
    for (unsigned pass = 0; pass < 5; ++pass) {
        unsigned active = 31;
        STEP(0u, 0);
        STEP(0x1f0u, 0);
        for (unsigned pos = 0; pos < 64; ++pos) {
            unsigned ones = 0;
            for (unsigned j = 0; j < 5; ++j)
                if ((roms[j][pos / 8] >> (pos % 8)) & 1u) ones |= 1u << j;
            STEP(0x400u, !(active & ~ones));
            STEP(0x400u, !(active & ones));
            unsigned branch = command & 1u;
            active &= branch ? ones : ~ones;
            CHECK(active != 0);
            STEP(0x300u | branch, 0);
        }
        CHECK(!(seen & active) && !(active & (active - 1u)));
        seen |= active;
        if (rc == SX_sensor_CAPACITY) {
            CHECK(capacity == 2u && scan.count == capacity && !scan.active);
            return 0;
        }
        unsigned id = 0;
        while (!(active & (1u << id))) ++id;
        if (roms[id][0] != 0x28) continue;
        unsigned parasite = id & 1u;
        unsigned index = scan.count;
        CHECK(index < capacity);
        for (unsigned op = 0; op < 3; ++op) {
            STEP(0u, 0);
            STEP(0x155u, 0);
            for (unsigned b = 0; b < 8; ++b) STEP(0x100u | roms[id][b], 0);
            if (op == 0) {
                STEP(0x1b4u, 0);
                STEP(0x400u, !parasite);
                if (parasite && !SX_sensor_HAS_SPU) break;
            } else if (op == 1 && parasite) {
                ms += 786u;
                CHECK(SX_sensor_PollScan(&scan, ms) == SX_sensor_PENDING);
                STEP(0x500u, 0);
            } else if (op == 1) {
                STEP(0x144u, 0);
                STEP(0x400u, 0);
                STEP(0x400u, 1);
            } else {
                STEP(0x1beu, 0);
                uint8_t scratch[9] = {(uint8_t)id, 1, 0, 0, 0x7f, 0xff, 0x0c, 0x10};
                scratch[8] = SX_sensor_Crc8(scratch, 8);
                for (unsigned b = 0; b < 9; ++b) STEP(0x200u, scratch[b]);
            }
        }
        CHECK(scan.count == index + 1 && !memcmp(readings[index].rom, roms[id], 8));
        CHECK(readings[index].parasite == parasite);
        if (parasite && !SX_sensor_HAS_SPU) CHECK(readings[index].status == SX_sensor_NEEDS_SPU);
        else CHECK(readings[index].status == SX_sensor_OK && readings[index].temperature_16 == (int)id + 256);
    }
    CHECK(rc == SX_sensor_OK && !scan.active && scan.count == 4 && seen == 31);
    return 0;
}
#undef STEP

int main(void)
{
    SX_sensor_DS18B20 ctx = {0};
    for (unsigned i = 0; i < 5; ++i) roms[i][7] = SX_sensor_Crc8(roms[i], 7);
    int check = check_scan(4);
    if (check) return check;
    check = check_scan(2);
    if (check) return check;
    CHECK(!SX_sensor_StartTemperatureAt(&ctx, 0, roms[4]));
    roms[0][7] ^= 1;
    CHECK(!SX_sensor_StartTemperatureAt(&ctx, 0, roms[0]));
    SX_sensor_Search search = {0};
    CHECK(SX_sensor_StartSearch(&search, 0));
    for (unsigned i = 0; i < 4; ++i) {
        status = SX_sensor_VALID | SX_sensor_PRESENT | 1u;
        CHECK(SX_sensor_PollSearch(&search, i) == (i == 3 ? SX_sensor_SEARCH_ERROR : SX_sensor_PENDING));
    }
    CHECK(!search.phase && SX_sensor_StartSearch(&search, 0));
    CHECK(SX_sensor_PollSearch(&search, 2000) == SX_sensor_TIMEOUT);
    status = SX_sensor_VALID;
    CHECK(SX_sensor_Discard());
    int16_t temperature = 0;
    uint8_t bytes[9] = {0x50, 0x05, 0x4b, 0x46, 0x7f, 0xff, 0x0c, 0x10, 0x1c};
    CHECK(SX_sensor_Temperature16(bytes, &temperature) == SX_sensor_OK && temperature == 85 * 16);
    bytes[0] = 0x5e;
    bytes[1] = 0xff;
    bytes[8] = SX_sensor_Crc8(bytes, 8);
    clock_hz = 160000000u;
    CHECK(!SX_sensor_StartTemperature(&ctx, 0));
    clock_hz = 200000000u;
    CHECK(SX_sensor_StartTemperature(&ctx, 1));
    CHECK(!SX_sensor_StartTemperature(&ctx, 2));
    const uint32_t commands[] = {0, 0x1cc, 0x1b4, 0x400, 0, 0x1cc, 0x144, 0x400, 0x400, 0, 0x1cc, 0x1be,
                                 0x200, 0x200, 0x200, 0x200, 0x200, 0x200, 0x200, 0x200, 0x200};
    for (unsigned i = 0; i < sizeof(commands) / sizeof(*commands); ++i) {
        CHECK(command == commands[i] && status == SX_sensor_BUSY);
        CHECK(SX_sensor_PollTemperature(&ctx, 4u + i, &temperature) == SX_sensor_PENDING);
        status = SX_sensor_VALID | SX_sensor_PRESENT | (i >= 12 ? bytes[i - 12] : (i == 3 || i == 8));
        int rc = SX_sensor_PollTemperature(&ctx, 5u + i, &temperature);
        CHECK(rc == (i == 20 ? SX_sensor_OK : SX_sensor_PENDING));
    }
    CHECK(temperature == -162 && !ctx.phase);
    bytes[0] ^= 1;
    CHECK(SX_sensor_Temperature16(bytes, &temperature) == SX_sensor_CRC_ERROR && temperature == -162);
    bytes[4] = 0x1f;
    bytes[8] = SX_sensor_Crc8(bytes, 8);
    CHECK(SX_sensor_Temperature16(bytes, &temperature) == SX_sensor_OK && temperature == -168);
    uint8_t zeroes[9] = {0};
    CHECK(SX_sensor_Temperature16(zeroes, &temperature) == SX_sensor_BAD_DATA);
    CHECK(SX_sensor_StartTemperature(&ctx, UINT32_MAX - 7u));
    CHECK(SX_sensor_PollTemperature(&ctx, 2, &temperature) == SX_sensor_PENDING);
    CHECK(SX_sensor_PollTemperature(&ctx, 1992, &temperature) == SX_sensor_TIMEOUT);
    CHECK(!SX_sensor_Discard());
    status = SX_sensor_VALID | SX_sensor_PRESENT;
    CHECK(!SX_sensor_StartTemperature(&ctx, 2000) && SX_sensor_Discard());
    CHECK(SX_sensor_StartTemperature(&ctx, 2001));
    status = SX_sensor_VALID | SX_sensor_ABSENT;
    CHECK(SX_sensor_PollTemperature(&ctx, 2002, &temperature) == SX_sensor_NO_DEVICE);
    CHECK(SX_sensor_StartTemperature(&ctx, 2003));
    status = SX_sensor_VALID | SX_sensor_LINE_ERROR | SX_sensor_ABSENT;
    CHECK(SX_sensor_PollTemperature(&ctx, 2004, &temperature) == SX_sensor_BUS_ERROR);
    CHECK(temperature == -168);
    return 0;
}
