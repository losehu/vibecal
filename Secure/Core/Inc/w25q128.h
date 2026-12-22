#ifndef W25Q128_H
#define W25Q128_H

#ifdef __cplusplus
extern "C" {
#endif

#include "stm32u5xx_hal.h"

#define W25Q128_JEDEC_MANUFACTURER_ID  0xEFU
#define W25Q128_JEDEC_MEMORY_TYPE      0x40U
#define W25Q128_JEDEC_CAPACITY         0x18U

#define W25Q128_SIZE_BYTES             (16U * 1024U * 1024U)
#define W25Q128_SECTOR_SIZE            4096U
#define W25Q128_PAGE_SIZE              256U

HAL_StatusTypeDef W25Q128_Init(OSPI_HandleTypeDef *hospi);
HAL_StatusTypeDef W25Q128_ReadJedecId(OSPI_HandleTypeDef *hospi, uint8_t id[3]);
HAL_StatusTypeDef W25Q128_Read(OSPI_HandleTypeDef *hospi, uint32_t address, uint8_t *data, uint32_t length);
HAL_StatusTypeDef W25Q128_FastRead(OSPI_HandleTypeDef *hospi, uint32_t address, uint8_t *data, uint32_t length);
HAL_StatusTypeDef W25Q128_PageProgram(OSPI_HandleTypeDef *hospi, uint32_t address, const uint8_t *data, uint32_t length);
HAL_StatusTypeDef W25Q128_SectorErase(OSPI_HandleTypeDef *hospi, uint32_t address);

#ifdef __cplusplus
}
#endif

#endif /* W25Q128_H */
