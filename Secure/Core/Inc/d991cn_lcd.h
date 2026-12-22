#ifndef D991CN_LCD_H
#define D991CN_LCD_H

#include "main.h"
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define D991CN_LCD_WIDTH        192U
#define D991CN_LCD_PAGES        8U
#define D991CN_LCD_FRAME_BYTES  (D991CN_LCD_WIDTH * D991CN_LCD_PAGES)
#define D991CN_LCD_PATTERN_MS   1500U
#define D991CN_CLASSWIZ_ROWS    63U
#define D991CN_CLASSWIZ_ROW_BYTES 32U
#define D991CN_CLASSWIZ_VISIBLE_BYTES 24U
#define D991CN_CLASSWIZ_SCREEN_BYTES ((D991CN_CLASSWIZ_ROWS + 1U) * D991CN_CLASSWIZ_ROW_BYTES)

typedef void (*D991CN_LCD_PrintFn)(const char *text);

void D991CN_LCD_Init(void);
void D991CN_LCD_RunTest(D991CN_LCD_PrintFn print);
void D991CN_LCD_Flush(void);
void D991CN_LCD_ClearBuffer(uint8_t value);
void D991CN_LCD_DrawPattern(uint32_t pattern);
void D991CN_LCD_DrawProgress(uint32_t percent, uint8_t failed);
void D991CN_LCD_RestoreBus(void);
void D991CN_LCD_LoadClasswizScreen(const uint8_t *screen_ram);

#ifdef __cplusplus
}
#endif

#endif /* D991CN_LCD_H */
