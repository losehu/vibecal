#define MICROPY_HW_BOARD_NAME               "STMCAL_U575"
#define MICROPY_HW_MCU_NAME                 "STM32U575RI"

#define MICROPY_HW_ENABLE_INTERNAL_FLASH_STORAGE (1)
#define MICROPY_HW_ENABLE_ADC               (1)
#define MICROPY_HW_ENABLE_DAC               (0)
#define MICROPY_HW_ENABLE_USB               (0)
#define MICROPY_HW_ENABLE_RNG               (0)
#define MICROPY_HW_ENABLE_RTC               (1)
#define MICROPY_HW_HAS_FLASH                (1)
#define MICROPY_HW_HAS_SWITCH               (0)

#define MICROPY_BOARD_EARLY_INIT            STMCAL_U575_board_early_init
void STMCAL_U575_board_early_init(void);

// HSE25 -> PLL -> 160MHz SYSCLK.
#define MICROPY_HW_CLK_PLLM                 (5)
#define MICROPY_HW_CLK_PLLN                 (64)
#define MICROPY_HW_CLK_PLLP                 (2)
#define MICROPY_HW_CLK_PLLQ                 (2)
#define MICROPY_HW_CLK_PLLR                 (2)
#define MICROPY_HW_CLK_PLLVCI               (RCC_PLLVCIRANGE_1)
#define MICROPY_HW_CLK_PLLFRAC              (0)

// 5 wait states, according to Table 37, Reference Manual (RM0481 Rev 1)
#define MICROPY_HW_FLASH_LATENCY            FLASH_LATENCY_5
// Enable ICACHE for performance at 160MHz
#define MICROPY_BOARD_ENABLE_ICACHE         (1)

// LSE uses PC14/PC15 (OSC32_IN/OSC32_OUT) which conflict with keypad COL5/COL6.
// Use LSI instead so those pins remain available for the keypad matrix.
#define MICROPY_HW_RTC_USE_LSE              (0)
#define MICROPY_HW_RCC_RTC_CLKSOURCE        (RCC_RTCCLKSOURCE_LSI)

// HSI48
#define MICROPY_HW_RCC_HSI48_STATE          (RCC_HSI48_ON)

// REPL UART is the same USART3 used by the stmcal serial/BLE bridge.
#define MICROPY_HW_UART3_TX                 (pin_C10)
#define MICROPY_HW_UART3_RX                 (pin_C11)

// USB Configuration
#define MICROPY_HW_USB_FS                   (MICROPY_HW_ENABLE_USB)

void stmc_poll_ac_interrupt(void);
int stmc_ac_interrupt_requested(void);
#define MICROPY_VM_HOOK_LOOP stmc_poll_ac_interrupt();
#define MICROPY_INTERNAL_EVENT_HOOK stmc_poll_ac_interrupt()
#define MICROPY_LONGINT_IMPL_MPZ_CHECK_CANCEL stmc_ac_interrupt_requested

// Run built-in startup Python code after boot.py / main.py
#define MICROPY_BOARD_RUN_MAIN_PY           STMCAL_U575_board_run_main_py
int STMCAL_U575_board_run_main_py(void *state);

// Run startup Python code after REPL banner "Type help()"
#define MICROPY_BOARD_STARTUP_CODE          STMCAL_U575_board_startup_code

// Minimal REPL banner
#define MICROPY_BANNER_NAME_AND_VERSION     "MicroPython v1.0.0"
#define MICROPY_BANNER_MACHINE              ""
#define MICROPY_PY_BUILTINS_HELP            (0)
