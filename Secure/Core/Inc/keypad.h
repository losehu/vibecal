#ifndef KEYPAD_H
#define KEYPAD_H

#include "main.h"

#ifdef __cplusplus
extern "C" {
#endif

#define KEYPAD_ROWS              7U
#define KEYPAD_COLS              7U
#define KEYPAD_SCAN_INTERVAL_MS  20U

typedef void (*Keypad_PrintFn)(const char *text);

void Keypad_Init(Keypad_PrintFn print);
void Keypad_ScanTask(void);
void Keypad_GetState(uint8_t state[KEYPAD_ROWS][KEYPAD_COLS]);
uint8_t Keypad_GetOnState(void);

#ifdef __cplusplus
}
#endif

#endif /* KEYPAD_H */
