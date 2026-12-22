# Renode backend

This directory is the instruction-level/backend path for the STM32U575RIT6Q
simulator.

Why Renode:

- current Renode releases include Cortex-M and ARMv8-M/TrustZone work needed by
  STM32U5-class firmware
- Renode platform files let us assemble a custom STM32U575RIT6Q SoC while
  replacing placeholder register windows with real C# peripheral models
- Renode can load unmodified local firmware images with `LoadBinary`/`LoadELF`

Files:

- `stm32u575rit6q.repl`: Cortex-M33, NVIC, shared Flash/SRAM/BKPSRAM aliases,
  immutable System Memory/OTP/electronic-signature regions, U5 UARTs and
  GPDMA1, hand-written STM32U5 RCC/PWR/FLASH/GPIO/EXTI models, the
  `STMCAL.UIBridge` C# peripheral, and inclusion of the generated SVD register
  map
- `stmcal_boot.resc`: loads bootloader, FX991 app, and MicroPython images once
  through the physical Flash view and starts from the shared secure alias at
  `0x0C000000`
- `stmcal_setup.resc`: configures all nine fixed STM32U575 IDAU partitions from
  RM0456/AN5347 before boot. It uses no implementation-defined attribution
  exemptions; the secure aliases are IDAU NSC regions whose final attribution
  is combined with the programmable SAU.
- `peripherals/STMCAL_UIBridge.cs`: board wiring plus D991CN model; host input
  changes external switches, keypad state reaches firmware through GPIO IDR,
  and LCD output is generated from captured i8080 bus cycles
- `peripherals/STMCAL_STM32U5Memory.cs`: guest-read-only System Memory/OTP and
  electronic-signature models; its default UID spells `SIMU575` and is an
  explicitly configurable simulator identity, never a claimed physical UID
- `peripherals/STMCAL_STM32U5GPDMA.cs`: 16-channel GPDMA1 programmer-visible
  transfer model with flags/IRQs, system-bus memory copies, and the connected
  USART3_RX request-28 path. FIFO arbitration/data packing/linked-list/2D/
  security and cycle timing remain explicitly incomplete
- `peripherals/STMCAL_STM32U5USART.cs`: U5-layout serial model whose USART3
  CR3.DMAR output drives GPDMA1 and whose RDR is consumed by a real DMA bus read
- `peripherals/STMCAL_STM32U5SPI.cs`: U575-specific SPI1/2/3 state machines
  with shared S/NS aliases, byte/halfword/word FIFO packing, real
  `ISPIPeripheral` transfers, IRQ/GPDMA request levels and RCC APB gate/reset
  inputs. The model exposes its completed-byte timing boundary and does not
  claim SCK-edge or die-cycle accuracy.
- `generate_stm32u575_from_svd.py`: regenerates the SVD-derived peripheral map
- `generated/stm32u575_svd_windows.repl` and `.cs`: exact-size generated
  programmer's-view shells for every STM32U575 SVD peripheral not modeled by
  hand. They enforce defined offsets, width, reset masks and RO/WO/RW access;
  each S/NS pair shares one object. They remain explicitly incomplete because
  they have no device side effects, IRQ, DMA or timing behavior
- `generated/stm32u575_peripherals.json`: machine-readable peripheral/register
  inventory

Generate the SVD map:

```sh
python3 simulator/renode/generate_stm32u575_from_svd.py
```

Run, after installing Renode:

```sh
renode simulator/renode/stmcal_boot.resc
```

Generate the ignored SVD-derived map first when invoking Renode directly.  The
desktop bridge does this automatically if the map is absent.

The host aperture at `0x2FFF0000` is a debug sideband for switch state and
panel output only.  It has no operation that writes firmware RAM or marks a
firmware framebuffer dirty.

End-to-end regression:

```sh
python3 tools/test_renode_chip_model.py
```

SVD parser and explicit fidelity audit:

```sh
python3 tools/test_u575_svd_generator.py
python3 tools/audit_u575_model.py
python3 tools/test_stm32u5_spi_model.py
python3 tools/test_u575_spi_platform_integration.py
```

The current backend is intentionally strict about the architecture: it uses a
Cortex-M33 CPU model, the published nine-region fixed IDAU map, and the real
secure/physical flash aliases. The Tk UI talks to a Renode C# peripheral at
`0x2FFF0000`; firmware-visible behavior is driven by normal STM32 register
traffic through the GPIO and EXTI models.
The exact coverage and the hard boundary between functional and cycle-accurate
simulation are recorded in `U575_FIDELITY.md`. A successful regression is not
a whole-chip or cycle-accuracy claim.
