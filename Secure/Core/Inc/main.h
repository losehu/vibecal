/* USER CODE BEGIN Header */
/**
  ******************************************************************************
  * @file           : main.h
  * @brief          : Header for main.c file.
  *                   This file contains the common defines of the application.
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

/* Define to prevent recursive inclusion -------------------------------------*/
#ifndef __MAIN_H
#define __MAIN_H

#ifdef __cplusplus
extern "C" {
#endif

#if defined ( __ICCARM__ )
#  define CMSE_NS_CALL  __cmse_nonsecure_call
#  define CMSE_NS_ENTRY __cmse_nonsecure_entry
#else
#  define CMSE_NS_CALL  __attribute((cmse_nonsecure_call))
#  define CMSE_NS_ENTRY __attribute((cmse_nonsecure_entry))
#endif

/* Includes ------------------------------------------------------------------*/
#include "stm32u5xx_hal.h"

/* Private includes ----------------------------------------------------------*/
/* USER CODE BEGIN Includes */

/* USER CODE END Includes */

/* Exported types ------------------------------------------------------------*/
/* Function pointer declaration in non-secure*/
#if defined ( __ICCARM__ )
typedef void (CMSE_NS_CALL *funcptr)(void);
#else
typedef void CMSE_NS_CALL (*funcptr)(void);
#endif

/* typedef for non-secure callback functions */
typedef funcptr funcptr_NS;

/* USER CODE BEGIN ET */

/* USER CODE END ET */

/* Exported constants --------------------------------------------------------*/
/* USER CODE BEGIN EC */

/* USER CODE END EC */

/* Exported macro ------------------------------------------------------------*/
/* USER CODE BEGIN EM */

/* USER CODE END EM */

/* Exported functions prototypes ---------------------------------------------*/
void Error_Handler(void);

/* USER CODE BEGIN EFP */

/* USER CODE END EFP */

/* Private defines -----------------------------------------------------------*/
#define SUN_ADC_Pin GPIO_PIN_0
#define SUN_ADC_GPIO_Port GPIOA
#define BAT_ADC_Pin GPIO_PIN_1
#define BAT_ADC_GPIO_Port GPIOA
#define BAT_ADC_SWITCH_Pin GPIO_PIN_2
#define BAT_ADC_SWITCH_GPIO_Port GPIOA

/* USER CODE BEGIN Private defines */
#define PWR_HOLD_Pin GPIO_PIN_14
#define PWR_HOLD_GPIO_Port GPIOB
#define BLE_SWITCH_Pin GPIO_PIN_15
#define BLE_SWITCH_GPIO_Port GPIOB

#define LCD_DATA0_Pin GPIO_PIN_12
#define LCD_DATA0_GPIO_Port GPIOC
#define LCD_DATA1_Pin GPIO_PIN_13
#define LCD_DATA1_GPIO_Port GPIOC
#define LCD_DATA2_Pin GPIO_PIN_4
#define LCD_DATA2_GPIO_Port GPIOB
#define LCD_DATA3_Pin GPIO_PIN_5
#define LCD_DATA3_GPIO_Port GPIOB
#define LCD_DATA4_Pin GPIO_PIN_6
#define LCD_DATA4_GPIO_Port GPIOB
#define LCD_DATA5_Pin GPIO_PIN_7
#define LCD_DATA5_GPIO_Port GPIOB
#define LCD_DATA6_Pin GPIO_PIN_8
#define LCD_DATA6_GPIO_Port GPIOB
#define LCD_DATA7_Pin GPIO_PIN_10
#define LCD_DATA7_GPIO_Port GPIOB

#define LCD_CS_Pin GPIO_PIN_10
#define LCD_CS_GPIO_Port GPIOA
#define LCD_RST_Pin GPIO_PIN_2
#define LCD_RST_GPIO_Port GPIOD
#define LCD_RESET_Pin LCD_RST_Pin
#define LCD_RESET_GPIO_Port LCD_RST_GPIO_Port
#define LCD_RS_Pin GPIO_PIN_13
#define LCD_RS_GPIO_Port GPIOB
#define LCD_WR_Pin GPIO_PIN_3
#define LCD_WR_GPIO_Port GPIOC

#define KEY_ROW0_Pin GPIO_PIN_9
#define KEY_ROW0_GPIO_Port GPIOA
#define KEY_ROW1_Pin GPIO_PIN_8
#define KEY_ROW1_GPIO_Port GPIOA
#define KEY_ROW2_Pin GPIO_PIN_5
#define KEY_ROW2_GPIO_Port GPIOA
#define KEY_ROW3_Pin GPIO_PIN_2
#define KEY_ROW3_GPIO_Port GPIOC
#define KEY_ROW4_Pin GPIO_PIN_6
#define KEY_ROW4_GPIO_Port GPIOC
#define KEY_ROW5_Pin GPIO_PIN_7
#define KEY_ROW5_GPIO_Port GPIOC
#define KEY_ROW6_Pin GPIO_PIN_8
#define KEY_ROW6_GPIO_Port GPIOC

#define KEY_ON_Pin GPIO_PIN_15
#define KEY_ON_GPIO_Port GPIOA

#define KEY_COL0_Pin GPIO_PIN_9
#define KEY_COL0_GPIO_Port GPIOC
#define KEY_COL1_Pin GPIO_PIN_0
#define KEY_COL1_GPIO_Port GPIOC
#define KEY_COL2_Pin GPIO_PIN_1
#define KEY_COL2_GPIO_Port GPIOC
#define KEY_COL3_Pin GPIO_PIN_2
#define KEY_COL3_GPIO_Port GPIOB
#define KEY_COL4_Pin GPIO_PIN_3
#define KEY_COL4_GPIO_Port GPIOB
#define KEY_COL5_Pin GPIO_PIN_14
#define KEY_COL5_GPIO_Port GPIOC
#define KEY_COL6_Pin GPIO_PIN_15
#define KEY_COL6_GPIO_Port GPIOC

/* USER CODE END Private defines */

#ifdef __cplusplus
}
#endif

#endif /* __MAIN_H */
