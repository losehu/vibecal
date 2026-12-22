#include <Arduino.h>
#include <string.h>

#define PWR_HOLD    PB14

#define LCD_DATA0 PB2
#define LCD_DATA1 PB3
#define LCD_DATA2 PB4
#define LCD_DATA3 PB5
#define LCD_DATA4 PB6
#define LCD_DATA5 PB7
#define LCD_DATA6 PB8
#define LCD_DATA7 PB10

#define LCD_OE     PB13
#define LCD_EN     PA8
#define LCD_CS     PA10
#define LCD_RST    PA11
#define LCD_RS     PA12
#define LCD_RD     PC2
#define LCD_WR     PC3
#define LCD_DIR    PD2

#define UART_RX    PC11
#define UART_TX    PC10

#define LCD_CS_TAKE     0
#define LCD_CS_KEEP     1
#define LCD_CS_RELEASE  2
#define LCD_CMD         0
#define LCD_DATA        1
#define LCD_W           192
#define LCD_PAGES       8
#define LCD_FB_SIZE     (LCD_W * LCD_PAGES)
#define LCD_PATTERN_MS  1500

HardwareSerial DebugSerial(UART_RX, UART_TX);

static const uint32_t lcdDataPins[8] = {
  LCD_DATA0,
  LCD_DATA1,
  LCD_DATA2,
  LCD_DATA3,
  LCD_DATA4,
  LCD_DATA5,
  LCD_DATA6,
  LCD_DATA7
};

static bool lcdReverseDataBits = false;
static bool lcdSwapRdWr = false;
static bool lcdReady = false;
static bool lcdAutoPattern = false;
static bool lcdA5Blink = false;
static bool lcdA5State = false;
static uint8_t framebuffer[LCD_FB_SIZE];
static uint32_t lastPrintMs = 0;
static uint32_t lastPatternMs = 0;
static uint32_t lastA5BlinkMs = 0;
static uint32_t lcdPattern = 0;

static uint8_t lcdReverseByte(uint8_t value) {
  value = ((value & 0x55) << 1) | ((value & 0xAA) >> 1);
  value = ((value & 0x33) << 2) | ((value & 0xCC) >> 2);
  return (value << 4) | (value >> 4);
}

static void lcdSetDataBus(uint8_t value) {
  if (lcdReverseDataBits) {
    value = lcdReverseByte(value);
  }

  digitalWrite(LCD_DATA0, (value & 0x01) ? HIGH : LOW);
  digitalWrite(LCD_DATA1, (value & 0x02) ? HIGH : LOW);
  digitalWrite(LCD_DATA2, (value & 0x04) ? HIGH : LOW);
  digitalWrite(LCD_DATA3, (value & 0x08) ? HIGH : LOW);
  digitalWrite(LCD_DATA4, (value & 0x10) ? HIGH : LOW);
  digitalWrite(LCD_DATA5, (value & 0x20) ? HIGH : LOW);
  digitalWrite(LCD_DATA6, (value & 0x40) ? HIGH : LOW);
  digitalWrite(LCD_DATA7, (value & 0x80) ? HIGH : LOW);
}

static void lcdBusWriteMode(void) {
  digitalWrite(LCD_OE, LOW);
  digitalWrite(LCD_DIR, HIGH);
  digitalWrite(LCD_RD, HIGH);
  digitalWrite(LCD_WR, HIGH);
}

static void lcdBusIdle(void) {
  lcdBusWriteMode();
  digitalWrite(LCD_CS, HIGH);
  digitalWrite(LCD_RS, LOW);
  lcdSetDataBus(0x00);
}

static void lcdWritePulse(uint8_t dc, uint8_t value) {
  uint32_t wrPin = lcdSwapRdWr ? LCD_RD : LCD_WR;

  lcdBusWriteMode();
  digitalWrite(LCD_RS, dc ? HIGH : LOW);
  lcdSetDataBus(value);

  digitalWrite(wrPin, LOW);
  delayMicroseconds(2);
  digitalWrite(wrPin, HIGH);
  delayMicroseconds(2);
}

static void lcdI8080Write(uint8_t flag, uint8_t dc, const uint8_t *buffer, uint16_t size) {
  lcdBusWriteMode();

  if (flag == LCD_CS_TAKE) {
    digitalWrite(LCD_CS, LOW);
  }

  for (uint16_t i = 0; i < size; i++) {
    lcdWritePulse(dc, buffer[i]);
  }

  if (flag == LCD_CS_RELEASE) {
    digitalWrite(LCD_CS, HIGH);
  }
}

static void lcdWriteCommand(uint8_t command) {
  lcdI8080Write(LCD_CS_TAKE, LCD_CMD, &command, 1);
  digitalWrite(LCD_CS, HIGH);
}

static void lcdWriteDataByte(uint8_t data) {
  lcdI8080Write(LCD_CS_TAKE, LCD_DATA, &data, 1);
  digitalWrite(LCD_CS, HIGH);
}

static void lcdResetSequence(void) {
  lcdBusWriteMode();

  lcdSetDataBus(0x00);
  digitalWrite(LCD_RD, LOW);
  digitalWrite(LCD_WR, LOW);
  digitalWrite(LCD_RS, LOW);
  digitalWrite(LCD_RST, LOW);
  digitalWrite(LCD_CS, LOW);
  delay(20);

  lcdSetDataBus(0xFF);
  digitalWrite(LCD_RD, HIGH);
  digitalWrite(LCD_WR, HIGH);
  digitalWrite(LCD_RS, HIGH);
  digitalWrite(LCD_RST, HIGH);
  digitalWrite(LCD_CS, HIGH);
  delay(13);

  digitalWrite(LCD_RST, LOW);
  delay(63);

  digitalWrite(LCD_RST, HIGH);
  delay(13);

  lcdBusIdle();
}

static void lcdPowerBiasInit(bool reverseBits, bool swapRdWr) {
  static const uint8_t sequence01_pre[] = {
    0x88, 0x88, 0x88, 0x88, 0x93,
    0xE3,
    0xF8, 0x00
  };
  static const uint8_t power_2c = 0x2C;
  static const uint8_t power_2e = 0x2E;
  static const uint8_t power_2f = 0x2F;
  static const uint8_t sequence12[] = {
    0x81, 0x3F,
    0x84, 0x3F,
    0x83,
    0x10, 0x00,
    0x32,
    0xA0,
    0xC8,
    0xA4,
    0xAF
  };
  static const uint8_t nop = 0xE3;

  lcdReverseDataBits = reverseBits;
  lcdSwapRdWr = swapRdWr;
  lcdAutoPattern = false;

  DebugSerial.println();
  DebugSerial.print("D991CN LCD power-bias init, data bits=");
  DebugSerial.print(reverseBits ? "REVERSED" : "NORMAL");
  DebugSerial.print(", write clock=");
  DebugSerial.println(swapRdWr ? "FPC25/RD pin" : "FPC26/WR pin");
  DebugSerial.println("Power control: 0x2C -> 0x2E -> 0x2F");

  lcdResetSequence();

  lcdI8080Write(LCD_CS_TAKE, LCD_CMD, sequence01_pre, sizeof(sequence01_pre));
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, &power_2c, 1);
  delay(50);
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, &power_2e, 1);
  delay(50);
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, &power_2f, 1);
  delay(465);

  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, sequence12, sizeof(sequence12));
  delay(13);

  lcdI8080Write(LCD_CS_RELEASE, LCD_CMD, &nop, 1);
  lcdBusIdle();
  lcdReady = true;

  DebugSerial.println("Init sent. Measure V0/V1/V2/V3/V4 now.");
  DebugSerial.println("Send 'n' for normal bits, 'r' for reversed bits.");
}

static void lcdSlowWriteByte(uint8_t dc, uint8_t value) {
  uint32_t wrPin = lcdSwapRdWr ? LCD_RD : LCD_WR;

  digitalWrite(LCD_RS, dc ? HIGH : LOW);
  lcdSetDataBus(value);

  DebugSerial.print("Hold byte 0x");
  if (value < 0x10) {
    DebugSerial.print("0");
  }
  DebugSerial.print(value, HEX);
  DebugSerial.println(" for 1s, then WR pulse");

  delay(1000);
  digitalWrite(wrPin, LOW);
  delay(500);
  digitalWrite(wrPin, HIGH);
  delay(500);
}

static void lcdSlowBusProbe(bool reverseBits, bool swapRdWr) {
  static const uint8_t sequence01[] = {
    0x88, 0x88, 0x88, 0x88, 0x93,
    0xE3,
    0xF8, 0x00,
    0x2E,
    0x81, 0x2A
  };

  lcdReverseDataBits = reverseBits;
  lcdSwapRdWr = swapRdWr;
  lcdAutoPattern = false;

  DebugSerial.println();
  DebugSerial.print("Slow FPC bus probe, data bits=");
  DebugSerial.print(reverseBits ? "REVERSED" : "NORMAL");
  DebugSerial.print(", write clock=");
  DebugSerial.println(swapRdWr ? "FPC25/RD pin" : "FPC26/WR pin");
  DebugSerial.println("Probe FPC 29=CS, 26/25=write clock, 27=RS, 17..24=data while bytes are held.");

  lcdResetSequence();
  lcdBusWriteMode();
  digitalWrite(LCD_CS, LOW);
  digitalWrite(LCD_RS, LOW);

  for (uint8_t i = 0; i < sizeof(sequence01); i++) {
    lcdSlowWriteByte(LCD_CMD, sequence01[i]);
  }

  digitalWrite(LCD_CS, HIGH);
  lcdBusIdle();
  DebugSerial.println("Slow probe done.");
}

static void lcdHoldPowerControlByte(bool reverseBits) {
  lcdReverseDataBits = reverseBits;
  lcdAutoPattern = false;

  lcdBusWriteMode();
  digitalWrite(LCD_CS, LOW);
  digitalWrite(LCD_RS, LOW);
  digitalWrite(LCD_WR, HIGH);
  lcdSetDataBus(0x2E);

  DebugSerial.println();
  DebugSerial.print("Holding command byte 0x2E, data bits=");
  DebugSerial.println(reverseBits ? "REVERSED" : "NORMAL");
  DebugSerial.println("Measure FPC 17..24 now. Send n/r/p/P to leave this hold mode.");
}

static void lcdForcePowerAllInit(void) {
  static const uint8_t sequence_a[] = {
    0x88, 0x88, 0x88, 0x88, 0x93,
    0xE3,
    0xF8, 0x00
  };
  static const uint8_t power_2c = 0x2C;
  static const uint8_t power_2e = 0x2E;
  static const uint8_t power_2f = 0x2F;
  static const uint8_t sequence_b[] = {
    0x81, 0x3F,
    0x84, 0x3F,
    0x83,
    0x10, 0x00,
    0x32,
    0xA0,
    0xC8,
    0xA4,
    0xAF
  };
  static const uint8_t nop = 0xE3;

  lcdReverseDataBits = false;
  lcdSwapRdWr = false;
  lcdAutoPattern = false;

  DebugSerial.println();
  DebugSerial.println("Force power-all init: 0x2C -> 0x2E -> 0x2F");

  lcdResetSequence();

  lcdI8080Write(LCD_CS_TAKE, LCD_CMD, sequence_a, sizeof(sequence_a));
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, &power_2c, 1);
  delay(50);
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, &power_2e, 1);
  delay(50);
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, &power_2f, 1);
  delay(50);
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, sequence_b, sizeof(sequence_b));
  delay(50);
  lcdI8080Write(LCD_CS_RELEASE, LCD_CMD, &nop, 1);
  lcdBusIdle();
  lcdReady = true;

  DebugSerial.println("Force init sent. Measure FPC2 V0 now.");
}

static void lcdSetPageColumn(uint8_t page, uint8_t column) {
  uint8_t commands[3];

  commands[0] = 0xB0 | (page & 0x07);
  commands[1] = 0x10 | ((column >> 4) & 0x0F);
  commands[2] = column & 0x0F;
  lcdI8080Write(LCD_CS_KEEP, LCD_CMD, commands, sizeof(commands));
}

static void lcdFlush(void) {
  static const uint8_t nop = 0xE3;

  if (!lcdReady) {
    return;
  }

  lcdI8080Write(LCD_CS_TAKE, LCD_CMD, &nop, 1);

  for (uint8_t page = 0; page < LCD_PAGES; page++) {
    for (uint16_t column = 0; column < LCD_W; column++) {
      uint8_t data = framebuffer[(page * LCD_W) + column];
      lcdSetPageColumn(page, (uint8_t)column);
      lcdI8080Write(LCD_CS_KEEP, LCD_DATA, &data, 1);
    }
  }

  lcdI8080Write(LCD_CS_RELEASE, LCD_CMD, &nop, 1);
  lcdBusIdle();
}

static void lcdClearBuffer(uint8_t value) {
  memset(framebuffer, value, sizeof(framebuffer));
}

static void lcdDrawPixel(uint16_t x, uint8_t y, bool on) {
  uint16_t index;
  uint8_t mask;

  if ((x >= LCD_W) || (y >= 64)) {
    return;
  }

  index = ((y >> 3) * LCD_W) + x;
  mask = 1 << (y & 0x07);

  if (on) {
    framebuffer[index] |= mask;
  } else {
    framebuffer[index] &= ~mask;
  }
}

static void lcdSetAllIcons(bool on) {
  static const uint8_t iconColumns[20] = {
    7, 15, 23, 31, 47,
    55, 63, 71, 79, 87,
    95, 103, 111, 127, 135,
    143, 151, 159, 175, 183
  };

  for (uint8_t i = 0; i < sizeof(iconColumns); i++) {
    lcdDrawPixel(iconColumns[i], 0, on);
  }
}

static void lcdDrawPattern(uint32_t pattern) {
  uint8_t mode = pattern & 0x03;

  if (mode == 0) {
    lcdClearBuffer(0x00);

    for (uint16_t x = 0; x < LCD_W; x++) {
      lcdDrawPixel(x, 1, true);
      lcdDrawPixel(x, 63, true);
    }

    for (uint8_t y = 1; y < 64; y++) {
      lcdDrawPixel(0, y, true);
      lcdDrawPixel(LCD_W - 1, y, true);
    }

    for (uint16_t x = 8; x < LCD_W; x += 8) {
      for (uint8_t y = 1; y < 64; y++) {
        lcdDrawPixel(x, y, true);
      }
    }

    for (uint8_t y = 8; y < 64; y += 8) {
      for (uint16_t x = 0; x < LCD_W; x++) {
        lcdDrawPixel(x, y, true);
      }
    }
  } else {
    for (uint8_t page = 0; page < LCD_PAGES; page++) {
      for (uint16_t column = 0; column < LCD_W; column++) {
        uint8_t value;

        if (mode == 1) {
          value = ((((column >> 3) + page) & 1) != 0) ? 0xAA : 0x55;
        } else if (mode == 2) {
          value = (((column >> 4) & 1) != 0) ? 0xFF : 0x00;
        } else {
          value = 1 << (((column >> 3) + page + pattern) & 0x07);
        }

        framebuffer[(page * LCD_W) + column] = value;
      }
    }
  }

  lcdSetAllIcons(true);
}

static void lcdDisplayTestStart(void) {
  DebugSerial.println("Display test: A5 entire ON, framebuffer 0xFF, then pattern loop");
  lcdA5Blink = false;

  lcdWriteCommand(0xA5);
  delay(2000);
  lcdWriteCommand(0xA4);

  lcdClearBuffer(0xFF);
  lcdFlush();
  delay(1000);

  lcdClearBuffer(0x00);
  lcdFlush();
  delay(200);

  lcdPattern = 0;
  lcdDrawPattern(lcdPattern);
  lcdFlush();
  lastPatternMs = millis();
  lcdAutoPattern = true;
}

static void lcdHoldEntireDisplayOn(void) {
  DebugSerial.println("Hold A5 entire display ON. Measure V0..V4 and watch panel.");
  lcdAutoPattern = false;
  lcdA5Blink = false;
  lcdWriteCommand(0xAF);
  lcdWriteCommand(0xA5);
}

static void lcdBlinkEntireDisplayOn(void) {
  DebugSerial.println("Blink A5/A4 every 1s. Watch for any gray/black change.");
  lcdAutoPattern = false;
  lcdA5Blink = true;
  lcdA5State = false;
  lastA5BlinkMs = 0;
}

static void lcdPowerOffCommand(void) {
  DebugSerial.println("Send single command 0x28 power control OFF. V0 should fall if single commands work.");
  lcdAutoPattern = false;
  lcdA5Blink = false;
  lcdWriteCommand(0x28);
}

static void lcdPowerOnCommand(void) {
  DebugSerial.println("Send single commands 0x2C -> 0x2E -> 0x2F. V0 should rise.");
  lcdAutoPattern = false;
  lcdA5Blink = false;
  lcdWriteCommand(0x2C);
  delay(50);
  lcdWriteCommand(0x2E);
  delay(50);
  lcdWriteCommand(0x2F);
}

static void lcdStandardSt7565A5Test(void) {
  static const uint8_t initCommands[] = {
    0xE2,
    0xA2,
    0xA0,
    0xC8,
    0x40,
    0x24,
    0x81, 0x3F,
    0x2C,
    0x2E,
    0x2F,
    0xAF,
    0xA5
  };

  DebugSerial.println("Standard ST7565-style init + A5 entire display ON.");
  lcdAutoPattern = false;
  lcdA5Blink = false;
  lcdResetSequence();

  for (uint8_t i = 0; i < sizeof(initCommands); i++) {
    lcdWriteCommand(initCommands[i]);
    if ((initCommands[i] == 0x2C) || (initCommands[i] == 0x2E) || (initCommands[i] == 0x2F)) {
      delay(50);
    }
  }

  lcdReady = true;
  DebugSerial.println("ST7565 A5 test sent. Watch panel and measure V0.");
}

static void printMeasureHint(void) {
  DebugSerial.println("Measure on FPC: 2=V0, 5=V1, 8=V2, 11=V3, 14=V4, 15=VDD, 16=GND");
}

void setup() {
  pinMode(PWR_HOLD, OUTPUT);
  pinMode(LCD_EN, OUTPUT);
  pinMode(LCD_OE, OUTPUT);
  pinMode(LCD_DIR, OUTPUT);
  pinMode(LCD_CS, OUTPUT);
  pinMode(LCD_RST, OUTPUT);
  pinMode(LCD_RS, OUTPUT);
  pinMode(LCD_RD, OUTPUT);
  pinMode(LCD_WR, OUTPUT);

  for (uint8_t i = 0; i < 8; i++) {
    pinMode(lcdDataPins[i], OUTPUT);
  }

  digitalWrite(PWR_HOLD, HIGH);
  digitalWrite(LCD_EN, HIGH);

  DebugSerial.begin(115200);
  delay(200);

  lcdBusIdle();
  delay(50);

  DebugSerial.println("D991CN LCD display test");
  printMeasureHint();
  lcdPowerBiasInit(false, false);
  lcdDisplayTestStart();
}

void loop() {
  if (DebugSerial.available() > 0) {
    char c = (char)DebugSerial.read();

    if ((c == 'n') || (c == 'N')) {
      lcdPowerBiasInit(false, false);
      lcdDisplayTestStart();
    } else if ((c == 'r') || (c == 'R')) {
      lcdPowerBiasInit(true, false);
      lcdDisplayTestStart();
    } else if (c == 'x') {
      lcdPowerBiasInit(false, true);
      lcdDisplayTestStart();
    } else if (c == 'X') {
      lcdPowerBiasInit(true, true);
      lcdDisplayTestStart();
    } else if (c == 'p') {
      lcdSlowBusProbe(false, false);
    } else if (c == 'P') {
      lcdSlowBusProbe(true, false);
    } else if (c == 'e') {
      lcdHoldPowerControlByte(false);
    } else if (c == 'E') {
      lcdHoldPowerControlByte(true);
    } else if ((c == 'f') || (c == 'F')) {
      lcdForcePowerAllInit();
      lcdDisplayTestStart();
    } else if ((c == 't') || (c == 'T')) {
      lcdDisplayTestStart();
    } else if (c == 'a') {
      lcdHoldEntireDisplayOn();
    } else if (c == 'b') {
      lcdBlinkEntireDisplayOn();
    } else if (c == 'q') {
      lcdPowerOffCommand();
    } else if (c == 'w') {
      lcdPowerOnCommand();
    } else if (c == 's') {
      lcdStandardSt7565A5Test();
    } else if ((c == 'h') || (c == 'H') || (c == '?')) {
      printMeasureHint();
      DebugSerial.println("Commands: n=normal, r=reversed, x=swap RD/WR, X=swap+reversed, t=display test, a=hold A5, b=blink A5/A4, q=power off, w=power on, s=ST7565 A5, p/P=slow probe, e/E=hold 0x2E, f=force 0x2F");
    }
  }

  if (lcdReady && lcdA5Blink && ((millis() - lastA5BlinkMs) >= 1000)) {
    lastA5BlinkMs = millis();
    lcdA5State = !lcdA5State;
    lcdWriteCommand(lcdA5State ? 0xA5 : 0xA4);
    DebugSerial.println(lcdA5State ? "A5 entire display ON" : "A4 normal display");
  }

  if (lcdReady && lcdAutoPattern && ((millis() - lastPatternMs) >= LCD_PATTERN_MS)) {
    lastPatternMs = millis();
    lcdPattern++;
    lcdDrawPattern(lcdPattern);
    lcdFlush();
  }

  if ((millis() - lastPrintMs) >= 3000) {
    lastPrintMs = millis();
    DebugSerial.println("Hold: PWR_HOLD=HIGH LCD_EN=HIGH OE=LOW DIR=HIGH RD=HIGH WR=HIGH CS=HIGH");
  }
}
