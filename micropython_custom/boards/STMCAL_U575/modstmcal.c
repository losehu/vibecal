#include <stdio.h>
#include <string.h>

#include "py/runtime.h"
#include "py/objstr.h"
#include "py/mphal.h"
#include "py/nlr.h"
#include "py/stream.h"
#include "extmod/vfs.h"
#include "pin.h"
#include "uart.h"
#include "extmod/font_petme128_8x8.h"
#include "stm32u5xx_hal.h"

#define STMCAL_KEY_ROWS 7
#define STMCAL_KEY_COLS 7
#define STMCAL_KEY_SHIFT_ROW 5
#define STMCAL_KEY_SHIFT_COL 5
#define STMCAL_KEY_ALPHA_ROW 5
#define STMCAL_KEY_ALPHA_COL 6
#define STMCAL_KEY_MENU_ROW 6
#define STMCAL_KEY_MENU_COL 2
#define STMCAL_LCD_WIDTH 192
#define STMCAL_LCD_PAGES 8
#define STMCAL_LCD_FRAME_BYTES (STMCAL_LCD_WIDTH * STMCAL_LCD_PAGES)
#define STMCAL_CONSOLE_COLS 24
#define STMCAL_CONSOLE_ROWS 8
#define STMCAL_CONSOLE_CHAR_W 8
#define STMCAL_CONSOLE_CHAR_H 8
#define STMCAL_KEY_DEBOUNCE_MS 5
#define STMCAL_KEY_IDLE_POLL_MS 8
#define STMCAL_LCD_DATA_GPIOB_MASK (GPIO_PIN_4 | GPIO_PIN_5 | GPIO_PIN_6 | GPIO_PIN_7 | GPIO_PIN_8 | GPIO_PIN_10)
#define STMCAL_LCD_DATA_GPIOC_MASK (GPIO_PIN_12 | GPIO_PIN_13)
#define STMCAL_LCD_RS_PIN GPIO_PIN_13
#define STMCAL_LCD_WR_PIN GPIO_PIN_3
#define STMCAL_SCRIPT_UPLOAD_BAUDRATE 460800
#define STMCAL_SCRIPT_UPLOAD_MAX_SIZE (128 * 1024)
#define STMCAL_SCRIPT_UPLOAD_MAGIC "STMPYUP1"
#define STMCAL_SCRIPT_UPLOAD_MAGIC_LEN 8
#define STMCAL_SCRIPT_UPLOAD_WAIT_MS 120000

static const GPIO_TypeDef *const stmc_key_row_ports[STMCAL_KEY_ROWS] = {
    GPIOA, GPIOA, GPIOA, GPIOC, GPIOC, GPIOC, GPIOC,
};
static const uint16_t stmc_key_row_pins[STMCAL_KEY_ROWS] = {
    GPIO_PIN_9, GPIO_PIN_8, GPIO_PIN_5, GPIO_PIN_2, GPIO_PIN_6, GPIO_PIN_7, GPIO_PIN_8,
};
static const GPIO_TypeDef *const stmc_key_col_ports[STMCAL_KEY_COLS] = {
    GPIOC, GPIOC, GPIOC, GPIOB, GPIOB, GPIOC, GPIOC,
};
static const uint16_t stmc_key_col_pins[STMCAL_KEY_COLS] = {
    GPIO_PIN_9, GPIO_PIN_0, GPIO_PIN_1, GPIO_PIN_2, GPIO_PIN_3, GPIO_PIN_14, GPIO_PIN_15,
};

static uint8_t stmc_lcd_frame[STMCAL_LCD_FRAME_BYTES];
static char stmc_console[STMCAL_CONSOLE_ROWS][STMCAL_CONSOLE_COLS];
static uint32_t stmc_lcd_bus_lut_b[256];
static uint32_t stmc_lcd_bus_lut_c[256];
static uint16_t stmc_lcd_delay_cycles = 96;
static uint8_t stmc_lcd_ready;
uint8_t stmc_shift_active;
uint8_t stmc_alpha_active;
static uint8_t stmc_console_x;
static uint8_t stmc_console_y;
static uint8_t stmc_esc_state;  // 0=none, 1=saw ESC, 2=saw '[', 3=accumulating digits
static uint16_t stmc_esc_param; // parameter for ESC[nX
static volatile uint8_t stmc_ac_cancel_requested;
static uint8_t stmc_ac_press_latched = 1;

static inline void stmc_lcd_rs(uint8_t is_data) {
    GPIOB->BSRR = is_data ? STMCAL_LCD_RS_PIN : ((uint32_t)STMCAL_LCD_RS_PIN << 16);
}

static inline void stmc_lcd_wr(uint8_t high) {
    GPIOC->BSRR = high ? STMCAL_LCD_WR_PIN : ((uint32_t)STMCAL_LCD_WR_PIN << 16);
}

static void stmc_lcd_delay(void);
static void stmc_keypad_scan(uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS]);

static void stmc_request_ac_interrupt(void) {
    stmc_ac_press_latched = 1;
    stmc_ac_cancel_requested = 1;
    mp_sched_keyboard_interrupt();
}

static int stmc_ac_pressed_edge(void) {
    uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];
    stmc_keypad_scan(state);

    if (state[4][3] && !state[5][5]) {
        if (stmc_ac_press_latched == 0) {
            stmc_ac_press_latched = 1;
            return 1;
        }
    } else {
        stmc_ac_press_latched = 0;
    }

    return 0;
}

static int stmc_ac_pressed_level(void) {
    uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];
    stmc_keypad_scan(state);
    return state[4][3] && !state[5][5];
}

static void stmc_ac_cancel_clear(void) {
    stmc_ac_cancel_requested = 0;
    stmc_ac_press_latched = stmc_ac_pressed_level() ? 1 : 0;
}

static void stmc_upload_cancel_arm_after_key_release(void) {
    uint32_t start = HAL_GetTick();
    stmc_ac_cancel_requested = 0;

    while (HAL_GetTick() - start < 1500) {
        uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];
        stmc_keypad_scan(state);
        if (!state[STMCAL_KEY_MENU_ROW][STMCAL_KEY_MENU_COL] && !state[4][3]) {
            break;
        }
        HAL_Delay(20);
    }

    stmc_ac_cancel_clear();
}

static int stmc_upload_cancel_requested(void) {
    static uint32_t last_scan_ms;

    if (stmc_ac_cancel_requested != 0) {
        stmc_ac_cancel_requested = 0;
        return 1;
    }

    uint32_t now = HAL_GetTick();
    if (now - last_scan_ms < 20) {
        return 0;
    }
    last_scan_ms = now;

    if (stmc_ac_pressed_level()) {
        stmc_ac_press_latched = 1;
        return 1;
    }

    return 0;
}

static void stmc_ble_power_off(void) {
    mp_hal_pin_config(pyb_pin_BLE_POWER, MP_HAL_PIN_MODE_ANALOG, MP_HAL_PIN_PULL_NONE, 0);
}

// Polled from the VM/event hooks. Long C loops call stmc_ac_interrupt_requested().
void stmc_poll_ac_interrupt(void) {
    static uint32_t last_scan_ms;
    uint32_t now = HAL_GetTick();
    if (now - last_scan_ms < 20) {
        return;
    }
    last_scan_ms = now;

    if (stmc_ac_pressed_edge()) {
        stmc_request_ac_interrupt();
    }
}

int stmc_ac_interrupt_requested(void) {
    static uint32_t tick;

    if (stmc_ac_cancel_requested != 0) {
        stmc_ac_cancel_requested = 0;
        return 1;
    }

    if (++tick < 128) {
        return 0;
    }
    tick = 0;

    return stmc_ac_pressed_edge();
}

static bool stmc_delay_cancelable(uint32_t delay_ms) {
    uint32_t start = HAL_GetTick();
    while (HAL_GetTick() - start < delay_ms) {
        if (stmc_upload_cancel_requested()) {
            return false;
        }
        HAL_Delay(20);
    }
    return true;
}

static uint32_t stmc_lcd_bus_bsrr_b(uint8_t value) {
    uint32_t mapped = 0;
    mapped |= (value & 0x04) ? GPIO_PIN_4 : 0;
    mapped |= (value & 0x08) ? GPIO_PIN_5 : 0;
    mapped |= (value & 0x10) ? GPIO_PIN_6 : 0;
    mapped |= (value & 0x20) ? GPIO_PIN_7 : 0;
    mapped |= (value & 0x40) ? GPIO_PIN_8 : 0;
    mapped |= (value & 0x80) ? GPIO_PIN_10 : 0;
    return (STMCAL_LCD_DATA_GPIOB_MASK << 16) | mapped;
}

static uint32_t stmc_lcd_bus_bsrr_c(uint8_t value) {
    uint32_t mapped = 0;
    mapped |= (value & 0x01) ? GPIO_PIN_12 : 0;
    mapped |= (value & 0x02) ? GPIO_PIN_13 : 0;
    return (STMCAL_LCD_DATA_GPIOC_MASK << 16) | mapped;
}

static void stmc_lcd_init_bus_lut(void) {
    for (size_t i = 0; i < 256; ++i) {
        stmc_lcd_bus_lut_b[i] = stmc_lcd_bus_bsrr_b(i);
        stmc_lcd_bus_lut_c[i] = stmc_lcd_bus_bsrr_c(i);
    }
}

static inline void stmc_lcd_write_bus(uint8_t value) {
    GPIOB->BSRR = stmc_lcd_bus_lut_b[value];
    GPIOC->BSRR = stmc_lcd_bus_lut_c[value];
}

static void stmc_lcd_bus_output(void) {
    GPIO_InitTypeDef gpio = {0};
    mp_hal_gpio_clock_enable(GPIOB);
    mp_hal_gpio_clock_enable(GPIOC);
    gpio.Pin = STMCAL_LCD_DATA_GPIOB_MASK;
    gpio.Mode = GPIO_MODE_OUTPUT_PP;
    gpio.Pull = GPIO_NOPULL;
    gpio.Speed = GPIO_SPEED_FREQ_HIGH;
    HAL_GPIO_Init(GPIOB, &gpio);
    gpio.Pin = STMCAL_LCD_DATA_GPIOC_MASK;
    HAL_GPIO_Init(GPIOC, &gpio);
}

static inline void stmc_lcd_write_data_byte_fast(uint8_t data) {
    GPIOB->BSRR = stmc_lcd_bus_lut_b[data];
    GPIOC->BSRR = stmc_lcd_bus_lut_c[data];
    stmc_lcd_delay();
    GPIOC->BSRR = (uint32_t)STMCAL_LCD_WR_PIN << 16;
    stmc_lcd_delay();
    GPIOC->BSRR = STMCAL_LCD_WR_PIN;
    stmc_lcd_delay();
}

static void stmc_lcd_write_frame_page_fast(const uint8_t *data) {
    GPIOB->BSRR = STMCAL_LCD_RS_PIN;
    for (size_t i = 0; i < STMCAL_LCD_WIDTH; ++i) {
        stmc_lcd_write_data_byte_fast(data[i]);
    }
}

static void stmc_lcd_control_output(void) {
    mp_hal_pin_config(pyb_pin_LCD_WR, MP_HAL_PIN_MODE_OUTPUT, MP_HAL_PIN_PULL_NONE, 0);
    mp_hal_pin_config(pyb_pin_LCD_RS, MP_HAL_PIN_MODE_OUTPUT, MP_HAL_PIN_PULL_NONE, 0);
    mp_hal_pin_config(pyb_pin_LCD_CS, MP_HAL_PIN_MODE_OUTPUT, MP_HAL_PIN_PULL_NONE, 0);
    mp_hal_pin_config(pyb_pin_LCD_RST, MP_HAL_PIN_MODE_OUTPUT, MP_HAL_PIN_PULL_NONE, 0);
    mp_hal_pin_write(pyb_pin_LCD_WR, 1);
    mp_hal_pin_write(pyb_pin_LCD_CS, 1);
    mp_hal_pin_write(pyb_pin_LCD_RS, 0);
}

static void stmc_lcd_delay(void) {
    for (volatile uint32_t i = 0; i < stmc_lcd_delay_cycles; ++i) {
    }
}

static void stmc_lcd_write_byte(uint8_t data, uint8_t is_data) {
    stmc_lcd_rs(is_data);
    stmc_lcd_write_bus(data);
    stmc_lcd_delay();
    stmc_lcd_wr(0);
    stmc_lcd_delay();
    stmc_lcd_wr(1);
    stmc_lcd_delay();
}

static void stmc_lcd_write_data_byte(uint8_t data) {
    stmc_lcd_write_bus(data);
    stmc_lcd_delay();
    stmc_lcd_wr(0);
    stmc_lcd_delay();
    stmc_lcd_wr(1);
    stmc_lcd_delay();
}

static void stmc_lcd_write_many(const uint8_t *data, size_t len, uint8_t is_data) {
    stmc_lcd_rs(is_data);
    for (size_t i = 0; i < len; ++i) {
        stmc_lcd_write_data_byte(data[i]);
    }
}

static void stmc_lcd_write_fill(uint8_t value, size_t len) {
    stmc_lcd_rs(1);
    for (size_t i = 0; i < len; ++i) {
        stmc_lcd_write_data_byte(value);
    }
}

static void stmc_lcd_clear_frame(void) {
    memset(stmc_lcd_frame, 0, sizeof(stmc_lcd_frame));
}

static inline void stmc_lcd_set_pixel(mp_int_t x, mp_int_t y, uint8_t color) {
    if ((uint32_t)x >= STMCAL_LCD_WIDTH || (uint32_t)y >= STMCAL_LCD_PAGES * 8) {
        return;
    }
    uint8_t mask = 1u << (y & 7);
    uint8_t *p = &stmc_lcd_frame[(y >> 3) * STMCAL_LCD_WIDTH + x];
    if (color) {
        *p |= mask;
    } else {
        *p &= (uint8_t)~mask;
    }
}

static void stmc_lcd_draw_line(mp_int_t x0, mp_int_t y0, mp_int_t x1, mp_int_t y1, uint8_t color) {
    mp_int_t dx = x1 > x0 ? x1 - x0 : x0 - x1;
    mp_int_t sx = x0 < x1 ? 1 : -1;
    mp_int_t dy = y1 > y0 ? y0 - y1 : y1 - y0;
    mp_int_t sy = y0 < y1 ? 1 : -1;
    mp_int_t err = dx + dy;

    for (;;) {
        stmc_lcd_set_pixel(x0, y0, color);
        if (x0 == x1 && y0 == y1) {
            break;
        }
        mp_int_t e2 = err * 2;
        if (e2 >= dy) {
            err += dy;
            x0 += sx;
        }
        if (e2 <= dx) {
            err += dx;
            y0 += sy;
        }
    }
}

static void stmc_lcd_draw_rect(mp_int_t x, mp_int_t y, mp_int_t w, mp_int_t h, uint8_t color) {
    if (w <= 0 || h <= 0) {
        return;
    }
    mp_int_t x_end = x + w;
    mp_int_t y_end = y + h;
    if (x < 0) {
        x = 0;
    }
    if (y < 0) {
        y = 0;
    }
    if (x_end > STMCAL_LCD_WIDTH) {
        x_end = STMCAL_LCD_WIDTH;
    }
    if (y_end > STMCAL_LCD_PAGES * 8) {
        y_end = STMCAL_LCD_PAGES * 8;
    }
    if (x >= x_end || y >= y_end) {
        return;
    }
    for (mp_int_t yy = y; yy < y_end; ++yy) {
        uint8_t mask = 1u << (yy & 7);
        uint8_t *p = &stmc_lcd_frame[(yy >> 3) * STMCAL_LCD_WIDTH + x];
        for (mp_int_t xx = x; xx < x_end; ++xx, ++p) {
            if (color) {
                *p |= mask;
            } else {
                *p &= (uint8_t)~mask;
            }
        }
    }
}

static void stmc_lcd_draw_text(const char *data, size_t len, mp_int_t x, mp_int_t y, uint8_t color) {
    for (size_t i = 0; i < len; ++i) {
        unsigned char ch = (unsigned char)data[i];
        if (ch < 32 || ch > 126) {
            ch = '?';
        }
        const uint8_t *glyph = &font_petme128_8x8[(ch - 32) * 8];
        for (mp_int_t gx = 0; gx < 8; ++gx) {
            uint8_t bits = glyph[gx];
            for (mp_int_t gy = 0; gy < 8; ++gy) {
                if (bits & (1u << gy)) {
                    stmc_lcd_set_pixel(x + gx, y + gy, color);
                }
            }
        }
        x += 8;
    }
}

static void stmc_lcd_init(void) {
    static const uint8_t sequence01_pre[] = {0x88, 0x88, 0x88, 0x88, 0x93, 0xE3, 0xF8, 0x00};
    static const uint8_t sequence12[] = {0x27, 0x81, 0x25, 0x84, 0x3F, 0x83, 0x10, 0x00, 0x32, 0xA0, 0xC8, 0xA4, 0xAF};
    static const uint8_t page_addr[] = {0xB0, 0x10, 0x00};

    if (stmc_lcd_ready) {
        return;
    }

    stmc_lcd_init_bus_lut();
    stmc_lcd_bus_output();
    stmc_lcd_control_output();
    stmc_lcd_write_bus(0x00);
    mp_hal_pin_write(pyb_pin_LCD_WR, 0);
    mp_hal_pin_write(pyb_pin_LCD_RS, 0);
    mp_hal_pin_write(pyb_pin_LCD_RST, 0);
    mp_hal_pin_write(pyb_pin_LCD_CS, 0);
    HAL_Delay(20);
    stmc_lcd_write_bus(0xff);
    mp_hal_pin_write(pyb_pin_LCD_WR, 1);
    mp_hal_pin_write(pyb_pin_LCD_RS, 1);
    mp_hal_pin_write(pyb_pin_LCD_RST, 1);
    mp_hal_pin_write(pyb_pin_LCD_CS, 1);
    HAL_Delay(13);
    mp_hal_pin_write(pyb_pin_LCD_RST, 0);
    HAL_Delay(63);
    mp_hal_pin_write(pyb_pin_LCD_RST, 1);
    HAL_Delay(13);

    mp_hal_pin_write(pyb_pin_LCD_CS, 0);
    stmc_lcd_write_many(sequence01_pre, sizeof(sequence01_pre), 0);
    stmc_lcd_write_byte(0x2c, 0);
    HAL_Delay(50);
    stmc_lcd_write_byte(0x2e, 0);
    HAL_Delay(50);
    stmc_lcd_write_byte(0x2f, 0);
    HAL_Delay(465);
    stmc_lcd_write_many(sequence12, sizeof(sequence12), 0);
    HAL_Delay(13);
    stmc_lcd_write_many(page_addr, sizeof(page_addr), 0);
    stmc_lcd_write_fill(0x00, STMCAL_LCD_FRAME_BYTES);
    mp_hal_pin_write(pyb_pin_LCD_CS, 1);

    stmc_lcd_clear_frame();
    for (size_t y = 0; y < STMCAL_CONSOLE_ROWS; ++y) {
        for (size_t x = 0; x < STMCAL_CONSOLE_COLS; ++x) {
            stmc_console[y][x] = ' ';
        }
    }
    stmc_lcd_ready = 1;
}

static void stmc_lcd_flush(void) {
    uint8_t page_cmd[3];
    const uint8_t *frame = stmc_lcd_frame;

    stmc_lcd_init();
    stmc_lcd_bus_output();
    stmc_lcd_control_output();
    mp_hal_pin_write(pyb_pin_LCD_CS, 0);
    stmc_lcd_write_byte(0xe3, 0);
    for (uint8_t page = 0; page < STMCAL_LCD_PAGES; ++page) {
        page_cmd[0] = 0xb0 + page;
        page_cmd[1] = 0x10;
        page_cmd[2] = 0x00;
        stmc_lcd_write_many(page_cmd, sizeof(page_cmd), 0);
        stmc_lcd_write_frame_page_fast(frame);
        frame += STMCAL_LCD_WIDTH;
    }
    stmc_lcd_write_byte(0xe3, 0);
    mp_hal_pin_write(pyb_pin_LCD_CS, 1);
}

static void stmc_console_draw(void) {
    stmc_lcd_clear_frame();

    // Draw text rows: page 0 bit 0 = icon row, bits 1-7 = text row 0
    for (size_t row = 0; row < STMCAL_CONSOLE_ROWS; ++row) {
        for (size_t col = 0; col < STMCAL_CONSOLE_COLS; ++col) {
            char ch = stmc_console[row][col];
            if (ch < 32 || ch > 126) {
                ch = '?';
            }
            const uint8_t *glyph = &font_petme128_8x8[(ch - 32) * 8];
            for (size_t gx = 0; gx < 8; ++gx) {
                uint8_t bits = glyph[gx];
                size_t x = col * STMCAL_CONSOLE_CHAR_W + gx;
                size_t page = row;
                // Page 0 shares bit 0 with icon row, shift text to bits 1-7
                if (page == 0) {
                    bits = (uint8_t)((uint16_t)bits << 1);
                }
                stmc_lcd_frame[page * STMCAL_LCD_WIDTH + x] = bits;
            }
        }
    }

    // Draw icon row (y=0 = page 0 bit 0) for S/A indicator
    // ICON_LUT byte indices from the cnblogs article: [7,15,23,31,47,55,63,71,79,87,95,103,111,127,135,143,151,159,175,183]
    // Each byte controls one icon position on the status row (page 0, bit 0)
    // S icon at byte offset 7  -> lcd_frame[7] bit 0 (0x01)
    // A icon at byte offset 15 -> lcd_frame[15] bit 0 (0x01)
    if (stmc_alpha_active) {
        stmc_lcd_frame[15] |= 0x01;  // A icon
    } else if (stmc_shift_active) {
        stmc_lcd_frame[7] |= 0x01;   // S icon only
    }

    if (stmc_console_x < STMCAL_CONSOLE_COLS && stmc_console_y < STMCAL_CONSOLE_ROWS) {
        size_t x = stmc_console_x * STMCAL_CONSOLE_CHAR_W;
        size_t page = stmc_console_y;
        for (size_t gx = 0; gx < 8; ++gx) {
            uint8_t bits = 0x80;
            if (page == 0) {
                bits = 0x40;
            }
            stmc_lcd_frame[page * STMCAL_LCD_WIDTH + x + gx] ^= bits;
        }
    }

    stmc_lcd_flush();
}

static void stmc_console_scroll(void) {
    for (size_t row = 1; row < STMCAL_CONSOLE_ROWS; ++row) {
        for (size_t col = 0; col < STMCAL_CONSOLE_COLS; ++col) {
            stmc_console[row - 1][col] = stmc_console[row][col];
        }
    }
    for (size_t col = 0; col < STMCAL_CONSOLE_COLS; ++col) {
        stmc_console[STMCAL_CONSOLE_ROWS - 1][col] = ' ';
    }
    stmc_console_y = STMCAL_CONSOLE_ROWS - 1;
}

static void stmc_console_newline(void) {
    stmc_console_x = 0;
    if (++stmc_console_y >= STMCAL_CONSOLE_ROWS) {
        stmc_console_scroll();
    }
}

static void stmc_console_backspace(void) {
    if (stmc_console_x > 0) {
        --stmc_console_x;
    } else if (stmc_console_y > 0) {
        --stmc_console_y;
        stmc_console_x = STMCAL_CONSOLE_COLS - 1;
    }
}

static void stmc_console_putc(char ch) {
    if (ch == '\x1b') {
        stmc_esc_state = 1;
        stmc_esc_param = 0;
        return;
    }

    if (stmc_esc_state == 1) {
        if (ch == '[') {
            stmc_esc_state = 2;
        } else {
            stmc_esc_state = 0;
        }
        return;
    }

    if (stmc_esc_state == 2) {
        if (ch >= '0' && ch <= '9') {
            stmc_esc_param = stmc_esc_param * 10 + (uint16_t)(ch - '0');
            stmc_esc_state = 3;
            return;
        }
        // ESC[ without digit, e.g. ESC[K
        stmc_esc_state = 0;
        if (ch == 'K') {
            // Erase from cursor to end of line
            for (size_t x = stmc_console_x; x < STMCAL_CONSOLE_COLS; ++x) {
                stmc_console[stmc_console_y][x] = ' ';
            }
            return;
        }
        if (ch == 'D') {
            // Cursor left (default 1)
            if (stmc_console_x > 0) {
                stmc_console_x--;
            }
            return;
        }
        if (ch == 'C') {
            // Cursor right (default 1)
            if (stmc_console_x + 1 < STMCAL_CONSOLE_COLS) {
                stmc_console_x++;
            }
            return;
        }
        return;
    }

    if (stmc_esc_state == 3) {
        if (ch >= '0' && ch <= '9') {
            stmc_esc_param = stmc_esc_param * 10 + (uint16_t)(ch - '0');
            return;
        }
        // Final char of ESC[nX sequence
        stmc_esc_state = 0;
        if (ch == 'D') {
            // Cursor left by n
            uint16_t n = stmc_esc_param;
            if (n > stmc_console_x) {
                n = stmc_console_x;
            }
            stmc_console_x -= (uint8_t)n;
            return;
        }
        if (ch == 'C') {
            // Cursor right by n
            uint16_t n = stmc_esc_param;
            if (stmc_console_x + n >= STMCAL_CONSOLE_COLS) {
                n = STMCAL_CONSOLE_COLS - 1 - stmc_console_x;
            }
            stmc_console_x += (uint8_t)n;
            return;
        }
        return;
    }

    if (ch == '\r') {
        return;
    } else if (ch == '\r') {
        return;
    } else if (ch == '\n') {
        stmc_console_newline();
    } else if (ch == '\b' || ch == 0x7f) {
        stmc_console_backspace();
    } else if (ch >= 32 && ch <= 126) {
        stmc_console[stmc_console_y][stmc_console_x++] = ch;
        if (stmc_console_x >= STMCAL_CONSOLE_COLS) {
            stmc_console_newline();
        }
    }
}

static void stmc_keypad_rows_input(void) {
    GPIO_InitTypeDef gpio = {0};
    gpio.Mode = GPIO_MODE_INPUT;
    gpio.Pull = GPIO_PULLUP;
    gpio.Speed = GPIO_SPEED_FREQ_LOW;
    for (size_t row = 0; row < STMCAL_KEY_ROWS; ++row) {
        gpio.Pin = stmc_key_row_pins[row];
        HAL_GPIO_Init((GPIO_TypeDef *)stmc_key_row_ports[row], &gpio);
    }
}

static void stmc_keypad_cols_input(void) {
    GPIO_InitTypeDef gpio = {0};
    gpio.Mode = GPIO_MODE_INPUT;
    gpio.Pull = GPIO_PULLUP;
    gpio.Speed = GPIO_SPEED_FREQ_LOW;
    for (size_t col = 0; col < STMCAL_KEY_COLS; ++col) {
        gpio.Pin = stmc_key_col_pins[col];
        HAL_GPIO_Init((GPIO_TypeDef *)stmc_key_col_ports[col], &gpio);
    }
}


static void stmc_keypad_init(void) {
    __HAL_RCC_GPIOA_CLK_ENABLE();
    __HAL_RCC_GPIOB_CLK_ENABLE();
    __HAL_RCC_GPIOC_CLK_ENABLE();
    stmc_keypad_cols_input();
    stmc_keypad_rows_input();
    mp_hal_pin_config(pyb_pin_KEY_ON, MP_HAL_PIN_MODE_INPUT, MP_HAL_PIN_PULL_UP, 0);
}

static void stmc_keypad_scan(uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS]) {
    stmc_keypad_init();

    for (size_t row = 0; row < STMCAL_KEY_ROWS; ++row) {
        stmc_keypad_rows_input();
        GPIO_InitTypeDef gpio = {0};
        HAL_GPIO_WritePin((GPIO_TypeDef *)stmc_key_row_ports[row], stmc_key_row_pins[row], GPIO_PIN_RESET);
        gpio.Pin = stmc_key_row_pins[row];
        gpio.Mode = GPIO_MODE_OUTPUT_PP;
        gpio.Pull = GPIO_NOPULL;
        gpio.Speed = GPIO_SPEED_FREQ_LOW;
        HAL_GPIO_Init((GPIO_TypeDef *)stmc_key_row_ports[row], &gpio);

        for (volatile uint32_t settle = 0; settle < 200; ++settle) {
        }

        for (size_t col = 0; col < STMCAL_KEY_COLS; ++col) {
            state[row][col] = (HAL_GPIO_ReadPin((GPIO_TypeDef *)stmc_key_col_ports[col], stmc_key_col_pins[col]) == GPIO_PIN_RESET) ? 1 : 0;
        }
    }

    stmc_keypad_rows_input();
}

static mp_obj_t stmc_scan(void) {
    uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];
    mp_obj_t rows[STMCAL_KEY_ROWS];
    stmc_keypad_scan(state);

    for (size_t row = 0; row < STMCAL_KEY_ROWS; ++row) {
        mp_obj_t cols[STMCAL_KEY_COLS];
        for (size_t col = 0; col < STMCAL_KEY_COLS; ++col) {
            cols[col] = mp_obj_new_bool(state[row][col]);
        }
        rows[row] = mp_obj_new_tuple(STMCAL_KEY_COLS, cols);
    }

    return mp_obj_new_tuple(STMCAL_KEY_ROWS, rows);
}
static MP_DEFINE_CONST_FUN_OBJ_0(stmc_scan_obj, stmc_scan);

static mp_obj_t stmc_pressed(mp_obj_t row_in, mp_obj_t col_in) {
    mp_int_t row = mp_obj_get_int(row_in);
    mp_int_t col = mp_obj_get_int(col_in);
    uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];

    if (row < 0 || row >= STMCAL_KEY_ROWS || col < 0 || col >= STMCAL_KEY_COLS) {
        mp_raise_ValueError(MP_ERROR_TEXT("key index out of range"));
    }

    stmc_keypad_scan(state);
    return mp_obj_new_bool(state[row][col]);
}
static MP_DEFINE_CONST_FUN_OBJ_2(stmc_pressed_obj, stmc_pressed);

static mp_obj_t stmc_on(void) {
    stmc_keypad_init();
    return mp_obj_new_bool(mp_hal_pin_read(pyb_pin_KEY_ON) == 0);
}
static MP_DEFINE_CONST_FUN_OBJ_0(stmc_on_obj, stmc_on);

static uint32_t stmc_crc32_update(uint32_t crc, const uint8_t *data, size_t len) {
    crc = ~crc;
    for (size_t i = 0; i < len; ++i) {
        crc ^= data[i];
        for (uint8_t bit = 0; bit < 8; ++bit) {
            crc = (crc >> 1) ^ (0xedb88320U & (uint32_t)-(int32_t)(crc & 1));
        }
    }
    return ~crc;
}

static uint32_t stmc_get_le32(const uint8_t *buf) {
    return (uint32_t)buf[0] | ((uint32_t)buf[1] << 8) | ((uint32_t)buf[2] << 16) | ((uint32_t)buf[3] << 24);
}

static void stmc_upload_uart_write(UART_HandleTypeDef *uart, const char *str) {
    HAL_UART_Transmit(uart, (uint8_t *)str, strlen(str), HAL_MAX_DELAY);
}

static bool stmc_ble_power_cycle(void) {
    mp_hal_pin_config(pyb_pin_BLE_POWER, MP_HAL_PIN_MODE_OUTPUT, MP_HAL_PIN_PULL_NONE, 0);
    mp_hal_pin_config_speed(pyb_pin_BLE_POWER, MP_HAL_PIN_SPEED_HIGH);
    mp_hal_pin_write(pyb_pin_BLE_POWER, 0);
    if (!stmc_delay_cancelable(300)) {
        return false;
    }
    mp_hal_pin_write(pyb_pin_BLE_POWER, 1);
    return stmc_delay_cancelable(1200);
}

static void stmc_upload_cancel(UART_HandleTypeDef *uart) {
    if (uart != NULL && uart->Instance != NULL) {
        stmc_upload_uart_write(uart, "ERR cancelled\n");
        HAL_UART_DeInit(uart);
    }
    stmc_ble_power_off();
    mp_hal_stdout_tx_strn("upload cancelled\nBLE off\n", 25);
}

static int stmc_upload_uart_poll_byte(UART_HandleTypeDef *uart) {
    if (__HAL_UART_GET_FLAG(uart, UART_FLAG_ORE)) {
        __HAL_UART_CLEAR_OREFLAG(uart);
    }
    if (__HAL_UART_GET_FLAG(uart, UART_FLAG_FE)) {
        __HAL_UART_CLEAR_FEFLAG(uart);
    }
    if (__HAL_UART_GET_FLAG(uart, UART_FLAG_NE)) {
        __HAL_UART_CLEAR_NEFLAG(uart);
    }
    if (__HAL_UART_GET_FLAG(uart, UART_FLAG_RXNE)) {
        return (int)(uint8_t)(uart->Instance->RDR & 0xffU);
    }
    return -1;
}

static int stmc_upload_uart_read_byte_cancelable(UART_HandleTypeDef *uart, uint32_t timeout_ms, bool *cancelled) {
    uint32_t start = HAL_GetTick();
    *cancelled = false;

    while (HAL_GetTick() - start < timeout_ms) {
        if (stmc_upload_cancel_requested()) {
            *cancelled = true;
            return -1;
        }

        int ch = stmc_upload_uart_poll_byte(uart);
        if (ch >= 0) {
            return ch;
        }
        HAL_Delay(1);
    }

    return -1;
}

static void stmc_upload_uart_drain(UART_HandleTypeDef *uart) {
    while (stmc_upload_uart_poll_byte(uart) >= 0) {
    }
    __HAL_UART_CLEAR_OREFLAG(uart);
    __HAL_UART_CLEAR_FEFLAG(uart);
    __HAL_UART_CLEAR_NEFLAG(uart);
    __HAL_UART_CLEAR_PEFLAG(uart);
}

static bool stmc_upload_read_exact(UART_HandleTypeDef *uart, uint8_t *buf, size_t len, uint32_t timeout_ms, bool *cancelled) {
    for (size_t i = 0; i < len; ++i) {
        int ch = stmc_upload_uart_read_byte_cancelable(uart, timeout_ms, cancelled);
        if (ch < 0) {
            return false;
        }
        buf[i] = ch;
    }
    return true;
}

static bool stmc_upload_wait_magic(UART_HandleTypeDef *uart, uint32_t wait_ms, bool *cancelled) {
    static const char magic[] = STMCAL_SCRIPT_UPLOAD_MAGIC;
    uint32_t start = HAL_GetTick();
    uint32_t last_ready = start - 1000;
    size_t pos = 0;
    bool saw_rx = false;
    uint8_t debug_count = 0;
    *cancelled = false;

    while (HAL_GetTick() - start < wait_ms) {
        if (stmc_upload_cancel_requested()) {
            *cancelled = true;
            return false;
        }

        if (HAL_GetTick() - last_ready >= 1000) {
            stmc_upload_uart_write(uart, STMCAL_SCRIPT_UPLOAD_MAGIC " READY\n");
            last_ready = HAL_GetTick();
        }

        int ch = stmc_upload_uart_read_byte_cancelable(uart, 50, cancelled);
        if (*cancelled) {
            return false;
        }
        if (ch < 0) {
            continue;
        }
        if (!saw_rx) {
            mp_hal_stdout_tx_strn("UART RX...\n", 11);
            saw_rx = true;
        }
        if (debug_count < 8) {
            char msg[8];
            snprintf(msg, sizeof(msg), "%02X ", (unsigned int)(uint8_t)ch);
            mp_hal_stdout_tx_strn(msg, strlen(msg));
            if (++debug_count == 8) {
                mp_hal_stdout_tx_strn("\n", 1);
            }
        }

        if ((char)ch == magic[pos]) {
            if (++pos == STMCAL_SCRIPT_UPLOAD_MAGIC_LEN) {
                mp_hal_stdout_tx_strn("upload start...\n", 16);
                return true;
            }
        } else {
            pos = (char)ch == magic[0] ? 1 : 0;
        }
    }

    return false;
}

static bool stmc_upload_write_main_py(const uint8_t *data, size_t len) {
    nlr_buf_t nlr;
    if (nlr_push(&nlr) == 0) {
        mp_obj_t args[2] = {
            mp_obj_new_str("/flash/main.py", strlen("/flash/main.py")),
            mp_obj_new_str("wb", 2),
        };
        mp_obj_t file = mp_vfs_open(MP_ARRAY_SIZE(args), args, (mp_map_t *)&mp_const_empty_map);
        mp_stream_write(file, data, len, MP_STREAM_RW_WRITE);
        mp_stream_close(file);
        nlr_pop();
        return true;
    }

    return false;
}
static bool stmc_upload_uart_init(UART_HandleTypeDef *uart, uint32_t baudrate);

static void stmc_script_upload_mode(void) {
    UART_HandleTypeDef uart;
    char msg[48];
    uint8_t header[8];
    bool cancelled = false;

    mp_hal_stdout_tx_strn("\nMPY file upload\n", 17);
    stmc_upload_cancel_arm_after_key_release();
    mp_hal_stdout_tx_strn("BLE reset...\n", 13);
    if (!stmc_ble_power_cycle()) {
        stmc_upload_cancel(NULL);
        return;
    }
    mp_hal_stdout_tx_strn("UART3/BLE wait...\n", 18);

    snprintf(msg, sizeof(msg), "baud %lu\n", (unsigned long)STMCAL_SCRIPT_UPLOAD_BAUDRATE);
    mp_hal_stdout_tx_strn(msg, strlen(msg));
    if (!stmc_upload_uart_init(&uart, STMCAL_SCRIPT_UPLOAD_BAUDRATE)) {
        mp_hal_stdout_tx_strn("UART init failed\n", 17);
        stmc_ble_power_off();
        return;
    }
    snprintf(msg, sizeof(msg), "sys %lu\n", (unsigned long)HAL_RCC_GetSysClockFreq());
    mp_hal_stdout_tx_strn(msg, strlen(msg));
    snprintf(msg, sizeof(msg), "pclk1 %lu\n", (unsigned long)HAL_RCC_GetPCLK1Freq());
    mp_hal_stdout_tx_strn(msg, strlen(msg));
    snprintf(msg, sizeof(msg), "brr %04lX\n", (unsigned long)USART3->BRR);
    mp_hal_stdout_tx_strn(msg, strlen(msg));
    stmc_upload_uart_drain(&uart);

    bool matched = stmc_upload_wait_magic(&uart, STMCAL_SCRIPT_UPLOAD_WAIT_MS, &cancelled);

    if (!matched) {
        if (cancelled) {
            stmc_upload_cancel(&uart);
        } else {
            stmc_upload_uart_write(&uart, "ERR timeout\n");
            mp_hal_stdout_tx_strn("upload timeout\n", 15);
            HAL_UART_DeInit(&uart);
            stmc_ble_power_off();
        }
        return;
    }

    if (!stmc_upload_read_exact(&uart, header, sizeof(header), 5000, &cancelled)) {
        if (cancelled) {
            stmc_upload_cancel(&uart);
        } else {
            stmc_upload_uart_write(&uart, "ERR header\n");
            mp_hal_stdout_tx_strn("bad header\n", 11);
            HAL_UART_DeInit(&uart);
            stmc_ble_power_off();
        }
        return;
    }

    uint32_t size = stmc_get_le32(&header[0]);
    uint32_t expected_crc = stmc_get_le32(&header[4]);
    if (size == 0 || size > STMCAL_SCRIPT_UPLOAD_MAX_SIZE) {
        stmc_upload_uart_write(&uart, "ERR size\n");
        mp_hal_stdout_tx_strn("bad size\n", 9);
        HAL_UART_DeInit(&uart);
        stmc_ble_power_off();
        return;
    }

    uint8_t *data = m_new(uint8_t, size);
    if (!stmc_upload_read_exact(&uart, data, size, 15000, &cancelled)) {
        m_del(uint8_t, data, size);
        if (cancelled) {
            stmc_upload_cancel(&uart);
        } else {
            stmc_upload_uart_write(&uart, "ERR data\n");
            mp_hal_stdout_tx_strn("data timeout\n", 13);
            HAL_UART_DeInit(&uart);
            stmc_ble_power_off();
        }
        return;
    }

    uint32_t actual_crc = stmc_crc32_update(0, data, size);
    if (actual_crc != expected_crc) {
        m_del(uint8_t, data, size);
        stmc_upload_uart_write(&uart, "ERR crc\n");
        mp_hal_stdout_tx_strn("crc error\n", 10);
        HAL_UART_DeInit(&uart);
        stmc_ble_power_off();
        return;
    }

    if (!stmc_upload_write_main_py(data, size)) {
        m_del(uint8_t, data, size);
        stmc_upload_uart_write(&uart, "ERR write\n");
        mp_hal_stdout_tx_strn("write failed\n", 13);
        HAL_UART_DeInit(&uart);
        stmc_ble_power_off();
        return;
    }

    m_del(uint8_t, data, size);
    snprintf(msg, sizeof(msg), "OK %lu\n", (unsigned long)size);
    stmc_upload_uart_write(&uart, msg);
    mp_hal_stdout_tx_strn("main.py updated\n", 16);
    HAL_UART_DeInit(&uart);
    stmc_ble_power_off();
}



static int stmc_key_to_chr(size_t row, size_t col) {
    // Key matrix layout (row x col) matches the physical calculator:
    // row0: a/b  (-)   STO  7   4   1   0
    // row1: sqrt .,,,  ENG  8   5   2   .
    // row2: x^2  x^-1  (    9   6   3   x10^x
    // row3: x^n  sin   )    DEL *   +   Ans
    // row4: log  cos   S<=>D AC  /   -   =
    // row5: jifen DOWN  LEFT CALC OPTN SHIFT ALPHA
    // row6: UP   RIGHT MENU x   ln   tan  M+
    static const char normal[STMCAL_KEY_ROWS][STMCAL_KEY_COLS] = {
        {'a', 'b', 'c', '7', '4', '1', '0'},
        {'d', 'e', 'f', '8', '5', '2', '.'},
        {'g', 'h', 'i', '9', '6', '3', 'j'},
        {'k', 'l', 'm', '\b', '*', '+', 'n'},
        {'o', 'p', 'q', 3, '/', '-', '\r'},
        {'s', 0, 0, 't', 'u', 0, 0},
        {0, 0, ' ', 'v', 'w', 'x', 'y'},
    };
    static const char alpha[STMCAL_KEY_ROWS][STMCAL_KEY_COLS] = {
        {'A', 'B', 'C', '7', '4', '1', '0'},
        {'D', 'E', 'F', '8', '5', '2', '.'},
        {'G', 'H', 'I', '9', '6', '3', 'J'},
        {'K', 'L', 'M', '\b', '*', '+', 'N'},
        {'O', 'P', 'Q', 3, '/', '-', '\r'},
        {'S', 0, 0, 'T', 'U', 0, 0},
        {0, 0, ' ', 'V', 'W', 'X', 'Y'},
    };
    static const char shift[STMCAL_KEY_ROWS][STMCAL_KEY_COLS] = {
        {'!', '@', '#', '7', '4', '1', '0'},
        {'$', '%', '^', '8', '5', '2', '.'},
        {'&', '*', '(', '9', '6', '3', '_'},
        {'~', '`', ')', '\b', '*', '+', '{'},
        {'[', ']', '}', 3, '/', '-', '='},
        {'|', 0, 0, '\\', ':', 0, 0},
        {0, 0, ' ', '<', '>', ';', '\''},
    };

    if (row == STMCAL_KEY_SHIFT_ROW && col == STMCAL_KEY_SHIFT_COL) {
        // SHIFT toggles S indicator on/off, clears ALPHA if any
        if (stmc_shift_active) {
            stmc_shift_active = 0;
        } else {
            stmc_shift_active = 1;
            stmc_alpha_active = 0;
        }
        return 0;
    }
    if (row == 5 && col == 6) {
        // ALPHA toggles S+A indicators on/off, clears SHIFT if any
        if (stmc_alpha_active) {
            stmc_alpha_active = 0;
            stmc_shift_active = 0;
        } else {
            stmc_alpha_active = 1;
            stmc_shift_active = 0;
        }
        return 0;
    }

    const char (*map)[STMCAL_KEY_COLS] = normal;
    if (stmc_alpha_active) {
        map = alpha;
        stmc_alpha_active = 0;
    } else if (stmc_shift_active) {
        map = shift;
        stmc_shift_active = 0;
    }
    return map[row][col];
}

int mp_hal_stdin_rx_chr(void) {
    static uint8_t previous[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];
    static uint8_t on_previous;
    static uint8_t last_shift_alpha;

    for (;;) {
        uint8_t state[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];
        uint8_t confirm[STMCAL_KEY_ROWS][STMCAL_KEY_COLS];
        int pending_ch = 0;
        uint8_t pending_upload = 0;

        stmc_keypad_scan(state);
        HAL_Delay(STMCAL_KEY_DEBOUNCE_MS);
        stmc_keypad_scan(confirm);

        for (size_t row = 0; row < STMCAL_KEY_ROWS; ++row) {
            for (size_t col = 0; col < STMCAL_KEY_COLS; ++col) {
                state[row][col] &= confirm[row][col];
                if (state[row][col] && !previous[row][col]) {
                    if (row == STMCAL_KEY_MENU_ROW && col == STMCAL_KEY_MENU_COL) {
                        pending_upload = 1;
                    } else if (row == 6 && col == 0) {
                        pending_ch = 16; // UP arrow -> Ctrl+P
                    } else if (row == 5 && col == 1) {
                        pending_ch = 14; // DOWN arrow -> Ctrl+N
                    } else if (row == 6 && col == 1) {
                        pending_ch = 6;  // RIGHT arrow -> Ctrl+F
                    } else if (row == 5 && col == 2) {
                        pending_ch = 2;  // LEFT arrow -> Ctrl+B
                    } else if (row == 4 && col == 3) {
                        // AC pressed - check if SHIFT is held (power off)
                        if (stmc_shift_active) {
                            // SHIFT+AC: power off immediately
                            mp_hal_pin_config(pyb_pin_PWR_HOLD, MP_HAL_PIN_MODE_OUTPUT, MP_HAL_PIN_PULL_NONE, 0);
                            mp_hal_pin_write(pyb_pin_PWR_HOLD, 0);
                            for (;;) { __WFI(); }
                        } else {
                            int ch = stmc_key_to_chr(row, col);
                            if (pending_ch == 0 && ch != 0) {
                                pending_ch = ch;
                            }
                        }
                    } else {
                        int ch = stmc_key_to_chr(row, col);
                        if (pending_ch == 0 && ch != 0) {
                            pending_ch = ch;
                        }
                    }
                }
            }
        }

        // Refresh LCD if S/A indicator state changed
        uint8_t sa_state = (stmc_shift_active ? 1 : 0) | (stmc_alpha_active ? 2 : 0);
        if (sa_state != last_shift_alpha) {
            last_shift_alpha = sa_state;
            stmc_console_draw();
        }

        uint8_t on_pressed = mp_hal_pin_read(pyb_pin_KEY_ON) == 0;
        HAL_Delay(STMCAL_KEY_DEBOUNCE_MS);
        on_pressed &= mp_hal_pin_read(pyb_pin_KEY_ON) == 0;
        if (on_pressed && !on_previous && pending_ch == 0) {
            pending_ch = 4;
        }

        for (size_t row = 0; row < STMCAL_KEY_ROWS; ++row) {
            for (size_t col = 0; col < STMCAL_KEY_COLS; ++col) {
                previous[row][col] = state[row][col];
            }
        }
        on_previous = on_pressed;

        if (pending_ch != 0) {
            return pending_ch;
        }
        if (pending_upload != 0) {
            stmc_script_upload_mode();
        }

        HAL_Delay(STMCAL_KEY_IDLE_POLL_MS);
    }
}

mp_uint_t mp_hal_stdout_tx_strn(const char *str, size_t len) {
    stmc_lcd_init();
    for (size_t i = 0; i < len; ++i) {
        stmc_console_putc(str[i]);
    }
    stmc_console_draw();
    return len;
}

static mp_obj_t stmc_flush(void) {
    stmc_lcd_init();
    stmc_lcd_flush();
    return mp_const_none;
}
static MP_DEFINE_CONST_FUN_OBJ_0(stmc_flush_obj, stmc_flush);

static mp_obj_t stmc_fill(size_t n_args, const mp_obj_t *args) {
    uint8_t value = 0;
    if (n_args > 0 && mp_obj_is_true(args[0])) {
        value = 0xff;
    }
    memset(stmc_lcd_frame, value, sizeof(stmc_lcd_frame));
    return mp_const_none;
}
static MP_DEFINE_CONST_FUN_OBJ_VAR_BETWEEN(stmc_fill_obj, 0, 1, stmc_fill);

static mp_obj_t stmc_pixel(size_t n_args, const mp_obj_t *args) {
    mp_int_t x = mp_obj_get_int(args[0]);
    mp_int_t y = mp_obj_get_int(args[1]);
    uint8_t color = n_args < 3 || mp_obj_is_true(args[2]);
    stmc_lcd_set_pixel(x, y, color);
    return mp_const_none;
}
static MP_DEFINE_CONST_FUN_OBJ_VAR_BETWEEN(stmc_pixel_obj, 2, 3, stmc_pixel);

static mp_obj_t stmc_line(size_t n_args, const mp_obj_t *args) {
    mp_int_t x0 = mp_obj_get_int(args[0]);
    mp_int_t y0 = mp_obj_get_int(args[1]);
    mp_int_t x1 = mp_obj_get_int(args[2]);
    mp_int_t y1 = mp_obj_get_int(args[3]);
    uint8_t color = n_args < 5 || mp_obj_is_true(args[4]);
    stmc_lcd_draw_line(x0, y0, x1, y1, color);
    return mp_const_none;
}
static MP_DEFINE_CONST_FUN_OBJ_VAR_BETWEEN(stmc_line_obj, 4, 5, stmc_line);

static mp_obj_t stmc_rect(size_t n_args, const mp_obj_t *args) {
    mp_int_t x = mp_obj_get_int(args[0]);
    mp_int_t y = mp_obj_get_int(args[1]);
    mp_int_t w = mp_obj_get_int(args[2]);
    mp_int_t h = mp_obj_get_int(args[3]);
    uint8_t color = n_args < 5 || mp_obj_is_true(args[4]);
    stmc_lcd_draw_rect(x, y, w, h, color);
    return mp_const_none;
}
static MP_DEFINE_CONST_FUN_OBJ_VAR_BETWEEN(stmc_rect_obj, 4, 5, stmc_rect);

static mp_obj_t stmc_text(size_t n_args, const mp_obj_t *args) {
    size_t len;
    const char *data = mp_obj_str_get_data(args[0], &len);
    mp_int_t x = mp_obj_get_int(args[1]);
    mp_int_t y = mp_obj_get_int(args[2]);
    uint8_t color = n_args < 4 || mp_obj_is_true(args[3]);
    stmc_lcd_draw_text(data, len, x, y, color);
    return mp_const_none;
}
static MP_DEFINE_CONST_FUN_OBJ_VAR_BETWEEN(stmc_text_obj, 3, 4, stmc_text);

static mp_obj_t stmc_get_fb(void) {
    return mp_obj_new_bytearray_by_ref(sizeof(stmc_lcd_frame), stmc_lcd_frame);
}
static MP_DEFINE_CONST_FUN_OBJ_0(stmc_get_fb_obj, stmc_get_fb);

static mp_obj_t stmc_lcd_delay_obj(size_t n_args, const mp_obj_t *args) {
    if (n_args > 0) {
        mp_int_t cycles = mp_obj_get_int(args[0]);
        if (cycles < 0) {
            cycles = 0;
        } else if (cycles > UINT16_MAX) {
            cycles = UINT16_MAX;
        }
        stmc_lcd_delay_cycles = cycles;
    }
    return mp_obj_new_int(stmc_lcd_delay_cycles);
}
static MP_DEFINE_CONST_FUN_OBJ_VAR_BETWEEN(stmc_lcd_delay_obj_obj, 0, 1, stmc_lcd_delay_obj);

static mp_obj_t stmc_sysinfo(void) {
    mp_obj_t info = mp_obj_new_dict(0);
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_sysclk), mp_obj_new_int_from_uint(HAL_RCC_GetSysClockFreq()));
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_hclk), mp_obj_new_int_from_uint(HAL_RCC_GetHCLKFreq()));
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_pclk1), mp_obj_new_int_from_uint(HAL_RCC_GetPCLK1Freq()));
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_pclk2), mp_obj_new_int_from_uint(HAL_RCC_GetPCLK2Freq()));
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_flash_latency), mp_obj_new_int_from_uint(__HAL_FLASH_GET_LATENCY()));
    #if defined(ICACHE)
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_icache), mp_obj_new_bool((ICACHE->CR & ICACHE_CR_EN) != 0));
    #else
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_icache), mp_const_false);
    #endif
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_mpu), mp_obj_new_bool((MPU->CTRL & MPU_CTRL_ENABLE_Msk) != 0));
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_lcd_delay), mp_obj_new_int(stmc_lcd_delay_cycles));
    mp_obj_dict_store(info, MP_OBJ_NEW_QSTR(MP_QSTR_fb_addr), mp_obj_new_int_from_uint((uintptr_t)stmc_lcd_frame));
    return info;
}
static MP_DEFINE_CONST_FUN_OBJ_0(stmc_sysinfo_obj, stmc_sysinfo);

static const mp_rom_map_elem_t stmc_module_globals_table[] = {
    { MP_ROM_QSTR(MP_QSTR___name__), MP_ROM_QSTR(MP_QSTR_stmcal) },
    { MP_ROM_QSTR(MP_QSTR_scan), MP_ROM_PTR(&stmc_scan_obj) },
    { MP_ROM_QSTR(MP_QSTR_pressed), MP_ROM_PTR(&stmc_pressed_obj) },
    { MP_ROM_QSTR(MP_QSTR_on), MP_ROM_PTR(&stmc_on_obj) },
    { MP_ROM_QSTR(MP_QSTR_flush), MP_ROM_PTR(&stmc_flush_obj) },
    { MP_ROM_QSTR(MP_QSTR_fill), MP_ROM_PTR(&stmc_fill_obj) },
    { MP_ROM_QSTR(MP_QSTR_pixel), MP_ROM_PTR(&stmc_pixel_obj) },
    { MP_ROM_QSTR(MP_QSTR_line), MP_ROM_PTR(&stmc_line_obj) },
    { MP_ROM_QSTR(MP_QSTR_rect), MP_ROM_PTR(&stmc_rect_obj) },
    { MP_ROM_QSTR(MP_QSTR_text), MP_ROM_PTR(&stmc_text_obj) },
    { MP_ROM_QSTR(MP_QSTR_lcd_delay), MP_ROM_PTR(&stmc_lcd_delay_obj_obj) },
    { MP_ROM_QSTR(MP_QSTR_sysinfo), MP_ROM_PTR(&stmc_sysinfo_obj) },
    { MP_ROM_QSTR(MP_QSTR_ROWS), MP_ROM_INT(STMCAL_KEY_ROWS) },
    { MP_ROM_QSTR(MP_QSTR_COLS), MP_ROM_INT(STMCAL_KEY_COLS) },
    { MP_ROM_QSTR(MP_QSTR_WIDTH), MP_ROM_INT(STMCAL_LCD_WIDTH) },
    { MP_ROM_QSTR(MP_QSTR_HEIGHT), MP_ROM_INT(STMCAL_LCD_PAGES * 8) },
    { MP_ROM_QSTR(MP_QSTR_PAGES), MP_ROM_INT(STMCAL_LCD_PAGES) },
    { MP_ROM_QSTR(MP_QSTR_SHIFT_ROW), MP_ROM_INT(STMCAL_KEY_SHIFT_ROW) },
    { MP_ROM_QSTR(MP_QSTR_SHIFT_COL), MP_ROM_INT(STMCAL_KEY_SHIFT_COL) },
    { MP_ROM_QSTR(MP_QSTR_MENU_ROW), MP_ROM_INT(STMCAL_KEY_MENU_ROW) },
    { MP_ROM_QSTR(MP_QSTR_MENU_COL), MP_ROM_INT(STMCAL_KEY_MENU_COL) },
    { MP_ROM_QSTR(MP_QSTR_get_fb), MP_ROM_PTR(&stmc_get_fb_obj) },
};
static MP_DEFINE_CONST_DICT(stmc_module_globals, stmc_module_globals_table);

const mp_obj_module_t stmc_user_cmodule = {
    .base = { &mp_type_module },
    .globals = (mp_obj_dict_t *)&stmc_module_globals,
};

MP_REGISTER_MODULE(MP_QSTR_stmcal, stmc_user_cmodule);
static bool stmc_upload_uart_init(UART_HandleTypeDef *uart, uint32_t baudrate) {
    #if defined(RCC_PERIPHCLK_USART3) && defined(RCC_USART3CLKSOURCE_PCLK1)
    RCC_PeriphCLKInitTypeDef periph_clk = {0};
    periph_clk.PeriphClockSelection = RCC_PERIPHCLK_USART3;
    periph_clk.Usart3ClockSelection = RCC_USART3CLKSOURCE_PCLK1;
    if (HAL_RCCEx_PeriphCLKConfig(&periph_clk) != HAL_OK) {
        return false;
    }
    #endif

    __HAL_RCC_GPIOC_CLK_ENABLE();
    __HAL_RCC_USART3_CLK_ENABLE();

    GPIO_InitTypeDef gpio = {0};
    gpio.Pin = GPIO_PIN_10 | GPIO_PIN_11;
    gpio.Mode = GPIO_MODE_AF_PP;
    gpio.Pull = GPIO_NOPULL;
    gpio.Speed = GPIO_SPEED_FREQ_LOW;
    gpio.Alternate = GPIO_AF7_USART3;
    HAL_GPIO_Init(GPIOC, &gpio);

    memset(uart, 0, sizeof(*uart));
    uart->Instance = USART3;
    uart->Init.BaudRate = baudrate;
    uart->Init.WordLength = UART_WORDLENGTH_8B;
    uart->Init.StopBits = UART_STOPBITS_1;
    uart->Init.Parity = UART_PARITY_NONE;
    uart->Init.Mode = UART_MODE_TX_RX;
    uart->Init.HwFlowCtl = UART_HWCONTROL_NONE;
    uart->Init.OverSampling = UART_OVERSAMPLING_16;
    uart->Init.OneBitSampling = UART_ONE_BIT_SAMPLE_DISABLE;
    #if defined(UART_PRESCALER_DIV1)
    uart->Init.ClockPrescaler = UART_PRESCALER_DIV1;
    #endif
    uart->AdvancedInit.AdvFeatureInit = UART_ADVFEATURE_NO_INIT;
    if (HAL_UART_Init(uart) != HAL_OK) {
        return false;
    }
    return true;
}
