#!/usr/bin/env python3
"""Verify production STM32U575 I2C/RCC/reset/IRQ/DMA topology.

The standalone regression proves II2CPeripheral transactions. This companion
loads the complete production platform with the CPU halted and proves that the
four generated I2C windows disappeared, every S/NS pair reaches one physical
controller, RCC gates and ResetFabric reach the documented instances, and the
SVD IRQ plus HAL GPDMA request numbers are wired without a second reset path.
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
PLATFORM = ROOT / "simulator/renode/stm32u575rit6q.repl"
INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
GENERATED_REPL = ROOT / "simulator/renode/generated/stm32u575_svd_windows.repl"
GENERATED_CS = ROOT / "simulator/renode/generated/stm32u575_svd_windows.cs"
CLOCK_POWER = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
)
RESET_FABRIC = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
)
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5I2C.cs"
DMA_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

RCC = 0x56020C00


@dataclass(frozen=True)
class Instance:
    number: int
    nonsecure: int
    secure: int
    enable_offset: int
    enable_bit: int
    reset_offset: int
    reset_bit: int
    event_irq: int
    error_irq: int
    dma_rx: int
    dma_tx: int
    dma_event: int


INSTANCES = (
    Instance(1, 0x40005400, 0x50005400, 0x9C, 21, 0x74, 21,
             55, 56, 12, 13, 14),
    Instance(2, 0x40005800, 0x50005800, 0x9C, 22, 0x74, 22,
             57, 58, 15, 16, 17),
    Instance(3, 0x46002800, 0x56002800, 0xA8, 7, 0x80, 7,
             88, 89, 18, 19, 20),
    Instance(4, 0x40008400, 0x50008400, 0xA0, 1, 0x78, 1,
             101, 100, 21, 22, 23),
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


def parse(output: str, pattern: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(pattern, clean, re.MULTILINE)


def instance_block(source: str, number: int) -> str:
    match = re.search(
        rf"(?ms)^i2c{number}: STMCAL\.STM32U5_I2C .*?"
        rf"(?=^i2c{number + 1}:|^// One state machine represents each physical timer)",
        source,
    )
    if match is None:
        raise AssertionError(f"production I2C{number} block is missing")
    return match.group(0)


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    clock_power = CLOCK_POWER.read_text(encoding="utf-8")
    reset_fabric = RESET_FABRIC.read_text(encoding="utf-8")
    model = MODEL.read_text(encoding="utf-8")

    for number in range(1, 5):
        required = f"I2C{number}ClockEnable -> i2c{number}@0"
        if required not in platform:
            raise AssertionError(f"production I2C gate missing: {required}")
        if f"I2C{number}Reset ->" in platform:
            raise AssertionError(
                f"production I2C{number} would reset twice instead of ResetFabric only"
            )
    if "resetFabric: resetFabric" not in platform:
        raise AssertionError("RCC is not connected to the physical reset fabric")
    if "include @peripherals/STMCAL_STM32U5I2C.cs" not in platform:
        raise AssertionError("production I2C model source is not included")

    if "Target mode, SMBus/PEC" not in model or "IsCycleAccurate()" not in model:
        raise AssertionError("I2C non-cycle timing boundary disappeared")

    expected_dma_macros: dict[str, int] = {}
    dma_header = DMA_HEADER.read_text(encoding="utf-8")
    for macro, value in re.findall(
        r"^#define GPDMA1_REQUEST_(I2C[1-4]_(?:RX|TX|EVC))\s+(\d+)U",
        dma_header,
        re.MULTILINE,
    ):
        expected_dma_macros[macro] = int(value)

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for instance in INSTANCES:
        block = instance_block(platform, instance.number)
        required = (
            f"address: 0x{instance.nonsecure:08X}",
            f"address: 0x{instance.secure:08X}",
            f"i2cNumber: {instance.number}",
            "clockEnabled: false",
            f"EventIRQ -> nvic@{instance.event_irq}",
            f"ErrorIRQ -> nvic@{instance.error_irq}",
            f"RxDMARequest -> gpdma1@{instance.dma_rx}",
            f"TxDMARequest -> gpdma1@{instance.dma_tx}",
            f"EventDMARequest -> gpdma1@{instance.dma_event}",
        )
        missing = [item for item in required if item not in block]
        if missing:
            raise AssertionError(
                f"I2C{instance.number} topology mismatch: {', '.join(missing)}"
            )

        for prefix in ("", "SEC_"):
            name = f"{prefix}I2C{instance.number}"
            entry = by_name[name]
            if not entry["hand_written"]:
                raise AssertionError(f"{name} still classified as generated")
            interrupts = {
                item["name"]: item["value"] for item in entry["interrupts"]
            }
            if interrupts != {
                f"I2C{instance.number}_EV": instance.event_irq,
                f"I2C{instance.number}_ER": instance.error_irq,
            }:
                raise AssertionError(f"{name} SVD IRQ mismatch: {interrupts}")

        expected_dma = {
            f"I2C{instance.number}_RX": instance.dma_rx,
            f"I2C{instance.number}_TX": instance.dma_tx,
            f"I2C{instance.number}_EVC": instance.dma_event,
        }
        for name, value in expected_dma.items():
            if expected_dma_macros.get(name) != value:
                raise AssertionError(
                    f"HAL GPDMA request changed: {name}="
                    f"{expected_dma_macros.get(name)} != {value}"
                )

    generated = GENERATED_REPL.read_text(encoding="utf-8") + "\n" + (
        GENERATED_CS.read_text(encoding="utf-8")
    )
    stale = re.findall(r"STM32U575_(?:I2C[1-4])_SVDWindow", generated)
    if stale:
        raise AssertionError(f"generated I2C windows remain: {sorted(set(stale))}")

    clock_evidence = (
        "I2C1ClockEnable.Set((apb1 & (1U << 21)) != 0)",
        "I2C2ClockEnable.Set((apb1 & (1U << 22)) != 0)",
        "I2C4ClockEnable.Set((apb1_2 & (1U << 1)) != 0)",
        "I2C3ClockEnable.Set((apb3 & (1U << 7)) != 0)",
        "register == Registers.APB1ENR2",
    )
    missing_clock = [item for item in clock_evidence if item not in clock_power]
    if missing_clock:
        raise AssertionError(
            "RCC I2C gate implementation missing: " + ", ".join(missing_clock)
        )

    reset_targets = (
        '"I2C1", 0x50005400',
        '"I2C2", 0x50005800',
        '"I2C3", 0x56002800',
        '"I2C4", 0x50008400',
    )
    missing_reset = [item for item in reset_targets if item not in reset_fabric]
    if missing_reset:
        raise AssertionError(
            "ResetFabric I2C secure targets missing: " + ", ".join(missing_reset)
        )


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production I2C topology regression",
        'mach create "stm32u575-i2c-platform"',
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

    def write(address: int, value: int) -> None:
        commands.append(
            f"sysbus WriteDoubleWord 0x{address:08X} 0x{value & 0xFFFFFFFF:08X}"
        )

    def read(address: int, expected: int) -> None:
        number(f"sysbus ReadDoubleWord 0x{address:08X}", expected)

    # All four physical APB gates reset low; gated reads are suppressed rather
    # than falling through to the old generated register windows.
    for instance in INSTANCES:
        boolean(f"i2c{instance.number} GetClockEnabled", False)
        read(instance.nonsecure + 0x18, 0)
        number(f"i2c{instance.number} GetClockGatedAccessCount", 1)
        gpio(f"rcc I2C{instance.number}ClockEnable", "unset")

    # Enable the exact APB1ENR1, APB1ENR2 and APB3 bits. APB1ENR2 exercises
    # the separate immediate-update path required by I2C4.
    write(RCC + 0x9C, (1 << 21) | (1 << 22))
    write(RCC + 0xA0, 1 << 1)
    write(RCC + 0xA8, 1 << 7)
    for instance in INSTANCES:
        gpio(f"rcc I2C{instance.number}ClockEnable", "set")
        boolean(f"i2c{instance.number} GetClockEnabled", True)
        read(instance.secure + 0x18, 1)

    # A secure configuration write is immediately visible through the same
    # physical object's non-secure registration for every instance.
    timing_values = (0xF0123456, 0xF0654321, 0xF0003333, 0xF0004444)
    for instance, timing in zip(INSTANCES, timing_values):
        write(instance.secure + 0x10, timing)
        read(instance.nonsecure + 0x10, timing)

    # Exercise both production IRQ outputs. The address is intentionally not
    # populated on the board, so this follows the controller NACK path.
    write(INSTANCES[0].nonsecure + 0x00, 0x31)
    write(INSTANCES[0].secure + 0x04, 0x020120FC)
    read(INSTANCES[0].nonsecure + 0x18, 0x31)
    gpio("i2c1 EventIRQ", "set")
    write(INSTANCES[0].secure + 0x1C, 0x30)
    gpio("i2c1 EventIRQ", "unset")
    write(INSTANCES[0].nonsecure + 0x00, 0x81)
    commands.append("i2c1 SignalBusError")
    read(INSTANCES[0].secure + 0x18, 0x101)
    gpio("i2c1 ErrorIRQ", "set")
    write(INSTANCES[0].nonsecure + 0x1C, 0x100)
    gpio("i2c1 ErrorIRQ", "unset")

    number("rcc GetResetFabricPropagatedResetCount", 0)
    # One assertion per RCC bank resets four physical objects by their Secure
    # mappings. No I2C reset GPIO is connected, so model-local ResetAsserted
    # remains false; ResetFabric holds each physical bus object inaccessible
    # until the matching RSTR bit is cleared.
    write(RCC + 0x74, (1 << 21) | (1 << 22))
    write(RCC + 0x78, 1 << 1)
    write(RCC + 0x80, 1 << 7)
    number("rcc GetResetFabricPropagatedResetCount", 4)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    number("rcc GetResetFabricHeldTargetCount", 4)
    number("rcc GetResetFabricHeldPeripheralCount", 4)
    number("rcc GetUnsupportedResetBitWriteCount", 0)
    for instance in INSTANCES:
        boolean(f"i2c{instance.number} GetResetAsserted", False)
        read(instance.nonsecure + 0x10, 0)
        read(instance.secure + 0x18, 0)
        write(instance.nonsecure + 0x10, 0xDEADBEEF)
        write(instance.secure + 0x10, 0xA5A5A5A5)
        read(instance.nonsecure + 0x10, 0)
        read(instance.secure + 0x10, 0)
    gpio("i2c1 EventIRQ", "unset")
    gpio("i2c1 ErrorIRQ", "unset")

    write(RCC + 0x74, 0)
    write(RCC + 0x78, 0)
    write(RCC + 0x80, 0)
    number("rcc GetResetFabricHeldTargetCount", 0)
    number("rcc GetResetFabricHeldPeripheralCount", 0)
    number("rcc GetResetFabricReleaseRefreshCount", 4)
    for instance in INSTANCES:
        read(instance.nonsecure + 0x10, 0)
        read(instance.secure + 0x18, 1)

    # Gate falls suppress all bus access but leave ResetFabric counters and
    # unsupported-reset accounting untouched.
    write(RCC + 0x9C, 0)
    write(RCC + 0xA0, 0)
    write(RCC + 0xA8, 0)
    for instance in INSTANCES:
        gpio(f"rcc I2C{instance.number}ClockEnable", "unset")
        boolean(f"i2c{instance.number} GetClockEnabled", False)
        read(instance.secure + 0x18, 0)
        number(f"i2c{instance.number} GetClockGatedAccessCount", 1)
    number("rcc GetUnsupportedResetBitWriteCount", 0)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-i2c-platform-") as directory:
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
            f"production I2C topology failed (exit={result.returncode}):\n"
            f"{output[-18000:]}"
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
            f"production I2C numeric mismatch:\nexpected={expected_numbers}\n"
            f"actual={numbers}\n{output[-18000:]}"
        )
    if booleans != expected_booleans:
        raise AssertionError(
            f"production I2C Boolean mismatch:\nexpected={expected_booleans}\n"
            f"actual={booleans}\n{output[-18000:]}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"production I2C GPIO mismatch:\nexpected={expected_gpios}\n"
            f"actual={gpios}\n{output[-18000:]}"
        )

    print(
        "u575-i2c-platform PASS: generated=removed aliases=8 physical=4 "
        "IRQ=EV55/57/88/101+ER56/58/89/100 GPDMA=12..23 "
        "RCC=APB1ENR1/APB1ENR2/APB3 gate+ResetFabric"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
