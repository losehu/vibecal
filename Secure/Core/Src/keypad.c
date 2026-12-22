#include "keypad.h"
#include "d991cn_lcd.h"

static uint8_t key_last_state[KEYPAD_ROWS][KEYPAD_COLS];
static uint8_t key_on_last_state;
static Keypad_PrintFn keypad_print;

static GPIO_TypeDef * const key_row_ports[KEYPAD_ROWS] = {
  KEY_ROW0_GPIO_Port, KEY_ROW1_GPIO_Port, KEY_ROW2_GPIO_Port, KEY_ROW3_GPIO_Port,
  KEY_ROW4_GPIO_Port, KEY_ROW5_GPIO_Port, KEY_ROW6_GPIO_Port
};
static const uint16_t key_row_pins[KEYPAD_ROWS] = {
  KEY_ROW0_Pin, KEY_ROW1_Pin, KEY_ROW2_Pin, KEY_ROW3_Pin,
  KEY_ROW4_Pin, KEY_ROW5_Pin, KEY_ROW6_Pin
};
static GPIO_TypeDef * const key_col_ports[KEYPAD_COLS] = {
  KEY_COL0_GPIO_Port, KEY_COL1_GPIO_Port, KEY_COL2_GPIO_Port, KEY_COL3_GPIO_Port,
  KEY_COL4_GPIO_Port, KEY_COL5_GPIO_Port, KEY_COL6_GPIO_Port
};
static const uint16_t key_col_pins[KEYPAD_COLS] = {
  KEY_COL0_Pin, KEY_COL1_Pin, KEY_COL2_Pin, KEY_COL3_Pin,
  KEY_COL4_Pin, KEY_COL5_Pin, KEY_COL6_Pin
};

static void Keypad_ConfigRowsInput(void);
static void Keypad_ConfigColsInput(void);
static void Keypad_ConfigOneRowOutputLow(uint32_t row);
static GPIO_PinState Keypad_ReadOnLevel(void);
static void Keypad_PrintOnDebug(GPIO_PinState on_level);
static void Keypad_PrintPress(uint32_t row, uint32_t col);
static void Keypad_PrintUint32(uint32_t value);

void Keypad_Init(Keypad_PrintFn print)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  keypad_print = print;

  __HAL_RCC_GPIOA_CLK_ENABLE();
  __HAL_RCC_GPIOB_CLK_ENABLE();
  __HAL_RCC_GPIOC_CLK_ENABLE();

  Keypad_ConfigColsInput();

  GPIO_InitStruct.Pin = KEY_ON_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_INPUT;
  GPIO_InitStruct.Pull = GPIO_PULLUP;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_LOW;
  HAL_GPIO_Init(KEY_ON_GPIO_Port, &GPIO_InitStruct);
  key_on_last_state = Keypad_GetOnState();

  Keypad_ConfigRowsInput();
  D991CN_LCD_RestoreBus();

  if (keypad_print != 0)
  {
    keypad_print("Keyboard scan ready\r\n");
  }
}

static void Keypad_ConfigRowsInput(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  GPIO_InitStruct.Mode = GPIO_MODE_INPUT;
  GPIO_InitStruct.Pull = GPIO_PULLUP;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_LOW;

  for (uint32_t row = 0U; row < KEYPAD_ROWS; row++)
  {
    GPIO_InitStruct.Pin = key_row_pins[row];
    HAL_GPIO_Init(key_row_ports[row], &GPIO_InitStruct);
  }
}

static void Keypad_ConfigColsInput(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  GPIO_InitStruct.Mode = GPIO_MODE_INPUT;
  GPIO_InitStruct.Pull = GPIO_PULLUP;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_LOW;

  for (uint32_t col = 0U; col < KEYPAD_COLS; col++)
  {
    GPIO_InitStruct.Pin = key_col_pins[col];
    HAL_GPIO_Init(key_col_ports[col], &GPIO_InitStruct);
  }
}

static void Keypad_ConfigOneRowOutputLow(uint32_t row)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};
  GPIO_TypeDef *port;
  uint16_t pin;

  port = key_row_ports[row];
  pin = key_row_pins[row];

  HAL_GPIO_WritePin(port, pin, GPIO_PIN_RESET);
  GPIO_InitStruct.Pin = pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_LOW;
  HAL_GPIO_Init(port, &GPIO_InitStruct);
}

static void Keypad_PrintUint32(uint32_t value)
{
  char buffer[11];
  uint32_t index = sizeof(buffer);

  if (keypad_print == 0)
  {
    return;
  }

  if (value == 0U)
  {
    keypad_print("0");
    return;
  }

  buffer[--index] = '\0';
  while ((value != 0U) && (index != 0U))
  {
    index--;
    buffer[index] = (char)('0' + (value % 10U));
    value /= 10U;
  }

  keypad_print(&buffer[index]);
}

static void Keypad_PrintPress(uint32_t row, uint32_t col)
{
  static const char * const key_names[KEYPAD_ROWS][KEYPAD_COLS] = {
    {"a/b", "(-)", "STO", "7", "4", "1", "0"},
    {"sqrt", ".,,,", "ENG", "8", "5", "2", "."},
    {"x^2", "x^-1", "(", "9", "6", "3", "x10^x"},
    {"x^n", "sin", ")", "DEL", "*", "+", "Ans"},
    {"log", "cos", "S<=>D", "AC", "/", "-", "="},
    {"jifen", "DOWN", "LEFT", "CALC", "OPTN", "SHIFT", "ALPHA"},
    {"UP", "RIGHT", "MENU", "x", "ln", "tan", "M+"}
  };

  if (keypad_print == 0)
  {
    return;
  }

  keypad_print("KEY row=");
  Keypad_PrintUint32(row);
  keypad_print(" col=");
  Keypad_PrintUint32(col);
  keypad_print(" ");
  keypad_print(key_names[row][col]);
  keypad_print("\r\n");
}

static GPIO_PinState Keypad_ReadOnLevel(void)
{
  return HAL_GPIO_ReadPin(KEY_ON_GPIO_Port, KEY_ON_Pin);
}

static void Keypad_PrintOnDebug(GPIO_PinState on_level)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};
  GPIO_PinState no_pull_level;
  GPIO_PinState pullup_level;

  if (keypad_print == 0)
  {
    return;
  }

  GPIO_InitStruct.Pin = KEY_ON_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_INPUT;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_LOW;
  HAL_GPIO_Init(KEY_ON_GPIO_Port, &GPIO_InitStruct);
  no_pull_level = Keypad_ReadOnLevel();

  GPIO_InitStruct.Pull = GPIO_PULLUP;
  HAL_GPIO_Init(KEY_ON_GPIO_Port, &GPIO_InitStruct);
  pullup_level = Keypad_ReadOnLevel();

  keypad_print("PA15=");
  keypad_print((on_level == GPIO_PIN_RESET) ? "LOW" : "HIGH");
  keypad_print(" NOPULL=");
  keypad_print((no_pull_level == GPIO_PIN_RESET) ? "LOW" : "HIGH");
  keypad_print(" PULLUP=");
  keypad_print((pullup_level == GPIO_PIN_RESET) ? "LOW" : "HIGH");
  keypad_print(" ON=");
  keypad_print((on_level == GPIO_PIN_RESET) ? "pressed" : "released");
  keypad_print("\r\n");
}

void Keypad_ScanTask(void)
{
  GPIO_PinState on_level = Keypad_ReadOnLevel();
  uint8_t on_pressed = (on_level == GPIO_PIN_RESET) ? 1U : 0U;

  Keypad_PrintOnDebug(on_level);

  if ((on_pressed != 0U) && (key_on_last_state == 0U) && (keypad_print != 0))
  {
    keypad_print("KEY ON\r\n");
  }
  key_on_last_state = on_pressed;

  for (uint32_t row = 0U; row < KEYPAD_ROWS; row++)
  {
    Keypad_ConfigRowsInput();
    Keypad_ConfigOneRowOutputLow(row);
    for (volatile uint32_t settle = 0U; settle < 200U; settle++)
    {
    }

    for (uint32_t col = 0U; col < KEYPAD_COLS; col++)
    {
      uint8_t pressed = (HAL_GPIO_ReadPin(key_col_ports[col], key_col_pins[col]) == GPIO_PIN_RESET) ? 1U : 0U;

      if ((pressed != 0U) && (key_last_state[row][col] == 0U))
      {
        Keypad_PrintPress(row, col);
      }

      key_last_state[row][col] = pressed;
    }
  }

  Keypad_ConfigRowsInput();
  D991CN_LCD_RestoreBus();
}

uint8_t Keypad_GetOnState(void)
{
  return (Keypad_ReadOnLevel() == GPIO_PIN_RESET) ? 1U : 0U;
}

void Keypad_GetState(uint8_t state[KEYPAD_ROWS][KEYPAD_COLS])
{
  if (state == 0)
  {
    return;
  }

  for (uint32_t row = 0U; row < KEYPAD_ROWS; row++)
  {
    for (uint32_t col = 0U; col < KEYPAD_COLS; col++)
    {
      state[row][col] = key_last_state[row][col];
    }
  }
}
