#include "serial_bootloader.h"
#include "d991cn_lcd.h"
#include <string.h>
#define BOOT_MAGIC                 "STMBOOT2"
#define BOOT_MAGIC_LEN             8U
#define BOOT_ACK                   0x79U
#define BOOT_NAK                   0x1FU
/* 12 KiB keeps protocol round trips lower while staying below risky 16 KiB bursts. */
#define BOOT_CHUNK_SIZE            12288U
#define BOOT_PACE_SLICE_SIZE       BOOT_CHUNK_SIZE
#define BOOT_UART_TIMEOUT_MS       180000U
#define BOOT_MAGIC_TIMEOUT_MS      500U
#define BOOT_BLE_CONNECT_TIMEOUT_MS 120000U
#define BOOT_BLE_CMD_TIMEOUT_MS    1000U
#define BOOT_FLASH_QUADWORD_BYTES  16U
#define BOOT_HEADER_SIZE           12U

static uint8_t boot_rx_buffer_a[BOOT_CHUNK_SIZE];
static uint8_t boot_rx_buffer_b[BOOT_CHUNK_SIZE];

typedef struct
{
  uint32_t start;
  uint32_t end;
} Boot_FlashRegion;

static const Boot_FlashRegion boot_flash_whitelist[] =
{
  {FIRMWARE_FX991_PHYS_ADDR, FIRMWARE_FX991_END_ADDR},
  {FIRMWARE_MICROPYTHON_PHYS_ADDR, FIRMWARE_MICROPYTHON_END_ADDR},
};

static HAL_StatusTypeDef Boot_PrepareBleBridge(UART_HandleTypeDef *uart);
static HAL_StatusTypeDef Boot_WaitBleBridgeOk(UART_HandleTypeDef *uart, uint32_t timeout);
static uint8_t Boot_ReadBleStatus(UART_HandleTypeDef *uart, uint32_t timeout);
static uint8_t Boot_LineContains(const char *line, const char *needle);
static HAL_StatusTypeDef Boot_WaitMagic(UART_HandleTypeDef *uart);
static HAL_StatusTypeDef Boot_ReceiveExact(UART_HandleTypeDef *uart, uint8_t *data, uint32_t length, uint32_t timeout);
static HAL_StatusTypeDef Boot_ReceiveChunkPaced(UART_HandleTypeDef *uart, uint8_t *data, uint32_t length, uint32_t timeout);
static HAL_StatusTypeDef Boot_StartChunkDma(UART_HandleTypeDef *uart, uint8_t *data, uint32_t length);
static HAL_StatusTypeDef Boot_WaitChunkDma(UART_HandleTypeDef *uart, uint32_t timeout);
static void Boot_SendByte(UART_HandleTypeDef *uart, uint8_t value);
static void Boot_SendText(UART_HandleTypeDef *uart, const char *text);
static void Boot_DrainRx(void);
static uint32_t Boot_ReadLe32(const uint8_t *data);
static uint32_t Boot_Crc32Update(uint32_t crc, const uint8_t *data, uint32_t length);
static uint8_t Boot_IsTargetAllowed(uint32_t target_addr, uint32_t image_size);
static uint32_t Boot_AlignUp(uint32_t value, uint32_t alignment);
static HAL_StatusTypeDef Boot_EraseTarget(uint32_t target_addr, uint32_t image_size);
static HAL_StatusTypeDef Boot_WriteTarget(uint32_t address, const uint8_t *data, uint32_t length);
static uint8_t Boot_VerifyTarget(uint32_t target_addr, uint32_t image_size, uint32_t expected_crc);
static void Boot_Fail(UART_HandleTypeDef *uart, const char *reason);

void SerialBootloader_Run(UART_HandleTypeDef *uart)
{
  uint8_t header[BOOT_HEADER_SIZE];
  uint32_t target_addr;
  uint32_t image_size;
  uint32_t expected_crc;
  uint32_t written = 0U;
  uint32_t total_crc = 0xFFFFFFFFU;
  uint32_t last_lcd_percent = 0U;
  uint8_t *current_buffer = boot_rx_buffer_a;
  uint8_t *next_buffer = boot_rx_buffer_b;
  uint8_t current_prefetched = 0U;

  D991CN_LCD_Init();
  D991CN_LCD_DrawProgress(0U, 0U);
  D991CN_LCD_Flush();

  if (Boot_PrepareBleBridge(uart) != HAL_OK)
  {
    Boot_Fail(uart, "ble bridge timeout\r\n");
  }

  if (Boot_WaitMagic(uart) != HAL_OK)
  {
    Boot_Fail(uart, "magic timeout\r\n");
  }

  Boot_DrainRx();
  Boot_SendByte(uart, BOOT_ACK);

  if (Boot_ReceiveExact(uart, header, sizeof(header), BOOT_UART_TIMEOUT_MS) != HAL_OK)
  {
    Boot_Fail(uart, "header timeout\r\n");
  }

  target_addr = Boot_ReadLe32(&header[0]);
  image_size = Boot_ReadLe32(&header[4]);
  expected_crc = Boot_ReadLe32(&header[8]);
  if ((image_size == 0U) || (image_size > SERIAL_BOOTLOADER_MAX_SIZE))
  {
    Boot_Fail(uart, "bad image size\r\n");
  }
  if (Boot_IsTargetAllowed(target_addr, image_size) == 0U)
  {
    Boot_Fail(uart, "bad target address\r\n");
  }

  D991CN_LCD_DrawProgress(1U, 0U);
  D991CN_LCD_Flush();
  if (Boot_EraseTarget(target_addr, image_size) != HAL_OK)
  {
    Boot_Fail(uart, "erase failed\r\n");
  }

  Boot_SendByte(uart, BOOT_ACK);
  if (HAL_FLASH_Unlock() != HAL_OK)
  {
    Boot_Fail(uart, "flash unlock failed\r\n");
  }

  while (written < image_size)
  {
    uint32_t chunk = image_size - written;
    uint32_t next_chunk;
    uint32_t percent;
    uint32_t lcd_percent;

    if (chunk > BOOT_CHUNK_SIZE)
    {
      chunk = BOOT_CHUNK_SIZE;
    }

    if (current_prefetched == 0U)
    {
      if (Boot_ReceiveChunkPaced(uart, current_buffer, chunk, BOOT_UART_TIMEOUT_MS) != HAL_OK)
      {
        Boot_Fail(uart, "data timeout\r\n");
      }
    }
    else
    {
      current_prefetched = 0U;
    }

    uint32_t chunk_crc = 0xFFFFFFFFU;
    chunk_crc = Boot_Crc32Update(chunk_crc, current_buffer, chunk);
    chunk_crc ^= 0xFFFFFFFFU;
    uint8_t crc_bytes[4];
    crc_bytes[0] = (uint8_t)(chunk_crc);
    crc_bytes[1] = (uint8_t)(chunk_crc >> 8);
    crc_bytes[2] = (uint8_t)(chunk_crc >> 16);
    crc_bytes[3] = (uint8_t)(chunk_crc >> 24);
    (void)HAL_UART_Transmit(uart, crc_bytes, 4U, HAL_MAX_DELAY);

    /* Wait for host decision: ACK = good, NAK = retransmit */
    uint8_t verdict;
    if (HAL_UART_Receive(uart, &verdict, 1U, BOOT_UART_TIMEOUT_MS) != HAL_OK)
    {
      Boot_Fail(uart, "verdict timeout\r\n");
    }

    if (verdict == BOOT_ACK)
    {
      next_chunk = image_size - (written + chunk);
      if (next_chunk > BOOT_CHUNK_SIZE)
      {
        next_chunk = BOOT_CHUNK_SIZE;
      }

      if (next_chunk > 0U)
      {
        if (Boot_StartChunkDma(uart, next_buffer, next_chunk) != HAL_OK)
        {
          Boot_Fail(uart, "dma start failed\r\n");
        }
      }

      if (Boot_WriteTarget(target_addr + written, current_buffer, chunk) != HAL_OK)
      {
        Boot_Fail(uart, "program failed\r\n");
      }

      total_crc = Boot_Crc32Update(total_crc, current_buffer, chunk);
      written += chunk;

      if (next_chunk > 0U)
      {
        uint8_t *tmp;

        if (Boot_WaitChunkDma(uart, BOOT_UART_TIMEOUT_MS) != HAL_OK)
        {
          Boot_Fail(uart, "dma data timeout\r\n");
        }
        Boot_SendByte(uart, BOOT_ACK);

        tmp = current_buffer;
        current_buffer = next_buffer;
        next_buffer = tmp;
        current_prefetched = 1U;
      }
    }
    else if (verdict == BOOT_NAK)
    {
      Boot_SendByte(uart, BOOT_ACK);
      continue;
    }
    else
    {
      Boot_Fail(uart, "bad verdict\r\n");
    }

    percent = 1U + ((written * 98U) / image_size);
    lcd_percent = (percent / 5U) * 5U;
    if (lcd_percent != last_lcd_percent)
    {
      last_lcd_percent = lcd_percent;
      D991CN_LCD_DrawProgress(percent, 0U);
      D991CN_LCD_Flush();
    }
  }

  (void)HAL_FLASH_Lock();
  total_crc ^= 0xFFFFFFFFU;
  if ((total_crc != expected_crc) || (Boot_VerifyTarget(target_addr, image_size, expected_crc) == 0U))
  {
    Boot_Fail(uart, "verify failed\r\n");
  }

  D991CN_LCD_DrawProgress(100U, 0U);
  D991CN_LCD_Flush();
  Boot_SendByte(uart, BOOT_ACK);
  Boot_SendText(uart, "done\r\n");
  HAL_Delay(300U);
  NVIC_SystemReset();
}

static HAL_StatusTypeDef Boot_PrepareBleBridge(UART_HandleTypeDef *uart)
{
  uint32_t start = HAL_GetTick();

  Boot_DrainRx();
  Boot_SendText(uart, "MODE OFF\r\n");
  (void)Boot_ReadBleStatus(uart, 200U);
  Boot_DrainRx();

  while ((HAL_GetTick() - start) < BOOT_BLE_CONNECT_TIMEOUT_MS)
  {
    uint8_t connected;

    Boot_SendText(uart, "STATUS\r\n");
    connected = Boot_ReadBleStatus(uart, BOOT_BLE_CMD_TIMEOUT_MS);

    if (connected != 0U)
    {
      Boot_SendText(uart, "MODE ON\r\n");
      if (Boot_WaitBleBridgeOk(uart, BOOT_BLE_CMD_TIMEOUT_MS) == HAL_OK)
      {
        return HAL_OK;
      }
    }
  }

  return HAL_TIMEOUT;
}

static HAL_StatusTypeDef Boot_WaitBleBridgeOk(UART_HandleTypeDef *uart, uint32_t timeout)
{
  uint32_t start = HAL_GetTick();
  char line[96];
  uint32_t line_len = 0U;

  while ((HAL_GetTick() - start) < timeout)
  {
    uint8_t byte;
    uint32_t elapsed = HAL_GetTick() - start;
    uint32_t remaining = timeout - elapsed;

    if (HAL_UART_Receive(uart, &byte, 1U, remaining) != HAL_OK)
    {
      continue;
    }

    if ((byte == '\r') || (byte == '\n') || (line_len >= (sizeof(line) - 1U)))
    {
      line[line_len] = '\0';
      if (Boot_LineContains(line, "OK MODE=BRIDGE") != 0U)
      {
        return HAL_OK;
      }
      line_len = 0U;
    }
    else
    {
      line[line_len++] = (char)byte;
    }
  }

  return HAL_TIMEOUT;
}

static uint8_t Boot_ReadBleStatus(UART_HandleTypeDef *uart, uint32_t timeout)
{
  uint32_t start = HAL_GetTick();
  char line[128];
  uint32_t line_len = 0U;
  uint8_t connected = 0U;

  while ((HAL_GetTick() - start) < timeout)
  {
    uint8_t byte;
    uint32_t elapsed = HAL_GetTick() - start;
    uint32_t remaining = timeout - elapsed;

    if (HAL_UART_Receive(uart, &byte, 1U, remaining) != HAL_OK)
    {
      continue;
    }

    if ((byte == '\r') || (byte == '\n') || (line_len >= (sizeof(line) - 1U)))
    {
      line[line_len] = '\0';
      if ((Boot_LineContains(line, "BLE CONNECTED") != 0U) ||
          (Boot_LineContains(line, "BLE=CONNECTED") != 0U))
      {
        connected = 1U;
      }
      line_len = 0U;
    }
    else
    {
      line[line_len++] = (char)byte;
    }
  }

  return connected;
}

static uint8_t Boot_LineContains(const char *line, const char *needle)
{
  uint32_t i;

  if ((line == NULL) || (needle == NULL) || (needle[0] == '\0'))
  {
    return 0U;
  }

  for (i = 0U; line[i] != '\0'; i++)
  {
    uint32_t j = 0U;

    while ((needle[j] != '\0') && (line[i + j] == needle[j]))
    {
      j++;
    }

    if (needle[j] == '\0')
    {
      return 1U;
    }
  }

  return 0U;
}

static HAL_StatusTypeDef Boot_WaitMagic(UART_HandleTypeDef *uart)
{
  static const uint8_t magic[BOOT_MAGIC_LEN] = BOOT_MAGIC;
  uint32_t matched = 0U;
  uint32_t last_beacon = HAL_GetTick();

  while (1)
  {
    uint8_t byte;
    HAL_StatusTypeDef status = HAL_UART_Receive(uart, &byte, 1U, BOOT_MAGIC_TIMEOUT_MS);

    if (status == HAL_OK)
    {
      if (byte == magic[matched])
      {
        matched++;
        if (matched == BOOT_MAGIC_LEN)
        {
          return HAL_OK;
        }
      }
      else
      {
        matched = (byte == magic[0]) ? 1U : 0U;
      }
    }

    if ((HAL_GetTick() - last_beacon) >= 1000U)
    {
      last_beacon = HAL_GetTick();
      Boot_SendText(uart, "STMBOOT2\r\n");
    }
  }
}

static HAL_StatusTypeDef Boot_ReceiveExact(UART_HandleTypeDef *uart, uint8_t *data, uint32_t length, uint32_t timeout)
{
  uint32_t start = HAL_GetTick();
  uint32_t received = 0U;

  while (received < length)
  {
    uint32_t elapsed = HAL_GetTick() - start;
    uint32_t remaining_timeout;
    uint16_t batch;

    if (elapsed >= timeout)
    {
      return HAL_TIMEOUT;
    }

    remaining_timeout = timeout - elapsed;
    batch = (uint16_t)((length - received) > 0xFFFFU ? 0xFFFFU : (length - received));
    if (HAL_UART_Receive(uart, &data[received], batch, remaining_timeout) != HAL_OK)
    {
      return HAL_ERROR;
    }

    received += batch;
  }

  return HAL_OK;
}

static HAL_StatusTypeDef Boot_ReceiveChunkPaced(UART_HandleTypeDef *uart, uint8_t *data, uint32_t length, uint32_t timeout)
{
  uint32_t start = HAL_GetTick();
  uint32_t received = 0U;

  while (received < length)
  {
    uint32_t slice = length - received;
    uint32_t elapsed = HAL_GetTick() - start;
    uint32_t remaining_timeout;

    if (slice > BOOT_PACE_SLICE_SIZE)
    {
      slice = BOOT_PACE_SLICE_SIZE;
    }

    if (elapsed >= timeout)
    {
      return HAL_TIMEOUT;
    }

    remaining_timeout = timeout - elapsed;
    if (Boot_ReceiveExact(uart, &data[received], slice, remaining_timeout) != HAL_OK)
    {
      return HAL_ERROR;
    }

    received += slice;
    Boot_SendByte(uart, BOOT_ACK);
  }

  return HAL_OK;
}

static HAL_StatusTypeDef Boot_StartChunkDma(UART_HandleTypeDef *uart, uint8_t *data, uint32_t length)
{
  if ((uart->hdmarx == NULL) || (data == NULL) || (length == 0U) || (length > 0xFFFFU))
  {
    return HAL_ERROR;
  }

  return HAL_UART_Receive_DMA(uart, data, (uint16_t)length);
}

static HAL_StatusTypeDef Boot_WaitChunkDma(UART_HandleTypeDef *uart, uint32_t timeout)
{
  uint32_t start = HAL_GetTick();

  if (uart->hdmarx == NULL)
  {
    return HAL_ERROR;
  }

  while (__HAL_DMA_GET_COUNTER(uart->hdmarx) != 0U)
  {
    if ((HAL_GetTick() - start) >= timeout)
    {
      (void)HAL_UART_AbortReceive(uart);
      return HAL_TIMEOUT;
    }
  }

  HAL_DMA_IRQHandler(uart->hdmarx);
  if (uart->RxState != HAL_UART_STATE_READY)
  {
    (void)HAL_UART_AbortReceive(uart);
  }

  return HAL_OK;
}

static void Boot_SendByte(UART_HandleTypeDef *uart, uint8_t value)
{
  (void)HAL_UART_Transmit(uart, &value, 1U, HAL_MAX_DELAY);
}

static void Boot_SendText(UART_HandleTypeDef *uart, const char *text)
{
  const char *end = text;

  while (*end != '\0')
  {
    end++;
  }

  (void)HAL_UART_Transmit(uart, (uint8_t *)text, (uint16_t)(end - text), HAL_MAX_DELAY);
}

static void Boot_DrainRx(void)
{
  while ((USART3->ISR & USART_ISR_RXNE_RXFNE) != 0U)
  {
    (void)USART3->RDR;
  }

  if ((USART3->ISR & (USART_ISR_ORE | USART_ISR_FE | USART_ISR_NE | USART_ISR_PE)) != 0U)
  {
    USART3->ICR = USART_ICR_ORECF | USART_ICR_FECF | USART_ICR_NECF | USART_ICR_PECF;
  }
}

static uint32_t Boot_ReadLe32(const uint8_t *data)
{
  return ((uint32_t)data[0]) |
         ((uint32_t)data[1] << 8) |
         ((uint32_t)data[2] << 16) |
         ((uint32_t)data[3] << 24);
}

static uint32_t Boot_Crc32Update(uint32_t crc, const uint8_t *data, uint32_t length)
{
  for (uint32_t i = 0U; i < length; i++)
  {
    crc ^= data[i];
    for (uint32_t bit = 0U; bit < 8U; bit++)
    {
      if ((crc & 1U) != 0U)
      {
        crc = (crc >> 1) ^ 0xEDB88320U;
      }
      else
      {
        crc >>= 1;
      }
    }
  }

  return crc;
}

static uint8_t Boot_IsTargetAllowed(uint32_t target_addr, uint32_t image_size)
{
  uint32_t image_end;
  uint32_t erase_end;

  if ((image_size == 0U) || ((target_addr % FLASH_PAGE_SIZE) != 0U))
  {
    return 0U;
  }

  image_end = target_addr + image_size;
  if (image_end < target_addr)
  {
    return 0U;
  }

  erase_end = Boot_AlignUp(image_end, FLASH_PAGE_SIZE);
  if (erase_end < image_end)
  {
    return 0U;
  }

  for (uint32_t i = 0U; i < (sizeof(boot_flash_whitelist) / sizeof(boot_flash_whitelist[0])); i++)
  {
    if ((target_addr >= boot_flash_whitelist[i].start) &&
        (erase_end <= boot_flash_whitelist[i].end))
    {
      return 1U;
    }
  }

  return 0U;
}

static uint32_t Boot_AlignUp(uint32_t value, uint32_t alignment)
{
  uint32_t remainder = value % alignment;

  if (remainder == 0U)
  {
    return value;
  }

  return value + (alignment - remainder);
}

static HAL_StatusTypeDef Boot_EraseTarget(uint32_t target_addr, uint32_t image_size)
{
  uint32_t page_error = 0U;
  uint32_t first_page = (target_addr - FIRMWARE_FLASH_PHYS_BASE) / FLASH_PAGE_SIZE;
  uint32_t image_end = target_addr + image_size;
  uint32_t erase_end = Boot_AlignUp(image_end, FLASH_PAGE_SIZE);
  uint32_t last_page = (erase_end - FIRMWARE_FLASH_PHYS_BASE) / FLASH_PAGE_SIZE;
  HAL_StatusTypeDef status = HAL_OK;

  if (HAL_FLASH_Unlock() != HAL_OK)
  {
    return HAL_ERROR;
  }

  while ((first_page < last_page) && (status == HAL_OK))
  {
    FLASH_EraseInitTypeDef erase = {0};
    uint32_t bank_page = first_page % FLASH_PAGE_NB;
    uint32_t pages_left_in_bank = FLASH_PAGE_NB - bank_page;
    uint32_t pages_to_erase = last_page - first_page;

    if (pages_to_erase > pages_left_in_bank)
    {
      pages_to_erase = pages_left_in_bank;
    }

    erase.TypeErase = FLASH_TYPEERASE_PAGES_NS;
    erase.Banks = (first_page < FLASH_PAGE_NB) ? FLASH_BANK_1 : FLASH_BANK_2;
    erase.Page = bank_page;
    erase.NbPages = pages_to_erase;
    status = HAL_FLASHEx_Erase(&erase, &page_error);
    first_page += pages_to_erase;
  }

  (void)HAL_FLASH_Lock();
  return status;
}

static HAL_StatusTypeDef Boot_WriteTarget(uint32_t address, const uint8_t *data, uint32_t length)
{
  uint32_t quadword[BOOT_FLASH_QUADWORD_BYTES / sizeof(uint32_t)];
  uint32_t offset = 0U;
  HAL_StatusTypeDef status = HAL_OK;

  while ((offset < length) && (status == HAL_OK))
  {
    uint32_t copy = length - offset;

    if (copy > BOOT_FLASH_QUADWORD_BYTES)
    {
      copy = BOOT_FLASH_QUADWORD_BYTES;
    }

    memset(quadword, 0xFF, sizeof(quadword));
    memcpy((uint8_t *)quadword, &data[offset], copy);
    status = HAL_FLASH_Program(FLASH_TYPEPROGRAM_QUADWORD_NS,
                               address + offset,
                               (uint32_t)quadword);
    offset += copy;
  }

  return status;
}

static uint8_t Boot_VerifyTarget(uint32_t target_addr, uint32_t image_size, uint32_t expected_crc)
{
  const uint8_t *flash = (const uint8_t *)target_addr;
  uint32_t crc = 0xFFFFFFFFU;

  crc = Boot_Crc32Update(crc, flash, image_size);
  crc ^= 0xFFFFFFFFU;
  return (crc == expected_crc) ? 1U : 0U;
}

static void Boot_Fail(UART_HandleTypeDef *uart, const char *reason)
{
  (void)HAL_FLASH_Lock();
  Boot_SendByte(uart, BOOT_NAK);
  Boot_SendText(uart, reason);
  D991CN_LCD_DrawProgress(100U, 1U);
  D991CN_LCD_Flush();

  while (1)
  {
    __WFI();
  }
}
