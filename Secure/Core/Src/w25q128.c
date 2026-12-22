#include "w25q128.h"

#define W25Q128_CMD_WRITE_ENABLE        0x06U
#define W25Q128_CMD_READ_STATUS1        0x05U
#define W25Q128_CMD_PAGE_PROGRAM        0x02U
#define W25Q128_CMD_READ_DATA           0x03U
#define W25Q128_CMD_FAST_READ           0x0BU
#define W25Q128_CMD_SECTOR_ERASE_4K     0x20U
#define W25Q128_CMD_JEDEC_ID            0x9FU
#define W25Q128_CMD_ENABLE_RESET        0x66U
#define W25Q128_CMD_RESET_DEVICE        0x99U

#define W25Q128_STATUS1_BUSY            0x01U
#define W25Q128_OSPI_TIMEOUT_MS         1000U
#define W25Q128_ERASE_TIMEOUT_MS        5000U

static HAL_StatusTypeDef W25Q128_Command(OSPI_HandleTypeDef *hospi,
                                         uint32_t instruction,
                                         uint32_t address_mode,
                                         uint32_t address,
                                         uint32_t data_mode,
                                         uint32_t length);
static HAL_StatusTypeDef W25Q128_WriteEnable(OSPI_HandleTypeDef *hospi);
static HAL_StatusTypeDef W25Q128_ReadStatus1(OSPI_HandleTypeDef *hospi, uint8_t *status);
static HAL_StatusTypeDef W25Q128_WaitWhileBusy(OSPI_HandleTypeDef *hospi, uint32_t timeout_ms);

HAL_StatusTypeDef W25Q128_Init(OSPI_HandleTypeDef *hospi)
{
  HAL_StatusTypeDef status;

  status = W25Q128_Command(hospi, W25Q128_CMD_ENABLE_RESET,
                           HAL_OSPI_ADDRESS_NONE, 0U,
                           HAL_OSPI_DATA_NONE, 0U);
  if (status != HAL_OK)
  {
    return status;
  }

  status = W25Q128_Command(hospi, W25Q128_CMD_RESET_DEVICE,
                           HAL_OSPI_ADDRESS_NONE, 0U,
                           HAL_OSPI_DATA_NONE, 0U);
  if (status != HAL_OK)
  {
    return status;
  }

  HAL_Delay(1U);
  return W25Q128_WaitWhileBusy(hospi, W25Q128_OSPI_TIMEOUT_MS);
}

HAL_StatusTypeDef W25Q128_ReadJedecId(OSPI_HandleTypeDef *hospi, uint8_t id[3])
{
  HAL_StatusTypeDef status;

  status = W25Q128_Command(hospi, W25Q128_CMD_JEDEC_ID,
                           HAL_OSPI_ADDRESS_NONE, 0U,
                           HAL_OSPI_DATA_1_LINE, 3U);
  if (status != HAL_OK)
  {
    return status;
  }

  return HAL_OSPI_Receive(hospi, id, W25Q128_OSPI_TIMEOUT_MS);
}

HAL_StatusTypeDef W25Q128_Read(OSPI_HandleTypeDef *hospi, uint32_t address, uint8_t *data, uint32_t length)
{
  HAL_StatusTypeDef status;

  if ((data == NULL) || (length == 0U) || (address >= W25Q128_SIZE_BYTES) ||
      (length > (W25Q128_SIZE_BYTES - address)))
  {
    return HAL_ERROR;
  }

  status = W25Q128_Command(hospi, W25Q128_CMD_READ_DATA,
                           HAL_OSPI_ADDRESS_1_LINE, address,
                           HAL_OSPI_DATA_1_LINE, length);
  if (status != HAL_OK)
  {
    return status;
  }

  return HAL_OSPI_Receive(hospi, data, W25Q128_OSPI_TIMEOUT_MS);
}

HAL_StatusTypeDef W25Q128_FastRead(OSPI_HandleTypeDef *hospi, uint32_t address, uint8_t *data, uint32_t length)
{
  OSPI_RegularCmdTypeDef cmd = {0};
  HAL_StatusTypeDef status;

  if ((data == NULL) || (length == 0U) || (address >= W25Q128_SIZE_BYTES) ||
      (length > (W25Q128_SIZE_BYTES - address)))
  {
    return HAL_ERROR;
  }

  cmd.OperationType = HAL_OSPI_OPTYPE_COMMON_CFG;
  cmd.FlashId = HAL_OSPI_FLASH_ID_1;
  cmd.Instruction = W25Q128_CMD_FAST_READ;
  cmd.InstructionMode = HAL_OSPI_INSTRUCTION_1_LINE;
  cmd.InstructionSize = HAL_OSPI_INSTRUCTION_8_BITS;
  cmd.InstructionDtrMode = HAL_OSPI_INSTRUCTION_DTR_DISABLE;
  cmd.Address = address;
  cmd.AddressMode = HAL_OSPI_ADDRESS_1_LINE;
  cmd.AddressSize = HAL_OSPI_ADDRESS_24_BITS;
  cmd.AddressDtrMode = HAL_OSPI_ADDRESS_DTR_DISABLE;
  cmd.AlternateBytesMode = HAL_OSPI_ALTERNATE_BYTES_NONE;
  cmd.DataMode = HAL_OSPI_DATA_1_LINE;
  cmd.NbData = length;
  cmd.DataDtrMode = HAL_OSPI_DATA_DTR_DISABLE;
  cmd.DummyCycles = 8U;
  cmd.DQSMode = HAL_OSPI_DQS_DISABLE;
  cmd.SIOOMode = HAL_OSPI_SIOO_INST_EVERY_CMD;

  status = HAL_OSPI_Command(hospi, &cmd, W25Q128_OSPI_TIMEOUT_MS);
  if (status != HAL_OK)
  {
    return status;
  }

  return HAL_OSPI_Receive(hospi, data, W25Q128_OSPI_TIMEOUT_MS);
}

HAL_StatusTypeDef W25Q128_PageProgram(OSPI_HandleTypeDef *hospi, uint32_t address, const uint8_t *data, uint32_t length)
{
  HAL_StatusTypeDef status;
  uint32_t page_remaining;

  if ((data == NULL) || (length == 0U) || (length > W25Q128_PAGE_SIZE) ||
      (address >= W25Q128_SIZE_BYTES) || (length > (W25Q128_SIZE_BYTES - address)))
  {
    return HAL_ERROR;
  }

  page_remaining = W25Q128_PAGE_SIZE - (address % W25Q128_PAGE_SIZE);
  if (length > page_remaining)
  {
    return HAL_ERROR;
  }

  status = W25Q128_WriteEnable(hospi);
  if (status != HAL_OK)
  {
    return status;
  }

  status = W25Q128_Command(hospi, W25Q128_CMD_PAGE_PROGRAM,
                           HAL_OSPI_ADDRESS_1_LINE, address,
                           HAL_OSPI_DATA_1_LINE, length);
  if (status != HAL_OK)
  {
    return status;
  }

  status = HAL_OSPI_Transmit(hospi, (uint8_t *)data, W25Q128_OSPI_TIMEOUT_MS);
  if (status != HAL_OK)
  {
    return status;
  }

  return W25Q128_WaitWhileBusy(hospi, W25Q128_OSPI_TIMEOUT_MS);
}

HAL_StatusTypeDef W25Q128_SectorErase(OSPI_HandleTypeDef *hospi, uint32_t address)
{
  HAL_StatusTypeDef status;

  if (address >= W25Q128_SIZE_BYTES)
  {
    return HAL_ERROR;
  }

  status = W25Q128_WriteEnable(hospi);
  if (status != HAL_OK)
  {
    return status;
  }

  status = W25Q128_Command(hospi, W25Q128_CMD_SECTOR_ERASE_4K,
                           HAL_OSPI_ADDRESS_1_LINE, address,
                           HAL_OSPI_DATA_NONE, 0U);
  if (status != HAL_OK)
  {
    return status;
  }

  return W25Q128_WaitWhileBusy(hospi, W25Q128_ERASE_TIMEOUT_MS);
}

static HAL_StatusTypeDef W25Q128_Command(OSPI_HandleTypeDef *hospi,
                                         uint32_t instruction,
                                         uint32_t address_mode,
                                         uint32_t address,
                                         uint32_t data_mode,
                                         uint32_t length)
{
  OSPI_RegularCmdTypeDef cmd = {0};

  cmd.OperationType = HAL_OSPI_OPTYPE_COMMON_CFG;
  cmd.FlashId = HAL_OSPI_FLASH_ID_1;
  cmd.Instruction = instruction;
  cmd.InstructionMode = HAL_OSPI_INSTRUCTION_1_LINE;
  cmd.InstructionSize = HAL_OSPI_INSTRUCTION_8_BITS;
  cmd.InstructionDtrMode = HAL_OSPI_INSTRUCTION_DTR_DISABLE;
  cmd.Address = address;
  cmd.AddressMode = address_mode;
  cmd.AddressSize = HAL_OSPI_ADDRESS_24_BITS;
  cmd.AddressDtrMode = HAL_OSPI_ADDRESS_DTR_DISABLE;
  cmd.AlternateBytesMode = HAL_OSPI_ALTERNATE_BYTES_NONE;
  cmd.DataMode = data_mode;
  cmd.NbData = length;
  cmd.DataDtrMode = HAL_OSPI_DATA_DTR_DISABLE;
  cmd.DummyCycles = 0U;
  cmd.DQSMode = HAL_OSPI_DQS_DISABLE;
  cmd.SIOOMode = HAL_OSPI_SIOO_INST_EVERY_CMD;

  return HAL_OSPI_Command(hospi, &cmd, W25Q128_OSPI_TIMEOUT_MS);
}

static HAL_StatusTypeDef W25Q128_WriteEnable(OSPI_HandleTypeDef *hospi)
{
  return W25Q128_Command(hospi, W25Q128_CMD_WRITE_ENABLE,
                         HAL_OSPI_ADDRESS_NONE, 0U,
                         HAL_OSPI_DATA_NONE, 0U);
}

static HAL_StatusTypeDef W25Q128_ReadStatus1(OSPI_HandleTypeDef *hospi, uint8_t *status)
{
  HAL_StatusTypeDef hal_status;

  hal_status = W25Q128_Command(hospi, W25Q128_CMD_READ_STATUS1,
                               HAL_OSPI_ADDRESS_NONE, 0U,
                               HAL_OSPI_DATA_1_LINE, 1U);
  if (hal_status != HAL_OK)
  {
    return hal_status;
  }

  return HAL_OSPI_Receive(hospi, status, W25Q128_OSPI_TIMEOUT_MS);
}

static HAL_StatusTypeDef W25Q128_WaitWhileBusy(OSPI_HandleTypeDef *hospi, uint32_t timeout_ms)
{
  uint32_t tickstart = HAL_GetTick();
  uint8_t status = 0U;

  do
  {
    if (W25Q128_ReadStatus1(hospi, &status) != HAL_OK)
    {
      return HAL_ERROR;
    }

    if ((status & W25Q128_STATUS1_BUSY) == 0U)
    {
      return HAL_OK;
    }
  } while ((HAL_GetTick() - tickstart) < timeout_ms);

  return HAL_TIMEOUT;
}
