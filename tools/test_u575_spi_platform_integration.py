#!/usr/bin/env python3
"""Verify the production STM32U575 SPI/RCC/IRQ/DMA topology.

The standalone SPI regression proves the controller state machine and a real
ISPIPeripheral exchange.  This companion loads the complete production REPL,
halts the CPU, and proves that the generated SVD windows are gone, every S/NS
alias reaches one physical SPI, and RCC APB gates/resets reach SPI1/2/3 at the
documented bits.  Static topology assertions lock the U575 IRQ and GPDMA
request numbers to the SVD/HAL evidence used by the platform.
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
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

RCC = 0x56020C00
SPI1_NS, SPI1_S = 0x40013000, 0x50013000
SPI2_NS, SPI2_S = 0x40003800, 0x50003800
SPI3_NS, SPI3_S = 0x46002000, 0x56002000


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
    source = PLATFORM.read_text(encoding="utf-8")
    required = (
        "SPI1ClockEnable -> spi1@0",
        "SPI2ClockEnable -> spi2@0",
        "SPI3ClockEnable -> spi3@0",
        "resetFabric: STMCAL.STM32U5_ResetFabric @ none",
        "resetFabric: resetFabric",
        "IRQ -> nvic@59",
        "IRQ -> nvic@60",
        "IRQ -> nvic@99",
        "RxDMARequest -> gpdma1@6",
        "TxDMARequest -> gpdma1@7",
        "RxDMARequest -> gpdma1@8",
        "TxDMARequest -> gpdma1@9",
        "RxDMARequest -> gpdma1@10",
        "TxDMARequest -> gpdma1@11",
        "include @peripherals/STMCAL_STM32U5SPI.cs",
    )
    missing = [item for item in required if item not in source]
    if missing:
        raise AssertionError("production SPI topology missing: " + ", ".join(missing))
    for connection in ("SPI1Reset ->", "SPI2Reset ->", "SPI3Reset ->"):
        if connection in source:
            raise AssertionError(
                f"production SPI reset would run twice: {connection}"
            )

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    instances = {
        item["name"]: item
        for item in inventory
        if item["name"] in {
            "SPI1", "SPI2", "SPI3", "SEC_SPI1", "SEC_SPI2", "SEC_SPI3"
        }
    }
    if len(instances) != 6 or not all(item["hand_written"] for item in instances.values()):
        raise AssertionError("all six U575 SPI address instances must be hand-written")
    expected_irqs = {
        "SPI1": 59, "SEC_SPI1": 59,
        "SPI2": 60, "SEC_SPI2": 60,
        "SPI3": 99, "SEC_SPI3": 99,
    }
    for name, irq in expected_irqs.items():
        observed = [entry["value"] for entry in instances[name]["interrupts"]]
        if observed != [irq]:
            raise AssertionError(f"{name} IRQ mismatch: {observed} != {[irq]}")


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production SPI topology regression",
        'mach create "stm32u575-spi-platform"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "logLevel 3 sysbus",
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

    for name in ("spi1", "spi2", "spi3"):
        boolean(f"{name} GetClockEnabled", False)
    for base in (SPI1_NS, SPI2_NS, SPI3_NS):
        number(f"sysbus ReadDoubleWord 0x{base + 8:08X}", 0)
    for name in ("spi1", "spi2", "spi3"):
        number(f"{name} GetClockGatedAccessCount", 1)

    commands.extend(
        (
            f"sysbus WriteDoubleWord 0x{RCC + 0xA4:08X} 0x00001000",
            f"sysbus WriteDoubleWord 0x{RCC + 0x9C:08X} 0x00004000",
            f"sysbus WriteDoubleWord 0x{RCC + 0xA8:08X} 0x00000020",
        )
    )
    for output in ("SPI1ClockEnable", "SPI2ClockEnable", "SPI3ClockEnable"):
        gpio(f"rcc {output}", "set")
    for name in ("spi1", "spi2", "spi3"):
        boolean(f"{name} GetClockEnabled", True)
    for base in (SPI1_S, SPI2_S, SPI3_S):
        number(f"sysbus ReadDoubleWord 0x{base + 8:08X}", 0x70007)

    # Security aliases of each instance share ordinary configuration state.
    for secure, nonsecure in (
        (SPI1_S, SPI1_NS), (SPI2_S, SPI2_NS), (SPI3_S, SPI3_NS)
    ):
        commands.append(
            f"sysbus WriteDoubleWord 0x{secure + 0x0C:08X} 0x00400000"
        )
        number(f"sysbus ReadDoubleWord 0x{nonsecure + 0x0C:08X}", 0x400000)

    # TXPIE drives the real controller IRQ level; IRQ-to-NVIC line numbers are
    # locked by check_static_topology above.
    commands.append(f"sysbus WriteDoubleWord 0x{SPI1_NS + 0x10:08X} 0x2")
    commands.append(f"sysbus WriteDoubleWord 0x{SPI1_NS:08X} 0x1")
    gpio("spi1 IRQ", "set")

    commands.extend(
        (
            f"sysbus WriteDoubleWord 0x{RCC + 0x7C:08X} 0x00001000",
            f"sysbus WriteDoubleWord 0x{RCC + 0x74:08X} 0x00004000",
            f"sysbus WriteDoubleWord 0x{RCC + 0x80:08X} 0x00000020",
        )
    )
    for name in ("spi1", "spi2", "spi3"):
        # ResetFabric invokes the physical instance's Reset() exactly once at
        # the assertion edge and holds its bus object inaccessible. No duplicate
        # GPIO receiver is connected, so this model-local diagnostic stays low.
        boolean(f"{name} GetResetAsserted", False)
    number("rcc GetResetFabricHeldTargetCount", 3)
    number("rcc GetResetFabricHeldPeripheralCount", 3)
    for base in (SPI1_NS, SPI2_NS, SPI3_NS):
        number(f"sysbus ReadDoubleWord 0x{base + 8:08X}", 0)
    for secure, nonsecure in (
        (SPI1_S, SPI1_NS), (SPI2_S, SPI2_NS), (SPI3_S, SPI3_NS)
    ):
        commands.append(
            f"sysbus WriteDoubleWord 0x{nonsecure + 0x0C:08X} 0x00ABCDEF"
        )
        commands.append(
            f"sysbus WriteDoubleWord 0x{secure + 0x0C:08X} 0x00123456"
        )
        number(f"sysbus ReadDoubleWord 0x{nonsecure + 0x0C:08X}", 0)
        number(f"sysbus ReadDoubleWord 0x{secure + 0x0C:08X}", 0)

    commands.extend(
        (
            f"sysbus WriteDoubleWord 0x{RCC + 0x7C:08X} 0x0",
            f"sysbus WriteDoubleWord 0x{RCC + 0x74:08X} 0x0",
            f"sysbus WriteDoubleWord 0x{RCC + 0x80:08X} 0x0",
        )
    )
    number("rcc GetResetFabricHeldTargetCount", 0)
    number("rcc GetResetFabricHeldPeripheralCount", 0)
    number("rcc GetResetFabricReleaseRefreshCount", 3)
    for name in ("spi1", "spi2", "spi3"):
        boolean(f"{name} GetResetAsserted", False)
    for base in (SPI1_S, SPI2_S, SPI3_S):
        number(f"sysbus ReadDoubleWord 0x{base + 8:08X}", 0x70007)
        number(f"sysbus ReadDoubleWord 0x{base + 0x0C:08X}", 0)
    gpio("spi1 IRQ", "unset")
    number("rcc GetUnsupportedResetBitWriteCount", 0)

    commands.extend(
        (
            f"sysbus WriteDoubleWord 0x{RCC + 0xA4:08X} 0x0",
            f"sysbus WriteDoubleWord 0x{RCC + 0x9C:08X} 0x0",
            f"sysbus WriteDoubleWord 0x{RCC + 0xA8:08X} 0x0",
        )
    )
    for name in ("spi1", "spi2", "spi3"):
        boolean(f"{name} GetClockEnabled", False)
    for base in (SPI1_NS, SPI2_NS, SPI3_NS):
        number(f"sysbus ReadDoubleWord 0x{base + 8:08X}", 0)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-spi-platform-") as directory:
        temporary = Path(directory)
        script = temporary / "test.resc"
        expected_numbers, expected_booleans, expected_gpios = make_script(script)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(temporary / "bundle")
        result = subprocess.run(
            [
                args.renode, "--plain", "--disable-xwt", "--console",
                "--config", str(config), str(script), "-e", "quit",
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
            f"production SPI topology failed (exit={result.returncode}):\n"
            f"{output[-16000:]}"
        )

    number_text = parse(output, r"^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$")
    numbers = [
        int(item, 16 if item.lower().startswith("0x") else 10)
        for item in number_text
    ]
    booleans = [item == "True" for item in parse(output, r"^\s*(True|False)\s*$")]
    gpios = parse(output, r"^GPIO:\s*(set|unset)\s*$")
    if numbers != expected_numbers:
        raise AssertionError(
            f"production SPI numeric mismatch:\nexpected={expected_numbers}\n"
            f"actual={numbers}\n{output[-16000:]}"
        )
    if booleans != expected_booleans:
        raise AssertionError(
            f"production SPI boolean mismatch:\nexpected={expected_booleans}\n"
            f"actual={booleans}\n{output[-16000:]}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"production SPI GPIO mismatch:\nexpected={expected_gpios}\n"
            f"actual={gpios}\n{output[-16000:]}"
        )

    print(
        "u575-spi-platform PASS: aliases=6 physical=3 IRQ=59/60/99 "
        "GPDMA=6..11 RCC=APB1/APB2/APB3 gate+reset"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
