#!/usr/bin/env python3
"""Verify production STM32U575 CORDIC HCLK/reset/IRQ/DMA integration."""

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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5CORDIC.cs"
CLOCK_POWER = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
RESET_FABRIC = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
DMA_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
DEVICE_HEADER = ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

CORDIC_NS = 0x40021000
CORDIC_S = 0x50021000
RCC_S = 0x56020C00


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
    return re.findall(
        pattern, ANSI_RE.sub("", output).replace("\r", ""), re.MULTILINE
    )


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    required = (
        "CORDICClockEnable -> cordic@0",
        "cordic: STMCAL.STM32U5_CORDIC @ {",
        "address: 0x40021000; size: 0x400",
        "address: 0x50021000; size: 0x400",
        "clockProvider: rcc",
        "IRQ -> nvic@123",
        "DMAReadRequest -> gpdma1@101",
        "DMAWriteRequest -> gpdma1@102",
    )
    missing = [item for item in required if item not in platform]
    if missing:
        raise AssertionError("production CORDIC topology mismatch: " + ", ".join(missing))
    if platform.count("cordic: STMCAL.STM32U5_CORDIC") != 1:
        raise AssertionError("production must instantiate one physical CORDIC")
    if re.search(r"(?m)^\s*CORDICReset\s*->", platform):
        raise AssertionError("CORDIC reset must be owned only by ResetFabric")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for name, base in (("CORDIC", CORDIC_NS), ("SEC_CORDIC", CORDIC_S)):
        item = by_name[name]
        if item["base"] != base or item["size"] != 0x400:
            raise AssertionError(f"{name} mapping drift: {item}")
        if not item["hand_written"]:
            raise AssertionError(f"{name} is still generated")
        if {irq["value"] for irq in item["interrupts"]} != {123}:
            raise AssertionError(f"{name} IRQ drift")
    generated = GENERATED_REPL.read_text(encoding="utf-8") + "\n" + (
        GENERATED_CS.read_text(encoding="utf-8")
    )
    if "STM32U575_CORDIC_SVDWindow" in generated:
        raise AssertionError("generated CORDIC window remains")

    model = MODEL.read_text(encoding="utf-8")
    clock = CLOCK_POWER.read_text(encoding="utf-8")
    reset = RESET_FABRIC.read_text(encoding="utf-8")
    evidence = (
        (model, "IGPIOReceiver, ISTM32U5HClockConsumer"),
        (model, "clockProvider.RegisterHClockConsumer(this)"),
        (model, "IsCycleAccurate() => false"),
        (clock, "CORDICClockEnable.Set((ahb1 & (1U << 1)) != 0)"),
        (reset, '"CORDICRST", Target("CORDIC", 0x50021000)'),
    )
    absent = [needle for source, needle in evidence if needle not in source]
    if absent:
        raise AssertionError("CORDIC integration evidence missing: " + ", ".join(absent))
    header = DEVICE_HEADER.read_text(encoding="utf-8")
    for name, bit in (
        ("RCC_AHB1RSTR_CORDICRST_Pos", 1),
        ("RCC_AHB1ENR_CORDICEN_Pos", 1),
    ):
        if not re.search(rf"^#define\s+{name}\s+\({bit}UL\)", header, re.MULTILINE):
            raise AssertionError(f"CMSIS {name} drift")
    dma_header = DMA_HEADER.read_text(encoding="utf-8")
    for name, request in (("READ", 101), ("WRITE", 102)):
        if not re.search(
            rf"^#define\s+GPDMA1_REQUEST_CORDIC_{name}\s+{request}U\b",
            dma_header,
            re.MULTILINE,
        ):
            raise AssertionError(f"HAL CORDIC {name} request drift")


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production CORDIC integration regression",
        'mach create "stm32u575-cordic-platform"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "cpu IsHalted true",
        "logLevel 3 sysbus",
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

    number("rcc GetHClockFrequency", 4_000_000)
    number("cordic GetHClockFrequency", 4_000_000)
    boolean("cordic GetClockEnabled", False)
    gpio("rcc CORDICClockEnable", "unset")
    read(CORDIC_NS, 0)
    number("cordic GetClockGatedAccessCount", 1)

    # Exact AHB1ENR bit 1 opens both aliases. SQRT at PRECISION=3 completes
    # after exactly three live HCLK cycles (750 ns at the reset 4 MHz HCLK).
    write(RCC_S + 0x88, 1 << 1)
    boolean("cordic GetClockEnabled", True)
    gpio("rcc CORDICClockEnable", "set")
    read(CORDIC_S, 0x50)
    write(CORDIC_NS, 0x00070139)
    gpio("cordic DMAWriteRequest", "set")
    boolean("gpdma1 GetRequestLevel 102", True)
    write(CORDIC_S + 0x04, 0x40000000)
    number("cordic GetScheduledHClockCycles", 3)
    commands.append('emulation RunFor "0.000000749"')
    read(CORDIC_NS, 0x00070139)
    gpio("cordic IRQ", "unset")
    commands.append('emulation RunFor "0.000000001"')
    read(CORDIC_S, 0x80070139)
    gpio("cordic IRQ", "set")
    gpio("cordic DMAReadRequest", "set")
    boolean("gpdma1 GetRequestLevel 101", True)
    read(CORDIC_NS + 0x08, 0x3FFFFA00)
    gpio("cordic IRQ", "unset")
    gpio("cordic DMAReadRequest", "unset")
    boolean("gpdma1 GetRequestLevel 101", False)

    # HPRE=/2 propagates 2 MHz HCLK. Gating after one cycle pauses the next
    # three-cycle operation; no monitor-side SetHClockFrequency is used.
    write(RCC_S + 0x20, 0x00000008)
    number("rcc GetHClockFrequency", 2_000_000)
    number("cordic GetHClockFrequency", 2_000_000)
    write(CORDIC_S, 0x00010139)
    write(CORDIC_NS + 0x04, 0x40000000)
    commands.append('emulation RunFor "0.000000500"')
    write(RCC_S + 0x88, 0)
    boolean("cordic GetClockEnabled", False)
    commands.append('emulation RunFor "0.000010"')
    gpio("cordic IRQ", "unset")
    write(RCC_S + 0x88, 1 << 1)
    commands.append('emulation RunFor "0.000000999"')
    gpio("cordic IRQ", "unset")
    commands.append('emulation RunFor "0.000000001"')
    gpio("cordic IRQ", "set")
    read(CORDIC_S + 0x08, 0x3FFFFA00)

    # ResetFabric resolves the secure address, resets one physical state and
    # holds both aliases inaccessible until AHB1RSTR bit 1 is deasserted.
    commands.append("rcc ResetResetFabricCounters")
    write(RCC_S + 0x60, 1 << 1)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    read(CORDIC_NS, 0)
    write(CORDIC_S, 0x00000060)
    read(CORDIC_NS, 0)
    write(RCC_S + 0x60, 0)
    read(CORDIC_S, 0x50)
    boolean("cordic GetResetAsserted", False)
    boolean("cordic IsCycleAccurate", False)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-cordic-platform-") as directory:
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
            f"production CORDIC integration failed (exit={result.returncode}):\n"
            f"{output[-24000:]}"
        )
    numbers = [
        int(item, 16 if item.lower().startswith("0x") else 10)
        for item in parse(output, r"^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$")
    ]
    booleans = [item == "True" for item in parse(output, r"^\s*(True|False)\s*$")]
    gpios = parse(output, r"^GPIO:\s*(set|unset)\s*$")
    if numbers != expected_numbers:
        raise AssertionError(
            f"production CORDIC numeric mismatch:\nexpected={expected_numbers}\n"
            f"actual={numbers}\n{output[-20000:]}"
        )
    if booleans != expected_booleans:
        raise AssertionError(
            f"production CORDIC boolean mismatch:\nexpected={expected_booleans}\n"
            f"actual={booleans}\n{output[-20000:]}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"production CORDIC GPIO mismatch:\nexpected={expected_gpios}\n"
            f"actual={gpios}\n{output[-20000:]}"
        )
    print(
        "u575-cordic-platform PASS: physical=1 aliases=2 HCLK=typed "
        "gate=AHB1.1 precision=3-cycles pause/resume ResetFabric=held "
        "IRQ=123 GPDMA=101/102"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
