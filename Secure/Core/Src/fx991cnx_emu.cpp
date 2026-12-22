#include "../Inc/fx991cnx_emu.h"

#include "fx991cnx/Chipset/Chipset.hpp"
#include "fx991cnx/Emulator.hpp"
#include "fx991cnx/Gui/ui.hpp"
#include "fx991cnx/Logger.hpp"

#include <cstdarg>
#include <cstddef>
#include <cstdint>
#include <new>

#ifndef FX991CNX_DEBUG_STATS
#define FX991CNX_DEBUG_STATS 0
#endif

#if FX991CNX_DEBUG_STATS
#define FX991CNX_DBG_INC(value) ((value)++)
#define FX991CNX_DBG_ADD(value, amount) ((value) += (amount))
#else
#define FX991CNX_DBG_INC(value) ((void)0)
#define FX991CNX_DBG_ADD(value, amount) ((void)0)
#endif

extern "C" {
extern const uint8_t fx991cnx_rom_start[];
extern const uint8_t fx991cnx_rom_tail_start[];
extern const uint8_t fx991cnx_rom_end[];
extern const uint8_t fx991cnx_rom_size[];
void D991CN_LCD_Init(void);
void D991CN_LCD_LoadClasswizScreen(const uint8_t *screen_ram);
void D991CN_LCD_Flush(void);
uint32_t HAL_GetTick(void);
}

namespace {
constexpr uint32_t kCyclesPerSecond = 1024U * 1024U;
constexpr uint32_t kTimerTicksPerSecond = 10000U;
constexpr uint32_t kTimerCyclesPerTickBase = kCyclesPerSecond / kTimerTicksPerSecond;
constexpr uint32_t kTimerCyclesPerTickRemainder = kCyclesPerSecond % kTimerTicksPerSecond;
constexpr uint32_t kMaxCatchupMs = 250U;
constexpr uint32_t kMaxCycleCredit = (kCyclesPerSecond / 1000U) * kMaxCatchupMs;
constexpr uint32_t kMaxCyclesPerTask = 65536U;
constexpr uint32_t kBootFastForwardMinCycles = kCyclesPerSecond * 6U;
constexpr uint32_t kBootFastForwardMaxCycles = kCyclesPerSecond * 12U;
constexpr uint32_t kBootFastForwardChunkCycles = 32768U;
constexpr uint32_t kFlushIntervalMs = 40U;
constexpr uint32_t kRomLogicalSize = 0x40000U;
constexpr uint32_t kRomGapStart = 0x2BEEEU;
constexpr uint32_t kRomGapEnd = 0x3FFC0U;
constexpr uint32_t kClasswizRamSize = 0x2000U;
constexpr uint32_t kClasswizScreenBytes = 64U * 32U;
constexpr uint32_t kD991cnFrameBytes = 192U * 8U;
constexpr uint8_t kNoKey = 0xFEU;

FX991CNX_PrintFn g_print = nullptr;

uint8_t g_ram[kClasswizRamSize];
uint8_t g_screen[kClasswizScreenBytes];
uint8_t g_screen_contrast;
uint8_t g_screen_mode;
uint8_t g_screen_range;
bool g_screen_require_frame;

uint16_t g_timer_interval;
uint16_t g_timer_counter;
uint8_t g_timer_f024;
uint8_t g_timer_control;
bool g_timer_raise_required;
uint32_t g_timer_ext_counter;
uint32_t g_timer_ext_next;
uint32_t g_timer_ext_done;
uint32_t g_timer_ext_error;

uint16_t g_keyboard_out;
uint16_t g_keyboard_out_mask;
uint8_t g_keyboard_in;
uint8_t g_keyboard_input_filter;
uint8_t g_keyboard_has_input;
bool g_key_pressed[64];
bool g_on_key_pressed;

uint8_t g_stpacp_last;
bool g_stop_acceptor_enabled;

uint8_t g_misc_data[13];
uint64_t g_misc_f048;
uint32_t g_misc_f220;

alignas(casioemu::Emulator) uint8_t g_emulator_storage[sizeof(casioemu::Emulator)];
alignas(casioemu::Chipset) uint8_t g_chipset_storage[sizeof(casioemu::Chipset)];
casioemu::Emulator *g_emulator = nullptr;
casioemu::Chipset *g_chipset = nullptr;
uint32_t g_last_task_ms;
uint32_t g_last_flush_ms;
uint32_t g_cycle_remainder;
uint32_t g_cycle_credit;
bool g_started;

uint32_t g_debug_last_ms;
uint32_t g_boot_fast_forward_cycles;
uint32_t g_task_count;
uint32_t g_tick_count;
uint32_t g_cpu_next_count;
uint32_t g_screen_write_count;
uint32_t g_screen_changed_count;
uint32_t g_screen_ignored_write_count;
uint32_t g_flush_count;
uint32_t g_sfr_read_count;
uint32_t g_sfr_write_count;
uint32_t g_memory_error_count;
uint32_t g_panic_count;
uint32_t g_logger_count;
uint32_t g_unknown_opcode_count;
uint32_t g_last_screen_checksum;
uint32_t g_last_memory_error_addr;
uint32_t g_last_unknown_pc;
uint16_t g_last_unknown_opcode;
uint16_t g_last_sfr_write_addr;
uint8_t g_last_memory_error_kind;
uint8_t g_last_sfr_write_data;

constexpr uint16_t kMiscAddr[13] = {
    0xF00AU, 0xF018U, 0xF033U, 0xF034U, 0xF041U,
    0xF035U, 0xF036U, 0xF039U, 0xF012U, 0xF03DU,
    0xF224U, 0xF028U, 0xF310U
};

/* Keep this in the same row/col order as keypad.c key_names. */
constexpr uint8_t kPhysicalToFxKey[FX991CNX_KEY_ROWS][FX991CNX_KEY_COLS] = {
    {0x05U, 0x04U, 0x03U, 0x02U, 0x01U, 0x00U, 0x64U},
    {0x15U, 0x14U, 0x13U, 0x12U, 0x11U, 0x10U, 0x63U},
    {0x25U, 0x24U, 0x23U, 0x22U, 0x21U, 0x20U, 0x62U},
    {0x35U, 0x34U, 0x33U, 0x32U, 0x31U, 0x30U, 0x61U},
    {0x45U, 0x44U, 0x43U, 0x42U, 0x41U, 0x40U, 0x60U},
    {0x46U, 0x36U, 0x26U, 0x16U, 0x06U, 0x07U, 0x17U},
    {0x27U, 0x37U, 0x47U, 0x56U, 0x55U, 0x54U, 0x53U}
};

bool StrEq(const char *a, const char *b) {
    while ((*a != '\0') && (*b != '\0')) {
        if (*a != *b) {
            return false;
        }
        a++;
        b++;
    }
    return (*a == '\0') && (*b == '\0');
}

bool StrStartsWith(const char *text, const char *prefix) {
    while (*prefix != '\0') {
        if (*text != *prefix) {
            return false;
        }
        text++;
        prefix++;
    }

    return true;
}

#if FX991CNX_DEBUG_STATS
void DebugPrint(const char *text) {
    if (g_print != nullptr) {
        g_print(text);
    }
}

void DebugPrintBool(bool value) {
    DebugPrint(value ? "1" : "0");
}

void DebugPrintU32(uint32_t value) {
    char buffer[11];
    uint32_t pos = sizeof(buffer);

    buffer[--pos] = '\0';
    do {
        buffer[--pos] = (char)('0' + (value % 10U));
        value /= 10U;
    } while ((value != 0U) && (pos > 0U));

    DebugPrint(&buffer[pos]);
}

void DebugPrintHex(uint32_t value, uint32_t nibbles) {
    char buffer[11];

    if (nibbles > 8U) {
        nibbles = 8U;
    }

    buffer[0] = '0';
    buffer[1] = 'x';
    for (uint32_t i = 0U; i < nibbles; i++) {
        uint32_t shift = (nibbles - 1U - i) * 4U;
        uint8_t nibble = (uint8_t)((value >> shift) & 0x0FU);
        buffer[2U + i] = (char)((nibble < 10U) ? ('0' + nibble) : ('A' + nibble - 10U));
    }
    buffer[2U + nibbles] = '\0';

    DebugPrint(buffer);
}

void DebugPrintRunMode(void) {
    if (g_chipset == nullptr) {
        DebugPrint("NONE");
    } else if (g_chipset->run_mode == casioemu::Chipset::RM_RUN) {
        DebugPrint("RUN");
    } else if (g_chipset->run_mode == casioemu::Chipset::RM_HALT) {
        DebugPrint("HALT");
    } else {
        DebugPrint("STOP");
    }
}
#endif

uint32_t ScreenChecksum(void) {
    uint32_t hash = 2166136261UL;

    for (uint32_t i = 0U; i < sizeof(g_screen); i++) {
        hash ^= g_screen[i];
        hash *= 16777619UL;
    }

    return hash;
}

void RecordMemoryError(uint32_t address, uint8_t kind) {
    g_last_memory_error_addr = address;
    g_last_memory_error_kind = kind;
}

void DebugMaybePrintStatus(uint32_t now_ms) {
#if !FX991CNX_DEBUG_STATS
    (void)now_ms;
#else
    if (g_print == nullptr) {
        return;
    }
    if ((now_ms - g_debug_last_ms) < 1000U) {
        return;
    }

    g_debug_last_ms = now_ms;
    DebugPrint("FXDBG pc=");
    DebugPrintHex((g_chipset != nullptr) ? (uint32_t)g_chipset->cpu.GetCurrentRealPC() : 0U, 6U);
    DebugPrint(" rm=");
    DebugPrintRunMode();
    DebugPrint(" pause=");
    DebugPrintBool((g_emulator != nullptr) && g_emulator->paused);
    DebugPrint(" memerr=");
    DebugPrintBool((g_emulator != nullptr) && g_emulator->memory_error);
    DebugPrint(" task=");
    DebugPrintU32(g_task_count);
    DebugPrint(" tick=");
    DebugPrintU32(g_tick_count);
    DebugPrint(" next=");
    DebugPrintU32(g_cpu_next_count);
    DebugPrint(" boot=");
    DebugPrintU32(g_boot_fast_forward_cycles);
    DebugPrint(" credit=");
    DebugPrintU32(g_cycle_credit);
    DebugPrint(" sw=");
    DebugPrintU32(g_screen_write_count);
    DebugPrint(" schg=");
    DebugPrintU32(g_screen_changed_count);
    DebugPrint(" fl=");
    DebugPrintU32(g_flush_count);
    DebugPrint(" chk=");
    DebugPrintHex(g_last_screen_checksum, 8U);
    DebugPrint(" sr=");
    DebugPrintU32(g_screen_range);
    DebugPrint(" sm=");
    DebugPrintU32(g_screen_mode);
    DebugPrint(" co=");
    DebugPrintU32(g_screen_contrast);
    DebugPrint(" sfrw=");
    DebugPrintU32(g_sfr_write_count);
    DebugPrint(" last=");
    DebugPrintHex(g_last_sfr_write_addr, 4U);
    DebugPrint("/");
    DebugPrintHex(g_last_sfr_write_data, 2U);
    DebugPrint(" unk=");
    DebugPrintU32(g_unknown_opcode_count);
    DebugPrint(" mem=");
    DebugPrintU32(g_memory_error_count);
    DebugPrint(" merr=");
    DebugPrintHex(g_last_memory_error_addr, 6U);
    DebugPrint("/");
    DebugPrintU32(g_last_memory_error_kind);
    DebugPrint("\r\n");
#endif
}

void DebugResetCounters(void) {
    g_debug_last_ms = 0U;
    g_boot_fast_forward_cycles = 0U;
    g_task_count = 0U;
    g_tick_count = 0U;
    g_cpu_next_count = 0U;
    g_screen_write_count = 0U;
    g_screen_changed_count = 0U;
    g_screen_ignored_write_count = 0U;
    g_flush_count = 0U;
    g_sfr_read_count = 0U;
    g_sfr_write_count = 0U;
    g_memory_error_count = 0U;
    g_panic_count = 0U;
    g_logger_count = 0U;
    g_unknown_opcode_count = 0U;
    g_last_screen_checksum = 0U;
    g_last_memory_error_addr = 0U;
    g_last_unknown_pc = 0U;
    g_last_unknown_opcode = 0U;
    g_last_sfr_write_addr = 0U;
    g_last_memory_error_kind = 0U;
    g_last_sfr_write_data = 0U;
}

uint8_t RomRead(uint32_t offset) {
    if (offset < kRomGapStart) {
        return fx991cnx_rom_start[offset];
    }

    if (offset < kRomGapEnd) {
        return 0xFFU;
    }

    if (offset < kRomLogicalSize) {
        return fx991cnx_rom_tail_start[offset - kRomGapEnd];
    }

    return 0U;
}

uint16_t RomRead16(uint32_t offset) {
    return (uint16_t)(((uint16_t)RomRead(offset + 1U) << 8) | RomRead(offset));
}

uint8_t ReadLeByte(const void *data, uint32_t base, uint32_t offset, uint32_t size) {
    const uint8_t *bytes = (const uint8_t *)data;
    uint32_t index = offset - base;

    if (index < size) {
        return bytes[index];
    }

    return 0U;
}

void WriteLeByte(void *data, uint32_t base, uint32_t offset, uint8_t value, uint32_t size) {
    uint8_t *bytes = (uint8_t *)data;
    uint32_t index = offset - base;

    if (index < size) {
        bytes[index] = value;
    }
}

uint8_t KeyIndexFromCode(uint8_t code) {
    return (uint8_t)(((code >> 1) & 0x38U) | (code & 0x07U));
}

uint8_t KeyKoBit(uint8_t code) {
    return (uint8_t)(1U << ((code >> 4) & 0x0FU));
}

uint8_t KeyKiBit(uint8_t code) {
    return (uint8_t)(1U << (code & 0x0FU));
}

void KeyboardRecalculateKI(void) {
    uint8_t active_ko = (uint8_t)(g_keyboard_out & (uint16_t)~g_keyboard_out_mask);

    g_keyboard_in = 0xFFU;
    g_keyboard_has_input = 0U;

    for (uint32_t row = 0U; row < FX991CNX_KEY_ROWS; row++) {
        for (uint32_t col = 0U; col < FX991CNX_KEY_COLS; col++) {
            uint8_t code = kPhysicalToFxKey[row][col];

            if (code == kNoKey) {
                continue;
            }

            uint8_t index = KeyIndexFromCode(code);
            if ((index >= 64U) || !g_key_pressed[index]) {
                continue;
            }

            uint8_t ki = KeyKiBit(code);
            if ((ki & g_keyboard_input_filter) != 0U) {
                g_keyboard_has_input |= ki;
            }

            if ((KeyKoBit(code) & active_ko) != 0U) {
                g_keyboard_in = (uint8_t)(g_keyboard_in & (uint8_t)~ki);
            }
        }
    }
}

void TimerAdvanceNext(void) {
    g_timer_ext_next += kTimerCyclesPerTickBase;
    g_timer_ext_error += kTimerCyclesPerTickRemainder;
    if (g_timer_ext_error >= kTimerTicksPerSecond) {
        g_timer_ext_error -= kTimerTicksPerSecond;
        g_timer_ext_next++;
    }
}

void TimerDivideTicks(void) {
    g_timer_ext_done++;
    if (g_timer_ext_done == kTimerTicksPerSecond) {
        g_timer_ext_done = 0U;
        g_timer_ext_counter = 0U;
        g_timer_ext_next = 0U;
        g_timer_ext_error = 0U;
    }

    TimerAdvanceNext();

    if ((g_timer_control & 0x01U) != 0U) {
        if (g_timer_counter == g_timer_interval) {
            g_timer_counter = 0U;
            if (g_chipset != nullptr && g_chipset->InterruptEnabledBySFR(9U)) {
                g_timer_raise_required = true;
            }
        }
        g_timer_counter++;
    }
}

void TimerReset(void) {
    g_timer_ext_counter = 0U;
    g_timer_ext_next = 0U;
    g_timer_ext_done = 0U;
    g_timer_ext_error = 0U;
    TimerAdvanceNext();
    TimerDivideTicks();

    g_timer_raise_required = false;
    g_timer_control = 0U;
    g_timer_counter = 0U;
    g_timer_interval = 0U;
}

void TimerTick(void) {
    if (g_timer_ext_counter == g_timer_ext_next) {
        TimerDivideTicks();
    }
    g_timer_ext_counter++;

    if (g_timer_raise_required && g_chipset != nullptr && g_chipset->InterruptEnabledBySFR(9U)) {
        g_chipset->RaiseMaskable(9U);
    }
}

void TimerTickAfterInterrupts(void) {
    if (g_timer_raise_required && g_chipset != nullptr && g_chipset->GetInterruptPendingSFR(9U)) {
        g_timer_raise_required = false;
    }
}

void PeripheralsReset(void) {
    for (uint32_t i = 0U; i < sizeof(g_ram); i++) {
        g_ram[i] = 0U;
    }
    for (uint32_t i = 0U; i < sizeof(g_screen); i++) {
        g_screen[i] = 0U;
    }
    for (uint32_t i = 0U; i < sizeof(g_key_pressed); i++) {
        g_key_pressed[i] = false;
    }
    g_on_key_pressed = false;
    for (uint32_t i = 0U; i < sizeof(g_misc_data); i++) {
        g_misc_data[i] = 0U;
    }

    g_screen_contrast = 0U;
    g_screen_mode = 0U;
    g_screen_range = 0U;
    g_screen_require_frame = true;

    g_keyboard_out = 0U;
    g_keyboard_out_mask = 0U;
    g_keyboard_input_filter = 0xFFU;
    g_keyboard_in = 0xFFU;
    g_keyboard_has_input = 0U;

    g_stpacp_last = 0U;
    g_stop_acceptor_enabled = false;
    g_misc_f048 = 0U;
    g_misc_f220 = 0U;

    TimerReset();
}

uint8_t ReadSfr(uint32_t offset) {
    FX991CNX_DBG_INC(g_sfr_read_count);

    if (offset == 0xF000U) {
        return g_chipset->cpu.GetDSR();
    }
    if ((offset >= 0xF010U) && (offset < 0xF012U)) {
        return ReadLeByte(&g_chipset->data_int_mask, 0xF010U, offset, 2U);
    }
    if ((offset >= 0xF014U) && (offset < 0xF016U)) {
        return ReadLeByte(&g_chipset->data_int_pending, 0xF014U, offset, 2U);
    }
    if ((offset >= 0xF020U) && (offset < 0xF022U)) {
        return ReadLeByte(&g_timer_interval, 0xF020U, offset, 2U);
    }
    if ((offset >= 0xF022U) && (offset < 0xF024U)) {
        return ReadLeByte(&g_timer_counter, 0xF022U, offset, 2U);
    }
    if (offset == 0xF024U) {
        return g_timer_f024;
    }
    if (offset == 0xF025U) {
        return (uint8_t)(g_timer_control & 0x01U);
    }
    if (offset == 0xF030U) {
        return (uint8_t)(g_screen_range & 0x07U);
    }
    if (offset == 0xF031U) {
        return (uint8_t)(g_screen_mode & 0x07U);
    }
    if (offset == 0xF032U) {
        return (uint8_t)(g_screen_contrast & 0x1FU);
    }
    if (offset == 0xF040U) {
        return g_keyboard_in;
    }
    if (offset == 0xF042U) {
        return g_keyboard_input_filter;
    }
    if ((offset >= 0xF044U) && (offset < 0xF046U)) {
        return ReadLeByte(&g_keyboard_out_mask, 0xF044U, offset, 2U);
    }
    if ((offset >= 0xF046U) && (offset < 0xF048U)) {
        return ReadLeByte(&g_keyboard_out, 0xF046U, offset, 2U);
    }
    if ((offset >= 0xF048U) && (offset < 0xF050U)) {
        return ReadLeByte(&g_misc_f048, 0xF048U, offset, 8U);
    }
    if ((offset >= 0xF220U) && (offset < 0xF224U)) {
        return ReadLeByte(&g_misc_f220, 0xF220U, offset, 4U);
    }

    for (uint32_t i = 0U; i < (sizeof(kMiscAddr) / sizeof(kMiscAddr[0])); i++) {
        if (offset == kMiscAddr[i]) {
            return g_misc_data[i];
        }
    }

    return 0U;
}

void WriteSfr(uint32_t offset, uint8_t data) {
    FX991CNX_DBG_INC(g_sfr_write_count);
#if FX991CNX_DEBUG_STATS
    g_last_sfr_write_addr = (uint16_t)offset;
    g_last_sfr_write_data = data;
#endif

    if (offset == 0xF000U) {
        g_chipset->cpu.SetDSR(data);
        return;
    }
    if (offset == 0xF008U) {
        if (((data & 0xF0U) == 0xA0U) && ((g_stpacp_last & 0xF0U) == 0x50U)) {
            g_stop_acceptor_enabled = true;
        }
        g_stpacp_last = data;
        return;
    }
    if (offset == 0xF009U) {
        if ((data & 0x01U) != 0U) {
            g_chipset->Halt();
            return;
        }
        if (((data & 0x02U) != 0U) && g_stop_acceptor_enabled) {
            g_stop_acceptor_enabled = false;
            g_chipset->Stop();
            return;
        }
        return;
    }
    if ((offset >= 0xF010U) && (offset < 0xF012U)) {
        WriteLeByte(&g_chipset->data_int_mask, 0xF010U, offset, data, 2U);
        g_chipset->data_int_mask &= 0x1FFFU;
        return;
    }
    if ((offset >= 0xF014U) && (offset < 0xF016U)) {
        WriteLeByte(&g_chipset->data_int_pending, 0xF014U, offset, data, 2U);
        g_chipset->data_int_pending &= 0x1FFFU;
        return;
    }
    if ((offset >= 0xF020U) && (offset < 0xF022U)) {
        WriteLeByte(&g_timer_interval, 0xF020U, offset, data, 2U);
        if (g_timer_interval == 0U) {
            g_timer_interval = 1U;
        }
        return;
    }
    if ((offset >= 0xF022U) && (offset < 0xF024U)) {
        g_timer_counter = 0U;
        return;
    }
    if (offset == 0xF024U) {
        g_timer_f024 = data;
        return;
    }
    if (offset == 0xF025U) {
        g_timer_control = (uint8_t)(data & 0x01U);
        g_timer_raise_required = false;
        return;
    }
    if (offset == 0xF030U) {
        uint8_t old = g_screen_range;
        g_screen_range = (uint8_t)(data & 0x07U);
        g_screen_require_frame |= old != g_screen_range;
        return;
    }
    if (offset == 0xF031U) {
        uint8_t old = g_screen_mode;
        g_screen_mode = (uint8_t)(data & 0x07U);
        g_screen_require_frame |= old != g_screen_mode;
        return;
    }
    if (offset == 0xF032U) {
        uint8_t old = g_screen_contrast;
        g_screen_contrast = (uint8_t)(data & 0x1FU);
        g_screen_require_frame |= old != g_screen_contrast;
        return;
    }
    if (offset == 0xF042U) {
        g_keyboard_input_filter = data;
        KeyboardRecalculateKI();
        return;
    }
    if ((offset >= 0xF044U) && (offset < 0xF046U)) {
        WriteLeByte(&g_keyboard_out_mask, 0xF044U, offset, data, 2U);
        g_keyboard_out_mask &= 0x03FFU;
        if (offset == 0xF044U) {
            KeyboardRecalculateKI();
        }
        return;
    }
    if ((offset >= 0xF046U) && (offset < 0xF048U)) {
        WriteLeByte(&g_keyboard_out, 0xF046U, offset, data, 2U);
        g_keyboard_out &= 0x03FFU;
        if (offset == 0xF046U) {
            KeyboardRecalculateKI();
        }
        return;
    }
    if ((offset >= 0xF048U) && (offset < 0xF050U)) {
        WriteLeByte(&g_misc_f048, 0xF048U, offset, data, 8U);
        return;
    }
    if ((offset >= 0xF220U) && (offset < 0xF224U)) {
        WriteLeByte(&g_misc_f220, 0xF220U, offset, data, 4U);
        return;
    }

    for (uint32_t i = 0U; i < (sizeof(kMiscAddr) / sizeof(kMiscAddr[0])); i++) {
        if (offset == kMiscAddr[i]) {
            g_misc_data[i] = data;
            return;
        }
    }
}

void MaybeFlushScreen(uint32_t now_ms) {
    if (!g_screen_require_frame) {
        return;
    }
    if ((now_ms - g_last_flush_ms) < kFlushIntervalMs) {
        return;
    }

    D991CN_LCD_LoadClasswizScreen(g_screen);
    D991CN_LCD_Flush();
    g_last_screen_checksum = ScreenChecksum();
    g_flush_count++;
    g_screen_require_frame = false;
    g_last_flush_ms = now_ms;
}

void RunEmulatorCycles(uint32_t cycles) {
    while (cycles != 0U) {
        if ((g_chipset->run_mode != casioemu::Chipset::RM_RUN) || g_emulator->paused) {
            uint32_t consumed = g_chipset->TickIdle(cycles);
            if (consumed == 0U) {
                return;
            }
            cycles -= consumed;
            continue;
        }

        uint32_t consumed = g_chipset->TickRun(cycles);
        if (consumed == 0U) {
            return;
        }
        cycles -= consumed;
    }
}

void BootFastForward(void) {
    while ((g_boot_fast_forward_cycles < kBootFastForwardMaxCycles) &&
           (g_emulator != nullptr) &&
           !g_emulator->memory_error) {
        uint32_t remaining = kBootFastForwardMaxCycles - g_boot_fast_forward_cycles;
        uint32_t chunk = (remaining > kBootFastForwardChunkCycles) ? kBootFastForwardChunkCycles : remaining;

        RunEmulatorCycles(chunk);
        g_boot_fast_forward_cycles += chunk;

        if ((g_boot_fast_forward_cycles >= kBootFastForwardMinCycles) &&
            (g_chipset->run_mode == casioemu::Chipset::RM_STOP) &&
            (g_screen_write_count >= kD991cnFrameBytes) &&
            (g_screen_changed_count >= 20U)) {
            break;
        }
    }

    if (g_screen_require_frame) {
        D991CN_LCD_LoadClasswizScreen(g_screen);
        D991CN_LCD_Flush();
        g_last_screen_checksum = ScreenChecksum();
        g_flush_count++;
        g_screen_require_frame = false;
    }
}

void PowerResetFastForward(void) {
    g_chipset->Reset();
    g_cycle_remainder = 0U;
    g_cycle_credit = 0U;
    g_boot_fast_forward_cycles = 0U;
    BootFastForward();

    uint32_t now = HAL_GetTick();
    g_last_task_ms = now;
    g_last_flush_ms = now;
}
}

namespace casioemu {
EmbeddedCodeViewer *code_viewer = nullptr;

void EmbeddedPanic(const char *, int) {
    g_panic_count++;
    if (g_print != nullptr) {
        g_print("FX991CNX panic\r\n");
    }
    if (g_emulator != nullptr) {
        g_emulator->memory_error = true;
        g_emulator->paused = true;
    }
}

namespace logger {
void Info(const char *format, ...) {
    g_logger_count++;
    if (StrStartsWith(format, "unrecognized instruction")) {
        va_list args;

        va_start(args, format);
        g_last_unknown_opcode = (uint16_t)va_arg(args, unsigned int);
        g_last_unknown_pc = (uint32_t)va_arg(args, size_t);
        va_end(args);
        g_unknown_opcode_count++;
    }
}
}

Emulator::Emulator(Chipset &_chipset) : chipset(_chipset) {
    paused = false;
    memory_error = false;
}

int Emulator::GetModelInfo(const char *key) const {
    if (StrEq(key, "hardware_id")) {
        return MODEL_INFO_HARDWARE_ID;
    }
    if (StrEq(key, "real_hardware")) {
        return MODEL_INFO_REAL_HARDWARE;
    }
    if (StrEq(key, "csr_mask")) {
        return MODEL_INFO_CSR_MASK;
    }
    if (StrEq(key, "pd_value")) {
        return MODEL_INFO_PD_VALUE;
    }
    return MODEL_INFO_UNKNOWN;
}

void Emulator::HandleMemoryError() {
    g_memory_error_count++;
    memory_error = true;
}

void Emulator::SetPaused(bool is_paused) {
    paused = is_paused;
}

unsigned int Emulator::GetCyclesPerSecond() const {
    return kCyclesPerSecond;
}

MMU::MMU(Emulator &_emulator) : emulator(_emulator) {
}

MMU::~MMU() {
}

void MMU::SetupInternals() {
}

void MMU::GenerateSegmentDispatch(size_t) {
}

uint16_t MMU::ReadCode(size_t offset) {
    if (offset >= (1U << 20)) {
        RecordMemoryError((uint32_t)offset, 1U);
        emulator.HandleMemoryError();
        return 0U;
    }

    uint32_t address = (uint32_t)offset & ~1U;
    if ((address >> 16U) == 0U) {
        return RomRead16(address & 0xFFFFU);
    }

    uint8_t low = ReadData(address);
    uint8_t high = ReadData(address + 1U);
    return (uint16_t)(((uint16_t)high << 8) | low);
}

uint8_t MMU::ReadData(size_t offset) {
    uint32_t address = (uint32_t)offset;

    if (address < 0x10000U) {
        if (address >= 0x0F800U) {
            uint32_t rel = address - 0x0F800U;
            if ((rel & 31U) >= 24U) {
                return 0U;
            }
            return g_screen[rel];
        }
        if (address >= 0x0F000U) {
            return ReadSfr(address);
        }
        if (address >= 0x0D000U) {
            return g_ram[address - 0x0D000U];
        }
        return RomRead(address);
    }

    if (address < 0x40000U) {
        return RomRead(address);
    }
    if ((address - 0x50000U) < 0x10000U) {
        return RomRead(address - 0x50000U);
    }

    RecordMemoryError(address, 2U);
    emulator.HandleMemoryError();
    return 0U;
}

void MMU::WriteData(size_t offset, uint8_t data) {
    uint32_t address = (uint32_t)offset;

    if (address < 0x10000U) {
        if (address >= 0x0F800U) {
            uint32_t rel = address - 0x0F800U;
            if ((rel & 31U) < 24U) {
                bool changed = g_screen[rel] != data;
                g_screen_require_frame |= changed;
                g_screen_write_count++;
                if (changed) {
                    g_screen_changed_count++;
                }
                g_screen[rel] = data;
            } else {
                g_screen_ignored_write_count++;
            }
            return;
        }
        if (address >= 0x0F000U) {
            WriteSfr(address, data);
            return;
        }
        if (address >= 0x0D000U) {
            g_ram[address - 0x0D000U] = data;
            return;
        }
        return;
    }

    if ((address < 0x40000U) || ((address - 0x50000U) < 0x10000U)) {
        return;
    }

    RecordMemoryError(address, 3U);
    emulator.HandleMemoryError();
}

Chipset::Chipset(Emulator &_emulator) : emulator(_emulator), cpu(_emulator), mmu(_emulator) {
}

void Chipset::Setup() {
    for (size_t i = 0U; i < INT_COUNT; i++) {
        interrupts_active[i] = false;
    }
    pending_interrupt_count = 0U;
    cpu.SetMemoryModel(CPU::MM_LARGE);
    run_mode = RM_RUN;
}

void Chipset::SetupInternals() {
    cpu.SetupInternals();
    mmu.SetupInternals();
}

void Chipset::Reset() {
    data_int_mask = 0U;
    data_int_pending = 0U;
    PeripheralsReset();
    cpu.Reset();

    for (size_t i = 0U; i < INT_COUNT; i++) {
        interrupts_active[i] = false;
    }
    interrupts_active[INT_RESET] = true;
    pending_interrupt_count = 1U;
    run_mode = RM_RUN;
}

void Chipset::Break() {
    if (cpu.GetExceptionLevel() > 1U) {
        Reset();
        return;
    }
    if (!interrupts_active[INT_BREAK]) {
        interrupts_active[INT_BREAK] = true;
        pending_interrupt_count++;
    }
}

void Chipset::Halt() {
    run_mode = RM_HALT;
}

void Chipset::Stop() {
    run_mode = RM_STOP;
}

void Chipset::RaiseEmulator() {
    if (!interrupts_active[INT_EMULATOR]) {
        interrupts_active[INT_EMULATOR] = true;
        pending_interrupt_count++;
    }
}

void Chipset::RaiseNonmaskable() {
    if (!interrupts_active[INT_NONMASKABLE]) {
        interrupts_active[INT_NONMASKABLE] = true;
        pending_interrupt_count++;
    }
}

void Chipset::RaiseMaskable(size_t index) {
    if ((index < INT_MASKABLE) || (index >= INT_SOFTWARE)) {
        return;
    }
    if (!interrupts_active[index]) {
        interrupts_active[index] = true;
        pending_interrupt_count++;
    }
}

void Chipset::RaiseSoftware(size_t index) {
    index += INT_SOFTWARE;
    if ((index < INT_COUNT) && !interrupts_active[index]) {
        interrupts_active[index] = true;
        pending_interrupt_count++;
    }
}

bool Chipset::InterruptEnabledBySFR(size_t index) {
    if ((index < managed_interrupt_base) || (index >= (managed_interrupt_base + managed_interrupt_amount))) {
        return false;
    }
    return (data_int_mask & (1U << (index - managed_interrupt_base))) != 0U;
}

bool Chipset::GetInterruptPendingSFR(size_t index) {
    if ((index < managed_interrupt_base) || (index >= (managed_interrupt_base + managed_interrupt_amount))) {
        return false;
    }
    return (data_int_pending & (1U << (index - managed_interrupt_base))) != 0U;
}

void Chipset::SetInterruptPendingSFR(size_t index) {
    if ((index >= managed_interrupt_base) && (index < (managed_interrupt_base + managed_interrupt_amount))) {
        data_int_pending = (uint16_t)(data_int_pending | (uint16_t)(1U << (index - managed_interrupt_base)));
    }
}

void Chipset::AcceptInterrupt() {
    size_t old_exception_level = cpu.GetExceptionLevel();
    size_t index = 0U;

    if (interrupts_active[INT_RESET]) {
        index = INT_RESET;
    }
    if (index == 0U) {
        for (size_t i = INT_SOFTWARE; i < INT_COUNT; i++) {
            if (interrupts_active[i]) {
                index = i;
                break;
            }
        }
    }
    if ((index == 0U) && interrupts_active[INT_EMULATOR]) {
        index = INT_EMULATOR;
    }
    if ((index == 0U) && interrupts_active[INT_BREAK]) {
        index = INT_BREAK;
    }
    if ((index == 0U) && interrupts_active[INT_NONMASKABLE] && (old_exception_level <= 2U)) {
        index = INT_NONMASKABLE;
    }
    if ((index == 0U) && (old_exception_level <= 1U)) {
        for (size_t i = INT_MASKABLE; i < INT_SOFTWARE; i++) {
            if (interrupts_active[i]) {
                index = i;
                break;
            }
        }
    }

    size_t exception_level = 1U;
    if (index == INT_RESET) {
        exception_level = 0U;
    } else if ((index == INT_BREAK) || (index == INT_NONMASKABLE)) {
        exception_level = 2U;
    } else if (index == INT_EMULATOR) {
        exception_level = 3U;
    }

    if ((index >= INT_MASKABLE) && (index < INT_SOFTWARE)) {
        if (InterruptEnabledBySFR(index)) {
            SetInterruptPendingSFR(index);
            if (cpu.GetMasterInterruptEnable()) {
                cpu.Raise(exception_level, index);
            }
        }
    } else if (index != 0U) {
        cpu.Raise(exception_level, index);
    }

    run_mode = RM_RUN;
    if (index != 0U) {
        interrupts_active[index] = false;
        pending_interrupt_count--;
    }
}

bool Chipset::GetRequireFrame() const {
    return g_screen_require_frame;
}

void Chipset::Frame() {
    g_screen_require_frame = false;
}

void Chipset::Tick() {
    FX991CNX_DBG_INC(g_tick_count);
    TimerTick();
    if (g_keyboard_has_input != 0U && InterruptEnabledBySFR(5U)) {
        RaiseMaskable(5U);
    }

    if (pending_interrupt_count != 0U) {
        AcceptInterrupt();
    }

    TimerTickAfterInterrupts();

    if (run_mode == RM_RUN && !emulator.paused) {
        FX991CNX_DBG_INC(g_cpu_next_count);
        cpu.Next();
    }
}

uint32_t Chipset::TickRun(uint32_t cycles) {
    uint32_t consumed = 0U;

    while ((consumed < cycles) && (run_mode == RM_RUN) && !emulator.paused) {
        if ((g_timer_ext_counter >= g_timer_ext_next) ||
            g_timer_raise_required ||
            (pending_interrupt_count != 0U) ||
            ((g_keyboard_has_input != 0U) && InterruptEnabledBySFR(5U))) {
            Tick();
            consumed++;
            continue;
        }

        uint32_t until_timer = g_timer_ext_next - g_timer_ext_counter;
        uint32_t remaining = cycles - consumed;
        uint32_t batch = (until_timer > remaining) ? remaining : until_timer;

        while ((batch != 0U) && (run_mode == RM_RUN) && !emulator.paused) {
            g_timer_ext_counter++;
            FX991CNX_DBG_INC(g_tick_count);
            FX991CNX_DBG_INC(g_cpu_next_count);
            cpu.Next();
            consumed++;
            batch--;

            if (pending_interrupt_count != 0U) {
                break;
            }
        }
    }

    return consumed;
}

uint32_t Chipset::TickIdle(uint32_t cycles) {
    uint32_t consumed = 0U;

    while ((consumed < cycles) && (run_mode != RM_RUN) && !emulator.paused) {
        if (g_keyboard_has_input != 0U && InterruptEnabledBySFR(5U)) {
            RaiseMaskable(5U);
        }

        if (pending_interrupt_count != 0U) {
            AcceptInterrupt();
            TimerTickAfterInterrupts();
            if (run_mode == RM_RUN) {
                break;
            }
        }

        if (g_timer_ext_counter < g_timer_ext_next) {
            uint32_t until_next = g_timer_ext_next - g_timer_ext_counter;
            uint32_t remaining = cycles - consumed;
            uint32_t skip = (until_next > remaining) ? remaining : until_next;

            g_timer_ext_counter += skip;
            FX991CNX_DBG_ADD(g_tick_count, skip);
            consumed += skip;
            continue;
        }

        FX991CNX_DBG_INC(g_tick_count);
        consumed++;
        TimerTick();
        if (g_keyboard_has_input != 0U && InterruptEnabledBySFR(5U)) {
            RaiseMaskable(5U);
        }
        if (pending_interrupt_count != 0U) {
            AcceptInterrupt();
        }
        TimerTickAfterInterrupts();
    }

    return consumed;
}
}

extern "C" void FX991CNX_Init(FX991CNX_PrintFn print) {
    g_print = print;

    D991CN_LCD_Init();

    g_emulator = new (g_emulator_storage) casioemu::Emulator(*(casioemu::Chipset *)g_chipset_storage);
    g_chipset = new (g_chipset_storage) casioemu::Chipset(*g_emulator);
    g_chipset->Setup();
    g_chipset->SetupInternals();
    g_chipset->Reset();

    g_started = true;
    g_cycle_remainder = 0U;
    g_cycle_credit = 0U;
    DebugResetCounters();
    BootFastForward();

    uint32_t now = HAL_GetTick();
    g_last_task_ms = now;
    g_last_flush_ms = now;

    if (g_print != nullptr) {
        g_print("FX991CNX embedded emulator init\r\n");
    }
}

extern "C" void FX991CNX_SetKeyMatrix(const uint8_t key_state[FX991CNX_KEY_ROWS][FX991CNX_KEY_COLS]) {
    if (!g_started) {
        return;
    }

    for (uint32_t i = 0U; i < sizeof(g_key_pressed); i++) {
        g_key_pressed[i] = false;
    }

    for (uint32_t row = 0U; row < FX991CNX_KEY_ROWS; row++) {
        for (uint32_t col = 0U; col < FX991CNX_KEY_COLS; col++) {
            uint8_t code = kPhysicalToFxKey[row][col];
            if ((code != kNoKey) && (key_state[row][col] != 0U)) {
                uint8_t index = KeyIndexFromCode(code);
                if (index < 64U) {
                    g_key_pressed[index] = true;
                }
            }
        }
    }

    KeyboardRecalculateKI();
}

extern "C" void FX991CNX_SetOnKey(uint8_t pressed) {
    bool is_pressed = pressed != 0U;

    if (!g_started || g_chipset == nullptr) {
        g_on_key_pressed = is_pressed;
        return;
    }

    if (is_pressed && !g_on_key_pressed) {
        if (g_print != nullptr) {
            g_print("ON pressed: reset\r\n");
        }
        PowerResetFastForward();
    }
    g_on_key_pressed = is_pressed;
}

extern "C" void FX991CNX_Task(uint32_t now_ms) {
    if (!g_started || g_chipset == nullptr) {
        return;
    }

    FX991CNX_DBG_INC(g_task_count);

    uint32_t delta_ms = now_ms - g_last_task_ms;
    if (delta_ms > kMaxCatchupMs) {
        delta_ms = kMaxCatchupMs;
    }
    if ((delta_ms == 0U) && (g_cycle_credit == 0U)) {
        return;
    }

    uint32_t scaled_cycles = (delta_ms * kCyclesPerSecond) + g_cycle_remainder;
    uint32_t new_cycles = (uint32_t)(scaled_cycles / 1000U);
    g_cycle_remainder = (uint32_t)(scaled_cycles % 1000U);
    g_last_task_ms = now_ms;

    if (new_cycles > (kMaxCycleCredit - g_cycle_credit)) {
        g_cycle_credit = kMaxCycleCredit;
    } else {
        g_cycle_credit += new_cycles;
    }

    uint32_t cycles = g_cycle_credit;
    if (cycles > kMaxCyclesPerTask) {
        cycles = kMaxCyclesPerTask;
    }
    g_cycle_credit -= cycles;

    RunEmulatorCycles(cycles);

    MaybeFlushScreen(now_ms);
    DebugMaybePrintStatus(now_ms);
}

extern "C" uint8_t FX991CNX_IsPoweredOff(void) {
    if (!g_started || g_chipset == nullptr) {
        return 0U;
    }

    if (g_chipset->run_mode != casioemu::Chipset::RM_STOP) {
        return 0U;
    }

    return g_chipset->InterruptEnabledBySFR(5U) ? 0U : 1U;
}
