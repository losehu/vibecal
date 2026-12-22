# STM32U575 fidelity boundary and coverage

This file is the acceptance record for the U575 backend. A firmware boot or a
working LCD is not treated as proof of whole-chip fidelity.

## Current measured coverage

The STM32CubeIDE `STM32U575.svd` currently resolves to 197 address instances
(99 logical peripherals) after excluding only the Arm DCB window already owned
by the Cortex-M/NVIC model. The generator resolves all SVD `derivedFrom`
relationships and currently inventories 4716 registers.

Run the live report:

```sh
python3 simulator/renode/generate_stm32u575_from_svd.py
python3 tools/audit_u575_model.py
```

At this revision the report is:

| Classification | Logical peripherals | Meaning |
|---|---:|---|
| `register-window` | 78 | SVD-sized storage initialized from reset values; no claim of peripheral state-machine or register-access semantics |
| `behavioral-partial` | 21 | A limited, named set of firmware-visible behaviors is implemented and tested; known documented behavior is missing |
| `complete-functional` | 0 | No model covers all programmer-visible behavior of the exact U575 part/revision |
| `cycle-accurate` | 0 | No validated STM32U575 RTL or cycle model is present |

The 21 `behavioral-partial` logical models are RCC, PWR, FLASH, ICACHE, EXTI,
GPDMA1, GPIOA-I, USART1-3, UART4-5 and LPUART1. "Hand-written" means only that these
models contain more than generated register storage. It does **not** mean that
the peripheral is complete. In particular:

- RCC/PWR expose selected control and ready/status effects without oscillator,
  PLL, regulator, voltage-scaling, clock-tree, gate or reset-propagation delays.
- FLASH exposes a partial register view without a connected program/erase
  state machine, busy/ECC/protection behavior or backing-array wear/timing.
- ICACHE exposes selected command/status behavior without a cache array,
  replacement policy, bus traffic, stalls or hit/miss timing.
- EXTI/GPIO cover board-relevant digital paths without the full security,
  privilege, event, alternate-function, lock and pad-electrical semantics.
- GPDMA1 covers all 16 register files, flags/clears/IRQ outputs, direct
  software-requested transfers and the USART3_RX request-28 path through the
  real system bus. It does not model FIFO/interconnect cycle timing,
  arbitration/data-width packing, linked lists, triggers, 2D/repeated blocks,
  every request source or full security/privilege enforcement; it is therefore
  not a complete DMA model and is not cycle-accurate.
- USART/UART/LPUART cover selected register, byte-I/O and IRQ behavior; they do
  not model the complete protocol modes, all DMA/error paths, serial shifter or
  clock/baud timing. USART3_RX exposes the tested CR3.DMAR level request used by
  GPDMA1, without promoting the serial model beyond behavioral-partial.
- SPI1/2/3 implement the U575 register/reset layout, S/NS alias sharing,
  8/16/32-bit CPU FIFO packing, master full-duplex/simplex transactions through
  Renode's real `ISPIPeripheral` connector, status/IRQ/DMA requests and RCC APB
  gate/reset inputs. SPI3 is separately constrained to its RM0456 8-byte FIFO,
  8/16-bit frame sizes, 10-bit TSIZE and absent CTSIZE. The connector exchanges
  completed bytes, so slave/TI/CRC/autonomous modes, SCK/NSS/RDY edges, FIFO
  arbitration and electrical timing remain explicit behavioral-partial gaps;
  `UntimedFrameCount` makes every transaction across that timing boundary
  observable instead of implying cycle accuracy.

The classifications have these acceptance meanings:

- `register-window`: an addressable storage image initialized from SVD reset
  values. Reads/writes are memory storage, not proof of read-only, W1C, command,
  side-effect, state-machine or access-control semantics. Sharing secure and
  non-secure storage does not add those behaviors.
- `behavioral-partial`: only individually documented and regression-tested
  effects may be claimed; all other behavior remains unimplemented. Passing one
  firmware path cannot promote this category.
- `complete-functional`: all documented programmer-visible state machines,
  access/security rules, interrupts, DMA handshakes, resets, clocks and relevant
  revision errata are implemented and covered by conformance/differential tests.
  This category still makes no per-cycle timing claim.
- `cycle-accurate`: a validated cycle model reproduces the applicable core,
  interconnect, memory and peripheral transitions/arbitration on every cycle.
  A MIPS setting, instruction counter, delay constant or silicon trace replay is
  not sufficient evidence.

Unknown hand-written models conservatively fall back to `register-window`, and
a logical S/NS peripheral receives the weaker classification of its two aliases.
The regression that fixes this accounting is:

```sh
python3 tools/test_audit_u575_model.py
```

The following gates deliberately fail at this revision:

```sh
python3 tools/audit_u575_model.py --require-no-register-windows
python3 tools/audit_u575_model.py --require-complete-functional
python3 tools/audit_u575_model.py --require-cycle-accurate
```

The first gate only proves that register-only windows are gone; it does not
prove functional completeness. The second and third gates cover the 99
SVD-inventoried logical peripherals only. Even if either passed, separate CPU,
memory, bus, boot/security, analog and exact-silicon validation would still be
required before making a whole-chip claim. `--require-no-placeholders` remains
only as a compatibility alias for `--require-no-register-windows`.

## Anti-shortcut invariants

- The Cortex-M33 uses the nine fixed IDAU address partitions published in
  [AN5347 table 2](https://www.st.com/resource/en/application_note/an5347-arm-trustzone-features-for-stm32l5-and-stm32u5-series-stmicroelectronics.pdf):
  the non-secure code/SRAM/peripheral/external-memory ranges and the three NSC
  aliases at `0x0C000000`, `0x30000000` and `0x50000000`. The SAU selects the
  more secure attribution. There are no implementation-defined exemption
  regions bypassing attribution; Renode's architectural PPB exemptions remain
  internal to its Cortex-M33 model.
- Secure and non-secure Flash, SRAM1/2/3, SRAM4, 2-KiB BKPSRAM, GPDMA1, UART,
  SPI1/2/3 and generated peripheral views share one backing object.
- Firmware images are loaded once through the non-secure Flash alias and become
  visible at the secure alias; the setup script does not duplicate them.
- System Memory (`0x0BF90000..0x0BF97FFF`) and OTP
  (`0x0BFA0000..0x0BFA01FF`) are immutable to guest bus writes. Their
  unpublished/die-specific bytes remain explicitly `0xFF`; no Boot ROM/RSS or
  OTP payload is fabricated. The RIT6Q package/Flash-size signatures are
  `0x08`/`0x0800`, and the configurable default UID is visibly synthetic.
- The setup script does not write UART ready/status flags.
- GPDMA data reaches SRAM only through modeled bus reads/writes. The
  USART3_RX regression injects a byte into the UART, observes the DMA read of
  RDR clear RXNE, then checks destination SRAM, BNDT, TCF and the channel's
  secure NVIC pending bit; it never injects firmware buffer/status state.
- Key input reaches firmware only as external GPIO pad levels.
- LCD pixels are produced only by D991CN command/data cycles observed on the
  configured GPIO i8080 bus; firmware SRAM is not copied into the panel.
- SVD inheritance, exact address blocks, ADC12 common registers and DBGMCU are
  retained. Overlapping generated address blocks abort generation.

These are exercised by:

```sh
python3 tools/test_u575_svd_generator.py
python3 tools/test_renode_chip_model.py
python3 tools/test_stm32u5_spi_model.py
python3 tools/test_u575_spi_platform_integration.py
```

## Why public information cannot yield 100% cycle accuracy

ST publishes the [STM32U575/585 reference manual](https://www.st.com/resource/en/reference_manual/rm0456-stm32u575585-armbased-32bit-mcus-stmicroelectronics.pdf),
[datasheet](https://www.st.com/resource/en/datasheet/stm32u575ai.pdf),
[errata](https://www.st.com/resource/en/errata_sheet/es0499-stm32u575xx-and-stm32u585xx-device-errata-stmicroelectronics.pdf),
CMSIS-SVD, IBIS and BSDL resources. These specify software-visible behavior,
electrical limits and selected errata, but do not publish the U575 RTL, gate
netlist, SDF, memory-macro timing, interconnect arbitration, Flash/cache
implementation, RSS/ROM source, or analog/mixed-signal models.

Renode's official [time framework](https://renode.readthedocs.io/en/latest/advanced/time_framework.html)
advances CPU virtual time from an assigned MIPS value. Its
[Verilator co-simulation](https://renode.readthedocs.io/en/latest/tutorials/co-simulating-custom-hdl.html)
can make a supplied HDL block cycle-aware, but it cannot reconstruct missing
STM32 RTL. Renode's own STM32 UART source is a functional programmer's-view
model, not U575 RTL: [STM32_UART.cs](https://github.com/renode/renode-infrastructure/blob/master/src/Emulator/Peripherals/Peripherals/UART/STM32_UART.cs).

Arm publishes the [Cortex-M33 TRM](https://documentation-service.arm.com/static/5e7c99b47158f500bd5c329c),
but the core integration/implementation details and the exact ST configuration
are not public. Arm's Cortex-M33 Cycle Model covered the CPU core only and the
[Cycle Models product reached end of life](https://developer.arm.com/community/arm-community-blogs/b/soc-design-and-simulation-blog/posts/ip-exchange-and-cycle-models-end-of-life-update)
in 2022; it did not include STM32U575 buses, memories or peripherals.

The MCU also contains PLLs, oscillators, ADCs, DAC, comparators, op-amps,
regulators, USB PHY, Flash and TRNG. Their exact response depends on voltage,
temperature, process, package and silicon revision, so “one digital cycle per
whole chip” is not even a complete accuracy definition for the analog portion.

Consequently, a literal whole-chip 100% cycle-accurate result requires, under
appropriate ST/Arm licenses:

- the exact STM32U575 part/package and silicon revision;
- ST RTL or gate netlist, SDF/UPF, bus and memory-macro models;
- the matching Cortex-M33 implementation/configuration model;
- Boot ROM/RSS, option-byte/OTP contents and revision errata behavior;
- AMS/SPICE/PVT models for analog, clocks, power and PHYs;
- ST internal validation vectors or equivalent per-cycle observability.

Without those assets the highest defensible target is high observable
functional fidelity plus silicon-in-the-loop timing validation. DWT_CYCCNT,
ETM/SWO and logic-analyzer traces from a real U575 can serve as the timing
oracle; that can validate external behavior and measured code paths, but must
not be mislabeled as a complete software cycle model.

## Next implementation gates

1. Connect the Flash controller to an erase-state `0xFF` Flash array and model
   unlock, program, erase, bank/protection, busy/ECC and reset behavior.
2. Implement RCC clock trees, delays, gates, reset propagation and dynamic
   SysTick/peripheral clocks.
3. Implement GTZC/MPCBB, Flash block-security and peripheral security/privilege
   enforcement beyond the now-configured Cortex-M33 IDAU/SAU attribution.
4. Extend GPDMA1 with FIFO/interconnect timing, arbitration, linked lists,
   trigger/2D/repeated-block behavior, every request source and complete access
   enforcement; implement LPDMA1 and the remaining peripheral DMA requests.
5. Supply a licensed/physical Boot ROM, RSS and OTP image; connect option-byte
   state to FLASH/boot selection; add BKPSRAM PWR/TAMP/GTZC retention and erase
   behavior. The exact immutable apertures, shared BKPSRAM aliases and
   RIT6Q UID/FLASHSIZE/PACKAGE view are now present.
6. Replace RTC/TAMP, watchdog, timer, ADC/analog, OCTOSPI/W25Q, USB and every
   remaining register window with tested behavior models.
7. Add hardware differential traces for every timing-sensitive path.

The project must keep reporting incomplete coverage until these gates and the
licensed-model boundary above are resolved.
