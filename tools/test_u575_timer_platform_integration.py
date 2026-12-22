#!/usr/bin/env python3
"""Check that all STM32U575 TIM models are wired into the production REPL.

This test loads the real platform but deliberately keeps the Cortex-M33 halted;
all elapsed time is Renode virtual time.  It therefore validates integration
without depending on a bootloader image or a successful whole-firmware boot.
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
PLATFORM = ROOT / "simulator/renode/stm32u575rit6q.repl"
ANSI_RE = re.compile(r"\x1b\[[0-9;?]*[ -/]*[@-~]")


@dataclass(frozen=True)
class Variant:
    number: int
    base: int
    apb2: bool
    rcc_bit: int
    global_irq: int = -1
    split_irqs: tuple[int, int, int, int] | None = None


VARIANTS = (
    Variant(1, 0x40012C00, True, 11, split_irqs=(41, 42, 43, 44)),
    Variant(2, 0x40000000, False, 0, 45),
    Variant(3, 0x40000400, False, 1, 46),
    Variant(4, 0x40000800, False, 2, 47),
    Variant(5, 0x40000C00, False, 3, 48),
    Variant(6, 0x40001000, False, 4, 49),
    Variant(7, 0x40001400, False, 5, 50),
    Variant(8, 0x40013400, True, 13, split_irqs=(51, 52, 53, 54)),
    Variant(15, 0x40014000, True, 16, 69),
    Variant(16, 0x40014400, True, 17, 70),
    Variant(17, 0x40014800, True, 18, 71),
)


def check_repl_wiring() -> None:
    text = PLATFORM.read_text(encoding="utf-8")
    timer_source = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5Timer.cs"
    ).read_text(encoding="utf-8")
    assert "rcc.ReadDoubleWord" not in timer_source
    assert "SetTimerClockFrequency" not in timer_source
    assert "ISTM32U5TimerClockConsumer.UpdateTimerClockFrequency" in timer_source
    assert "include @peripherals/STMCAL_STM32U5ClockInterfaces.cs" in text
    for variant in VARIANTS:
        number = variant.number
        secure_base = variant.base + 0x10000000
        assert (
            f"tim{number}S: STMCAL.STM32U5_Timer "
            f"@ sysbus 0x{secure_base:08X}"
        ) in text
        assert (
            f"tim{number}NS: STMCAL.STM32U5_Timer "
            f"@ sysbus 0x{variant.base:08X}"
        ) in text
        assert f"sharedTimer: tim{number}S" in text
        assert f"TIM{number}ClockEnable -> tim{number}S@0" in text
        assert f"TIM{number}Reset -> tim{number}S@1" not in text

        match = re.search(
            rf"(?ms)^tim{number}S:.*?(?=^tim{number}NS:)", text
        )
        assert match is not None
        secure_block = match.group(0)
        assert "clockProvider: rcc" in secure_block
        assert "clockEnabled: false" in secure_block
        assert "timerClockFrequency:" not in secure_block
        assert "rcc: rcc" not in secure_block
        if variant.global_irq >= 0:
            assert f"IRQ -> nvic@{variant.global_irq}" in secure_block
        else:
            assert variant.split_irqs is not None
            for output, irq in zip(
                ("BreakIRQ", "UpdateIRQ", "TriggerCommutationIRQ",
                 "CaptureCompareIRQ"),
                variant.split_irqs,
            ):
                assert f"{output} -> nvic@{irq}" in secure_block
    assert "resetFabric: STMCAL.STM32U5_ResetFabric @ none" in text
    assert "resetFabric: resetFabric" in text


def write_config(path: Path, history: Path) -> None:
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
                "max-tb-size = 134217728",
                "",
            )
        ),
        encoding="utf-8",
    )


def add_query(commands: list[str], expected: list[tuple[str, int]],
              command: str, value: int, label: str) -> None:
    commands.append(command)
    expected.append((label, value))


def add_write(commands: list[str], address: int, value: int) -> None:
    commands.append(
        f"sysbus WriteDoubleWord 0x{address:08X} 0x{value & 0xFFFFFFFF:08X}"
    )


def add_read(commands: list[str], expected: list[tuple[str, int]],
             address: int, value: int, label: str) -> None:
    add_query(
        commands,
        expected,
        f"sysbus ReadDoubleWord 0x{address:08X}",
        value & 0xFFFFFFFF,
        label,
    )


def build_script(
    path: Path,
) -> tuple[list[tuple[str, int]], list[tuple[str, str]]]:
    commands = [
        ":name: STM32U575 production timer topology regression",
        'mach create "stm32u575-timer-platform"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "logLevel 3 sysbus",
        # Only peripherals advance while virtual time is stepped below.
        "cpu IsHalted true",
    ]
    expected: list[tuple[str, int]] = []
    expected_gpios: list[tuple[str, str]] = []

    for variant in VARIANTS:
        name = f"tim{variant.number}S"
        enable_offset = 0xA4 if variant.apb2 else 0x9C
        reset_offset = 0x7C if variant.apb2 else 0x74
        for prop, value in (
            ("TimerNumber", variant.number),
            ("ExpectedNonSecureBase", variant.base),
            ("ExpectedSecureBase", variant.base + 0x10000000),
            ("RccEnableOffset", enable_offset),
            ("RccEnableMask", 1 << variant.rcc_bit),
            ("RccResetOffset", reset_offset),
            ("RccResetMask", 1 << variant.rcc_bit),
        ):
            add_query(commands, expected, f"{name} {prop}", value,
                      f"TIM{variant.number}.{prop}")
        if variant.global_irq >= 0:
            add_query(commands, expected, f"{name} GlobalIrqNumber",
                      variant.global_irq, f"TIM{variant.number}.IRQ")
        else:
            assert variant.split_irqs is not None
            for prop, value in zip(
                ("BreakIrqNumber", "UpdateIrqNumber",
                 "TriggerCommutationIrqNumber", "CaptureCompareIrqNumber"),
                variant.split_irqs,
            ):
                add_query(commands, expected, f"{name} {prop}", value,
                          f"TIM{variant.number}.{prop}")

    # RCC APB timer gates reset disabled. The physical timer state must start
    # frozen even before any GPIO transition has occurred on the connection.
    add_write(commands, 0x5000002C, 100)
    add_write(commands, 0x50000014, 1)
    add_write(commands, 0x50000010, 0)
    add_write(commands, 0x50000000, 1)
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x40000024, 0,
             "TIM2 RCC-reset clock gate initial state")
    commands.append("tim2S Reset")

    # Exercise every named RCC edge source, not only the two representative
    # counter paths below. This detects a missing bit or a cross-wired output.
    for variant in VARIANTS:
        commands.append(f"rcc TIM{variant.number}ClockEnable")
        expected_gpios.append((f"TIM{variant.number} gate reset level", "unset"))
        commands.append(f"rcc TIM{variant.number}Reset")
        expected_gpios.append((f"TIM{variant.number} reset reset level", "unset"))
    add_write(commands, 0x56020C9C, 0x3F)
    add_write(commands, 0x56020CA4, (1 << 11) | (1 << 13) | (7 << 16))
    for variant in VARIANTS:
        commands.append(f"rcc TIM{variant.number}ClockEnable")
        expected_gpios.append((f"TIM{variant.number} gate asserted", "set"))
    add_write(commands, 0x46020C9C, 0)
    add_write(commands, 0x46020CA4, 0)
    add_write(commands, 0x56020C74, 0x3F)
    add_write(commands, 0x56020C7C, (1 << 11) | (1 << 13) | (7 << 16))
    for variant in VARIANTS:
        commands.append(f"rcc TIM{variant.number}Reset")
        expected_gpios.append((f"TIM{variant.number} reset asserted", "set"))
    add_write(commands, 0x46020C74, 0)
    add_write(commands, 0x46020C7C, 0)

    # A secure write must be immediately visible through the NS frontend.
    add_write(commands, 0x50014824, 0x1234)
    add_read(commands, expected, 0x40014824, 0x1234, "TIM17 shared aliases")

    # All eleven physical timers register exactly once. The NS frontends share
    # those states and therefore never register a second clock consumer.
    add_query(commands, expected, "rcc GetAttachedTimerClockConsumerCount",
              11, "RCC timer clock consumer count")
    add_query(commands, expected, "rcc GetAttachedTimerClockConsumerMask",
              0x381FE, "RCC timer clock consumer mask")
    add_query(commands, expected, "rcc GetTimerClockFrequency 2", 4_000_000,
              "TIM2 reset TIMxCLK")
    add_query(commands, expected, "rcc GetTimerClockFrequency 1", 4_000_000,
              "TIM1 reset TIMxCLK")
    add_query(commands, expected, "tim2S TimerClockFrequency", 4_000_000,
              "TIM2 secure reset clock callback")
    add_query(commands, expected, "tim2NS TimerClockFrequency", 4_000_000,
              "TIM2 shared NS reset clock")

    # Run TIM2 (APB1) and TIM1 (APB2) continuously across an actual SYSCLK
    # source transition. HSI becomes ready after five virtual microseconds;
    # SWS and both timer consumers change only at the following 1-us mux edge.
    add_write(commands, 0x56020C9C, 1)
    add_write(commands, 0x56020CA4, 1 << 11)
    for base in (0x50000000, 0x50012C00):
        add_write(commands, base + 0x2C, 1000)
        add_write(commands, base + 0x14, 1)
        add_write(commands, base + 0x10, 0)
        add_write(commands, base + 0x00, 1)
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x40000024, 4,
             "TIM2 reset MSIS interval")
    add_read(commands, expected, 0x40012C24, 4,
             "TIM1 reset MSIS interval")
    add_write(commands, 0x56020C00, 0x00000135)
    commands.append('emulation RunFor "0.000005"')
    add_read(commands, expected, 0x50000024, 24,
             "TIM2 HSI startup preserves old clock")
    add_write(commands, 0x46020C1C, 1)
    add_query(commands, expected, "tim2S TimerClockFrequency", 4_000_000,
              "TIM2 before HSI mux boundary")
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x40000024, 28,
             "TIM2 continuous at HSI mux boundary")
    add_query(commands, expected, "tim2S TimerClockFrequency", 16_000_000,
              "TIM2 after HSI mux boundary")
    add_query(commands, expected, "tim1S TimerClockFrequency", 16_000_000,
              "TIM1 after HSI mux boundary")
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x50000024, 44,
             "TIM2 first HSI interval")
    add_read(commands, expected, 0x50012C24, 44,
             "TIM1 first HSI interval")

    # HCLK=/2, PCLK1=/4 and PCLK2=/2. Per RM0456, divided APB domains feed
    # TIMxCLK=2*PCLKx: TIM2 becomes 4 MHz and TIM1 becomes 8 MHz immediately.
    add_write(commands, 0x56020C20, 0x00006458)
    for variant in VARIANTS:
        frequency = 8_000_000 if variant.apb2 else 4_000_000
        add_query(
            commands,
            expected,
            f"rcc GetTimerClockFrequency {variant.number}",
            frequency,
            f"TIM{variant.number} RCC APB x2 formula",
        )
        add_query(
            commands,
            expected,
            f"tim{variant.number}S TimerClockFrequency",
            frequency,
            f"TIM{variant.number} pushed APB clock",
        )
    add_query(commands, expected, "tim2NS TimerClockFrequency", 4_000_000,
              "TIM2 NS frontend sees pushed clock")
    commands.append('emulation RunFor "0.000002"')
    add_read(commands, expected, 0x40000024, 52,
             "TIM2 continuous across PPRE1 change")
    add_read(commands, expected, 0x40012C24, 60,
             "TIM1 continuous across PPRE2 change")

    # At the live 4-MHz APB1 timer clock, ARR=27 updates exactly at 7 us.
    add_write(commands, 0x50000000, 0)
    add_write(commands, 0x5000002C, 27)
    add_write(commands, 0x50000014, 1)
    add_write(commands, 0x50000010, 0)
    add_write(commands, 0x5000000C, 1)
    add_write(commands, 0x50000000, 1)
    commands.append('emulation RunFor "0.000006"')
    add_read(commands, expected, 0x40000024, 24,
             "TIM2 divided clock one microsecond before IRQ")
    commands.append("tim2S IRQ")
    expected_gpios.append(("TIM2 divided-clock IRQ not early", "unset"))
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x40000024, 0,
             "TIM2 divided clock update boundary")
    add_read(commands, expected, 0x40000010, 0x1F,
             "TIM2 divided clock UIF/zero-CCR boundary")
    commands.append("tim2S IRQ")
    expected_gpios.append(("TIM2 divided-clock IRQ", "set"))

    # Restoring /1 makes both timer domains equal HCLK immediately. Then switch
    # SYSCLK back to MSIS while counting: the last HSI interval completes at
    # 16 MHz and the following interval advances at 4 MHz.
    add_write(commands, 0x50000010, 0)
    add_write(commands, 0x56020C20, 0)
    add_query(commands, expected, "tim2S TimerClockFrequency", 16_000_000,
              "TIM2 restored APB /1")
    add_write(commands, 0x50000000, 0)
    add_write(commands, 0x5000002C, 1000)
    add_write(commands, 0x50000014, 1)
    add_write(commands, 0x50000010, 0)
    add_write(commands, 0x50000000, 1)
    add_write(commands, 0x46020C1C, 0)
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x50000024, 16,
             "TIM2 final HSI interval at MSIS mux boundary")
    add_query(commands, expected, "tim2S TimerClockFrequency", 4_000_000,
              "TIM2 after MSIS mux boundary")
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x40000024, 20,
             "TIM2 first restored MSIS interval")

    # Leave both representative timers gated before the dedicated RCC
    # gate/reset edge checks below.
    add_write(commands, 0x46020C9C, 0)
    add_write(commands, 0x46020CA4, 0)

    # TIM2 proves the APB1ENR1/APB1RSTR1 connections. At reset MSIS, one
    # microsecond advances four ticks; a falling gate freezes at that edge.
    add_write(commands, 0x5000002C, 1000)
    add_write(commands, 0x40000014, 1)
    add_write(commands, 0x50000010, 0)
    add_write(commands, 0x40000000, 1)
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x50000024, 0, "TIM2 reset clock gate")
    add_write(commands, 0x56020C9C, 1)
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x40000024, 4, "TIM2 APB1 gate rise")
    add_write(commands, 0x46020C9C, 0)
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x50000024, 4, "TIM2 APB1 gate fall")
    add_write(commands, 0x56020C74, 1)
    add_read(commands, expected, 0x40000024, 0,
             "TIM2 NS bus blocked while reset held")
    add_read(commands, expected, 0x5000002C, 0,
             "TIM2 S bus blocked while reset held")
    add_write(commands, 0x4000002C, 0x1234)
    add_write(commands, 0x5000002C, 0x5678)
    add_read(commands, expected, 0x4000002C, 0,
             "TIM2 NS write blocked while reset held")
    add_read(commands, expected, 0x5000002C, 0,
             "TIM2 S write blocked while reset held")
    add_write(commands, 0x46020C74, 0)
    add_read(commands, expected, 0x40000024, 0,
             "TIM2 reset CNT after release")
    add_read(commands, expected, 0x5000002C, 0xFFFFFFFF,
             "TIM2 reset ARR after release")

    # TIM1 independently covers the APB2 enable/reset bank and its secure/NS
    # aliases; split IRQ numbers were checked from the live instance above.
    add_write(commands, 0x50012C2C, 1000)
    add_write(commands, 0x40012C14, 1)
    add_write(commands, 0x50012C10, 0)
    add_write(commands, 0x40012C00, 1)
    add_write(commands, 0x56020CA4, 1 << 11)
    commands.append('emulation RunFor "0.000001"')
    add_read(commands, expected, 0x40012C24, 4, "TIM1 APB2 gate rise")
    add_write(commands, 0x46020C7C, 1 << 11)
    add_read(commands, expected, 0x50012C24, 0,
             "TIM1 S bus blocked while reset held")
    add_read(commands, expected, 0x40012C2C, 0,
             "TIM1 NS bus blocked while reset held")
    add_write(commands, 0x50012C2C, 0x1234)
    add_write(commands, 0x40012C2C, 0x5678)
    add_read(commands, expected, 0x50012C2C, 0,
             "TIM1 S write blocked while reset held")
    add_read(commands, expected, 0x40012C2C, 0,
             "TIM1 NS write blocked while reset held")
    add_write(commands, 0x46020C7C, 0)
    add_read(commands, expected, 0x50012C24, 0,
             "TIM1 reset CNT after release")
    add_read(commands, expected, 0x40012C2C, 0xFFFF,
             "TIM1 reset ARR after release")

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return expected, expected_gpios


def parse_numbers(output: str) -> list[int]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return [
        int(match.group(1), 16 if match.group(1).lower().startswith("0x") else 10)
        for match in re.finditer(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
        )
    ]


def parse_gpios(output: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_repl_wiring()

    with tempfile.TemporaryDirectory(prefix="stmcal-timer-platform-") as directory:
        temporary = Path(directory)
        script = temporary / "timer-platform.resc"
        config = temporary / "renode.config"
        write_config(config, temporary / "history")
        expected, expected_gpios = build_script(script)
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(temporary / "bundle")
        result = subprocess.run(
            [
                args.renode,
                "--plain",
                "--disable-xwt",
                "--console",
                "--config",
                str(config),
                str(script),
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
            f"Renode production TIM integration failed (exit={result.returncode}):\n"
            f"{output[-12000:]}"
        )

    observed = parse_numbers(output)
    if len(observed) != len(expected):
        raise AssertionError(
            "numeric observation count differs: "
            f"expected={len(expected)} observed={len(observed)}\n"
            f"output tail:\n{output[-12000:]}"
        )
    for index, ((label, wanted), actual) in enumerate(zip(expected, observed)):
        if actual != wanted:
            raise AssertionError(
                f"observation {index} failed ({label}): "
                f"expected=0x{wanted:X} observed=0x{actual:X}\n"
                f"output tail:\n{output[-12000:]}"
            )

    observed_gpios = parse_gpios(output)
    if len(observed_gpios) != len(expected_gpios):
        raise AssertionError(
            "GPIO observation count differs: "
            f"expected={len(expected_gpios)} observed={len(observed_gpios)}\n"
            f"output tail:\n{output[-12000:]}"
        )
    for index, ((label, wanted), actual) in enumerate(
        zip(expected_gpios, observed_gpios)
    ):
        if actual != wanted:
            raise AssertionError(
                f"GPIO observation {index} failed ({label}): "
                f"expected={wanted} observed={actual}\n"
                f"output tail:\n{output[-12000:]}"
            )

    print(
        "u575-timer-platform PASS: aliases=22 variants=11 "
        "IRQs=45..54,69..71 RCC=MSIS/HSI+HPRE/PPRE+x2 "
        "gate/reset virtual-time=dynamic"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
