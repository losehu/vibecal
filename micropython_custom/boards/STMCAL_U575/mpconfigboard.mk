USE_MBOOT ?= 0

# MCU settings
MCU_SERIES = u5
CMSIS_MCU = STM32U575xx
MICROPY_FLOAT_IMPL = single
AF_FILE = boards/stm32u5a5_af.csv

LD_FILES = boards/STMCAL_U575/stmcal_u575.ld boards/common_bl.ld
TEXT0_ADDR = 0x0C110000

# MicroPython settings
LTO ?= 1
#MICROPY_HW_ENABLE_ISR_UART_FLASH_FUNCS_IN_RAM = 1
# Use -Ofast for maximum speed (instead of default -Os)
COPT = -Ofast -DNDEBUG
