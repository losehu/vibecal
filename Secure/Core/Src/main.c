/* USER CODE BEGIN Header */
/**
  ******************************************************************************
  * @file           : main.c
  * @brief          : Main program body
  ******************************************************************************
  * @attention
  *
  * Copyright (c) 2026 STMicroelectronics.
  * All rights reserved.
  *
  * This software is licensed under terms that can be found in the LICENSE file
  * in the root directory of this software component.
  * If no LICENSE file comes with this software, it is provided AS-IS.
  *
  ******************************************************************************
  */
/* USER CODE END Header */
/* Includes ------------------------------------------------------------------*/
#include "main.h"

/* Private includes ----------------------------------------------------------*/
/* USER CODE BEGIN Includes */
#include "w25q128.h"
#include "d991cn_lcd.h"
#include "keypad.h"
#include "fx991cnx_emu.h"
#include "serial_bootloader.h"
#include "firmware_layout.h"
#include "stm32u5xx_ll_icache.h"

/* USER CODE END Includes */

/* Private typedef -----------------------------------------------------------*/
/* USER CODE BEGIN PTD */

/* USER CODE END PTD */

/* Private define ------------------------------------------------------------*/
/* USER CODE BEGIN PD */
#define QSPI_CLK_Pin   GPIO_PIN_3
#define QSPI_CLK_Port  GPIOA
#define QSPI_CS_Pin    GPIO_PIN_4
#define QSPI_CS_Port   GPIOA
#define QSPI_HOLD_Pin  GPIO_PIN_6
#define QSPI_HOLD_Port GPIOA
#define QSPI_WP_Pin    GPIO_PIN_7
#define QSPI_WP_Port   GPIOA
#define QSPI_MISO_Pin  GPIO_PIN_0
#define QSPI_MISO_Port GPIOB
#define QSPI_MOSI_Pin  GPIO_PIN_1
#define QSPI_MOSI_Port GPIOB

#define D991CN_LCD_DATA_GPIOB_MASK (LCD_DATA2_Pin | LCD_DATA3_Pin | LCD_DATA4_Pin | \
                                    LCD_DATA5_Pin | LCD_DATA6_Pin | LCD_DATA7_Pin)
#define D991CN_LCD_DATA_GPIOC_MASK (LCD_DATA0_Pin | LCD_DATA1_Pin)

#define EMU_POWER_OFF_DEBOUNCE_MS 120U
#define POWER_OFF_SHIFT_ROW     5U
#define POWER_OFF_SHIFT_COL     5U
#define BOOT_MENU_ROW           6U
#define BOOT_MENU_COL           2U
#define UART_DEBUG_ENABLED      0U


/* Non-secure Vector table to jump to (internal Flash Bank2 here)             */
/* Caution: address must correspond to non-secure internal Flash where is     */
/*          mapped in the non-secure vector table                             */
#define VTOR_TABLE_NS_START_ADDR  0x08100000UL

/* USER CODE END PD */

/* Private macro -------------------------------------------------------------*/
/* USER CODE BEGIN PM */

/* USER CODE END PM */

/* Private variables ---------------------------------------------------------*/
ADC_HandleTypeDef hadc1;

OSPI_HandleTypeDef hospi1;

UART_HandleTypeDef huart3;
DMA_HandleTypeDef hdma_usart3_rx;

/* USER CODE BEGIN PV */
static uint32_t ospi_clock_prescaler = 16U;
static uint8_t flash_test_tx[W25Q128_SECTOR_SIZE];
static uint8_t flash_test_rx[W25Q128_SECTOR_SIZE];

/* USER CODE END PV */

/* Private function prototypes -----------------------------------------------*/
static void NonSecure_Init(void);
static void SystemClock_Config(void);
static HAL_StatusTypeDef MX_ADC1_Init(void);
static void MX_GPIO_Init(void);
static void MX_GTZC_S_Init(void);
static void MX_OCTOSPI1_Init(void);
static void MX_USART3_UART_Init(void);
/* USER CODE BEGIN PFP */
/* UART power management: pull TX low when idle to avoid leakage into BLE chip */
static void UART_IdleLow(void);
static void UART_Activate(void);
static void UART_Print(const char *text);
static void UART_PrintHexByte(uint8_t value);
static void UART_PrintUint32(uint32_t value);
static void UART_PrintFixed1FromX10(uint32_t value_x10);
static void UART_PrintFixed4FromX10000(uint32_t value_x10000);
static void PrintJedecResult(const char *prefix, const uint8_t id[3]);
static HAL_StatusTypeDef ADC_ConfigChannel(uint32_t channel);
static HAL_StatusTypeDef ADC_ReadOnce(uint32_t *value);
static HAL_StatusTypeDef Battery_ReadAverageX10(uint32_t *average_x10);
static void Battery_PrintVoltage(uint32_t adc_average_x10);
static void QSPI_RunSpeedBenchmark(void);
static HAL_StatusTypeDef QSPI_ReInitWithPrescaler(uint32_t prescaler);
static HAL_StatusTypeDef QSPI_TestOnePrescaler(uint32_t prescaler);
static void UART_PrintRate(uint32_t bytes, uint32_t elapsed_ms);
static void QSPI_GPIO_ReadJedecId(uint8_t id[3]);
static uint8_t QSPI_GPIO_Transfer(uint8_t value);
static void QSPI_GPIO_ConfigForBitBang(void);
static void QSPI_GPIO_Delay(void);
static void Board_EarlyPowerHoldInit(void);
static void Board_SwitchPinsHiZ(void);
static void Board_PowerOff(void);
#if defined(STM_BOOTLOADER_BUILD)
static void Board_BleSwitchOn(void);
static void Bootloader_ReadStartupKeys(uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS]);
static uint8_t Bootloader_IsMenuHeld(const uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS]);
static uint8_t Bootloader_IsMicroPythonHeld(const uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS]);
static uint8_t Bootloader_IsAppValid(uint32_t app_addr);
static void Bootloader_JumpToApp(uint32_t app_addr);
#else
static uint8_t App_IsMicroPythonBootHeld(void);
static uint8_t App_IsImageValid(uint32_t app_addr);
static void App_JumpToImage(uint32_t app_addr);
#endif

/* USER CODE END PFP */

/* Private user code ---------------------------------------------------------*/
/* USER CODE BEGIN 0 */

/* USER CODE END 0 */

/**
  * @brief  The application entry point.
  * @retval int
  */
int main(void)
{
  /* SAU/IDAU, FPU and interrupts secure/non-secure allocation setup done */
  /* in SystemInit() based on partition_stm32u575xx.h file's definitions. */

  /* USER CODE BEGIN 1 */

  /* USER CODE END 1 */

  /* MCU Configuration--------------------------------------------------------*/

  /* Reset of all peripherals, Initializes the Flash interface and the Systick. */
  HAL_Init();
  // Enable ICACHE for performance
  LL_ICACHE_Enable();
  while (!LL_ICACHE_IsEnabled()) {}

  Board_EarlyPowerHoldInit();
  SystemClock_Config();

  /* USER CODE BEGIN Init */

  /* USER CODE END Init */

  /* GTZC initialisation */
  MX_GTZC_S_Init();

  /* USER CODE BEGIN SysInit */

  /* USER CODE END SysInit */

  /* Initialize all configured peripherals */
  MX_GPIO_Init();
  MX_USART3_UART_Init();
  UART_IdleLow();  /* TX low to prevent leakage via BLE RX */
  /* USER CODE BEGIN 2_PRE */
  UART_Print("\r\nBoot OK, D991CN LCD exact driver\r\n");
  UART_Print("SYSCLK=");
  UART_PrintUint32(HAL_RCC_GetSysClockFreq());
  UART_Print("\r\n");
  /* USER CODE END 2_PRE */
  /* USER CODE BEGIN 2 */
#if defined(STM_BOOTLOADER_BUILD)
  uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS];
  uint32_t selected_app_addr = FIRMWARE_FX991_SECURE_ADDR;

  HAL_GPIO_WritePin(LCD_CS_GPIO_Port, LCD_CS_Pin, GPIO_PIN_SET);
  Bootloader_ReadStartupKeys(key_state);
  if (Bootloader_IsMenuHeld(key_state) != 0U)
  {
    Board_BleSwitchOn();
    UART_Activate();
    SerialBootloader_Run(&huart3);
  }

  if (Bootloader_IsMicroPythonHeld(key_state) != 0U)
  {
    selected_app_addr = FIRMWARE_MICROPYTHON_SECURE_ADDR;
  }

  if (Bootloader_IsAppValid(selected_app_addr) == 0U)
  {
    Board_BleSwitchOn();
    UART_Activate();
    SerialBootloader_Run(&huart3);
  }

  Board_SwitchPinsHiZ();
  Bootloader_JumpToApp(selected_app_addr);

  while (1)
  {
    __WFI();
  }
#else
  uint32_t key_last_scan;
  uint32_t emu_power_off_since_ms = 0U;
  uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS];
  uint8_t emu_power_off_pending = 0U;

  HAL_GPIO_WritePin(LCD_CS_GPIO_Port, LCD_CS_Pin, GPIO_PIN_SET);
  if (App_IsMicroPythonBootHeld() != 0U)
  {
    App_JumpToImage(FIRMWARE_MICROPYTHON_SECURE_ADDR);
  }

  UART_Print("\r\nFX991CNX on STM32U575\r\n");
  FX991CNX_Init(0);
  Keypad_Init(0);
  key_last_scan = HAL_GetTick();
  Keypad_GetState(key_state);
  FX991CNX_SetKeyMatrix(key_state);
  FX991CNX_SetOnKey(Keypad_GetOnState());
  UART_Print("FX991CNX run loop ready\r\n");
  while (1)
  {
    uint32_t now = HAL_GetTick();

    if ((now - key_last_scan) >= KEYPAD_SCAN_INTERVAL_MS)
    {
      key_last_scan = now;
      Keypad_ScanTask();
      Keypad_GetState(key_state);
      FX991CNX_SetKeyMatrix(key_state);
      FX991CNX_SetOnKey(Keypad_GetOnState());
    }

    FX991CNX_Task(now);
    if (FX991CNX_IsPoweredOff() != 0U)
    {
      if (emu_power_off_pending == 0U)
      {
        emu_power_off_pending = 1U;
        emu_power_off_since_ms = now;
      }
      else if ((now - emu_power_off_since_ms) >= EMU_POWER_OFF_DEBOUNCE_MS)
      {
        Board_PowerOff();
      }
    }
    else
    {
      emu_power_off_pending = 0U;
    }
  }

  uint32_t lcd_pattern = 0U;
  uint8_t adc_ready = (MX_ADC1_Init() == HAL_OK) ? 1U : 0U;
  uint8_t gpio_jedec_id[3] = {0U};
  uint8_t jedec_id[3] = {0U};
  uint32_t battery_last_print = HAL_GetTick();
  uint32_t lcd_last_update = HAL_GetTick();

  UART_Print("\r\nW25Q128 QSPI test\r\n");

  QSPI_GPIO_ReadJedecId(gpio_jedec_id);
  PrintJedecResult("GPIO SPI ID: ", gpio_jedec_id);

  MX_OCTOSPI1_Init();
  if ((W25Q128_Init(&hospi1) == HAL_OK) &&
      (W25Q128_ReadJedecId(&hospi1, jedec_id) == HAL_OK))
  {
    PrintJedecResult("OSPI ID: ", jedec_id);
  }
  else
  {
    UART_Print("OSPI read failed\r\n");
  }

  QSPI_RunSpeedBenchmark();

  UART_Print("LCD pattern cycle + UART echo ready\r\n");
  while (1)
  {
    uint32_t now = HAL_GetTick();

    if ((adc_ready != 0U) && ((now - battery_last_print) >= 1000U))
    {
      uint32_t battery_average_x10 = 0U;
      battery_last_print = now;
      if (Battery_ReadAverageX10(&battery_average_x10) == HAL_OK)
      {
        Battery_PrintVoltage(battery_average_x10);
      }
      else
      {
        UART_Print("VBAT ADC read failed\r\n");
      }
    }

    if ((now - lcd_last_update) >= D991CN_LCD_PATTERN_MS)
    {
      lcd_last_update = now;
      lcd_pattern++;
      D991CN_LCD_DrawPattern(lcd_pattern);
      D991CN_LCD_Flush();
    }

    uint32_t uart_isr = USART3->ISR;

    if ((uart_isr & (USART_ISR_ORE | USART_ISR_FE | USART_ISR_NE | USART_ISR_PE)) != 0U)
    {
      USART3->ICR = USART_ICR_ORECF | USART_ICR_FECF | USART_ICR_NECF | USART_ICR_PECF;
    }

    if ((uart_isr & USART_ISR_RXNE_RXFNE) != 0U)
    {
      uint8_t uart_rx = (uint8_t)USART3->RDR;
      while ((USART3->ISR & USART_ISR_TXE_TXFNF) == 0U)
      {
      }
      USART3->TDR = uart_rx;
    }
  }

#endif
  /* USER CODE END 2 */

  /*************** Setup and jump to non-secure *******************************/

  NonSecure_Init();

  /* Non-secure software does not return, this code is not executed */

  /* Infinite loop */
  /* USER CODE BEGIN WHILE */
  while (1)
  {
    /* USER CODE END WHILE */

    /* USER CODE BEGIN 3 */
  }
  /* USER CODE END 3 */
}

/**
  * @brief  Non-secure call function
  *         This function is responsible for Non-secure initialization and switch
  *         to non-secure state
  * @retval None
  */
static void NonSecure_Init(void)
{
  funcptr_NS NonSecure_ResetHandler;

  SCB_NS->VTOR = VTOR_TABLE_NS_START_ADDR;

  /* Set non-secure main stack (MSP_NS) */
  __TZ_set_MSP_NS((*(uint32_t *)VTOR_TABLE_NS_START_ADDR));

  /* Get non-secure reset handler */
  NonSecure_ResetHandler = (funcptr_NS)(*((uint32_t *)((VTOR_TABLE_NS_START_ADDR) + 4U)));

  /* Start non-secure state software application */
  NonSecure_ResetHandler();
}

/**
  * @brief GTZC_S Initialization Function
  * @param None
  * @retval None
  */
static void MX_GTZC_S_Init(void)
{

  /* USER CODE BEGIN GTZC_S_Init 0 */

  /* USER CODE END GTZC_S_Init 0 */

  MPCBB_ConfigTypeDef MPCBB_Area_Desc = {0};

  /* USER CODE BEGIN GTZC_S_Init 1 */

  /* USER CODE END GTZC_S_Init 1 */
  /* SRAM3 becomes nonsecure below while the secure image still uses its
     secure-alias stack. RM0456 requires SRWILADIS=1 for those secure data
     reads/writes; execution from a nonsecure block remains illegal. */
  MPCBB_Area_Desc.SecureRWIllegalMode = GTZC_MPCBB_SRWILADIS_DISABLE;
  MPCBB_Area_Desc.InvertSecureState = GTZC_MPCBB_INVSECSTATE_NOT_INVERTED;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[0] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[1] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[2] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[3] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[4] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[5] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[6] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[7] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[8] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[9] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[10] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[11] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[12] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[13] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[14] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[15] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[16] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[17] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[18] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[19] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[20] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[21] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[22] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[23] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[24] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[25] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[26] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[27] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[28] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[29] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[30] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_SecConfig_array[31] =   0x00000000;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[0] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[1] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[2] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[3] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[4] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[5] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[6] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[7] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[8] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[9] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[10] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[11] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[12] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[13] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[14] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[15] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[16] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[17] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[18] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[19] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[20] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[21] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[22] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[23] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[24] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[25] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[26] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[27] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[28] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[29] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[30] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_PrivConfig_array[31] =   0xFFFFFFFF;
  MPCBB_Area_Desc.AttributeConfig.MPCBB_LockConfig_array[0] =   0x00000000;
  /* HAL writes CR after SECCFGR. Enable the data-access exception first so
     changing the superblock that contains the live secure stack is atomic
     from the software-visible security policy. */
  SET_BIT(GTZC_MPCBB3->CR, GTZC_MPCBB_CR_SRWILADIS_Msk);
  if (HAL_GTZC_MPCBB_ConfigMem(SRAM3_BASE, &MPCBB_Area_Desc) != HAL_OK)
  {
    Error_Handler();
  }
  /* USER CODE BEGIN GTZC_S_Init 2 */

  /* USER CODE END GTZC_S_Init 2 */

}

/**
  * @brief ADC1 Initialization Function
  * @param None
  * @retval None
  */
static HAL_StatusTypeDef MX_ADC1_Init(void)
{
  hadc1.Instance = ADC1;
  hadc1.Init.ClockPrescaler = ADC_CLOCK_ASYNC_DIV2;
  hadc1.Init.Resolution = ADC_RESOLUTION_12B;
  hadc1.Init.GainCompensation = 0;
  hadc1.Init.ScanConvMode = ADC_SCAN_DISABLE;
  hadc1.Init.EOCSelection = ADC_EOC_SINGLE_CONV;
  hadc1.Init.LowPowerAutoWait = DISABLE;
  hadc1.Init.ContinuousConvMode = DISABLE;
  hadc1.Init.NbrOfConversion = 1;
  hadc1.Init.DiscontinuousConvMode = DISABLE;
  hadc1.Init.ExternalTrigConv = ADC_SOFTWARE_START;
  hadc1.Init.ExternalTrigConvEdge = ADC_EXTERNALTRIGCONVEDGE_NONE;
  hadc1.Init.DMAContinuousRequests = DISABLE;
  hadc1.Init.TriggerFrequencyMode = ADC_TRIGGER_FREQ_HIGH;
  hadc1.Init.Overrun = ADC_OVR_DATA_OVERWRITTEN;
  hadc1.Init.LeftBitShift = ADC_LEFTBITSHIFT_NONE;
  hadc1.Init.ConversionDataManagement = ADC_CONVERSIONDATA_DR;
  hadc1.Init.OversamplingMode = DISABLE;
  if (HAL_ADC_Init(&hadc1) != HAL_OK)
  {
    return HAL_ERROR;
  }

  if (ADC_ConfigChannel(ADC_CHANNEL_6) != HAL_OK)
  {
    return HAL_ERROR;
  }

  if (HAL_ADCEx_Calibration_Start(&hadc1, ADC_CALIB_OFFSET, ADC_SINGLE_ENDED) != HAL_OK)
  {
    return HAL_ERROR;
  }

  return HAL_OK;
}

/**
  * @brief OCTOSPI1 Initialization Function
  * @param None
  * @retval None
  */
static void MX_OCTOSPI1_Init(void)
{
  OSPIM_CfgTypeDef sOspiManagerCfg = {0};

  hospi1.Instance = OCTOSPI1;
  hospi1.Init.FifoThreshold = 1U;
  hospi1.Init.DualQuad = HAL_OSPI_DUALQUAD_DISABLE;
  hospi1.Init.MemoryType = HAL_OSPI_MEMTYPE_MACRONIX;
  hospi1.Init.DeviceSize = 24U;
  hospi1.Init.ChipSelectHighTime = 2U;
  hospi1.Init.FreeRunningClock = HAL_OSPI_FREERUNCLK_DISABLE;
  hospi1.Init.ClockMode = HAL_OSPI_CLOCK_MODE_0;
  hospi1.Init.WrapSize = HAL_OSPI_WRAP_NOT_SUPPORTED;
  hospi1.Init.ClockPrescaler = ospi_clock_prescaler;
  hospi1.Init.SampleShifting = HAL_OSPI_SAMPLE_SHIFTING_NONE;
  hospi1.Init.DelayHoldQuarterCycle = HAL_OSPI_DHQC_DISABLE;
  hospi1.Init.ChipSelectBoundary = 0U;
  hospi1.Init.DelayBlockBypass = HAL_OSPI_DELAY_BLOCK_BYPASSED;
  hospi1.Init.MaxTran = 0U;
  hospi1.Init.Refresh = 0U;
  if (HAL_OSPI_Init(&hospi1) != HAL_OK)
  {
    Error_Handler();
  }

  sOspiManagerCfg.ClkPort = 1U;
  sOspiManagerCfg.DQSPort = 0U;
  sOspiManagerCfg.NCSPort = 1U;
  sOspiManagerCfg.IOLowPort = HAL_OSPIM_IOPORT_1_LOW;
  sOspiManagerCfg.IOHighPort = HAL_OSPIM_IOPORT_NONE;
  sOspiManagerCfg.Req2AckTime = 1U;
  if (HAL_OSPIM_Config(&hospi1, &sOspiManagerCfg, HAL_OSPI_TIMEOUT_DEFAULT_VALUE) != HAL_OK)
  {
    Error_Handler();
  }
}

/**
  * @brief USART3 Initialization Function
  * @param None
  * @retval None
  */
static void MX_USART3_UART_Init(void)
{

  /* USER CODE BEGIN USART3_Init 0 */

  /* USER CODE END USART3_Init 0 */

  /* USER CODE BEGIN USART3_Init 1 */

  /* USER CODE END USART3_Init 1 */
  huart3.Instance = USART3;
  huart3.Init.BaudRate = 460800;
  huart3.Init.WordLength = UART_WORDLENGTH_8B;
  huart3.Init.StopBits = UART_STOPBITS_1;
  huart3.Init.Parity = UART_PARITY_NONE;
  huart3.Init.Mode = UART_MODE_TX_RX;
  huart3.Init.HwFlowCtl = UART_HWCONTROL_NONE;
  huart3.Init.OverSampling = UART_OVERSAMPLING_16;
  huart3.Init.OneBitSampling = UART_ONE_BIT_SAMPLE_DISABLE;
  huart3.Init.ClockPrescaler = UART_PRESCALER_DIV1;
  huart3.AdvancedInit.AdvFeatureInit = UART_ADVFEATURE_NO_INIT;
  if (HAL_UART_Init(&huart3) != HAL_OK)
  {
    Error_Handler();
  }
  if (HAL_UARTEx_SetTxFifoThreshold(&huart3, UART_TXFIFO_THRESHOLD_1_8) != HAL_OK)
  {
    Error_Handler();
  }
  if (HAL_UARTEx_SetRxFifoThreshold(&huart3, UART_RXFIFO_THRESHOLD_1_8) != HAL_OK)
  {
    Error_Handler();
  }
  if (HAL_UARTEx_DisableFifoMode(&huart3) != HAL_OK)
  {
    Error_Handler();
  }
  /* USER CODE BEGIN USART3_Init 2 */

  /* USER CODE END USART3_Init 2 */

}

/**
  * @brief GPIO Initialization Function
  * @param None
  * @retval None
  */
static void MX_GPIO_Init(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};
  /* USER CODE BEGIN MX_GPIO_Init_1 */

  /* USER CODE END MX_GPIO_Init_1 */

  /* GPIO Ports Clock Enable */
  __HAL_RCC_GPIOA_CLK_ENABLE();
  __HAL_RCC_GPIOB_CLK_ENABLE();
  __HAL_RCC_GPIOC_CLK_ENABLE();
  __HAL_RCC_GPIOD_CLK_ENABLE();

  /*Configure GPIO pin Output Level */
  HAL_GPIO_WritePin(LCD_CS_GPIO_Port, LCD_CS_Pin, GPIO_PIN_SET);

  /*Configure GPIO pin Output Level */
  HAL_GPIO_WritePin(LCD_RST_GPIO_Port, LCD_RST_Pin, GPIO_PIN_SET);

  /*Configure GPIO pin Output Level */
  HAL_GPIO_WritePin(LCD_RS_GPIO_Port, LCD_RS_Pin, GPIO_PIN_RESET);

  /*Configure GPIO pin Output Level */
  HAL_GPIO_WritePin(GPIOB, D991CN_LCD_DATA_GPIOB_MASK, GPIO_PIN_RESET);

  /*Configure GPIO pin Output Level */
  HAL_GPIO_WritePin(GPIOC, D991CN_LCD_DATA_GPIOC_MASK, GPIO_PIN_RESET);

  /*Configure GPIO pin Output Level */
  HAL_GPIO_WritePin(PWR_HOLD_GPIO_Port, PWR_HOLD_Pin, GPIO_PIN_SET);
  /*Configure GPIO pin Output Level */
  HAL_GPIO_WritePin(GPIOC, LCD_WR_Pin, GPIO_PIN_SET);

  /*Configure GPIO pin : LCD_CS_Pin */
  GPIO_InitStruct.Pin = LCD_CS_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_HIGH;
  HAL_GPIO_Init(GPIOA, &GPIO_InitStruct);

  Board_SwitchPinsHiZ();

  /*Configure GPIO pins : LCD_DATA2_Pin..LCD_DATA7_Pin LCD_RS_Pin PWR_HOLD_Pin */
  GPIO_InitStruct.Pin = D991CN_LCD_DATA_GPIOB_MASK | LCD_RS_Pin | PWR_HOLD_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_HIGH;
  HAL_GPIO_Init(GPIOB, &GPIO_InitStruct);

  /*Configure GPIO pins : LCD_DATA0_Pin LCD_DATA1_Pin LCD_WR_Pin */
  GPIO_InitStruct.Pin = D991CN_LCD_DATA_GPIOC_MASK | LCD_WR_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_HIGH;
  HAL_GPIO_Init(GPIOC, &GPIO_InitStruct);

  /*Configure GPIO pin : LCD_RST_Pin */
  GPIO_InitStruct.Pin = LCD_RST_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_HIGH;
  HAL_GPIO_Init(LCD_RST_GPIO_Port, &GPIO_InitStruct);

  /* USER CODE BEGIN MX_GPIO_Init_2 */

  /* USER CODE END MX_GPIO_Init_2 */
}

/* USER CODE BEGIN 4 */
static void UART_IdleLow(void)
{
  GPIO_InitTypeDef gpio = {0};
  HAL_UART_DeInit(&huart3);
  gpio.Pin = GPIO_PIN_10;
  gpio.Mode = GPIO_MODE_OUTPUT_PP;
  gpio.Pull = GPIO_NOPULL;
  gpio.Speed = GPIO_SPEED_FREQ_LOW;
  HAL_GPIO_Init(GPIOC, &gpio);
  HAL_GPIO_WritePin(GPIOC, GPIO_PIN_10, GPIO_PIN_RESET);
}

static void UART_Activate(void)
{
  MX_USART3_UART_Init();
}

static void SystemClock_Config(void)
{
  RCC_OscInitTypeDef RCC_OscInitStruct = {0};
  RCC_ClkInitTypeDef RCC_ClkInitStruct = {0};

  if (HAL_PWREx_ControlVoltageScaling(PWR_REGULATOR_VOLTAGE_SCALE1) != HAL_OK)
  {
    Error_Handler();
  }

  // HSE 25MHz -> PLL -> 160MHz SYSCLK. Keep HSI16 running because the ADC
  // MSP selects RCC_ADCDACCLKSOURCE_HSI; without this the real ADC calibration
  // state machine has no kernel clock and cannot complete.
  RCC_OscInitStruct.OscillatorType = RCC_OSCILLATORTYPE_HSE |
                                     RCC_OSCILLATORTYPE_HSI;
  RCC_OscInitStruct.HSEState = RCC_HSE_ON;
  RCC_OscInitStruct.HSIState = RCC_HSI_ON;
  RCC_OscInitStruct.HSICalibrationValue = RCC_HSICALIBRATION_DEFAULT;
  RCC_OscInitStruct.PLL.PLLState = RCC_PLL_ON;
  RCC_OscInitStruct.PLL.PLLSource = RCC_PLLSOURCE_HSE;
  RCC_OscInitStruct.PLL.PLLM = 5;
  RCC_OscInitStruct.PLL.PLLN = 64;
  RCC_OscInitStruct.PLL.PLLP = 2;
  RCC_OscInitStruct.PLL.PLLQ = 2;
  RCC_OscInitStruct.PLL.PLLR = 2;
  RCC_OscInitStruct.PLL.PLLRGE = RCC_PLLVCIRANGE_1;
  RCC_OscInitStruct.PLL.PLLFRACN = 0;
  if (HAL_RCC_OscConfig(&RCC_OscInitStruct) != HAL_OK)
  {
    Error_Handler();
  }

  RCC_ClkInitStruct.ClockType = RCC_CLOCKTYPE_HCLK | RCC_CLOCKTYPE_SYSCLK |
                                RCC_CLOCKTYPE_PCLK1 | RCC_CLOCKTYPE_PCLK2 |
                                RCC_CLOCKTYPE_PCLK3;
  RCC_ClkInitStruct.SYSCLKSource = RCC_SYSCLKSOURCE_PLLCLK;
  RCC_ClkInitStruct.AHBCLKDivider = RCC_SYSCLK_DIV1;
  RCC_ClkInitStruct.APB1CLKDivider = RCC_HCLK_DIV1;
  RCC_ClkInitStruct.APB2CLKDivider = RCC_HCLK_DIV1;
  RCC_ClkInitStruct.APB3CLKDivider = RCC_HCLK_DIV1;

  // 5 wait states for 160MHz (RM0481 Table 37)
  if (HAL_RCC_ClockConfig(&RCC_ClkInitStruct, FLASH_LATENCY_5) != HAL_OK)
  {
    Error_Handler();
  }
}

static void Board_EarlyPowerHoldInit(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  __HAL_RCC_GPIOA_CLK_ENABLE();
  __HAL_RCC_GPIOB_CLK_ENABLE();

  HAL_GPIO_WritePin(PWR_HOLD_GPIO_Port, PWR_HOLD_Pin, GPIO_PIN_SET);

  GPIO_InitStruct.Pin = PWR_HOLD_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_HIGH;
  HAL_GPIO_Init(PWR_HOLD_GPIO_Port, &GPIO_InitStruct);

  Board_SwitchPinsHiZ();
}

static void Board_SwitchPinsHiZ(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  __HAL_RCC_GPIOA_CLK_ENABLE();
  __HAL_RCC_GPIOB_CLK_ENABLE();

  GPIO_InitStruct.Mode = GPIO_MODE_ANALOG;
  GPIO_InitStruct.Pull = GPIO_NOPULL;

  GPIO_InitStruct.Pin = BAT_ADC_SWITCH_Pin;
  HAL_GPIO_Init(BAT_ADC_SWITCH_GPIO_Port, &GPIO_InitStruct);

#if defined(STM_BOOTLOADER_BUILD)
  GPIO_InitStruct.Pin = BLE_SWITCH_Pin;
  HAL_GPIO_Init(BLE_SWITCH_GPIO_Port, &GPIO_InitStruct);
#endif
}

#if defined(STM_BOOTLOADER_BUILD)
static void Board_BleSwitchOn(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  __HAL_RCC_GPIOB_CLK_ENABLE();
  HAL_GPIO_WritePin(BLE_SWITCH_GPIO_Port, BLE_SWITCH_Pin, GPIO_PIN_SET);
  GPIO_InitStruct.Pin = BLE_SWITCH_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_HIGH;
  HAL_GPIO_Init(BLE_SWITCH_GPIO_Port, &GPIO_InitStruct);
  HAL_GPIO_WritePin(BLE_SWITCH_GPIO_Port, BLE_SWITCH_Pin, GPIO_PIN_SET);
  HAL_Delay(1200U);
}
#endif

static void Board_PowerOff(void)
{
  UART_Print("FX991CNX firmware powered off: PWR_HOLD_Pin -> LOW\r\n");
  HAL_GPIO_WritePin(PWR_HOLD_GPIO_Port, PWR_HOLD_Pin, GPIO_PIN_RESET);

  while (1)
  {
    __WFI();
  }
}

#if defined(STM_BOOTLOADER_BUILD)
static void Bootloader_ReadStartupKeys(uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS])
{
  Keypad_Init(0);

  for (uint32_t row = 0U; row < KEYPAD_ROWS; row++)
  {
    for (uint32_t col = 0U; col < KEYPAD_COLS; col++)
    {
      key_state[row][col] = 0U;
    }
  }

  HAL_Delay(80U);
  for (uint32_t sample = 0U; sample < 25U; sample++)
  {
    uint8_t sample_state[KEYPAD_ROWS][KEYPAD_COLS];

    Keypad_ScanTask();
    Keypad_GetState(sample_state);
    for (uint32_t row = 0U; row < KEYPAD_ROWS; row++)
    {
      for (uint32_t col = 0U; col < KEYPAD_COLS; col++)
      {
        key_state[row][col] |= sample_state[row][col];
      }
    }
    HAL_Delay(20U);
  }
}

static uint8_t Bootloader_IsMenuHeld(const uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS])
{
  return key_state[BOOT_MENU_ROW][BOOT_MENU_COL];
}

static uint8_t Bootloader_IsMicroPythonHeld(const uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS])
{
  return key_state[POWER_OFF_SHIFT_ROW][POWER_OFF_SHIFT_COL];
}

static uint8_t Bootloader_IsAppValid(uint32_t app_addr)
{
  uint32_t app_msp = *(uint32_t *)app_addr;
  uint32_t app_reset = *(uint32_t *)(app_addr + 4U);
  uint32_t app_end = FIRMWARE_FLASH_SECURE_BASE + FIRMWARE_FLASH_SIZE_BYTES;

  if ((app_msp < 0x30000000UL) || (app_msp > 0x300C0000UL))
  {
    return 0U;
  }

  if ((app_reset < app_addr) || (app_reset >= app_end) || ((app_reset & 1U) == 0U))
  {
    return 0U;
  }

  return 1U;
}

static void Bootloader_JumpToApp(uint32_t app_addr)
{
  typedef void (*AppEntryFn)(void);
  uint32_t app_msp = *(uint32_t *)app_addr;
  uint32_t app_reset = *(uint32_t *)(app_addr + 4U);
  AppEntryFn app_entry = (AppEntryFn)app_reset;

  HAL_UART_DeInit(&huart3);
  HAL_DeInit();
  /* A direct image branch is not a hardware reset. Return SYSCLK/PLL/HSE and
     SysTick to the documented reset clock state before the destination's
     SystemInit runs; otherwise its reset-only RCC write sequence can attempt
     to disable the PLL that is still feeding the core. */
  if (HAL_RCC_DeInit() != HAL_OK)
  {
    Error_Handler();
  }
  __disable_irq();

  SysTick->CTRL = 0U;
  SysTick->LOAD = 0U;
  SysTick->VAL = 0U;

  for (uint32_t i = 0U; i < 8U; i++)
  {
    NVIC->ICER[i] = 0xFFFFFFFFUL;
    NVIC->ICPR[i] = 0xFFFFFFFFUL;
  }

  SCB->VTOR = app_addr;
  __DSB();
  __ISB();
  __set_MSP(app_msp);
  __enable_irq();
  app_entry();
}
#else
static uint8_t App_IsMicroPythonBootHeld(void)
{
  uint8_t key_state[KEYPAD_ROWS][KEYPAD_COLS];

  Keypad_Init(0);
  HAL_Delay(80U);
  for (uint32_t sample = 0U; sample < 25U; sample++)
  {
    Keypad_ScanTask();
    Keypad_GetState(key_state);
    if (key_state[POWER_OFF_SHIFT_ROW][POWER_OFF_SHIFT_COL] != 0U)
    {
      return App_IsImageValid(FIRMWARE_MICROPYTHON_SECURE_ADDR);
    }
    HAL_Delay(20U);
  }

  return 0U;
}

static uint8_t App_IsImageValid(uint32_t app_addr)
{
  uint32_t app_msp = *(uint32_t *)app_addr;
  uint32_t app_reset = *(uint32_t *)(app_addr + 4U);
  uint32_t app_end = FIRMWARE_FLASH_SECURE_BASE + FIRMWARE_FLASH_SIZE_BYTES;

  if ((app_msp < 0x30000000UL) || (app_msp > 0x300C0000UL))
  {
    return 0U;
  }

  if ((app_reset < app_addr) || (app_reset >= app_end) || ((app_reset & 1U) == 0U))
  {
    return 0U;
  }

  return 1U;
}

static void App_JumpToImage(uint32_t app_addr)
{
  typedef void (*AppEntryFn)(void);
  uint32_t app_msp = *(uint32_t *)app_addr;
  uint32_t app_reset = *(uint32_t *)(app_addr + 4U);
  AppEntryFn app_entry = (AppEntryFn)app_reset;

  HAL_UART_DeInit(&huart3);
  HAL_DeInit();
  /* Keep the MicroPython handoff equivalent to a reset-time clock entry too. */
  if (HAL_RCC_DeInit() != HAL_OK)
  {
    Error_Handler();
  }
  __disable_irq();

  SysTick->CTRL = 0U;
  SysTick->LOAD = 0U;
  SysTick->VAL = 0U;

  for (uint32_t i = 0U; i < 8U; i++)
  {
    NVIC->ICER[i] = 0xFFFFFFFFUL;
    NVIC->ICPR[i] = 0xFFFFFFFFUL;
  }

  SCB->VTOR = app_addr;
  __DSB();
  __ISB();
  __set_MSP(app_msp);
  __enable_irq();
  app_entry();
}
#endif

static void UART_Print(const char *text)
{
  UART_Activate();
  const char *end = text;

  if (UART_DEBUG_ENABLED == 0U)
  {
    UART_IdleLow();
    return;
  }

  while (*end != '\0')
  {
    end++;
  }

  (void)HAL_UART_Transmit(&huart3, (uint8_t *)text, (uint16_t)(end - text), HAL_MAX_DELAY);
  UART_IdleLow();
}

static void UART_PrintHexByte(uint8_t value)
{
  UART_Activate();
  static const char hex[] = "0123456789ABCDEF";
  char out[2];

  if (UART_DEBUG_ENABLED == 0U)
  {
    UART_IdleLow();
    return;
  }

  out[0] = hex[(value >> 4) & 0x0FU];
  out[1] = hex[value & 0x0FU];
  (void)HAL_UART_Transmit(&huart3, (uint8_t *)out, sizeof(out), HAL_MAX_DELAY);
  UART_IdleLow();
}

static void UART_PrintUint32(uint32_t value)
{
  char buffer[10];
  uint32_t index = sizeof(buffer);

  if (UART_DEBUG_ENABLED == 0U)
  {
    return;
  }

  if (value == 0U)
  {
    UART_Print("0");
    return;
  }

  while ((value != 0U) && (index != 0U))
  {
    index--;
    buffer[index] = (char)('0' + (value % 10U));
    value /= 10U;
  }

  (void)HAL_UART_Transmit(&huart3, (uint8_t *)&buffer[index], (uint16_t)(sizeof(buffer) - index), HAL_MAX_DELAY);
}

static void UART_PrintFixed1FromX10(uint32_t value_x10)
{
  UART_PrintUint32(value_x10 / 10U);
  UART_Print(".");
  UART_PrintUint32(value_x10 % 10U);
}

static void UART_PrintFixed4FromX10000(uint32_t value_x10000)
{
  char frac[4];
  uint32_t frac_value = value_x10000 % 10000U;

  if (UART_DEBUG_ENABLED == 0U)
  {
    return;
  }

  UART_PrintUint32(value_x10000 / 10000U);
  UART_Print(".");
  frac[0] = (char)('0' + (frac_value / 1000U));
  frac[1] = (char)('0' + ((frac_value / 100U) % 10U));
  frac[2] = (char)('0' + ((frac_value / 10U) % 10U));
  frac[3] = (char)('0' + (frac_value % 10U));
  (void)HAL_UART_Transmit(&huart3, (uint8_t *)frac, sizeof(frac), HAL_MAX_DELAY);
}

static void PrintJedecResult(const char *prefix, const uint8_t id[3])
{
  UART_Print(prefix);
  UART_PrintHexByte(id[0]);
  UART_Print(" ");
  UART_PrintHexByte(id[1]);
  UART_Print(" ");
  UART_PrintHexByte(id[2]);

  if ((id[0] == W25Q128_JEDEC_MANUFACTURER_ID) &&
      (id[1] == W25Q128_JEDEC_MEMORY_TYPE) &&
      (id[2] == W25Q128_JEDEC_CAPACITY))
  {
    UART_Print(" OK\r\n");
  }
  else
  {
    UART_Print(" unexpected\r\n");
  }
}

static HAL_StatusTypeDef Battery_ReadAverageX10(uint32_t *average_x10)
{
  uint32_t sum = 0U;
  uint32_t raw;
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  GPIO_InitStruct.Pin = BAT_ADC_SWITCH_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_LOW;
  HAL_GPIO_WritePin(BAT_ADC_SWITCH_GPIO_Port, BAT_ADC_SWITCH_Pin, GPIO_PIN_SET);
  HAL_GPIO_Init(BAT_ADC_SWITCH_GPIO_Port, &GPIO_InitStruct);
  HAL_Delay(5U);

  if (ADC_ConfigChannel(ADC_CHANNEL_6) != HAL_OK)
  {
    Board_SwitchPinsHiZ();
    return HAL_ERROR;
  }

  for (uint32_t i = 0U; i < 10U; i++)
  {
    if (ADC_ReadOnce(&raw) != HAL_OK)
    {
      Board_SwitchPinsHiZ();
      return HAL_ERROR;
    }

    sum += raw;
    HAL_Delay(100U);
  }

  *average_x10 = sum;
  Board_SwitchPinsHiZ();
  return HAL_OK;
}

static HAL_StatusTypeDef ADC_ConfigChannel(uint32_t channel)
{
  ADC_ChannelConfTypeDef sConfig = {0};

  sConfig.Channel = channel;
  sConfig.Rank = ADC_REGULAR_RANK_1;
  sConfig.SamplingTime = ADC_SAMPLETIME_391CYCLES;
  sConfig.SingleDiff = ADC_SINGLE_ENDED;
  sConfig.OffsetNumber = ADC_OFFSET_NONE;
  sConfig.Offset = 0;

  return HAL_ADC_ConfigChannel(&hadc1, &sConfig);
}

static HAL_StatusTypeDef ADC_ReadOnce(uint32_t *value)
{
  if (HAL_ADC_Start(&hadc1) != HAL_OK)
  {
    return HAL_ERROR;
  }

  if (HAL_ADC_PollForConversion(&hadc1, 10U) != HAL_OK)
  {
    (void)HAL_ADC_Stop(&hadc1);
    return HAL_ERROR;
  }

  *value = HAL_ADC_GetValue(&hadc1);

  if (HAL_ADC_Stop(&hadc1) != HAL_OK)
  {
    return HAL_ERROR;
  }

  return HAL_OK;
}

static void Battery_PrintVoltage(uint32_t adc_average_x10)
{
  const uint32_t adc_ref_x10000 = 33000U;
  const uint32_t r_series_ohm = 330000U;
  const uint32_t r_pulldown_ohm = 1000000U;
  uint32_t adc_voltage_x10000;
  uint32_t input_voltage_x10000;

  adc_voltage_x10000 = (uint32_t)(((uint64_t)adc_average_x10 * adc_ref_x10000 +
                                   (4095ULL * 10ULL / 2ULL)) /
                                  (4095ULL * 10ULL));
  input_voltage_x10000 = (uint32_t)(((uint64_t)adc_voltage_x10000 *
                                     (r_series_ohm + r_pulldown_ohm) +
                                     (r_pulldown_ohm / 2U)) /
                                    r_pulldown_ohm);

  UART_Print("raw_avg=");
  UART_PrintFixed1FromX10(adc_average_x10);
  UART_Print("  ADC=");
  UART_PrintFixed4FromX10000(adc_voltage_x10000);
  UART_Print("V  VIN=");
  UART_PrintFixed4FromX10000(input_voltage_x10000);
  UART_Print("V\r\n");
}

static void QSPI_RunSpeedBenchmark(void)
{
  static const uint32_t prescalers[] = {1U, 2U, 3U, 4U, 6U, 8U, 10U, 12U, 16U, 24U, 32U};

  UART_Print("\r\nW25Q128 speed benchmark, test sector: 0x");
  UART_PrintHexByte((uint8_t)((W25Q128_SIZE_BYTES - W25Q128_SECTOR_SIZE) >> 16));
  UART_PrintHexByte((uint8_t)((W25Q128_SIZE_BYTES - W25Q128_SECTOR_SIZE) >> 8));
  UART_PrintHexByte((uint8_t)(W25Q128_SIZE_BYTES - W25Q128_SECTOR_SIZE));
  UART_Print("\r\n");

  for (uint32_t i = 0U; i < (sizeof(prescalers) / sizeof(prescalers[0])); i++)
  {
    (void)QSPI_TestOnePrescaler(prescalers[i]);
  }

  (void)QSPI_ReInitWithPrescaler(16U);
  UART_Print("W25Q128 speed benchmark done\r\n\r\n");
}

static HAL_StatusTypeDef QSPI_ReInitWithPrescaler(uint32_t prescaler)
{
  ospi_clock_prescaler = prescaler;
  (void)HAL_OSPI_DeInit(&hospi1);
  MX_OCTOSPI1_Init();
  return W25Q128_Init(&hospi1);
}

static HAL_StatusTypeDef QSPI_TestOnePrescaler(uint32_t prescaler)
{
  const uint32_t address = W25Q128_SIZE_BYTES - W25Q128_SECTOR_SIZE;
  uint8_t id[3] = {0U};
  uint32_t tick_start;
  uint32_t write_ms;
  uint32_t read_ms;

  UART_Print("presc=");
  UART_PrintUint32(prescaler);
  UART_Print(" ");

  if ((QSPI_ReInitWithPrescaler(prescaler) != HAL_OK) ||
      (W25Q128_ReadJedecId(&hospi1, id) != HAL_OK) ||
      (id[0] != W25Q128_JEDEC_MANUFACTURER_ID) ||
      (id[1] != W25Q128_JEDEC_MEMORY_TYPE) ||
      (id[2] != W25Q128_JEDEC_CAPACITY))
  {
    UART_Print("ID FAIL\r\n");
    return HAL_ERROR;
  }

  for (uint32_t i = 0U; i < W25Q128_SECTOR_SIZE; i++)
  {
    flash_test_tx[i] = (uint8_t)(i ^ prescaler ^ 0xA5U);
    flash_test_rx[i] = 0U;
  }

  if (W25Q128_SectorErase(&hospi1, address) != HAL_OK)
  {
    UART_Print("ERASE FAIL\r\n");
    return HAL_ERROR;
  }

  tick_start = HAL_GetTick();
  for (uint32_t offset = 0U; offset < W25Q128_SECTOR_SIZE; offset += W25Q128_PAGE_SIZE)
  {
    if (W25Q128_PageProgram(&hospi1, address + offset, &flash_test_tx[offset], W25Q128_PAGE_SIZE) != HAL_OK)
    {
      UART_Print("WRITE FAIL\r\n");
      return HAL_ERROR;
    }
  }
  write_ms = HAL_GetTick() - tick_start;

  tick_start = HAL_GetTick();
  if (W25Q128_FastRead(&hospi1, address, flash_test_rx, W25Q128_SECTOR_SIZE) != HAL_OK)
  {
    UART_Print("READ FAIL\r\n");
    return HAL_ERROR;
  }
  read_ms = HAL_GetTick() - tick_start;

  for (uint32_t i = 0U; i < W25Q128_SECTOR_SIZE; i++)
  {
    if (flash_test_rx[i] != flash_test_tx[i])
    {
      UART_Print("VERIFY FAIL @");
      UART_PrintUint32(i);
      UART_Print("\r\n");
      return HAL_ERROR;
    }
  }

  UART_Print("OK write ");
  UART_PrintRate(W25Q128_SECTOR_SIZE, write_ms);
  UART_Print(" read ");
  UART_PrintRate(W25Q128_SECTOR_SIZE, read_ms);
  UART_Print("\r\n");
  return HAL_OK;
}

static void UART_PrintRate(uint32_t bytes, uint32_t elapsed_ms)
{
  uint32_t kbps;

  if (elapsed_ms == 0U)
  {
    UART_Print(">9999 KB/s");
    return;
  }

  kbps = (uint32_t)(((uint64_t)bytes * 1000ULL) / (elapsed_ms * 1024ULL));
  UART_PrintUint32(kbps);
  UART_Print(" KB/s(");
  UART_PrintUint32(elapsed_ms);
  UART_Print("ms)");
}

static void QSPI_GPIO_ReadJedecId(uint8_t id[3])
{
  QSPI_GPIO_ConfigForBitBang();

  HAL_GPIO_WritePin(QSPI_CS_Port, QSPI_CS_Pin, GPIO_PIN_RESET);
  QSPI_GPIO_Delay();

  (void)QSPI_GPIO_Transfer(0x9FU);
  id[0] = QSPI_GPIO_Transfer(0xFFU);
  id[1] = QSPI_GPIO_Transfer(0xFFU);
  id[2] = QSPI_GPIO_Transfer(0xFFU);

  QSPI_GPIO_Delay();
  HAL_GPIO_WritePin(QSPI_CS_Port, QSPI_CS_Pin, GPIO_PIN_SET);
}

static uint8_t QSPI_GPIO_Transfer(uint8_t value)
{
  uint8_t rx = 0U;
  uint8_t mask = 0x80U;

  while (mask != 0U)
  {
    HAL_GPIO_WritePin(QSPI_MOSI_Port, QSPI_MOSI_Pin, ((value & mask) != 0U) ? GPIO_PIN_SET : GPIO_PIN_RESET);
    QSPI_GPIO_Delay();
    HAL_GPIO_WritePin(QSPI_CLK_Port, QSPI_CLK_Pin, GPIO_PIN_SET);
    QSPI_GPIO_Delay();

    rx <<= 1;
    if (HAL_GPIO_ReadPin(QSPI_MISO_Port, QSPI_MISO_Pin) == GPIO_PIN_SET)
    {
      rx |= 1U;
    }

    HAL_GPIO_WritePin(QSPI_CLK_Port, QSPI_CLK_Pin, GPIO_PIN_RESET);
    QSPI_GPIO_Delay();
    mask >>= 1;
  }

  return rx;
}

static void QSPI_GPIO_ConfigForBitBang(void)
{
  GPIO_InitTypeDef GPIO_InitStruct = {0};

  __HAL_RCC_GPIOA_CLK_ENABLE();
  __HAL_RCC_GPIOB_CLK_ENABLE();

  HAL_GPIO_WritePin(QSPI_CS_Port, QSPI_CS_Pin, GPIO_PIN_SET);
  HAL_GPIO_WritePin(QSPI_CLK_Port, QSPI_CLK_Pin, GPIO_PIN_RESET);
  HAL_GPIO_WritePin(QSPI_HOLD_Port, QSPI_HOLD_Pin, GPIO_PIN_SET);
  HAL_GPIO_WritePin(QSPI_WP_Port, QSPI_WP_Pin, GPIO_PIN_SET);
  HAL_GPIO_WritePin(QSPI_MOSI_Port, QSPI_MOSI_Pin, GPIO_PIN_RESET);

  GPIO_InitStruct.Pin = QSPI_CLK_Pin | QSPI_CS_Pin | QSPI_HOLD_Pin | QSPI_WP_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_OUTPUT_PP;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  GPIO_InitStruct.Speed = GPIO_SPEED_FREQ_LOW;
  HAL_GPIO_Init(GPIOA, &GPIO_InitStruct);

  GPIO_InitStruct.Pin = QSPI_MOSI_Pin;
  HAL_GPIO_Init(GPIOB, &GPIO_InitStruct);

  GPIO_InitStruct.Pin = QSPI_MISO_Pin;
  GPIO_InitStruct.Mode = GPIO_MODE_INPUT;
  GPIO_InitStruct.Pull = GPIO_NOPULL;
  HAL_GPIO_Init(GPIOB, &GPIO_InitStruct);
}

static void QSPI_GPIO_Delay(void)
{
  for (volatile uint32_t i = 0U; i < 80U; i++)
  {
  }
}

/* USER CODE END 4 */

/**
  * @brief  This function is executed in case of error occurrence.
  * @retval None
  */
void Error_Handler(void)
{
  /* USER CODE BEGIN Error_Handler_Debug */
  /* User can add his own implementation to report the HAL error return state */
  __disable_irq();
  while (1)
  {
  }
  /* USER CODE END Error_Handler_Debug */
}
#ifdef USE_FULL_ASSERT
/**
  * @brief  Reports the name of the source file and the source line number
  *         where the assert_param error has occurred.
  * @param  file: pointer to the source file name
  * @param  line: assert_param error line source number
  * @retval None
  */
void assert_failed(uint8_t *file, uint32_t line)
{
  /* USER CODE BEGIN 6 */
  /* User can add his own implementation to report the file name and line number,
     ex: printf("Wrong parameters value: file %s on line %d\r\n", file, line) */
  /* USER CODE END 6 */
}
#endif /* USE_FULL_ASSERT */
