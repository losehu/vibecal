#!/usr/bin/env python3
"""Standalone STM32U575 TIM virtual-time regression.

This fixture deliberately has no CPU and no firmware hooks.  Renode virtual
time drives the timer LimitTimer instances; register reads only observe state.
It covers the full U575 instance table and representative 32-bit general,
16-bit basic, and 16-bit one-channel timer behavior.
"""

from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import tempfile
from dataclasses import dataclass
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

CR1 = 0x00
DIER = 0x0C
SR = 0x10
EGR = 0x14
CNT = 0x24
PSC = 0x28
ARR = 0x2C
CCR1 = 0x34
CCR2 = 0x38
DCR = 0x3DC
DMAR = 0x3E0

RCC_APB1ENR1 = 0x9C
RCC_APB2ENR = 0xA4


@dataclass(frozen=True)
class Variant:
    number: int
    base: int
    width: int
    channels: int
    apb2: bool
    rcc_bit: int
    cr1_mask: int
    dier_mask: int
    status_mask: int
    egr_mask: int
    global_irq: int
    split_irqs: tuple[int, int, int, int] | None = None


VARIANTS = (
    Variant(1, 0x40012C00, 16, 6, True, 11,
            0x1BFF, 0x00F07FFF, 0x00F33FFF, 0x1FF,
            -1, (41, 42, 43, 44)),
    Variant(2, 0x40000000, 32, 4, False, 0,
            0x1BFF, 0x00F05F5F, 0x00F01E5F, 0x5F, 45),
    Variant(3, 0x40000400, 32, 4, False, 1,
            0x1BFF, 0x00F05F5F, 0x00F01E5F, 0x5F, 46),
    Variant(4, 0x40000800, 32, 4, False, 2,
            0x1BFF, 0x00F05F5F, 0x00F01E5F, 0x5F, 47),
    Variant(5, 0x40000C00, 32, 4, False, 3,
            0x1BFF, 0x00F05F5F, 0x00F01E5F, 0x5F, 48),
    Variant(6, 0x40001000, 16, 0, False, 4,
            0x188F, 0x0101, 0x0001, 0x1, 49),
    Variant(7, 0x40001400, 16, 0, False, 5,
            0x188F, 0x0101, 0x0001, 0x1, 50),
    Variant(8, 0x40013400, 16, 6, True, 13,
            0x1BFF, 0x00F07FFF, 0x00F33FFF, 0x1FF,
            -1, (51, 52, 53, 54)),
    Variant(15, 0x40014000, 16, 2, True, 16,
            0x1B8F, 0x63E7, 0x06E7, 0xE7, 69),
    Variant(16, 0x40014400, 16, 1, True, 17,
            0x1B8F, 0x03A3, 0x02A3, 0xA3, 70),
    Variant(17, 0x40014800, 16, 1, True, 18,
            0x1B8F, 0x03A3, 0x02A3, 0xA3, 71),
)


def make_config(path: Path, history: Path) -> None:
    path.write_text(
        "\n".join(
            (
                "[general]",
                "terminal = Termsharp",
                "compiler-cache-enabled = False",
                "serialization-mode = Generated",
                "use-synchronous-logging = False",
                "always-log-machine-name = False",
                "collapse-repeated-log-entries = True",
                "log-history-limit = 1000",
                f"history-path = {history}",
                "store-table-bits = 41",
                "[monitor]",
                "consume-exceptions-from-command = True",
                "break-script-on-exception = True",
                "number-format = Hexadecimal",
                "[plugins]",
                "enabled-plugins =",
                "[translation]",
                "min-tb-size = 33554432",
                "max-tb-size = 536870912",
                "",
            )
        ),
        encoding="utf-8",
    )


def make_platform(path: Path) -> None:
    clock_interfaces = (
        ROOT
        / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
    ).resolve()
    timer_model = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5Timer.cs"
    ).resolve()
    lines: list[str] = []
    for index, variant in enumerate(VARIANTS):
        secure_base = variant.base + 0x10000000
        lines.extend(
            (
                f"tim{variant.number}S: STMCAL.STM32U5_Timer "
                f"@ sysbus 0x{secure_base:08X}",
                f"    timerNumber: {variant.number}",
                "    timerClockFrequency: 1000000",
                "    clockEnabled: true",
                "    secureAlias: true",
            )
        )
        if index == 0:
            lines.extend(
                (
                    "    preinit:",
                    f"        include @{clock_interfaces}",
                    f"        include @{timer_model}",
                )
            )
        lines.append("")

    # Representative aliases share exactly one physical state object.
    for number in (2, 6, 16):
        variant = next(item for item in VARIANTS if item.number == number)
        lines.extend(
            (
                f"tim{number}NS: STMCAL.STM32U5_Timer "
                f"@ sysbus 0x{variant.base:08X}",
                f"    timerNumber: {number}",
                "    secureAlias: false",
                f"    sharedTimer: tim{number}S",
                "",
            )
        )
    path.write_text("\n".join(lines), encoding="utf-8")


class Script:
    def __init__(self, platform: Path) -> None:
        self.commands = [
            ":name: STM32U575 TIM standalone regression",
            'mach create "stm32u575-tim-test"',
            f"machine LoadPlatformDescription @{platform}",
        ]
        self.numbers: list[tuple[str, int]] = []
        self.gpios: list[tuple[str, str]] = []

    def command(self, command: str) -> None:
        self.commands.append(command)

    def query(self, command: str, expected: int, label: str) -> None:
        self.commands.append(command)
        self.numbers.append((label, expected))

    def read32(self, address: int, expected: int, label: str) -> None:
        self.query(
            f"sysbus ReadDoubleWord 0x{address:08X}",
            expected & 0xFFFFFFFF,
            label,
        )

    def write32(self, address: int, value: int) -> None:
        self.command(
            f"sysbus WriteDoubleWord 0x{address:08X} 0x{value & 0xFFFFFFFF:08X}"
        )

    def write16(self, address: int, value: int) -> None:
        self.command(f"sysbus WriteWord 0x{address:08X} 0x{value & 0xFFFF:04X}")

    def gpio(self, command: str, expected: str, label: str) -> None:
        self.commands.append(command)
        self.gpios.append((label, expected))

    def run_us(self, microseconds: int) -> None:
        self.commands.append(f'emulation RunFor "0.{microseconds:06d}"')

    def save(self, path: Path) -> None:
        path.write_text("\n".join(self.commands) + "\n", encoding="utf-8")


def add_variant_table_checks(script: Script) -> None:
    for variant in VARIANTS:
        name = f"tim{variant.number}S"
        prefix = f"TIM{variant.number}"
        enable_offset = RCC_APB2ENR if variant.apb2 else RCC_APB1ENR1
        reset_offset = 0x7C if variant.apb2 else 0x74
        properties = (
            ("Size", 0x400),
            ("TimerNumber", variant.number),
            ("CounterWidth", variant.width),
            ("ChannelCount", variant.channels),
            ("ExpectedNonSecureBase", variant.base),
            ("ExpectedSecureBase", variant.base + 0x10000000),
            ("RccEnableOffset", enable_offset),
            ("RccEnableMask", 1 << variant.rcc_bit),
            ("RccResetOffset", reset_offset),
            ("RccResetMask", 1 << variant.rcc_bit),
            ("Cr1Mask", variant.cr1_mask),
            ("DierMask", variant.dier_mask),
            ("StatusMask", variant.status_mask),
            ("EventGenerationMask", variant.egr_mask),
        )
        for prop, expected in properties:
            script.query(f"{name} {prop}", expected, f"{prefix}.{prop}")
        if variant.global_irq >= 0:
            script.query(
                f"{name} GlobalIrqNumber",
                variant.global_irq,
                f"{prefix}.GlobalIrqNumber",
            )
        if variant.split_irqs is not None:
            for prop, expected in zip(
                (
                    "BreakIrqNumber",
                    "UpdateIrqNumber",
                    "TriggerCommutationIrqNumber",
                    "CaptureCompareIrqNumber",
                ),
                variant.split_irqs,
            ):
                script.query(f"{name} {prop}", expected, f"{prefix}.{prop}")

        secure = variant.base + 0x10000000
        script.command(f"{name} Reset")
        script.write32(secure + CR1, 0xFFFFFFFF)
        script.read32(secure + CR1, variant.cr1_mask, f"{prefix}.CR1 mask")
        script.write32(secure + DIER, 0xFFFFFFFF)
        script.read32(secure + DIER, variant.dier_mask, f"{prefix}.DIER mask")
        script.read32(secure + EGR, 0, f"{prefix}.EGR is write-only")
        arr_reset = 0xFFFFFFFF if variant.width == 32 else 0xFFFF
        script.command(f"{name} Reset")
        script.read32(secure + ARR, arr_reset, f"{prefix}.ARR reset")


def add_tim2_checks(script: Script) -> None:
    ns = 0x40000000
    secure = 0x50000000

    # S/NS identity and true 32-bit upper-halfword behavior.
    script.command("tim2S Reset")
    script.write32(ns + CNT, 0x12345678)
    script.read32(secure + CNT, 0x12345678, "TIM2 alias shares CNT")
    script.write16(ns + CNT + 2, 0xABCD)
    script.read32(secure + CNT, 0xABCD5678, "TIM2 upper halfword")

    # PSC=1 divides the 1 MHz kernel by two. Compare and overflow must land on
    # the exact sixth and twentieth kernel cycles respectively.
    script.command("tim2S Reset")
    script.write32(ns + PSC, 1)
    script.write32(ns + ARR, 9)
    script.write32(ns + CCR1, 3)
    script.write32(ns + DIER, 3)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0xFFFFFFFE)
    script.gpio("tim2S IRQ", "unset", "TIM2 IRQ after UIF clear")
    script.write32(ns + CR1, 1)
    script.run_us(5)
    script.read32(ns + CNT, 2, "TIM2 cycle 5 CNT")
    script.read32(secure + CNT, 2, "TIM2 read does not advance")
    script.run_us(1)
    script.read32(ns + CNT, 3, "TIM2 compare boundary CNT")
    script.read32(ns + SR, 2, "TIM2 CC1IF")
    script.gpio("tim2S IRQ", "set", "TIM2 CC1 IRQ")
    script.write32(ns + SR, 0xFFFFFFFF)
    script.read32(ns + SR, 2, "TIM2 SR one retains rc_w0")
    script.write32(ns + SR, 0xFFFFFFFD)
    script.read32(ns + SR, 0, "TIM2 SR zero clears rc_w0")
    script.gpio("tim2S IRQ", "unset", "TIM2 IRQ cleared")
    script.run_us(13)
    script.read32(ns + CNT, 9, "TIM2 one cycle before update")
    script.read32(ns + SR, 0, "TIM2 UIF not early")
    script.run_us(1)
    script.read32(ns + CNT, 0, "TIM2 update boundary CNT")
    # CCR2-4 reset to zero and therefore also match at the zero overflow
    # boundary; only UIF is enabled here, so IRQ routing remains selective.
    script.read32(ns + SR, 0x1D, "TIM2 UIF plus zero-valued CCR matches")
    script.gpio("tim2S IRQ", "set", "TIM2 update IRQ")

    # Values above 0xffff are live counter/ARR/CCR state on every U575
    # general-purpose TIM2-5 instance.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 0x00010001)
    script.write32(ns + CCR1, 0x00010000)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + CNT, 0x0000FFFF)
    script.write32(ns + DIER, 2)
    script.write32(ns + CR1, 1)
    script.run_us(1)
    script.read32(ns + CNT, 0x00010000, "TIM2 32-bit CNT")
    script.read32(ns + SR, 2, "TIM2 32-bit CCR1 match")

    # OPM stops CEN on the next actual update event.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 2)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + DIER, 1)
    script.write32(ns + CR1, 0x9)
    script.run_us(3)
    script.read32(ns + CNT, 0, "TIM2 OPM update CNT")
    script.read32(ns + CR1, 0x8, "TIM2 OPM clears CEN")
    script.read32(ns + SR, 0x1F, "TIM2 OPM UIF and zero CCR matches")

    # A software-generated UEV is still the next update event for OPM.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 2)
    script.write32(ns + CR1, 0x9)
    script.write32(ns + EGR, 1)
    script.read32(ns + CR1, 0x8, "TIM2 OPM software UEV clears CEN")
    script.read32(ns + SR, 1, "TIM2 OPM software UEV UIF")

    # DITHEN and CMS writes are hardware-blocked while CEN is already set.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 10)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + CR1, 1)
    script.write32(ns + CR1, 0x1021)
    script.read32(ns + CR1, 1, "TIM2 running DITHEN/CMS write blocked")

    # UIFREMAP observes UIF in CNT[31] without a read-side time advance.
    script.command("tim2S Reset")
    script.write32(ns + EGR, 1)
    script.write32(ns + CR1, 0x800)
    script.read32(ns + CNT, 0x80000000, "TIM2 UIFREMAP set")
    script.write16(ns + SR + 2, 0)
    script.read32(ns + SR, 1, "TIM2 high-half SR write preserves UIF")
    script.write32(ns + SR, 0)
    script.read32(ns + CNT, 0, "TIM2 UIFREMAP clear")

    # URS suppresses software-requested UIF but not the update/preload transfer.
    script.command("tim2S Reset")
    script.write32(ns + PSC, 1)
    script.write32(ns + ARR, 9)
    script.write32(ns + CR1, 0x4)
    script.write32(ns + EGR, 1)
    script.query("tim2S ActivePrescaler", 1, "TIM2 URS PSC transfer")
    script.read32(ns + SR, 0, "TIM2 URS suppresses UG UIF")

    # UDIS still resets CNT/prescaler phase on UG, but blocks UEV/preloads.
    script.write32(ns + PSC, 3)
    script.write32(ns + CNT, 5)
    script.write32(ns + CR1, 0x2)
    script.write32(ns + EGR, 1)
    script.read32(ns + CNT, 0, "TIM2 UDIS UG resets CNT")
    script.query("tim2S ActivePrescaler", 1, "TIM2 UDIS blocks PSC transfer")
    script.read32(ns + SR, 0, "TIM2 UDIS blocks UIF")

    # ARPE exposes the written preload while the active period changes at UEV.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 9)
    script.write32(ns + CR1, 0x80)
    script.write32(ns + ARR, 4)
    script.read32(ns + ARR, 4, "TIM2 ARR preload readback")
    script.query("tim2S ActiveAutoReload", 9, "TIM2 active ARR before UEV")
    script.write32(ns + EGR, 1)
    script.query("tim2S ActiveAutoReload", 4, "TIM2 active ARR after UEV")

    # At a natural update the compare result belongs to the old period, while
    # ARR/CCR shadow values become active for the next period.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 5)
    script.write32(ns + CCR1, 7)
    script.write32(ns + 0x18, 0x8)  # OC1PE
    script.write32(ns + CR1, 0x80)  # ARPE
    script.write32(ns + ARR, 3)
    script.write32(ns + CCR1, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + DIER, 3)
    script.write32(ns + CR1, 0x81)
    script.run_us(6)
    script.read32(ns + CNT, 0, "TIM2 preload overflow CNT")
    script.read32(ns + SR, 0x1F, "TIM2 old-period compare at preload UEV")
    script.query("tim2S ActiveAutoReload", 3, "TIM2 preload ARR activated")
    script.run_us(1)
    script.read32(ns + CNT, 1, "TIM2 new-period compare CNT")

    # Down-count reload uses the ARR value transferred by that UEV, not the
    # old period value.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 5)
    script.write32(ns + CR1, 0x10)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + CR1, 0x90)
    script.write32(ns + ARR, 8)
    script.write32(ns + CR1, 0x91)
    script.run_us(6)
    script.read32(ns + CNT, 8, "TIM2 down reloads transferred ARR")
    script.query("tim2S ActiveAutoReload", 8, "TIM2 down active new ARR")

    # Edge-aligned down counting, including compare and underflow update.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 5)
    script.write32(ns + CCR1, 3)
    script.write32(ns + CR1, 0x10)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + DIER, 3)
    script.write32(ns + CR1, 0x11)
    script.run_us(2)
    script.read32(ns + CNT, 3, "TIM2 down-count compare CNT")
    script.read32(ns + SR, 2, "TIM2 down-count CC1IF")
    script.write32(ns + SR, 0)
    script.run_us(4)
    script.read32(ns + CNT, 5, "TIM2 down-count underflow reload")
    script.read32(ns + SR, 0x1D, "TIM2 down-count UIF")

    # RM0456/LL contract: ARR=0 blocks the counter; it is not a fabricated
    # one-cycle periodic timer.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 0)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + CR1, 1)
    script.run_us(1)
    script.read32(ns + CNT, 0, "TIM2 ARR zero blocks CNT")
    script.read32(ns + SR, 0, "TIM2 ARR zero blocks update")

    # The signal input captures the exact RCC edge in virtual time.
    script.command("tim2S Reset")
    script.write32(ns + ARR, 100)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + CR1, 1)
    script.run_us(3)
    script.read32(ns + CNT, 3, "TIM2 before RCC gate")
    script.command("tim2S OnGPIO 0 false")
    script.run_us(10)
    script.read32(ns + CNT, 3, "TIM2 frozen at exact gate edge")
    script.command("tim2S OnGPIO 0 true")
    script.run_us(2)
    script.read32(ns + CNT, 5, "TIM2 resumes at exact gate edge")

    # Both aliases feed the same physical timer state. Exercise the GPIO
    # receiver on the NS wrapper too, so this regression cannot silently fall
    # back to the monitor-only SetClockEnabled helper.
    script.command("tim2NS OnGPIO 0 false")
    script.run_us(4)
    script.read32(secure + CNT, 5, "TIM2 NS GPIO gate freezes shared state")
    script.command("tim2NS OnGPIO 0 true")
    script.run_us(1)
    script.read32(secure + CNT, 6, "TIM2 NS GPIO gate resumes shared state")

    # The exact reset input holds the register bank at reset and ignores
    # writes; production RCC wiring is checked by the platform regression.
    script.command("tim2S OnGPIO 1 true")
    script.read32(ns + ARR, 0xFFFFFFFF, "TIM2 APB1RSTR1 resets ARR")
    script.read32(ns + CR1, 0, "TIM2 APB1RSTR1 resets CR1")
    script.write32(ns + CNT, 0x12345678)
    script.read32(ns + CNT, 0, "TIM2 held in RCC reset")
    script.command("tim2S OnGPIO 1 false")
    script.read32(ns + CNT, 0, "TIM2 leaves RCC reset cleanly")

    script.write32(ns + CNT, 7)
    script.command("tim2S OnGPIO 1 true")
    script.read32(ns + CNT, 0, "TIM2 exact reset signal asserts")
    script.command("tim2S OnGPIO 0 false")
    script.command("tim2S OnGPIO 0 true")
    script.write32(ns + CNT, 9)
    script.read32(ns + CNT, 0, "TIM2 reset dominates GPIO clock edges")
    script.command("tim2S OnGPIO 1 false")
    script.write32(ns + CNT, 9)
    script.read32(ns + CNT, 9, "TIM2 exact reset signal releases")

    script.query(
        "tim2S TimerClockFrequency",
        1_000_000,
        "TIM2 standalone kernel frequency",
    )


def add_tim6_checks(script: Script) -> None:
    ns = 0x40001000
    secure = 0x50001000
    script.command("tim6S Reset")
    script.write32(ns + ARR, 0xFFFFFFFF)
    script.read32(secure + ARR, 0xFFFF, "TIM6 ARR is 16-bit")
    script.write32(ns + CCR1, 0x1234)
    script.read32(ns + CCR1, 0, "TIM6 has no CCR1")
    before = 2  # CCR1 write + read above both touch a reserved register.
    script.query(
        "tim6S UnsupportedRegisterAccessCount",
        before,
        "TIM6 reserved CCR accounting",
    )
    script.read32(ns + DCR, 0, "TIM6 DCR is reserved")
    script.query(
        "tim6S UnsupportedRegisterAccessCount",
        before + 1,
        "TIM6 reserved DCR accounting",
    )

    script.command("tim6S Reset")
    script.write32(ns + ARR, 2)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + DIER, 1)
    script.write32(ns + CR1, 1)
    script.run_us(2)
    script.read32(ns + CNT, 2, "TIM6 one cycle before update")
    script.read32(ns + SR, 0, "TIM6 UIF not early")
    script.gpio("tim6S IRQ", "unset", "TIM6 IRQ not early")
    script.run_us(1)
    script.read32(secure + CNT, 0, "TIM6 update boundary")
    script.read32(ns + SR, 1, "TIM6 UIF")
    script.gpio("tim6S IRQ", "set", "TIM6 update IRQ")


def add_tim16_checks(script: Script) -> None:
    ns = 0x40014400
    secure = 0x50014400
    script.command("tim16S Reset")
    script.read32(ns + DCR, 0, "TIM16 DCR RM0456 reset")
    script.read32(secure + DMAR, 0, "TIM16 DMAR RM0456 reset")
    script.read32(ns + 0x60, 1, "TIM16 AF1 reset")
    script.read32(ns + 0x64, 0, "TIM16 AF2 reset")
    script.write32(ns + 0x68, 1)
    script.read32(ns + 0x68, 1, "TIM16 OR1 presence")
    script.write32(ns + CCR2, 0x1234)
    script.read32(ns + CCR2, 0, "TIM16 has no CCR2")

    # DITHEN widens ARR/CCR storage to 20 bits, but fractional counting is an
    # explicit gap and therefore increments a public diagnostic counter.
    script.write32(ns + ARR, 0xABCDE)
    script.read32(ns + ARR, 0xBCDE, "TIM16 non-dither ARR width")
    script.write32(ns + CR1, 0x1000)
    script.write32(ns + ARR, 0xABCDE)
    script.write32(ns + CCR1, 0x92345)
    script.read32(ns + ARR, 0xABCDE, "TIM16 dither ARR storage")
    script.read32(ns + CCR1, 0x92345, "TIM16 dither CCR1 storage")
    script.query(
        "tim16S UnsupportedDitheringCount",
        1,
        "TIM16 dithering gap is explicit",
    )

    # One-channel compare timing and shared alias IRQ state.
    script.command("tim16S Reset")
    script.write32(ns + ARR, 10)
    script.write32(ns + CCR1, 2)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + DIER, 2)
    script.write32(ns + CR1, 1)
    script.run_us(1)
    script.read32(secure + CNT, 1, "TIM16 before compare")
    script.read32(ns + SR, 0, "TIM16 CC1IF not early")
    script.gpio("tim16S IRQ", "unset", "TIM16 IRQ not early")
    script.run_us(1)
    script.read32(ns + CNT, 2, "TIM16 compare boundary")
    script.read32(secure + SR, 2, "TIM16 CC1IF")
    script.gpio("tim16S IRQ", "set", "TIM16 compare IRQ")
    script.write32(secure + SR, 0)
    script.gpio("tim16S IRQ", "unset", "TIM16 alias clears IRQ")

    # RCR=1 suppresses the first overflow UEV and emits the second one.
    script.command("tim16S Reset")
    script.write32(ns + ARR, 1)
    script.write32(ns + 0x30, 1)
    script.write32(ns + EGR, 1)
    script.write32(ns + SR, 0)
    script.write32(ns + DIER, 1)
    script.write32(ns + CR1, 1)
    script.run_us(2)
    script.read32(ns + SR, 2, "TIM16 RCR suppresses first UIF")
    script.gpio("tim16S IRQ", "unset", "TIM16 RCR first overflow IRQ")
    script.run_us(2)
    script.read32(ns + SR, 3, "TIM16 RCR second overflow UIF")
    script.gpio("tim16S IRQ", "set", "TIM16 RCR update IRQ")


def add_tim1_split_irq_check(script: Script) -> None:
    secure = 0x50012C00
    script.command("tim1S Reset")
    script.write32(secure + ARR, 1)
    script.write32(secure + EGR, 1)
    script.write32(secure + SR, 0)
    script.write32(secure + DIER, 1)
    script.write32(secure + CR1, 1)
    script.run_us(2)
    script.gpio("tim1S IRQ", "unset", "TIM1 has no collapsed global IRQ")
    script.gpio("tim1S UpdateIRQ", "set", "TIM1 update split IRQ")
    script.gpio(
        "tim1S CaptureCompareIRQ",
        "unset",
        "TIM1 CC split IRQ independent",
    )

    # B2IF is SR bit 8, but its interrupt enable is BIE bit 7. DIER bit 8 is
    # UDE (DMA), so matching status/DIER bit positions here would be wrong.
    script.command("tim1S Reset")
    script.write32(secure + EGR, 0x100)
    script.write32(secure + DIER, 0x100)
    script.gpio("tim1S BreakIRQ", "unset", "TIM1 UDE does not enable B2IF")
    script.write32(secure + DIER, 0x80)
    script.gpio("tim1S BreakIRQ", "set", "TIM1 BIE enables B2IF")


def parse_numbers(output: str) -> list[int]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    values = []
    for match in re.finditer(
        r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
    ):
        text = match.group(1)
        values.append(int(text, 16 if text.lower().startswith("0x") else 10))
    return values


def parse_gpios(output: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)


def assert_observations(
    output: str,
    expected_numbers: list[tuple[str, int]],
    expected_gpios: list[tuple[str, str]],
) -> None:
    numbers = parse_numbers(output)
    if len(numbers) != len(expected_numbers):
        raise AssertionError(
            "numeric observation count differs: "
            f"expected={len(expected_numbers)} observed={len(numbers)}\n"
            f"output tail:\n{output[-8000:]}"
        )
    for index, ((label, expected), observed) in enumerate(
        zip(expected_numbers, numbers)
    ):
        if observed != expected:
            raise AssertionError(
                f"numeric observation {index} failed ({label}): "
                f"expected=0x{expected:X} observed=0x{observed:X}\n"
                f"output tail:\n{output[-8000:]}"
            )

    gpios = parse_gpios(output)
    if len(gpios) != len(expected_gpios):
        raise AssertionError(
            "GPIO observation count differs: "
            f"expected={len(expected_gpios)} observed={len(gpios)}\n"
            f"output tail:\n{output[-8000:]}"
        )
    for index, ((label, expected), observed) in enumerate(
        zip(expected_gpios, gpios)
    ):
        if observed != expected:
            raise AssertionError(
                f"GPIO observation {index} failed ({label}): "
                f"expected={expected} observed={observed}\n"
                f"output tail:\n{output[-8000:]}"
            )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    with tempfile.TemporaryDirectory(prefix="stmcal-tim-test-") as directory:
        temporary = Path(directory)
        platform = temporary / "stm32u575_tim_test.repl"
        resc = temporary / "stm32u575_tim_test.resc"
        config = temporary / "renode.config"
        make_platform(platform)
        make_config(config, temporary / "history")
        script = Script(platform)
        add_variant_table_checks(script)
        add_tim2_checks(script)
        add_tim6_checks(script)
        add_tim16_checks(script)
        add_tim1_split_irq_check(script)
        script.save(resc)

        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            temporary / "bundle"
        )
        result = subprocess.run(
            [
                args.renode,
                "--plain",
                "--disable-xwt",
                "--console",
                "--config",
                str(config),
                str(resc),
                "-e",
                "quit",
            ],
            cwd=ROOT,
            env=environment,
            capture_output=True,
            text=True,
            check=False,
            timeout=45,
        )

    output = result.stdout + result.stderr
    if args.show_output:
        print(output)
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode TIM regression failed (exit={result.returncode}):\n"
            f"{output[-10000:]}"
        )
    assert_observations(output, script.numbers, script.gpios)
    print(
        "u575-timers PASS (first-stage representative): variants=11 "
        "TIM2=32bit/core/preload TIM6=basic TIM16=1ch/RCR/dither-gap "
        "aliases=shared GPIO=exact clock/reset virtual-time=LimitTimer"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
