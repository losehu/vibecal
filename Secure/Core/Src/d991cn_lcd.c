#include "d991cn_lcd.h"

#define D991CN_LCD_NOP                 0xE3U
#define D991CN_LCD_REVERSE_DATA_BITS   0U
#define D991CN_LCD_BUS_DELAY_LOOPS     96U
#define D991CN_LCD_USE_FAST_PAGE_FLUSH 1U

#define D991CN_LCD_DATA_GPIOB_MASK (LCD_DATA2_Pin | LCD_DATA3_Pin | LCD_DATA4_Pin | \
                                    LCD_DATA5_Pin | LCD_DATA6_Pin | LCD_DATA7_Pin)
#define D991CN_LCD_DATA_GPIOC_MASK (LCD_DATA0_Pin | LCD_DATA1_Pin)

#define LCD_CS_TAKE             0U
#define LCD_CS_KEEP             1U
#define LCD_CS_RELEASE          2U
#define LCD_CMD                 0U
#define LCD_DATA                1U

static uint8_t lcd_framebuffer[D991CN_LCD_FRAME_BYTES];
static uint8_t lcd_initialized = 0U;

static void D991CN_LCD_ResetPanel(void);
static void D991CN_LCD_BusWritePulse(uint8_t dc, uint8_t value);
static void D991CN_LCD_SetBusIdle(void);
static void D991CN_LCD_SetControlLinesForWrite(void);
static void D991CN_LCD_WriteDataBusOnly(uint8_t value);
static void D991CN_LCD_i8080Write(uint8_t flag, uint8_t dc, const void *buffer, uint32_t size);
static void D991CN_LCD_i8080WriteEx(uint8_t flag, uint8_t dc, uint8_t data, uint32_t size);
static void D991CN_LCD_WriteCommand(uint8_t command);
static void D991CN_LCD_DataBusOutput(void);
static void D991CN_LCD_FlushIconColumns(void);
static void D991CN_LCD_DrawPixel(uint32_t x, uint32_t y, uint8_t on);
static void D991CN_LCD_SetAllIcons(uint8_t on);
static uint32_t D991CN_LCD_MapDataBitsGPIOB(uint8_t value);
static uint32_t D991CN_LCD_MapDataBitsGPIOC(uint8_t value);
static void D991CN_LCD_BusDelay(void);

void D991CN_LCD_RunTest(D991CN_LCD_PrintFn print)
{
  D991CN_LCD_Init();
  if (print != 0)
  {
    print("LCD init OK\r\n");
    print("Display test: A5 entire ON, framebuffer 0xFF, then pattern loop\r\n");
  }

  D991CN_LCD_WriteCommand(0xA5U);
  HAL_Delay(2000U);
  D991CN_LCD_WriteCommand(0xA4U);

  D991CN_LCD_ClearBuffer(0xFFU);
  D991CN_LCD_Flush();
  HAL_Delay(1000U);

  D991CN_LCD_ClearBuffer(0x00U);
  D991CN_LCD_Flush();
  HAL_Delay(200U);

  D991CN_LCD_DrawPattern(0U);
  D991CN_LCD_Flush();
}

void D991CN_LCD_Init(void)
{
  static const uint8_t sequence01_pre[] = {
    0x88U, 0x88U, 0x88U, 0x88U, 0x93U,
    0xE3U,
    0xF8U, 0x00U
  };
  static const uint8_t power_2c = 0x2CU;
  static const uint8_t power_2e = 0x2EU;
  static const uint8_t power_2f = 0x2FU;
  static const uint8_t sequence12[] = {
    0x27U,
    0x81U, 0x25U,
    0x84U, 0x3FU,
    0x83U,
    0x10U, 0x00U,
    0x32U,
    0xA0U,
    0xC8U,
    0xA4U,
    0xAFU
  };
  static const uint8_t page_addr[] = {0xB0U, 0x10U, 0x00U};

  D991CN_LCD_ResetPanel();

  D991CN_LCD_i8080Write(LCD_CS_TAKE, LCD_CMD, sequence01_pre, sizeof(sequence01_pre));
  D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, &power_2c, 1U);
  HAL_Delay(50U);
  D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, &power_2e, 1U);
  HAL_Delay(50U);
  D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, &power_2f, 1U);
  HAL_Delay(465U);

  D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, sequence12, sizeof(sequence12));
  HAL_Delay(13U);

  D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, page_addr, sizeof(page_addr));
  D991CN_LCD_i8080WriteEx(LCD_CS_RELEASE, LCD_DATA, 0x00U, D991CN_LCD_FRAME_BYTES);
  HAL_Delay(1U);

  D991CN_LCD_ClearBuffer(0x00U);
  lcd_initialized = 1U;
}

void D991CN_LCD_RestoreBus(void)
{
  D991CN_LCD_DataBusOutput();
  D991CN_LCD_SetBusIdle();
}

static void D991CN_LCD_ResetPanel(void)
{
  D991CN_LCD_DataBusOutput();
  D991CN_LCD_SetControlLinesForWrite();

  D991CN_LCD_WriteDataBusOnly(0x00U);
  LCD_WR_GPIO_Port->BRR = LCD_WR_Pin;
  LCD_RS_GPIO_Port->BRR = LCD_RS_Pin;
  LCD_RST_GPIO_Port->BRR = LCD_RST_Pin;
  LCD_CS_GPIO_Port->BRR = LCD_CS_Pin;
  HAL_Delay(20U);

  D991CN_LCD_WriteDataBusOnly(0xFFU);
  LCD_WR_GPIO_Port->BSRR = LCD_WR_Pin;
  LCD_RS_GPIO_Port->BSRR = LCD_RS_Pin;
  LCD_RST_GPIO_Port->BSRR = LCD_RST_Pin;
  LCD_CS_GPIO_Port->BSRR = LCD_CS_Pin;
  HAL_Delay(13U);

  LCD_RST_GPIO_Port->BRR = LCD_RST_Pin;
  HAL_Delay(63U);
  LCD_RST_GPIO_Port->BSRR = LCD_RST_Pin;
  HAL_Delay(13U);

  D991CN_LCD_SetBusIdle();
}

static void D991CN_LCD_SetBusIdle(void)
{
  D991CN_LCD_SetControlLinesForWrite();
  LCD_CS_GPIO_Port->BSRR = LCD_CS_Pin;
  LCD_RS_GPIO_Port->BRR = LCD_RS_Pin;
  D991CN_LCD_WriteDataBusOnly(0x00U);
}

static void D991CN_LCD_SetControlLinesForWrite(void)
{
  LCD_WR_GPIO_Port->BSRR = LCD_WR_Pin;
}

static void D991CN_LCD_WriteDataBusOnly(uint8_t value)
{
#if D991CN_LCD_REVERSE_DATA_BITS
  value = (uint8_t)(((value & 0x55U) << 1) | ((value & 0xAAU) >> 1));
  value = (uint8_t)(((value & 0x33U) << 2) | ((value & 0xCCU) >> 2));
  value = (uint8_t)((value << 4) | (value >> 4));
#endif

  GPIOB->BSRR = ((uint32_t)D991CN_LCD_DATA_GPIOB_MASK << 16) | D991CN_LCD_MapDataBitsGPIOB(value);
  GPIOC->BSRR = ((uint32_t)D991CN_LCD_DATA_GPIOC_MASK << 16) | D991CN_LCD_MapDataBitsGPIOC(value);
}

static void D991CN_LCD_BusWritePulse(uint8_t dc, uint8_t value)
{
  if (dc != 0U)
  {
    LCD_RS_GPIO_Port->BSRR = LCD_RS_Pin;
  }
  else
  {
    LCD_RS_GPIO_Port->BRR = LCD_RS_Pin;
  }

  D991CN_LCD_WriteDataBusOnly(value);
  D991CN_LCD_BusDelay();
  LCD_WR_GPIO_Port->BRR = LCD_WR_Pin;
  D991CN_LCD_BusDelay();
  LCD_WR_GPIO_Port->BSRR = LCD_WR_Pin;
  D991CN_LCD_BusDelay();
}

static void D991CN_LCD_i8080Write(uint8_t flag, uint8_t dc, const void *buffer, uint32_t size)
{
  const uint8_t *bytes = (const uint8_t *)buffer;

  D991CN_LCD_SetControlLinesForWrite();

  if (flag == LCD_CS_TAKE)
  {
    LCD_CS_GPIO_Port->BRR = LCD_CS_Pin;
  }

  for (uint32_t i = 0U; i < size; i++)
  {
    D991CN_LCD_BusWritePulse(dc, bytes[i]);
  }

  if (flag == LCD_CS_RELEASE)
  {
    LCD_CS_GPIO_Port->BSRR = LCD_CS_Pin;
  }
}

static void D991CN_LCD_i8080WriteEx(uint8_t flag, uint8_t dc, uint8_t data, uint32_t size)
{
  D991CN_LCD_SetControlLinesForWrite();

  if (flag == LCD_CS_TAKE)
  {
    LCD_CS_GPIO_Port->BRR = LCD_CS_Pin;
  }

  for (uint32_t i = 0U; i < size; i++)
  {
    D991CN_LCD_BusWritePulse(dc, data);
  }

  if (flag == LCD_CS_RELEASE)
  {
    LCD_CS_GPIO_Port->BSRR = LCD_CS_Pin;
  }
}

static void D991CN_LCD_WriteCommand(uint8_t command)
{
  D991CN_LCD_i8080Write(LCD_CS_TAKE, LCD_CMD, &command, 1U);
  LCD_CS_GPIO_Port->BSRR = LCD_CS_Pin;
}

static void D991CN_LCD_DataBusOutput(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_HIGH;

  GPIO_InitStruct.Pin = D991CN_LCD_DATA_GPIOB_MASK;
  HAL_GPIO_Init(GPIOB, &GPIO_InitStruct);

  GPIO_InitStruct.Pin = D991CN_LCD_DATA_GPIOC_MASK;
  HAL_GPIO_Init(GPIOC, &GPIO_InitStruct);
}

void D991CN_LCD_Flush(void)
{
  const uint8_t nop = D991CN_LCD_NOP;
  const uint8_t *frame = lcd_framebuffer;
  uint8_t page_buffer[3];

  if (lcd_initialized == 0U)
  {
    return;
  }

  D991CN_LCD_i8080Write(LCD_CS_TAKE, LCD_CMD, &nop, 1U);
  for (uint32_t page = 0U; page < D991CN_LCD_PAGES; page++)
  {
#if D991CN_LCD_USE_FAST_PAGE_FLUSH
    page_buffer[0] = (uint8_t)(0xB0U + page);
    page_buffer[1] = 0x10U;
    page_buffer[2] = 0x00U;
    D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, page_buffer, sizeof(page_buffer));
    D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_DATA, frame, D991CN_LCD_WIDTH);
    frame += D991CN_LCD_WIDTH;
#else
    for (uint32_t column = 0U; column < D991CN_LCD_WIDTH; column++)
    {
      page_buffer[0] = (uint8_t)(0xB0U + page);
      page_buffer[1] = (uint8_t)(0x10U | ((column >> 4) & 0x0FU));
      page_buffer[2] = (uint8_t)(column & 0x0FU);
      D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, page_buffer, sizeof(page_buffer));
      D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_DATA, frame + column, 1U);
    }

    frame += D991CN_LCD_WIDTH;
#endif
  }
#if D991CN_LCD_USE_FAST_PAGE_FLUSH
  D991CN_LCD_FlushIconColumns();
#endif
  D991CN_LCD_i8080Write(LCD_CS_RELEASE, LCD_CMD, &nop, 1U);
}

static void D991CN_LCD_FlushIconColumns(void)
{
  static const uint8_t icon_columns[] = {
    7U, 15U, 23U, 31U, 47U,
    55U, 63U, 71U, 79U, 87U,
    95U, 103U, 111U, 127U, 135U,
    143U, 151U, 159U, 175U, 183U
  };
  uint8_t page_buffer[3];

  page_buffer[0] = 0xB0U;
  for (uint32_t i = 0U; i < (sizeof(icon_columns) / sizeof(icon_columns[0])); i++)
  {
    uint8_t column = icon_columns[i];

    page_buffer[1] = (uint8_t)(0x10U | ((column >> 4) & 0x0FU));
    page_buffer[2] = (uint8_t)(column & 0x0FU);
    D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_CMD, page_buffer, sizeof(page_buffer));
    D991CN_LCD_i8080Write(LCD_CS_KEEP, LCD_DATA, &lcd_framebuffer[column], 1U);
  }
}

void D991CN_LCD_ClearBuffer(uint8_t value)
{
  for (uint32_t i = 0U; i < D991CN_LCD_FRAME_BYTES; i++)
  {
    lcd_framebuffer[i] = value;
  }
}

void D991CN_LCD_LoadClasswizScreen(const uint8_t *screen_ram)
{
  static const uint8_t classwiz_icon_offsets[] = {
    0x00U, 0x01U, 0x02U, 0x03U, 0x05U,
    0x06U, 0x07U, 0x08U, 0x09U, 0x0AU,
    0x0BU, 0x0CU, 0x0DU, 0x0FU, 0x10U,
    0x11U, 0x12U, 0x13U, 0x15U, 0x16U
  };
  static const uint8_t physical_icon_columns[] = {
    7U, 15U, 23U, 31U, 47U,
    55U, 63U, 71U, 79U, 87U,
    95U, 103U, 111U, 127U, 135U,
    143U, 151U, 159U, 175U, 183U
  };

  if (screen_ram == 0)
  {
    return;
  }

  D991CN_LCD_ClearBuffer(0x00U);

  for (uint32_t i = 0U; i < (sizeof(classwiz_icon_offsets) / sizeof(classwiz_icon_offsets[0])); i++)
  {
    if ((screen_ram[classwiz_icon_offsets[i]] & 0x01U) != 0U)
    {
      D991CN_LCD_DrawPixel(physical_icon_columns[i], 0U, 1U);
    }
  }

  for (uint32_t y = 0U; y < D991CN_CLASSWIZ_ROWS; y++)
  {
    const uint8_t *row = screen_ram + ((y + 1U) * D991CN_CLASSWIZ_ROW_BYTES);

    for (uint32_t byte_x = 0U; byte_x < D991CN_CLASSWIZ_VISIBLE_BYTES; byte_x++)
    {
      uint8_t value = row[byte_x];
      for (uint32_t bit = 0U; bit < 8U; bit++)
      {
        if ((value & (uint8_t)(0x80U >> bit)) != 0U)
        {
          D991CN_LCD_DrawPixel((byte_x * 8U) + bit, y + 1U, 1U);
        }
      }
    }
  }
}

static void D991CN_LCD_DrawPixel(uint32_t x, uint32_t y, uint8_t on)
{
  uint32_t index;
  uint8_t mask;

  if ((x >= D991CN_LCD_WIDTH) || (y >= (D991CN_LCD_PAGES * 8U)))
  {
    return;
  }

  index = ((y >> 3) * D991CN_LCD_WIDTH) + x;
  mask = (uint8_t)(1U << (y & 0x07U));

  if (on != 0U)
  {
    lcd_framebuffer[index] |= mask;
  }
  else
  {
    lcd_framebuffer[index] &= (uint8_t)~mask;
  }
}

static void D991CN_LCD_SetAllIcons(uint8_t on)
{
  static const uint8_t icon_columns[] = {
    7U, 15U, 23U, 31U, 47U,
    55U, 63U, 71U, 79U, 87U,
    95U, 103U, 111U, 127U, 135U,
    143U, 151U, 159U, 175U, 183U
  };

  for (uint32_t i = 0U; i < (sizeof(icon_columns) / sizeof(icon_columns[0])); i++)
  {
    D991CN_LCD_DrawPixel(icon_columns[i], 0U, on);
  }
}

void D991CN_LCD_DrawPattern(uint32_t pattern)
{
  uint32_t mode = pattern & 0x03U;

  if (mode == 0U)
  {
    D991CN_LCD_ClearBuffer(0x00U);

    for (uint32_t x = 0U; x < D991CN_LCD_WIDTH; x++)
    {
      D991CN_LCD_DrawPixel(x, 1U, 1U);
      D991CN_LCD_DrawPixel(x, 63U, 1U);
    }

    for (uint32_t y = 1U; y < 64U; y++)
    {
      D991CN_LCD_DrawPixel(0U, y, 1U);
      D991CN_LCD_DrawPixel(D991CN_LCD_WIDTH - 1U, y, 1U);
    }

    for (uint32_t x = 8U; x < D991CN_LCD_WIDTH; x += 8U)
    {
      for (uint32_t y = 1U; y < 64U; y++)
      {
        D991CN_LCD_DrawPixel(x, y, 1U);
      }
    }

    for (uint32_t y = 8U; y < 64U; y += 8U)
    {
      for (uint32_t x = 0U; x < D991CN_LCD_WIDTH; x++)
      {
        D991CN_LCD_DrawPixel(x, y, 1U);
      }
    }
  }
  else
  {
    for (uint32_t page = 0U; page < D991CN_LCD_PAGES; page++)
    {
      for (uint32_t column = 0U; column < D991CN_LCD_WIDTH; column++)
      {
        uint8_t value;

        if (mode == 1U)
        {
          value = ((((column >> 3) + page) & 1U) != 0U) ? 0xAAU : 0x55U;
        }
        else if (mode == 2U)
        {
          value = (((column >> 4) & 1U) != 0U) ? 0xFFU : 0x00U;
        }
        else
        {
          value = (uint8_t)(1U << (((column >> 3) + page + pattern) & 0x07U));
        }

        lcd_framebuffer[(page * D991CN_LCD_WIDTH) + column] = value;
      }
    }
  }

  D991CN_LCD_SetAllIcons(1U);
}

void D991CN_LCD_DrawProgress(uint32_t percent, uint8_t failed)
{
  const uint32_t left = 16U;
  const uint32_t top = 24U;
  const uint32_t width = 160U;
  const uint32_t height = 16U;
  uint32_t fill;

  if (percent > 100U)
  {
    percent = 100U;
  }

  fill = ((width - 4U) * percent) / 100U;
  D991CN_LCD_ClearBuffer(0x00U);

  for (uint32_t x = left; x < (left + width); x++)
  {
    D991CN_LCD_DrawPixel(x, top, 1U);
    D991CN_LCD_DrawPixel(x, top + height - 1U, 1U);
  }

  for (uint32_t y = top; y < (top + height); y++)
  {
    D991CN_LCD_DrawPixel(left, y, 1U);
    D991CN_LCD_DrawPixel(left + width - 1U, y, 1U);
  }

  for (uint32_t x = 0U; x < fill; x++)
  {
    for (uint32_t y = top + 3U; y < (top + height - 3U); y++)
    {
      D991CN_LCD_DrawPixel(left + 2U + x, y, 1U);
    }
  }

  if (failed != 0U)
  {
    for (uint32_t i = 0U; i < 24U; i++)
    {
      D991CN_LCD_DrawPixel(84U + i, 48U + i / 2U, 1U);
      D991CN_LCD_DrawPixel(108U - i, 48U + i / 2U, 1U);
    }
  }

  D991CN_LCD_SetAllIcons((failed == 0U) ? 0U : 1U);
}

static uint32_t D991CN_LCD_MapDataBitsGPIOB(uint8_t value)
{
  uint32_t mapped = 0U;

  mapped |= ((value & 0x04U) != 0U) ? LCD_DATA2_Pin : 0U;
  mapped |= ((value & 0x08U) != 0U) ? LCD_DATA3_Pin : 0U;
  mapped |= ((value & 0x10U) != 0U) ? LCD_DATA4_Pin : 0U;
  mapped |= ((value & 0x20U) != 0U) ? LCD_DATA5_Pin : 0U;
  mapped |= ((value & 0x40U) != 0U) ? LCD_DATA6_Pin : 0U;
  mapped |= ((value & 0x80U) != 0U) ? LCD_DATA7_Pin : 0U;
  return mapped;
}

static uint32_t D991CN_LCD_MapDataBitsGPIOC(uint8_t value)
{
  uint32_t mapped = 0U;

  mapped |= ((value & 0x01U) != 0U) ? LCD_DATA0_Pin : 0U;
  mapped |= ((value & 0x02U) != 0U) ? LCD_DATA1_Pin : 0U;
  return mapped;
}

static void D991CN_LCD_BusDelay(void)
{
#if D991CN_LCD_BUS_DELAY_LOOPS > 0U
  for (volatile uint32_t i = 0U; i < D991CN_LCD_BUS_DELAY_LOOPS; i++)
  {
    __NOP();
  }
#else
  __NOP();
  __NOP();
  __NOP();
  __NOP();
#endif
}
