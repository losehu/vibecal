#!/usr/bin/env python3
"""Strict standalone STM32U575 LPTIM1-4 virtual-time regression.

The fixture contains no CPU and no firmware hooks. Renode virtual time is the
only source of APB/kernel cycles. The test checks exact U575 instance metadata,
AN4865 CDC latency, RM0456 delayed enable/start/event flags, shadow transfers,
repetition/single-shot behavior, RCC gate/reset inputs and ES0499 behavior.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import tempfile
from dataclasses import dataclass
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_lptim_test.repl"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
LPTIM_MODEL = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5LPTIM.cs"
)
TEST_CLOCK_PROVIDER = (
    ROOT
    / "simulator/renode/tests/STMCAL_STM32U5LPTIMClockTestProvider.cs"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

ISR = 0x00
ICR = 0x04
DIER = 0x08
CFGR = 0x0C
CR = 0x10
CCR1 = 0x14
ARR = 0x18
CNT = 0x1C
CFGR2 = 0x24
RCR = 0x28
CCMR1 = 0x2C
CCR2 = 0x34


@dataclass(frozen=True)
class Variant:
    number: int
    ns_base: int
    rcc_enable_offset: int
    rcc_reset_offset: int
    rcc_mask: int
    irq: int
    channels: int
    encoder: bool
    autonomous: bool
    status_mask: int
    dier_mask: int
    cfgr_mask: int
    cfgr2_mask: int
    ccmr_mask: int
    gpdma_requests: tuple[int, int, int]
    lpdma_update_request: int

    @property
    def apb_clock_domain(self) -> str:
        return "PCLK1" if self.number == 2 else "PCLK3"

    @property
    def kernel_selector(self) -> tuple[int, int, int, bool]:
        if self.number == 2:
            return (0xE0, 18, 0x000C0000, False)
        if self.number == 1:
            return (0xE8, 10, 0x00000C00, False)
        return (0xE8, 8, 0x00000300, True)


VARIANTS = (
    Variant(1, 0x46004400, 0xA8, 0x80, 1 << 11, 67, 2, True, True,
            0x010803FF, 0x008803FF, 0x01DEEEDF, 0x00330033,
            0x330F330F, (105, 106, 107), 13),
    Variant(2, 0x40009400, 0xA0, 0x78, 1 << 5, 68, 2, True, True,
            0x010803FF, 0x008803FF, 0x01DEEEDF, 0x00330033,
            0x330F330F, (108, 109, 110), -1),
    Variant(3, 0x46004800, 0xA8, 0x80, 1 << 12, 98, 2, False, True,
            0x0108039F, 0x0088039F, 0x00DEEEDF, 0x00330003,
            0x330F330F, (111, 112, 113), 16),
    Variant(4, 0x46004C00, 0xA8, 0x80, 1 << 13, 110, 0, False, False,
            0x0100019F, 0x0000019F, 0x00FEEEDF, 0x00000003,
            0, (-1, -1, -1), -1),
)


def check_local_source_contracts() -> None:
    """Tie the behavioral oracle to checked-in exact-part source artifacts."""
    manifest_path = (
        ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
    )
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in manifest}
    expected_offsets = {
        0x00: 0,
        0x04: 0,
        0x08: 0,
        0x0C: 0,
        0x10: 0,
        0x14: 0,
        0x18: 1,
        0x1C: 0,
        0x24: 0,
        0x28: 0,
        0x2C: 0,
        0x34: 0,
    }
    for variant in VARIANTS:
        item = by_name[f"LPTIM{variant.number}"]
        assert item["base"] == variant.ns_base
        assert item["size"] == 0x400
        assert item["interrupts"] == [
            {
                "name": f"LPTIM{variant.number}",
                "value": variant.irq,
                "description": f"LPTIM{variant.number} global interrupt",
            }
        ]
        offsets: dict[int, int] = {}
        for register in item["registers"]:
            offsets.setdefault(register["offset"], register["reset"])
        assert offsets == expected_offsets, (variant.number, offsets)

        secure = by_name[f"SEC_LPTIM{variant.number}"]
        assert secure["base"] == variant.ns_base + 0x10000000
        assert secure["size"] == 0x400

    header = (
        ROOT
        / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
    ).read_text(encoding="utf-8")
    dma_header = (
        ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
    ).read_text(encoding="utf-8")
    required_header_tokens = (
        "LPTIM1_IRQn               = 67",
        "LPTIM2_IRQn               = 68",
        "LPTIM3_IRQn               = 98",
        "LPTIM4_IRQn               = 110",
        "RCC_APB1RSTR2_LPTIM2RST_Pos         (5UL)",
        "RCC_APB3RSTR_LPTIM1RST_Pos          (11UL)",
        "RCC_APB3RSTR_LPTIM3RST_Pos          (12UL)",
        "RCC_APB3RSTR_LPTIM4RST_Pos          (13UL)",
        "RCC_APB1ENR2_LPTIM2EN_Pos           (5UL)",
        "RCC_APB3ENR_LPTIM1EN_Pos            (11UL)",
        "RCC_APB3ENR_LPTIM3EN_Pos            (12UL)",
        "RCC_APB3ENR_LPTIM4EN_Pos            (13UL)",
        "LPTIM_CR_RSTARE_Pos                 (4UL)",
        "LPTIM_ISR_DIEROK_Pos                (24UL)",
        "LPTIM_DIER_UEDE_Pos                 (23UL)",
    )
    missing_header = [x for x in required_header_tokens if x not in header]
    assert not missing_header, f"CMSIS LPTIM contract drift: {missing_header}"
    required_dma = (
        ("GPDMA1_REQUEST_LPTIM1_IC1", 105),
        ("GPDMA1_REQUEST_LPTIM1_IC2", 106),
        ("GPDMA1_REQUEST_LPTIM1_UE", 107),
        ("GPDMA1_REQUEST_LPTIM2_IC1", 108),
        ("GPDMA1_REQUEST_LPTIM2_IC2", 109),
        ("GPDMA1_REQUEST_LPTIM2_UE", 110),
        ("GPDMA1_REQUEST_LPTIM3_IC1", 111),
        ("GPDMA1_REQUEST_LPTIM3_IC2", 112),
        ("GPDMA1_REQUEST_LPTIM3_UE", 113),
        ("LPDMA1_REQUEST_LPTIM1_UE", 13),
        ("LPDMA1_REQUEST_LPTIM3_UE", 16),
    )
    missing_dma = [
        name
        for name, request in required_dma
        if not re.search(
            rf"#define\s+{re.escape(name)}\s+{request}U\b", dma_header
        )
    ]
    assert not missing_dma, f"DMA LPTIM request drift: {missing_dma}"

    # Exact-part RCC selector evidence. LPTIM3 and LPTIM4 deliberately share
    # one LPTIM34SEL field; there are four consumers but only three mux fields.
    required_rcc_tokens = (
        "RCC_CCIPR1_LPTIM2SEL_Pos            (18UL)",
        "RCC_CCIPR1_LPTIM2SEL_Msk            (0x3UL << RCC_CCIPR1_LPTIM2SEL_Pos)",
        "RCC_CCIPR3_LPTIM34SEL_Pos           (8UL)",
        "RCC_CCIPR3_LPTIM34SEL_Msk           (0x3UL << RCC_CCIPR3_LPTIM34SEL_Pos)",
        "RCC_CCIPR3_LPTIM1SEL_Pos            (10UL)",
        "RCC_CCIPR3_LPTIM1SEL_Msk            (0x3UL << RCC_CCIPR3_LPTIM1SEL_Pos)",
    )
    missing_rcc = [item for item in required_rcc_tokens if item not in header]
    assert not missing_rcc, f"CMSIS LPTIM RCC selector drift: {missing_rcc}"

    rcc_ex_header = (
        ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_rcc_ex.h"
    ).read_text(encoding="utf-8")
    required_sources = (
        "RCC_LPTIM1CLKSOURCE_MSIK       0x00000000U",
        "RCC_LPTIM1CLKSOURCE_LSI        RCC_CCIPR3_LPTIM1SEL_0",
        "RCC_LPTIM1CLKSOURCE_HSI        RCC_CCIPR3_LPTIM1SEL_1",
        "RCC_LPTIM1CLKSOURCE_LSE        RCC_CCIPR3_LPTIM1SEL",
        "RCC_LPTIM2CLKSOURCE_PCLK1      0x00000000U",
        "RCC_LPTIM2CLKSOURCE_LSI        RCC_CCIPR1_LPTIM2SEL_0",
        "RCC_LPTIM2CLKSOURCE_HSI        RCC_CCIPR1_LPTIM2SEL_1",
        "RCC_LPTIM2CLKSOURCE_LSE        RCC_CCIPR1_LPTIM2SEL",
        "RCC_LPTIM34CLKSOURCE_MSIK       0x00000000U",
        "RCC_LPTIM34CLKSOURCE_LSI        RCC_CCIPR3_LPTIM34SEL_0",
        "RCC_LPTIM34CLKSOURCE_HSI        RCC_CCIPR3_LPTIM34SEL_1",
        "RCC_LPTIM34CLKSOURCE_LSE        (RCC_CCIPR3_LPTIM34SEL_0 | RCC_CCIPR3_LPTIM34SEL_1)",
    )
    missing_sources = [
        item for item in required_sources if item not in rcc_ex_header
    ]
    assert not missing_sources, f"HAL LPTIM source mapping drift: {missing_sources}"

    interface_source = CLOCK_INTERFACES.read_text(encoding="utf-8")
    model_source = LPTIM_MODEL.read_text(encoding="utf-8")
    provider_source = TEST_CLOCK_PROVIDER.read_text(encoding="utf-8")
    typed_contract = (
        "interface ISTM32U5LPTIMClockConsumer",
        "interface ISTM32U5LPTIMClockProvider",
        "UpdateLPTIMClockFrequencies",
        "GetLPTIMKernelClockFrequency",
        "GetLPTIMApbClockFrequency",
        "RegisterLPTIMClockConsumer",
    )
    missing_interface = [
        item for item in typed_contract if item not in interface_source
    ]
    assert not missing_interface, (
        f"typed LPTIM clock contract drift: {missing_interface}"
    )
    assert "ISTM32U5LPTIMClockConsumer" in model_source
    assert "if(clockProvider != null)" in model_source
    assert "Only the physical STM32U5 LPTIM frontend" in model_source
    assert "ISTM32U5LPTIMClockProvider" in provider_source
    assert "zero frequency means that domain's selected source" in (
        interface_source
    )


def make_config(path: Path, history: Path) -> None:
    path.write_text(
        "\n".join(
            (
                "[general]",
                "terminal = Termsharp",
                "compiler-cache-enabled = False",
                "serialization-mode = Generated",
                "use-synchronous-logging = True",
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


class Script:
    def __init__(self) -> None:
        self.commands = [
            ":name: STM32U575 LPTIM standalone regression",
            'mach create "stm32u575-lptim-test"',
            f"machine LoadPlatformDescription @{PLATFORM.resolve()}",
        ]
        self.numbers: list[tuple[str, int]] = []
        self.booleans: list[tuple[str, bool]] = []
        self.gpios: list[tuple[str, str]] = []
        self.strings: list[tuple[str, str]] = []

    def command(self, command: str) -> None:
        self.commands.append(command)

    def number(self, command: str, expected: int, label: str) -> None:
        self.commands.append(command)
        self.numbers.append((label, expected))

    def boolean(self, command: str, expected: bool, label: str) -> None:
        self.commands.append(command)
        self.booleans.append((label, expected))

    def gpio(self, command: str, expected: str, label: str) -> None:
        self.commands.append(command)
        self.gpios.append((label, expected))

    def string(self, command: str, expected: str, label: str) -> None:
        self.commands.append(command)
        self.strings.append((label, expected))

    def write(self, address: int, value: int) -> None:
        self.command(
            f"sysbus WriteDoubleWord 0x{address:08X} "
            f"0x{value & 0xFFFFFFFF:08X}"
        )

    def read(self, address: int, expected: int, label: str) -> None:
        self.number(
            f"sysbus ReadDoubleWord 0x{address:08X}",
            expected & 0xFFFFFFFF,
            label,
        )

    def run_us(self, microseconds: int) -> None:
        self.command(f'emulation RunFor "0.{microseconds:06d}"')

    def save(self, path: Path) -> None:
        path.write_text("\n".join(self.commands) + "\n", encoding="utf-8")


def add_variant_checks(script: Script) -> None:
    script.number(
        "lptimClockProvider RegistrationCount",
        4,
        "physical LPTIM provider registrations",
    )
    script.number(
        "lptimClockProvider RegistrationMask",
        0x1E,
        "physical LPTIM provider registration mask",
    )
    for variant in VARIANTS:
        name = f"lptim{variant.number}S"
        prefix = f"LPTIM{variant.number}"
        secure = variant.ns_base + 0x10000000
        numeric = (
            ("Size", 0x400),
            ("TimerNumber", variant.number),
            ("ChannelCount", variant.channels),
            ("ExpectedNonSecureBase", variant.ns_base),
            ("ExpectedSecureBase", secure),
            ("RccEnableOffset", variant.rcc_enable_offset),
            ("RccEnableMask", variant.rcc_mask),
            ("RccResetOffset", variant.rcc_reset_offset),
            ("RccResetMask", variant.rcc_mask),
            ("LPTIMNumber", variant.number),
            ("RccKernelClockSelectionOffset", variant.kernel_selector[0]),
            ("RccKernelClockSelectionShift", variant.kernel_selector[1]),
            ("RccKernelClockSelectionMask", variant.kernel_selector[2]),
            ("GlobalIrqNumber", variant.irq),
            # Renode's monitor renders negative C# int properties in its
            # hexadecimal number format as their 32-bit two's complement.
            ("GpdmaCapture1Request", variant.gpdma_requests[0] & 0xFFFFFFFF),
            ("GpdmaCapture2Request", variant.gpdma_requests[1] & 0xFFFFFFFF),
            ("GpdmaUpdateRequest", variant.gpdma_requests[2] & 0xFFFFFFFF),
            ("LpdmaUpdateRequest", variant.lpdma_update_request & 0xFFFFFFFF),
            ("StatusMask", variant.status_mask),
            ("InterruptEnableMask", variant.dier_mask),
            ("ConfigurationMask", variant.cfgr_mask),
            ("Configuration2Mask", variant.cfgr2_mask),
            ("CaptureCompareModeMask", variant.ccmr_mask),
        )
        for prop, expected in numeric:
            script.number(f"{name} {prop}", expected, f"{prefix}.{prop}")
        script.boolean(
            f"{name} SupportsEncoder",
            variant.encoder,
            f"{prefix}.SupportsEncoder",
        )
        script.boolean(
            f"{name} SupportsAutonomousMode",
            variant.autonomous,
            f"{prefix}.SupportsAutonomousMode",
        )
        script.boolean(
            f"{name} SharesKernelClockSelector",
            variant.kernel_selector[3],
            f"{prefix}.SharesKernelClockSelector",
        )
        script.string(
            f"{name} ApbClockDomain",
            variant.apb_clock_domain,
            f"{prefix}.ApbClockDomain",
        )

        script.command(f"{name} Reset")
        script.read(secure + ISR, 0, f"{prefix}.ISR reset")
        script.read(secure + ICR, 0, f"{prefix}.ICR reads zero")
        script.read(secure + ARR, 1, f"{prefix}.ARR reset")
        script.write(secure + CFGR, 0xFFFFFFFF)
        script.read(secure + CFGR, variant.cfgr_mask, f"{prefix}.CFGR mask")
        script.write(secure + CFGR2, 0xFFFFFFFF)
        script.read(secure + CFGR2, variant.cfgr2_mask, f"{prefix}.CFGR2 mask")
        if variant.channels:
            script.write(secure + CCMR1, 0xFFFFFFFF)
            script.read(secure + CCMR1, variant.ccmr_mask, f"{prefix}.CCMR1 mask")
        else:
            script.write(secure + CCMR1, 0xFFFFFFFF)
            script.read(secure + CCMR1, 0, f"{prefix}.CCMR1 reserved")
        script.command(f"{name} Reset")

    # The two address views are frontends over exactly one physical state.
    script.write(VARIANTS[0].ns_base + CFGR, 3 << 9)
    script.read(
        VARIANTS[0].ns_base + 0x10000000 + CFGR,
        3 << 9,
        "LPTIM1 S/NS shared CFGR",
    )
    script.command("lptim1S Reset")


def add_cdc_and_continuous_checks(script: Script) -> None:
    ns = VARIANTS[0].ns_base
    secure = ns + 0x10000000

    script.command("lptim1S Reset")
    script.write(ns + CR, 1)
    script.run_us(1)
    script.boolean("lptim1S KernelEnabled", False, "ENABLE cycle 1")
    script.run_us(1)
    script.boolean("lptim1S KernelEnabled", True, "ENABLE cycle 2")

    # AN4865: completion is 2 APB + 3 kernel + 2 APB = 7 us here.
    script.write(ns + ARR, 3)
    script.write(ns + CCR1, 1)
    script.write(ns + RCR, 0)
    script.read(secure + ARR, 3, "ARR bus view immediate")
    script.run_us(6)
    script.read(ns + ISR, 0, "CDC completion not early")
    script.number("lptim1S ActiveAutoReload", 1, "ARR active before CDC")
    script.run_us(1)
    script.read(ns + ISR, 0x118, "ARR/CCR1/RCR completion flags")
    script.number("lptim1S ActiveAutoReload", 3, "ARR active at CDC")
    script.number("lptim1S ActiveCompare1", 1, "CCR1 active at CDC")

    # Enable output channel 1 so UEDE has a physical DMA-request condition.
    script.write(ns + CCMR1, 1 << 1)
    script.write(ns + ICR, 0xFFFFFFFF)
    script.write(ns + DIER, 0x00800083)
    script.run_us(6)
    script.read(ns + ISR, 0, "DIER CDC completion not early")
    script.run_us(1)
    script.read(ns + ISR, 1 << 24, "DIEROK at cycle 7")
    script.write(ns + ICR, 1 << 24)

    # Software start takes exactly three kernel clocks. Event flags occur one
    # counter tick after compare/ARR match, as required by RM0456.
    script.write(ns + CR, 0x5)
    script.run_us(2)
    script.boolean("lptim1S Running", False, "start cycle 2")
    script.read(ns + CNT, 0, "CNT before start completion")
    script.run_us(1)
    script.boolean("lptim1S Running", True, "start cycle 3")
    script.read(ns + CR, 1, "CNTSTRT self-clears")
    script.run_us(1)
    script.read(ns + CNT, 1, "first counter tick")
    script.read(secure + CNT, 1, "register reads do not advance")
    # Channel 2 is in its reset output-compare mode with CCR2=0, so its
    # independently delayed CC2IF is already set at CNT=1.
    script.read(ns + ISR, 0x200, "CC1 flag not at match count")
    script.run_us(1)
    script.read(ns + CNT, 2, "compare flag delayed count")
    script.read(ns + ISR, 0x201, "CC1 flag one count after match")
    script.gpio("lptim1S IRQ", "set", "CC1 IRQ")
    script.write(ns + ICR, 1)
    script.gpio("lptim1S IRQ", "unset", "CC1 IRQ clear")
    script.run_us(2)
    script.read(ns + CNT, 0, "counter wraps after ARR")
    script.read(ns + ISR, 0x282, "ARRM and UE delayed flags")
    script.number("lptim1S CompletedPeriodCount", 1, "period count")
    script.gpio("lptim1S IRQ", "set", "ARRM/UE IRQ")
    script.gpio("lptim1S UpdateDMA", "set", "UE DMA request")
    script.write(ns + ICR, 0x80)
    script.gpio("lptim1S UpdateDMA", "unset", "UE DMA clear")
    script.gpio("lptim1S IRQ", "set", "ARRM keeps IRQ")
    script.write(ns + ICR, 0x2)
    script.gpio("lptim1S IRQ", "unset", "ARRM clear")

    # A gate edge freezes elapsed phase and state; reads still only observe it.
    script.run_us(1)
    script.command("lptim1S OnGPIO 0 false")
    script.read(ns + CNT, 1, "gate-off CNT")
    script.run_us(50)
    script.read(ns + CNT, 1, "gate freezes CNT")
    script.command("lptim1S OnGPIO 0 true")
    script.run_us(1)
    script.read(ns + CNT, 2, "gate resume preserves phase")

    # RCC-style reset input resets the full physical state and both aliases.
    script.command("lptim1S OnGPIO 1 true")
    script.read(ns + ARR, 1, "reset input ARR")
    script.read(secure + CNT, 0, "reset input shared CNT")
    script.boolean("lptim1S Running", False, "reset stops timer")
    script.gpio("lptim1S IRQ", "unset", "reset clears IRQ")
    script.command("lptim1S OnGPIO 1 false")


def add_dier_erratum_checks(script: Script) -> None:
    base = VARIANTS[1].ns_base
    script.command("lptim2S Reset")
    script.write(base + CR, 1)
    script.run_us(2)
    script.write(base + ARR, 20)
    script.write(base + CCR1, 0)
    script.write(base + CCR2, 10)
    script.run_us(7)
    script.write(base + ICR, 0xFFFFFFFF)
    script.write(base + CR, 5)
    script.run_us(3)
    script.run_us(1)
    script.read(base + ISR, 1, "unenabled CC1 flag")
    script.gpio("lptim2S IRQ", "unset", "flag without IE")

    # ES0499 2.17.3: changing CC1IE clears an already-set CC1IF.
    script.write(base + DIER, 1)
    script.run_us(6)
    script.read(base + ISR, 1, "DIER erratum waits for CDC")
    script.gpio("lptim2S IRQ", "unset", "no early late-enable IRQ")
    script.run_us(1)
    script.read(base + ISR, 1 << 24, "DIER change clears CC1IF")
    script.number(
        "lptim2S Es0499DierFlagClearCount", 1, "ES0499 DIER clear count"
    )
    script.gpio("lptim2S IRQ", "unset", "cleared flag no IRQ")
    script.write(base + ICR, 1 << 24)
    script.run_us(15)
    script.read(base + ISR, 0x283, "next CC1 event asserts")
    script.gpio("lptim2S IRQ", "set", "next CC1 IRQ")
    script.write(base + ICR, 1)

    # The second compare-write completion source uses bit 19, not a copied
    # general-timer IRQ bit. This also exercises the exact U5 alternate DIER.
    script.command("lptim2S Reset")
    script.write(base + CR, 1)
    script.run_us(2)
    script.write(base + DIER, 1 << 19)
    script.run_us(7)
    script.write(base + ICR, 0xFFFFFFFF)
    script.write(base + CCR2, 7)
    script.run_us(7)
    script.read(base + ISR, 1 << 19, "CMP2OK status")
    script.gpio("lptim2S IRQ", "set", "CMP2OK IRQ")
    script.write(base + ICR, 1 << 19)
    script.gpio("lptim2S IRQ", "unset", "CMP2OK IRQ clear")


def add_single_repetition_checks(script: Script) -> None:
    base = VARIANTS[1].ns_base
    script.command("lptim2S Reset")
    script.write(base + CFGR, 1 << 22)
    script.write(base + CR, 1)
    script.run_us(2)
    script.write(base + ARR, 1)
    script.write(base + CCR1, 0)
    script.write(base + RCR, 1)
    script.run_us(7)
    script.number("lptim2S ActiveRepetition", 1, "active repetition")
    script.write(base + ICR, 0xFFFFFFFF)
    script.write(base + CR, 3)
    script.run_us(3)
    script.run_us(2)
    script.boolean("lptim2S Running", True, "single after first period")
    script.number("lptim2S CompletedPeriodCount", 1, "first repetition")
    script.read(base + ISR, 0x203, "first period match flags only")
    script.write(base + ICR, 0x3)
    script.run_us(2)
    script.boolean("lptim2S Running", False, "single stops on update")
    script.number("lptim2S CompletedPeriodCount", 2, "second repetition")
    script.read(base + CNT, 0, "single final CNT")
    script.read(base + ISR, 0x283, "single final match/update flags")


def add_preload_reset_and_prescaler_checks(script: Script) -> None:
    base = VARIANTS[2].ns_base
    script.command("lptim3S Reset")
    script.write(base + CFGR, 1 << 22)
    script.write(base + CR, 1)
    script.run_us(2)
    script.write(base + ARR, 20)
    script.write(base + CCR1, 4)
    script.write(base + CCR2, 8)
    script.run_us(7)
    script.write(base + ICR, 0xFFFFFFFF)
    script.write(base + CR, 5)
    script.run_us(3)
    script.boolean("lptim3S Running", True, "LPTIM3 start")
    script.read(base + CNT, 0, "LPTIM3 start CNT")
    script.run_us(1)
    script.read(base + CNT, 1, "LPTIM3 first tick")
    script.write(base + ARR, 30)
    script.write(base + CCR1, 6)
    script.run_us(7)
    script.read(base + CNT, 8, "LPTIM3 during preload CDC")
    script.number("lptim3S ActiveAutoReload", 20, "preloaded ARR shadow")
    script.number("lptim3S ActiveCompare1", 4, "preloaded CCR shadow")
    # Run one cycle beyond the wrap boundary so the one-shot LimitTimer event
    # is necessarily dispatched before querying non-synchronizing properties.
    script.run_us(14)
    script.number("lptim3S ActiveAutoReload", 30, "ARR transfer on update")
    script.number("lptim3S ActiveCompare1", 6, "CCR transfer on update")
    script.number("lptim3S CompletedPeriodCount", 1, "preload boundary")

    # COUNTRST is a self-clearing command with three kernel cycles latency.
    script.write(base + CR, 0x9)
    script.run_us(2)
    script.read(base + CR, 0x9, "COUNTRST pending")
    script.run_us(1)
    script.read(base + CR, 1, "COUNTRST self-cleared")
    script.read(base + CNT, 0, "COUNTRST result")

    # RSTARE returns the sampled value and asynchronously clears CNT.
    script.run_us(2)
    script.write(base + CR, 0x11)
    script.read(base + CNT, 2, "RSTARE sampled value")
    script.read(base + CNT, 0, "RSTARE reset after read")

    # LPTIM4 retains the legacy compare/output path but has no CC channels or
    # DMA requests. PRESC=1 divides its 1 MHz kernel clock by two.
    base4 = VARIANTS[3].ns_base
    script.command("lptim4S Reset")
    script.write(base4 + CFGR, 1 << 9)
    script.write(base4 + CR, 1)
    script.run_us(2)
    script.write(base4 + ARR, 3)
    script.write(base4 + CCR1, 1)
    script.run_us(7)
    script.write(base4 + ICR, 0xFFFFFFFF)
    script.write(base4 + CR, 5)
    script.run_us(3)
    script.run_us(3)
    script.read(base4 + CNT, 1, "LPTIM4 prescaler cycle 3")
    script.read(base4 + ISR, 0, "LPTIM4 compare flag not early")
    script.run_us(1)
    script.read(base4 + CNT, 2, "LPTIM4 prescaler cycle 4")
    script.read(base4 + ISR, 1, "LPTIM4 compare flag")
    script.gpio("lptim4S UpdateDMA", "unset", "LPTIM4 has no DMA")


def add_gap_checks(script: Script) -> None:
    base = VARIANTS[0].ns_base
    script.command("lptim1S Reset")
    # Valid programmer-visible modes whose physical input/output frontends are
    # intentionally absent are retained in registers and counted, never faked.
    external = (1 << 0) | (1 << 17) | (1 << 20) | (1 << 23) | (1 << 24)
    script.write(base + CFGR, external)
    script.number(
        "lptim1S UnsupportedExternalClockCount", 1, "external clock gap"
    )
    script.number(
        "lptim1S UnsupportedExternalTriggerCount", 1, "trigger gap"
    )
    script.number("lptim1S UnsupportedEncoderCount", 1, "encoder gap")
    script.number("lptim1S UnsupportedWaveformCount", 1, "waveform gap")
    script.write(base + CCMR1, 1)
    script.number("lptim1S UnsupportedCaptureCount", 1, "capture gap")
    script.write(base + CFGR2, 1)
    script.command("lptim1S OnGPIO 7 true")
    script.number("lptim1S BehavioralGapEventCount", 7, "total gap events")
    script.command("lptim1S TimingBoundary")


def add_clocked_cdc_and_overlap_checks(script: Script) -> None:
    base = VARIANTS[3].ns_base
    script.command("lptim4S Reset")
    script.write(base + CR, 1)
    script.run_us(2)
    script.write(base + ARR, 5)
    script.run_us(2)
    script.command("lptim4S OnGPIO 0 false")
    script.run_us(20)
    script.number("lptim4S ActiveAutoReload", 1, "gated CDC active ARR")
    script.read(base + ISR, 0, "gated CDC status")
    script.command("lptim4S OnGPIO 0 true")
    script.run_us(4)
    script.read(base + ISR, 0, "resumed CDC not early")
    script.run_us(1)
    script.number("lptim4S ActiveAutoReload", 5, "resumed CDC completion")
    script.read(base + ISR, 1 << 4, "resumed CDC ARROK")

    script.write(base + ICR, 0xFFFFFFFF)
    script.write(base + ARR, 6)
    script.write(base + ARR, 7)
    script.number(
        "lptim4S SynchronizationOverlapCount", 1, "ARR overlap count"
    )
    script.run_us(7)
    script.read(base + ARR, 6, "overlap keeps first bus write")
    script.number("lptim4S ActiveAutoReload", 6, "overlap keeps first ARR")


def add_typed_clock_provider_checks(script: Script) -> None:
    base = VARIANTS[0].ns_base
    script.command("lptim1S Reset")
    script.command("lptimClockProvider SetClockFrequencies 1 2000000 500000")
    script.number(
        "lptim1S KernelClockFrequency", 2_000_000, "provider kernel update"
    )
    script.number(
        "lptim1NS KernelClockFrequency",
        2_000_000,
        "provider kernel update shared alias",
    )
    script.number(
        "lptim1S ApbClockFrequency", 500_000, "provider APB update"
    )
    script.number(
        "lptim1NS ApbClockFrequency",
        500_000,
        "provider APB update shared alias",
    )
    script.number(
        "lptimClockProvider RegistrationCount",
        4,
        "aliases never register as clock consumers",
    )

    # At 2 MHz kernel, ENABLE completes in exactly 1 us. The ARR CDC path is
    # 2/500 kHz + 3/2 MHz + 2/500 kHz = 9.5 us, so it cannot complete at 9 us
    # and must have completed after the next 1 us observation quantum.
    script.write(base + CR, 1)
    script.run_us(1)
    script.boolean("lptim1S KernelEnabled", True, "provider enable timing")
    script.write(base + ARR, 9)
    script.run_us(9)
    script.number(
        "lptim1S ActiveAutoReload", 1, "provider CDC not rounded early"
    )
    script.run_us(1)
    script.number(
        "lptim1S ActiveAutoReload", 9, "provider CDC mixed-clock completion"
    )

    # A zero effective frequency means the selected oscillator/domain is not
    # ready. Pending work must retain its phase and consume no virtual cycles.
    script.command("lptim1S Reset")
    script.command("lptimClockProvider SetClockFrequencies 1 0 500000")
    script.number(
        "lptim1S KernelClockFrequency", 0, "stopped provider kernel clock"
    )
    script.write(base + CR, 1)
    script.run_us(20)
    script.boolean(
        "lptim1S KernelEnabled", False, "zero kernel pauses ENABLE"
    )
    script.command("lptimClockProvider SetClockFrequencies 1 2000000 0")
    script.number("lptim1S ApbClockFrequency", 0, "stopped provider APB clock")
    script.run_us(1)
    script.boolean(
        "lptim1S KernelEnabled", True, "restored kernel resumes ENABLE"
    )
    script.write(base + ARR, 11)
    script.run_us(20)
    script.number(
        "lptim1S ActiveAutoReload", 1, "zero APB pauses CDC ingress"
    )
    script.command("lptimClockProvider SetClockFrequencies 1 2000000 500000")
    script.run_us(9)
    script.number(
        "lptim1S ActiveAutoReload", 1, "restored APB CDC not early"
    )
    script.run_us(1)
    script.number(
        "lptim1S ActiveAutoReload", 11, "restored APB resumes CDC phase"
    )


def parse_numbers(output: str) -> list[int]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return [
        int(value, 16 if value.lower().startswith("0x") else 10)
        for value in re.findall(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
        )
    ]


def parse_booleans(output: str) -> list[bool]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return [
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", clean)
    ]


def parse_gpios(output: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)


def parse_clock_domains(output: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(r'(?m)^\s*"?(PCLK[13])"?\s*$', clean)


def compare_observations(
    kind: str,
    observed: list[object],
    expected: list[tuple[str, object]],
    output: str,
) -> None:
    values = [value for _, value in expected]
    if observed == values:
        return
    lines = [f"{kind} observations differ:"]
    count = max(len(observed), len(expected))
    for index in range(count):
        label = expected[index][0] if index < len(expected) else "<extra>"
        want = expected[index][1] if index < len(expected) else "<none>"
        got = observed[index] if index < len(observed) else "<missing>"
        if want != got:
            lines.append(f"  [{index}] {label}: expected={want!r} got={got!r}")
            if len(lines) >= 24:
                break
    raise AssertionError("\n".join(lines) + f"\noutput tail:\n{output[-12000:]}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    if not PLATFORM.is_file():
        parser.error(f"missing LPTIM platform: {PLATFORM}")
    check_local_source_contracts()

    script = Script()
    add_variant_checks(script)
    add_cdc_and_continuous_checks(script)
    add_dier_erratum_checks(script)
    add_single_repetition_checks(script)
    add_preload_reset_and_prescaler_checks(script)
    add_gap_checks(script)
    add_clocked_cdc_and_overlap_checks(script)
    add_typed_clock_provider_checks(script)

    with tempfile.TemporaryDirectory(prefix="stmcal-lptim-test-") as directory:
        temporary = Path(directory)
        config = temporary / "renode.config"
        resc = temporary / "stm32u5_lptim_test.resc"
        make_config(config, temporary / "history")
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
            timeout=60,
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
            f"Renode LPTIM regression failed (exit={result.returncode}):\n"
            f"{output[-16000:]}"
        )

    compare_observations(
        "numeric", parse_numbers(output), script.numbers, output
    )
    compare_observations(
        "boolean", parse_booleans(output), script.booleans, output
    )
    compare_observations("GPIO", parse_gpios(output), script.gpios, output)
    compare_observations(
        "clock-domain", parse_clock_domains(output), script.strings, output
    )

    required_boundaries = (
        "2 APB + 3 kernel + 2 APB cycles",
        "asynchronous inputs, capture/filtering, encoder direction",
        "ES0499 2.17.1 and 2.17.2",
    )
    missing = [item for item in required_boundaries if item not in output]
    if missing:
        raise AssertionError(f"LPTIM fidelity declarations missing: {missing}")

    print(
        "u575-lptim PASS: exact LPTIM1-4 variants, shared S/NS state, "
        "virtual-time CDC/start/count boundaries, repetition/preload, "
        "RCC gate/reset and typed dynamic-clock contracts, IRQ/DMA and "
        "ES0499 behavior"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
