#ifndef FX991CNX_EMU_H
#define FX991CNX_EMU_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define FX991CNX_KEY_ROWS 7U
#define FX991CNX_KEY_COLS 7U

typedef void (*FX991CNX_PrintFn)(const char *text);

void FX991CNX_Init(FX991CNX_PrintFn print);
void FX991CNX_SetKeyMatrix(const uint8_t key_state[FX991CNX_KEY_ROWS][FX991CNX_KEY_COLS]);
void FX991CNX_SetOnKey(uint8_t pressed);
void FX991CNX_Task(uint32_t now_ms);
uint8_t FX991CNX_IsPoweredOff(void);

#ifdef __cplusplus
}
#endif

#endif /* FX991CNX_EMU_H */
