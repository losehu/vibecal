#!/usr/bin/env python3
"""Regression checks for the STM32U575 CMSIS-SVD inheritance parser."""

from __future__ import annotations

import argparse
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from simulator.renode.generate_stm32u575_from_svd import (
    DEFAULT_SVD,
    STM32U575_LINE_EXCLUDED_LOGICAL_PERIPHERALS,
    filter_exact_stm32u575,
    load_peripherals,
    write_csharp,
    write_repl,
    write_reset_script,
)


def check_real_svd(svd: Path) -> None:
    raw = load_peripherals(svd)
    raw_peripherals = {item.name: item for item in raw}
    assert len(raw_peripherals) == 197
    assert "DCB" not in raw_peripherals
    assert sum(len(item.registers) for item in raw_peripherals.values()) == 4716

    # SVD 2.2 is a family-superset source despite its STM32U575 name.  Preserve
    # that fact in the parser test, then prove production generation applies
    # the U575 line filter instead of materializing U585-only address windows.
    for name in STM32U575_LINE_EXCLUDED_LOGICAL_PERIPHERALS:
        assert name in raw_peripherals
        assert f"SEC_{name}" in raw_peripherals
    exact = filter_exact_stm32u575(raw)
    peripherals = {item.name: item for item in exact}
    assert len(peripherals) == 191
    assert sum(len(item.registers) for item in peripherals.values()) == 4538
    for name in STM32U575_LINE_EXCLUDED_LOGICAL_PERIPHERALS:
        assert name not in peripherals
        assert f"SEC_{name}" not in peripherals

    header = (
        ROOT
        / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
    ).read_text(encoding="utf-8")
    for name in STM32U575_LINE_EXCLUDED_LOGICAL_PERIPHERALS:
        assert f"{name}_BASE" not in header
    assert "HASH_BASE_NS" in header and "RNG_BASE_NS" in header

    # STM32U575.svd 2.2 carries family/wrong-revision register metadata. The
    # raw parser preserves it, while exact production artifacts follow RM0456.
    raw_rcc_cfgr2 = next(
        register for register in raw_peripherals["RCC"].registers
        if register.offset == 0x20
    )
    assert raw_rcc_cfgr2.reset == 0x00006000
    for name in ("RCC", "SEC_RCC"):
        cfgr2 = next(
            register for register in peripherals[name].registers
            if register.offset == 0x20
        )
        assert cfgr2.reset == 0x00000000
    raw_rng = {register.offset: register for register in raw_peripherals["RNG"].registers}
    assert raw_rng[0x00].reset == 0
    assert 0x0C not in raw_rng
    assert raw_rng[0x10].reset == 0x6274
    for name in ("RNG", "SEC_RNG"):
        rng = {register.offset: register for register in peripherals[name].registers}
        assert rng[0x00].reset == 0x00800D00
        assert rng[0x0C].name == "NSCR" and rng[0x0C].reset == 0x0003FFFF
        assert rng[0x10].reset == 0x000072AC

    raw_syscfg = {
        register.offset: register
        for register in raw_peripherals["SYSCFG"].registers
    }
    assert raw_syscfg[0x04].reset == 0x10000000
    assert raw_syscfg[0x1C].reset == 0x2A
    assert raw_syscfg[0x24].reset == 0x787878
    assert 0x74 in raw_syscfg and 0x7C in raw_syscfg
    for name in ("SYSCFG", "SEC_SYSCFG"):
        syscfg = {
            register.offset: register
            for register in peripherals[name].registers
        }
        assert syscfg[0x04].reset == 0
        assert syscfg[0x1C].reset == 0xA
        assert syscfg[0x24].reset == 0x7878
        assert 0x74 not in syscfg and 0x7C not in syscfg
        assert peripherals[name].hand_written

    raw_ramcfg_offsets = {
        register.offset for register in raw_peripherals["RAMCFG"].registers
    }
    assert {0x140, 0x148, 0x168} <= raw_ramcfg_offsets
    for name in ("RAMCFG", "SEC_RAMCFG"):
        ramcfg_offsets = {
            register.offset for register in peripherals[name].registers
        }
        assert {0x140, 0x148, 0x168}.isdisjoint(ramcfg_offsets)

    assert peripherals["SEC_USART3"].registers == peripherals["USART1"].registers
    assert peripherals["SEC_USART3"].description == peripherals["USART1"].description
    assert peripherals["USART3"].interrupts[0].value == 63
    assert peripherals["SEC_USART3"].interrupts == peripherals["USART3"].interrupts

    assert peripherals["ADC1"].base == 0x42028000
    assert peripherals["ADC1"].size == 0xCC
    assert peripherals["ADC12"].base == 0x42028300
    assert peripherals["ADC12"].size == 0xC
    assert [(item.name, item.offset) for item in peripherals["ADC12"].registers] == [
        ("ADC12_CCR", 0x8)
    ]
    assert peripherals["SEC_ADC12"].registers == peripherals["ADC12"].registers
    for timer in ("TIM1", "TIM2", "TIM3", "TIM4", "TIM5", "TIM6", "TIM7", "TIM8", "TIM15", "TIM16", "TIM17"):
        assert peripherals[timer].hand_written
        assert peripherals[f"SEC_{timer}"].hand_written
    assert peripherals["CRC"].hand_written
    assert peripherals["SEC_CRC"].hand_written
    assert peripherals["DCACHE"].hand_written
    assert peripherals["SEC_DCACHE"].hand_written
    for spi in ("SPI1", "SPI2", "SPI3"):
        assert peripherals[spi].hand_written
        assert peripherals[f"SEC_{spi}"].hand_written
    for i2c in ("I2C1", "I2C2", "I2C3", "I2C4"):
        assert peripherals[i2c].hand_written
        assert peripherals[f"SEC_{i2c}"].hand_written
    assert peripherals["HASH"].hand_written
    assert peripherals["SEC_HASH"].hand_written

    assert peripherals["DBGMCU"].base == 0xE0044000
    assert peripherals["DBGMCU"].size == 0x1000
    idcode = next(
        register
        for register in peripherals["DBGMCU"].registers
        if register.name == "IDCODE"
    )
    assert idcode.reset == 0x30076482
    assert idcode.access == "read-only"

    assert peripherals["SEC_DMA2D"].size == 0xC00
    assert peripherals["SEC_OTG_FS"].size == 0xE04


def check_synthetic_arrays() -> None:
    fixture = """<?xml version="1.0"?>
<device>
  <size>32</size><resetValue>0</resetValue>
  <peripherals>
    <peripheral>
      <name>TEST</name><baseAddress>0x1000</baseAddress>
      <addressBlock><offset>0</offset><size>0x200</size><usage>registers</usage></addressBlock>
      <registers>
        <cluster>
          <name>CH%s</name><addressOffset>0x100</addressOffset>
          <dim>2</dim><dimIncrement>0x20</dimIncrement><dimIndex>0-1</dimIndex>
          <register><name>CR</name><addressOffset>0x4</addressOffset></register>
        </cluster>
        <register>
          <name>CCR%s</name><addressOffset>0x20</addressOffset>
          <dim>4</dim><dimIncrement>4</dimIncrement><dimIndex>1-4</dimIndex>
        </register>
      </registers>
    </peripheral>
  </peripherals>
</device>
"""
    with tempfile.TemporaryDirectory(prefix="stmcal-svd-test-") as temporary:
        path = Path(temporary) / "fixture.svd"
        path.write_text(fixture, encoding="utf-8")
        registers = load_peripherals(path)[0].registers

    observed = [(register.name, register.offset) for register in registers]
    assert observed == [
        ("CH0.CR", 0x104),
        ("CH1.CR", 0x124),
        ("CCR1", 0x20),
        ("CCR2", 0x24),
        ("CCR3", 0x28),
        ("CCR4", 0x2C),
    ]


def check_strict_generated_windows(svd: Path) -> None:
    peripherals = filter_exact_stm32u575(load_peripherals(svd))
    with tempfile.TemporaryDirectory(prefix="stmcal-svd-output-") as temporary:
        output = Path(temporary)
        repl_path = output / "windows.repl"
        csharp_path = output / "windows.cs"
        reset_path = output / "resets.resc"
        write_repl(peripherals, repl_path)
        write_csharp(peripherals, csharp_path)
        write_reset_script(peripherals, reset_path)
        repl = repl_path.read_text(encoding="utf-8")
        csharp = csharp_path.read_text(encoding="utf-8")
        reset = reset_path.read_text(encoding="utf-8")

    assert "Memory.ArrayMemory" not in repl
    assert "STMCAL.STM32U575_TIM2_SVDWindow" not in repl
    assert "STM32U575_PKA_SVDWindow" not in repl
    assert "STM32U575_OTFDEC1_SVDWindow" not in repl
    assert "STM32U575_OTFDEC2_SVDWindow" not in repl
    assert "STMCAL.STM32U575_SPI1_SVDWindow" not in repl
    assert "STMCAL.STM32U575_SPI2_SVDWindow" not in repl
    assert "STMCAL.STM32U575_SPI3_SVDWindow" not in repl
    assert "STMCAL.STM32U575_I2C1_SVDWindow" not in repl
    assert "STMCAL.STM32U575_I2C2_SVDWindow" not in repl
    assert "STMCAL.STM32U575_I2C3_SVDWindow" not in repl
    assert "STMCAL.STM32U575_I2C4_SVDWindow" not in repl
    assert "STMCAL.STM32U575_HASH_SVDWindow" not in repl
    assert "include @stm32u575_svd_windows.cs" in repl
    assert "Read from undefined {0} offset" in csharp
    assert "Write to read-only {0}.{1}" in csharp
    assert "RegisterAccess.WriteOnly" in csharp
    assert "public sealed class STM32U575_DBGMCU_SVDWindow" in csharp
    assert "0x30076482U" in csharp
    assert "dBGMCU Reset" in reset
    assert "sysbus Write" not in reset


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--svd", type=Path, default=DEFAULT_SVD)
    args = parser.parse_args()
    check_real_svd(args.svd)
    check_synthetic_arrays()
    check_strict_generated_windows(args.svd)
    print(
        "SVD parser PASS: raw=197/4716 exact-U575=191/4538 "
        "family-only-PKA/OTFDEC=excluded register-errata=corrected "
        "arrays/clusters=expanded"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
