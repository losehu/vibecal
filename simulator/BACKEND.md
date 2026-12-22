# STM32U575 backend

The real backend lives in `simulator/renode`.  It uses Renode's Cortex-M33 CPU
model, maps the STM32U575 secure/physical flash aliases, maps SRAM, loads the
three project firmware images, and creates register windows for all SVD
peripherals.

Backend layers:

1. Cortex-M33 core

   Renode is the selected CPU backend.  A plain Cortex-M3/M4 backend is not
   enough for STM32U575 firmware because the firmware is linked as secure code
   and uses TrustZone-era registers.

2. Memory map

   Register the one internal Flash array at both aliases:

   - physical alias: `0x08000000..0x081FFFFF`
   - secure alias: `0x0C000000..0x0C1FFFFF`

   Register the same SRAM1/2/3 backing store at `0x20000000..0x200BFFFF` and
   `0x30000000..0x300BFFFF`, plus SRAM4 at its `0x28000000`/`0x38000000`
   aliases and the 2-KiB BKPSRAM at `0x40036400`/`0x50036400`. The bootloader
   validates secure MSP values in the
   `0x3000_0000..0x300B_FFFF` range.

   System Memory and OTP use their exact RM0456 sizes and reject guest writes.
   Their proprietary/die-specific contents are left visibly unavailable rather
   than synthesized. PACKAGE and FLASHSIZE identify STM32U575RIT6Q, while the
   default UID is an explicit configurable simulator identity.

3. Boot handoff

   Mirror the firmware logic:

   - bootloader starts at `0x0C000000`
   - normal reset jumps to `0x0C020000`
   - SHIFT-held reset jumps to `0x0C110000`
   - MENU-held reset stays in `SerialBootloader_Run`

4. Minimal STM32U5 peripherals needed first

   - RCC/clock reads and enable bits used by HAL init
   - ICACHE enable/status bits
   - GTZC/SAU access enforcement (currently still a reported placeholder)
   - GPIO ports A/B/C for keypad and LCD pins
   - SysTick/HAL_GetTick timing
   - USART3 for the bootloader protocol
   - FLASH erase/program/lock/unlock for virtual slot updates (not yet tied to
     the Flash array)
   - D991CN LCD bus capture so `D991CN_LCD_Flush()` becomes pixels

5. FX991 app integration

   The current STM32 app already embeds the fx-991CN X emulator port.  Once GPIO
   and LCD bus capture exist, the app firmware should render through the same
   calculator skin instead of launching the desktop CasioEmuX subprocess.

   Current status: `simulator/renode/peripherals/STMCAL_UIBridge.cs` models the
   external keypad wiring and the D991CN controller.  It resolves the 7x7
   switch network from GPIO MODER/ODR state and captures LCD RAM only from
   CS/RESET/RS/WR/D0-D7 bus transitions.  There are no PC hooks, key-array
   writes, or framebuffer reads from firmware SRAM.  The remaining refinement
   is timing validation against logic-analyzer traces from physical hardware.

6. MicroPython integration

   After SysTick, GPIO, FLASH, UART, and basic USB stubs exist, the MicroPython
   firmware can boot far enough to drive its LCD REPL.  Filesystem flash should
   be backed by a host file representing the `0x081D0000` MicroPython FS slot.
