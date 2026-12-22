#ifndef SERIAL_BOOTLOADER_H
#define SERIAL_BOOTLOADER_H

#include "main.h"
#include "firmware_layout.h"
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define SERIAL_BOOTLOADER_DEFAULT_TARGET_ADDR  FIRMWARE_APP_PHYS_ADDR
#define SERIAL_BOOTLOADER_MAX_SIZE             FIRMWARE_UPDATE_MAX_SIZE

void SerialBootloader_Run(UART_HandleTypeDef *uart);

#ifdef __cplusplus
}
#endif

#endif /* SERIAL_BOOTLOADER_H */
