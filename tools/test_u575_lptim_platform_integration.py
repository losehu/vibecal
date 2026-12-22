#!/usr/bin/env python3
"""Verify production STM32U575 LPTIM/RCC/reset/IRQ/DMA topology.

The standalone regression owns detailed LPTIM register and timing coverage.
This test loads the complete platform with the CPU halted and proves that the
four generated windows are gone, each S/NS pair shares one physical state,
RCC drives the real APB and kernel clocks, ResetFabric is the only reset path,
and the documented NVIC/GPDMA connections carry live levels.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
PLATFORM = ROOT / "simulator/renode/stm32u575rit6q.repl"
INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
GENERATED_REPL = ROOT / "simulator/renode/generated/stm32u575_svd_windows.repl"
GENERATED_CS = ROOT / "simulator/renode/generated/stm32u575_svd_windows.cs"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5LPTIM.cs"
CLOCK_POWER = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
RESET_FABRIC = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
)
DMA_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

RCC_S = 0x56020C00
LPTIMS = {
    1: (0x46004400, 0x56004400, 67, (105, 106, 107)),
    2: (0x40009400, 0x50009400, 68, (108, 109, 110)),
    3: (0x46004800, 0x56004800, 98, (111, 112, 113)),
    4: (0x46004C00, 0x56004C00, 110, ()),
}
LPDMA_REQUESTS = {1: (11, 12, 13), 3: (14, 15, 16)}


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


def parse(output: str, pattern: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(pattern, clean, re.MULTILINE)


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    for number, (ns, secure, irq, requests) in LPTIMS.items():
        required = (
            f"lptim{number}S: STMCAL.STM32U5_LPTIM @ sysbus 0x{secure:08X}",
            f"lptim{number}NS: STMCAL.STM32U5_LPTIM @ sysbus 0x{ns:08X}",
            f"LPTIM{number}ClockEnable -> lptim{number}S@0",
            f"IRQ -> nvic@{irq}",
            f"sharedTimer: lptim{number}S",
        )
        missing = [item for item in required if item not in platform]
        if missing:
            raise AssertionError(
                f"production LPTIM{number} topology mismatch: {missing}"
            )
        for output, request in zip(
            ("Capture1DMA", "Capture2DMA", "UpdateDMA"), requests
        ):
            needle = f"{output} -> gpdma1@{request}"
            if needle not in platform:
                raise AssertionError(f"missing LPTIM{number} {needle}")
        for output, request, low_power_request in zip(
            ("Capture1DMA", "Capture2DMA", "UpdateDMA"),
            requests,
            LPDMA_REQUESTS.get(number, ()),
        ):
            needle = (
                f"{output} -> gpdma1@{request} | "
                f"lpdma1S@{low_power_request}"
            )
            if needle not in platform:
                raise AssertionError(f"missing LPTIM{number} fanout {needle}")
    if platform.count("clockProvider: rcc") < 4:
        raise AssertionError("all physical LPTIMs must consume the live RCC provider")
    if re.search(r"(?m)^\s*LPTIM[1-4]Reset\s*->", platform):
        raise AssertionError("LPTIM reset must not bypass ResetFabric")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for number, (ns, secure, irq, _) in LPTIMS.items():
        for name, base in ((f"LPTIM{number}", ns), (f"SEC_LPTIM{number}", secure)):
            item = by_name[name]
            if item["base"] != base or item["size"] != 0x400:
                raise AssertionError(f"{name} SVD mapping changed: {item}")
            if not item["hand_written"]:
                raise AssertionError(f"{name} is still generated")
            interrupts = {entry["value"] for entry in item["interrupts"]}
            if interrupts != {irq}:
                raise AssertionError(f"{name} IRQ mismatch: {interrupts}")

    generated = GENERATED_REPL.read_text(encoding="utf-8") + "\n" + (
        GENERATED_CS.read_text(encoding="utf-8")
    )
    for number in LPTIMS:
        if f"STM32U575_LPTIM{number}_SVDWindow" in generated:
            raise AssertionError(f"generated LPTIM{number} window remains")

    model = MODEL.read_text(encoding="utf-8")
    clock_power = CLOCK_POWER.read_text(encoding="utf-8")
    interfaces = CLOCK_INTERFACES.read_text(encoding="utf-8")
    reset_fabric = RESET_FABRIC.read_text(encoding="utf-8")
    evidence = (
        (model, "ISTM32U5LPTIMClockConsumer"),
        (model, "clockProvider.RegisterLPTIMClockConsumer(this)"),
        (interfaces, "interface ISTM32U5LPTIMClockProvider"),
        (clock_power, "ISTM32U5LPTIMClockProvider"),
        (clock_power, "SynchronizeLPTIMClockConsumersLocked()"),
        (clock_power, "LPTIM1ClockEnable.Set"),
        (clock_power, "LPTIM2ClockEnable.Set"),
        (reset_fabric, '"LPTIM1RST", Target("LPTIM1", 0x56004400)'),
        (reset_fabric, '"LPTIM2RST", Target("LPTIM2", 0x50009400)'),
        (reset_fabric, '"LPTIM3RST", Target("LPTIM3", 0x56004800)'),
        (reset_fabric, '"LPTIM4RST", Target("LPTIM4", 0x56004C00)'),
    )
    absent = [needle for source, needle in evidence if needle not in source]
    if absent:
        raise AssertionError("LPTIM implementation evidence missing: " + ", ".join(absent))

    dma_header = DMA_HEADER.read_text(encoding="utf-8")
    for number, (_, _, _, requests) in LPTIMS.items():
        for suffix, request in zip(("IC1", "IC2", "UE"), requests):
            pattern = rf"^#define GPDMA1_REQUEST_LPTIM{number}_{suffix}\s+{request}U"
            if not re.search(pattern, dma_header, re.MULTILINE):
                raise AssertionError(f"HAL LPTIM{number}_{suffix} request changed")


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production LPTIM topology regression",
        'mach create "stm32u575-lptim-platform"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "cpu IsHalted true",
    ]
    numbers: list[int] = []
    booleans: list[bool] = []
    gpios: list[str] = []

    def number(command: str, expected: int) -> None:
        commands.append(command)
        numbers.append(expected)

    def boolean(command: str, expected: bool) -> None:
        commands.append(command)
        booleans.append(expected)

    def gpio(command: str, expected: str) -> None:
        commands.append(command)
        gpios.append(expected)

    def write(address: int, value: int) -> None:
        commands.append(f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}")

    def read(address: int, expected: int) -> None:
        number(f"sysbus ReadDoubleWord 0x{address:08X}", expected)

    number("rcc GetAttachedLPTIMClockConsumerCount", 4)
    number("rcc GetAttachedLPTIMClockConsumerMask", 0x1E)
    for index in LPTIMS:
        number(f"lptim{index}S KernelClockFrequency", 4_000_000)
        number(f"lptim{index}S ApbClockFrequency", 4_000_000)
        gpio(f"rcc LPTIM{index}ClockEnable", "unset")

    # A write while ENR is clear cannot configure the physical timer.
    ns1, s1, _, _ = LPTIMS[1]
    write(ns1 + 0x0C, 0x00000200)
    read(s1 + 0x0C, 0)
    number("lptim1S InvalidProgrammingSequenceCount", 1)

    # Exact APB3/APB1ENR2 bits gate the four physical instances.
    write(RCC_S + 0xA8, (1 << 11) | (1 << 12) | (1 << 13))
    write(RCC_S + 0xA0, 1 << 5)
    for index in LPTIMS:
        gpio(f"rcc LPTIM{index}ClockEnable", "set")

    # Both aliases expose the same state, and selector changes are pushed by
    # RCC without monitor-side SetClockFrequency calls.
    write(ns1 + 0x0C, 0x00000200)
    read(s1 + 0x0C, 0x00000200)
    write(RCC_S + 0xE8, (2 << 10) | (2 << 8))
    # HSI16 is off at U575 reset. Selecting it first must pause the three
    # kernel domains at 0 Hz; it becomes usable only on the documented RCC
    # ready transition five virtual microseconds after HSION.
    number("rcc GetLPTIMKernelClockFrequency 1", 0)
    number("lptim1S KernelClockFrequency", 0)
    number("lptim3S KernelClockFrequency", 0)
    number("lptim4S KernelClockFrequency", 0)
    write(RCC_S + 0xE0, 2 << 18)
    number("lptim2S KernelClockFrequency", 0)
    write(RCC_S + 0x00, 0x00000135)
    commands.append('emulation RunFor "0.000004"')
    number("lptim1S KernelClockFrequency", 0)
    commands.append('emulation RunFor "0.000001"')
    for index in LPTIMS:
        number(f"lptim{index}S KernelClockFrequency", 16_000_000)

    # HPRE=/2 and PPRE1=/4 retime LPTIM2's APB interface while its HSI16
    # kernel remains independent. PCLK3 follows HCLK until CFGR3 changes.
    write(RCC_S + 0x20, 0x00000058)
    number("lptim2S KernelClockFrequency", 16_000_000)
    number("lptim2S ApbClockFrequency", 500_000)
    number("lptim1S ApbClockFrequency", 2_000_000)
    write(RCC_S + 0x24, 0x00000050)
    number("lptim1S ApbClockFrequency", 500_000)
    number("lptim3S ApbClockFrequency", 500_000)
    write(RCC_S + 0x20, 0x00000000)
    write(RCC_S + 0x24, 0x00000000)
    write(RCC_S + 0xE0, 0)
    write(RCC_S + 0xE8, 0)
    for index in LPTIMS:
        number(f"lptim{index}S KernelClockFrequency", 4_000_000)
        number(f"lptim{index}S ApbClockFrequency", 4_000_000)

    # Drive a real update event through IRQ67 and GPDMA request 107. Detailed
    # edge boundaries are covered by the standalone cycle regression.
    commands.append("lptim1S Reset")
    write(ns1 + 0x10, 1)
    commands.append('emulation RunFor "0.000001"')
    boolean("lptim1S KernelEnabled", True)
    write(ns1 + 0x18, 3)
    write(s1 + 0x14, 1)
    write(ns1 + 0x28, 0)
    commands.append('emulation RunFor "0.000002"')
    write(ns1 + 0x2C, 1 << 1)
    write(s1 + 0x04, 0xFFFFFFFF)
    write(ns1 + 0x08, 0x00800083)
    commands.append('emulation RunFor "0.000002"')
    write(s1 + 0x04, 1 << 24)
    write(ns1 + 0x10, 5)
    commands.append('emulation RunFor "0.000002"')
    gpio("lptim1S IRQ", "set")
    gpio("lptim1S UpdateDMA", "set")
    boolean("gpdma1 GetRequestLevel 107", True)
    boolean("lpdma1S GetRequestLevel 13", True)
    write(s1 + 0x04, 0x80)
    gpio("lptim1S UpdateDMA", "unset")
    boolean("gpdma1 GetRequestLevel 107", False)
    boolean("lpdma1S GetRequestLevel 13", False)

    # ResetFabric resolves the secure physical address. While the RSTR bit is
    # held high, writes remain blocked; deassertion leaves reset values until
    # software explicitly reprograms the timer.
    commands.append("rcc ResetResetFabricCounters")
    write(RCC_S + 0x80, 1 << 11)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    read(ns1 + 0x18, 0)
    gpio("lptim1S IRQ", "unset")
    gpio("lptim1S UpdateDMA", "unset")
    write(ns1 + 0x0C, 0x00000200)
    read(s1 + 0x0C, 0)
    write(RCC_S + 0x80, 0)
    read(ns1 + 0x18, 1)
    write(s1 + 0x0C, 0x00000200)
    read(ns1 + 0x0C, 0x00000200)

    # Closing ENR again freezes programming through both aliases.
    write(RCC_S + 0xA8, 0)
    write(RCC_S + 0xA0, 0)
    for index in LPTIMS:
        gpio(f"rcc LPTIM{index}ClockEnable", "unset")
    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-lptim-platform-") as directory:
        temporary = Path(directory)
        script = temporary / "test.resc"
        expected_numbers, expected_booleans, expected_gpios = make_script(script)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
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
    fatal = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(item in output for item in fatal):
        raise AssertionError(
            f"production LPTIM topology failed (exit={result.returncode}):\n"
            f"{output[-22000:]}"
        )

    numbers = [
        int(item, 16 if item.lower().startswith("0x") else 10)
        for item in parse(output, r"^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$")
    ]
    booleans = [
        item == "True" for item in parse(output, r"^\s*(True|False)\s*$")
    ]
    gpios = parse(output, r"^GPIO:\s*(set|unset)\s*$")
    if numbers != expected_numbers:
        raise AssertionError(
            f"production LPTIM numeric mismatch:\nexpected={expected_numbers}\n"
            f"actual={numbers}\n{output[-18000:]}"
        )
    if booleans != expected_booleans:
        raise AssertionError(
            f"production LPTIM boolean mismatch:\nexpected={expected_booleans}\n"
            f"actual={booleans}\n{output[-18000:]}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"production LPTIM GPIO mismatch:\nexpected={expected_gpios}\n"
            f"actual={gpios}\n{output[-18000:]}"
        )
    print(
        "u575-lptim-platform PASS: physical=4 aliases=8 RCC=3-mux+2-APB "
        "gates=4 ResetFabric=held IRQ=67/68/98/110 GPDMA=105..113 "
        "LPDMA=11..16"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
