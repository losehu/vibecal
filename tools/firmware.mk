ROOT := $(abspath $(dir $(lastword $(MAKEFILE_LIST)))/..)
BUILD_DIR ?= $(ROOT)/build
TOOLCHAIN_BIN ?=

TOOL_PREFIX := $(if $(TOOLCHAIN_BIN),$(TOOLCHAIN_BIN)/,)
CC := $(TOOL_PREFIX)arm-none-eabi-gcc
CXX := $(TOOL_PREFIX)arm-none-eabi-g++
OBJCOPY := $(TOOL_PREFIX)arm-none-eabi-objcopy
SIZE := $(TOOL_PREFIX)arm-none-eabi-size

BOOT_DIR := $(BUILD_DIR)/bootloader
APP_DIR := $(BUILD_DIR)/app
FX991_ROM := $(ROOT)/fx991cnx_emulator/models/fx991cnx/rom.bin

INCLUDES := \
  -I$(ROOT)/Secure/Core/Inc \
  -I$(ROOT)/Secure_nsclib \
  -I$(ROOT)/Drivers/STM32U5xx_HAL_Driver/Inc \
  -I$(ROOT)/Drivers/CMSIS/Device/ST/STM32U5xx/Include \
  -I$(ROOT)/Drivers/STM32U5xx_HAL_Driver/Inc/Legacy \
  -I$(ROOT)/Drivers/CMSIS/Include

COMMON_DEFS := -DDEBUG -DUSE_HAL_DRIVER -DSTM32U575xx
CPU_FLAGS := -mcpu=cortex-m33 -mfpu=fpv5-sp-d16 -mfloat-abi=hard -mthumb
LTO_FLAGS ?= -flto
CFLAGS_COMMON := $(CPU_FLAGS) -std=gnu11 -g3 -Ofast -funroll-loops -ffunction-sections -fdata-sections -Wall -fstack-usage -mcmse -MMD -MP --specs=nano.specs
CXXFLAGS_COMMON := $(CPU_FLAGS) -std=gnu++14 -g3 -Ofast -funroll-loops -ffunction-sections -fdata-sections -fno-exceptions -fno-rtti -fno-use-cxa-atexit -Wall -fstack-usage -MMD -MP --specs=nano.specs
ASFLAGS_COMMON := $(CPU_FLAGS) -Wa,-I$(ROOT)/fx991cnx_emulator/models -g3 -x assembler-with-cpp -MMD -MP --specs=nano.specs
LDFLAGS_COMMON := $(CPU_FLAGS) --specs=nosys.specs --specs=nano.specs -Wl,--gc-sections -static -Wl,--cmse-implib -Wl,--out-implib=secure_nsclib.o -Wl,--start-group -lc -lm -lstdc++ -lsupc++ -Wl,--end-group
APP_CFLAGS := $(CFLAGS_COMMON) $(LTO_FLAGS)
APP_CXXFLAGS := $(CXXFLAGS_COMMON) $(LTO_FLAGS)
APP_LDFLAGS := $(LDFLAGS_COMMON) $(LTO_FLAGS)

STARTUP_SRC := STM32CubeIDE/Secure/Application/User/Startup/startup_stm32u575ritxq.s
SYSTEM_SRC := Secure/Core/Src/system_stm32u5xx_s.c
USER_SUPPORT_SRCS := \
  STM32CubeIDE/Secure/Application/User/Core/syscalls.c \
  STM32CubeIDE/Secure/Application/User/Core/sysmem.c

HAL_SRCS := \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_adc.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_adc_ex.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_cortex.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_dma.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_dma_ex.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_exti.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_flash.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_flash_ex.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_gpio.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_gtzc.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_i2c.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_i2c_ex.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_icache.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_ospi.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_pwr.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_pwr_ex.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_rcc.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_rcc_ex.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_uart.c \
  Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_uart_ex.c

BOOT_C_SRCS := \
  $(SYSTEM_SRC) \
  Secure/Core/Src/main.c \
  Secure/Core/Src/d991cn_lcd.c \
  Secure/Core/Src/keypad.c \
  Secure/Core/Src/serial_bootloader.c \
  Secure/Core/Src/secure_nsc.c \
  Secure/Core/Src/stm32u5xx_hal_msp.c \
  Secure/Core/Src/stm32u5xx_it.c \
  $(USER_SUPPORT_SRCS) \
  $(HAL_SRCS)
BOOT_S_SRCS := $(STARTUP_SRC)

APP_C_SRCS := \
  $(SYSTEM_SRC) \
  Secure/Core/Src/main.c \
  Secure/Core/Src/d991cn_lcd.c \
  Secure/Core/Src/keypad.c \
  Secure/Core/Src/secure_nsc.c \
  Secure/Core/Src/stm32u5xx_hal_msp.c \
  Secure/Core/Src/stm32u5xx_it.c \
  Secure/Core/Src/w25q128.c \
  $(USER_SUPPORT_SRCS) \
  $(HAL_SRCS)
APP_CPP_SRCS := \
  Secure/Core/Src/fx991cnx_emu.cpp \
  Secure/Core/Src/fx991cnx/Chipset/CPU.cpp \
  Secure/Core/Src/fx991cnx/Chipset/CPUArithmetic.cpp \
  Secure/Core/Src/fx991cnx/Chipset/CPUControl.cpp \
  Secure/Core/Src/fx991cnx/Chipset/CPULoadStore.cpp \
  Secure/Core/Src/fx991cnx/Chipset/CPUPushPop.cpp
APP_S_SRCS := \
  $(STARTUP_SRC) \
  Secure/Core/Src/fx991cnx_rom.s

BOOT_OBJS := $(addprefix $(BOOT_DIR)/,$(BOOT_C_SRCS:.c=.o) $(BOOT_S_SRCS:.s=.o))
APP_OBJS := $(addprefix $(APP_DIR)/,$(APP_C_SRCS:.c=.o) $(APP_CPP_SRCS:.cpp=.o) $(APP_S_SRCS:.s=.o))

.PHONY: all bootloader app clean

all: bootloader app

bootloader: $(BOOT_DIR)/stmcal_bootloader.bin

app: $(APP_DIR)/stmcal_app.bin

$(BOOT_DIR)/stmcal_bootloader.elf: $(BOOT_OBJS) $(ROOT)/STM32CubeIDE/Secure/STM32U575RITXQ_BOOTLOADER.ld
	$(CXX) -o $@ $(BOOT_OBJS) -T$(ROOT)/STM32CubeIDE/Secure/STM32U575RITXQ_BOOTLOADER.ld -Wl,-Map=$(BOOT_DIR)/stmcal_bootloader.map $(LDFLAGS_COMMON)
	$(SIZE) $@

$(APP_DIR)/stmcal_app.elf: $(APP_OBJS) $(ROOT)/STM32CubeIDE/Secure/STM32U575RITXQ_APP.ld
	$(CXX) -o $@ $(APP_OBJS) -T$(ROOT)/STM32CubeIDE/Secure/STM32U575RITXQ_APP.ld -Wl,-Map=$(APP_DIR)/stmcal_app.map $(APP_LDFLAGS)
	$(SIZE) $@

$(BOOT_DIR)/stmcal_bootloader.bin: $(BOOT_DIR)/stmcal_bootloader.elf
	$(OBJCOPY) -O binary -R .gnu.sgstubs $< $@

$(APP_DIR)/stmcal_app.bin: $(APP_DIR)/stmcal_app.elf
	$(OBJCOPY) -O binary -R .gnu.sgstubs $< $@

$(FX991_ROM):
	@echo "missing $@ : the ROM is not distributed, see fx991cnx_emulator/README.md" >&2; exit 1

$(APP_DIR)/Secure/Core/Src/fx991cnx_rom.o: $(FX991_ROM)

$(APP_DIR)/Secure/Core/Src/secure_nsc.o: APP_CFLAGS += -fno-lto

$(BOOT_DIR)/%.o: $(ROOT)/%.c
	@mkdir -p $(dir $@)
	$(CC) $< $(COMMON_DEFS) -DSTM_BOOTLOADER_BUILD=1 $(INCLUDES) $(CFLAGS_COMMON) -Wno-unused-function -MF"$(@:.o=.d)" -MT"$@" -c -o $@

$(BOOT_DIR)/%.o: $(ROOT)/%.s
	@mkdir -p $(dir $@)
	$(CC) $(COMMON_DEFS) -DSTM_BOOTLOADER_BUILD=1 $(ASFLAGS_COMMON) -MF"$(@:.o=.d)" -MT"$@" -c $< -o $@

$(APP_DIR)/%.o: $(ROOT)/%.c
	@mkdir -p $(dir $@)
	$(CC) $< $(COMMON_DEFS) -DSTM_APP_BUILD=1 -DVECT_TAB_OFFSET=0x20000 $(INCLUDES) $(APP_CFLAGS) -MF"$(@:.o=.d)" -MT"$@" -c -o $@

$(APP_DIR)/%.o: $(ROOT)/%.cpp
	@mkdir -p $(dir $@)
	$(CXX) $< -DSTM_APP_BUILD=1 $(INCLUDES) $(APP_CXXFLAGS) -MF"$(@:.o=.d)" -MT"$@" -c -o $@

$(APP_DIR)/%.o: $(ROOT)/%.s
	@mkdir -p $(dir $@)
	$(CC) $(COMMON_DEFS) -DSTM_APP_BUILD=1 -DVECT_TAB_OFFSET=0x20000 $(ASFLAGS_COMMON) -MF"$(@:.o=.d)" -MT"$@" -c $< -o $@

clean:
	rm -rf $(BUILD_DIR)

-include $(BOOT_OBJS:.o=.d)
-include $(APP_OBJS:.o=.d)
