# STMCAL simulator

This directory now has two layers:

- `renode/`: the instruction-level STM32U575RIT6Q backend path.  Start here for
  real firmware execution.
- `stmcal_sim.py`: the calculator-skin UI.  It starts Renode by default, renders
  the LCD frame exposed by Renode's `STMCAL.UIBridge` peripheral into the
  CasioEmuX screen cutout, and writes clicked keys into that Renode peripheral.

Run the Renode backend after installing Renode 1.16.1 or newer:

```sh
tools/run_renode_simulator.sh
```

Run the live skin:

```sh
tools/run_simulator.sh
```

Optional:

```sh
python3 simulator/stmcal_sim.py --no-renode
python3 simulator/stmcal_sim.py --scale 1.3
python3 simulator/stmcal_sim.py --casioemux-root /path/to/CasioEmuX
```

Keyboard shortcuts:

- `n`: normal boot
- `s`: hold SHIFT at reset
- `m`: hold MENU at reset
- `Return`: reset

The FX991 button hit boxes come from CasioEmuX.  Clicks are translated to
external switch closures in the Renode board model.  The firmware sees them
only by driving the real row GPIOs and sampling the real column GPIOs; ON is
the active-low PA15 pad.  Multi-key combinations are resolved as a passive,
diode-less matrix, including its possible ghost paths.

The screen is likewise not copied from firmware SRAM.  The model observes the
current PCB's CS/RESET/RS/WR/D0-D7 GPIO pins, decodes D991CN i8080 commands and
data on WR edges, and exposes the LCD controller's own 192x64 display RAM to
the skin.  Display-off, display-on, normal-display, and entire-display-on
commands affect the visible output without rewriting display RAM.

When the firmware powers off by pulling `PWR_HOLD` low, the Renode UI marks the
machine as powered off.  In that state, press `s` or click SHIFT once, then
press ON to power-cycle into MicroPython; press `n` to return to normal boot.

See `renode/README.md` and `BACKEND.md` for the STM32U575 execution backend.

Run the chip-model regression with:

```sh
python3 tools/test_renode_chip_model.py
```

It boots the real images, waits for an LCD bus frame, verifies that writes to
the old firmware-SRAM shortcut addresses cannot change the display, writes a
known byte through CS/RESET/RS/WR/D0-D7, and checks the relocated PC2/PB2
matrix lines plus the PA15 ON pad through GPIO IDR. It also checks shared
secure/non-secure Flash, SRAM and peripheral aliases, STM32U5 USART register
semantics, all 16 GPDMA1 channel register files, byte/half-word/word memory
copies, USART3 RDR-to-SRAM DMA with BNDT/TCF/NVIC behavior, and selected SVD
reset/command behavior.

See `renode/U575_FIDELITY.md` for the machine-readable coverage gates and why
the public model cannot be called whole-chip cycle-accurate.
