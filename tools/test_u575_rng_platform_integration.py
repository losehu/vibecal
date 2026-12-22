#!/usr/bin/env python3
"""Verify production STM32U575 RNG/RCC/reset/IRQ topology and timing."""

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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5RNG.cs"
INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

RCC = 0x56020C00
RNG_NS = 0x420C0800
RNG_S = 0x520C0800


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


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    required = (
        "RNGClockEnable -> rng@0",
        "rng: STMCAL.STM32U5_RNG",
        "address: 0x420C0800",
        "address: 0x520C0800",
        "clockProvider: rcc",
        "IRQ -> nvic@94",
        "include @peripherals/STMCAL_STM32U5RNG.cs",
    )
    missing = [item for item in required if item not in platform]
    if missing:
        raise AssertionError("production RNG topology missing: " + ", ".join(missing))

    source = MODEL.read_text(encoding="utf-8")
    for evidence in (
        "ISTM32U5RNGClockConsumer",
        "InitialHClockCyclesLocked",
        "RefillHClockCyclesLocked",
        "AnalogEntropySubstitutionCount",
        "Queue<uint>",
    ):
        if evidence not in source:
            raise AssertionError(f"RNG model evidence missing: {evidence}")

    inventory = {
        item["name"]: item for item in json.loads(INVENTORY.read_text(encoding="utf-8"))
    }
    for name in ("RNG", "SEC_RNG"):
        if not inventory[name]["hand_written"]:
            raise AssertionError(f"generated RNG window still active: {name}")
        if [irq["value"] for irq in inventory[name]["interrupts"]] != [94]:
            raise AssertionError(f"{name} IRQ is not exact U575 line 94")


def make_script(path: Path) -> tuple[list[int | None], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production RNG integration regression",
        'mach create "stm32u575-rng-platform"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "cpu IsHalted true",
    ]
    expected: list[int | None] = []
    booleans: list[bool] = []
    gpios: list[str] = []

    def number(command: str, value: int | None) -> None:
        commands.append(command)
        expected.append(value)

    def boolean(command: str, value: bool) -> None:
        commands.append(command)
        booleans.append(value)

    def gpio(command: str, value: str) -> None:
        commands.append(command)
        gpios.append(value)

    number("rcc HasAttachedRNGClockConsumer", 1)
    number("rcc GetAttachedHClockConsumerCount", 1)  # HASH
    number("rcc GetRNGKernelClockFrequency", 0)
    number("rng GetHClockFrequency", 4_000_000)
    number("rng GetRNGClockFrequency", 0)
    boolean("rng GetClockEnabled", False)
    number(f"sysbus ReadDoubleWord 0x{RNG_NS:08X}", 0)
    number("rng GetClockGatedAccessCount", 1)

    # HPRE changes are pushed directly to the physical RNG consumer.
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0x20:08X} 0x00006008")
    number("rcc GetHClockFrequency", 2_000_000)
    number("rng GetHClockFrequency", 2_000_000)
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0x20:08X} 0x00006000")
    number("rng GetHClockFrequency", 4_000_000)

    # HSI48 readiness and all three legal RNGSEL encodings reach the model.
    commands.append(f"sysbus WriteDoubleWord 0x{RCC:08X} 0x00001035")
    number("rcc GetRNGKernelClockFrequency", 0)
    commands.append('emulation RunFor "0.000009"')
    number("rcc GetRNGKernelClockFrequency", 0)
    commands.append('emulation RunFor "0.000001"')
    number("rcc GetRNGKernelClockFrequency", 48_000_000)
    number("rng GetRNGClockFrequency", 48_000_000)
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0xE4:08X} 0x00001000")
    number("rcc GetRNGKernelClockFrequency", 24_000_000)
    number("rng GetRNGClockFrequency", 24_000_000)
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0xE4:08X} 0x00002000")
    number("rcc GetRNGKernelClockFrequency", 0)
    number("rng GetRNGClockFrequency", 0)
    commands.append(f"sysbus WriteDoubleWord 0x{RCC:08X} 0x00001135")
    commands.append('emulation RunFor "0.000004"')
    number("rcc GetRNGKernelClockFrequency", 0)
    commands.append('emulation RunFor "0.000001"')
    number("rcc GetRNGKernelClockFrequency", 16_000_000)
    number("rng GetRNGClockFrequency", 16_000_000)
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0xE4:08X} 0x00000000")
    number("rng GetRNGClockFrequency", 48_000_000)

    # AHB2 gate exposes one shared register file. At reset HCLK=4 MHz and
    # RNGCLK=48 MHz, Table 463 evaluates to exactly 3868 HCLK cycles.
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0x8C:08X} 0xC0040000")
    boolean("rng GetClockEnabled", True)
    number(f"sysbus ReadDoubleWord 0x{RNG_NS:08X}", 0x00800D00)
    number(f"sysbus ReadDoubleWord 0x{RNG_S + 0x0C:08X}", 0x0003FFFF)
    commands.append(f"sysbus WriteDoubleWord 0x{RNG_S:08X} 0x00800D0C")
    number("rng GetScheduledHClockCycles", 3868)
    number(f"sysbus ReadDoubleWord 0x{RNG_NS + 4:08X}", 0)
    commands.append('emulation RunFor "0.000966"')
    number(f"sysbus ReadDoubleWord 0x{RNG_S + 4:08X}", 0)
    commands.append('emulation RunFor "0.000001"')
    number(f"sysbus ReadDoubleWord 0x{RNG_NS + 4:08X}", 1)
    gpio("rng IRQ", "set")
    number("rng GetPendingWordCount", 4)
    for index in range(4):
        base = RNG_NS if index % 2 == 0 else RNG_S
        number(f"sysbus ReadDoubleWord 0x{base + 8:08X}", None)
    number(f"sysbus ReadDoubleWord 0x{RNG_S + 4:08X}", 0)
    gpio("rng IRQ", "unset")
    number("rng GetAnalogEntropySubstitutionCount", 4)

    # ResetFabric reaches the physical object at the Secure address exactly
    # once; diagnostics reset with the peripheral but the RCC gate remains.
    commands.append("rcc ResetResetFabricCounters")
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0x64:08X} 0x00040000")
    number("rcc GetResetFabricPropagatedResetCount", 1)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    number(f"sysbus ReadDoubleWord 0x{RNG_NS:08X}", 0)
    number("rng GetAnalogEntropySubstitutionCount", 0)
    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0x64:08X} 0x00000000")
    number(f"sysbus ReadDoubleWord 0x{RNG_NS:08X}", 0x00800D00)
    boolean("rng GetClockEnabled", True)

    commands.append(f"sysbus WriteDoubleWord 0x{RCC + 0x8C:08X} 0xC0000000")
    boolean("rng GetClockEnabled", False)
    number(f"sysbus ReadDoubleWord 0x{RNG_S:08X}", 0)
    number("rng GetClockGatedAccessCount", 1)
    number("rcc GetUnsupportedResetBitWriteCount", 0)
    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return expected, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-rng-platform-") as directory:
        temporary = Path(directory)
        script = temporary / "test.resc"
        expected, expected_booleans, expected_gpios = make_script(script)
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
            timeout=90,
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
            f"production RNG integration failed (exit={result.returncode}):\n"
            f"{output[-20000:]}"
        )

    clean = ANSI_RE.sub("", output).replace("\r", "")
    numbers = [
        int(value, 16 if value.lower().startswith("0x") else 10)
        for value in re.findall(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
        )
    ]
    if len(numbers) != len(expected):
        raise AssertionError(
            f"RNG production number count {len(numbers)} != {len(expected)}:\n"
            f"{numbers}\n{output[-18000:]}"
        )
    mismatches = []
    for index, (actual, wanted) in enumerate(zip(numbers, expected)):
        if wanted is None:
            if actual == 0:
                mismatches.append((index, "nonzero-random", actual))
        elif actual != wanted:
            mismatches.append((index, wanted, actual))
    if mismatches:
        raise AssertionError(
            f"RNG production numeric mismatch: {mismatches}\n{numbers}\n"
            f"{output[-18000:]}"
        )

    booleans = [
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", clean)
    ]
    gpios = re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)
    if booleans != expected_booleans:
        raise AssertionError(
            f"RNG production Boolean mismatch: {booleans} != {expected_booleans}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"RNG production GPIO mismatch: {gpios} != {expected_gpios}"
        )

    print(
        "u575-rng-platform PASS: aliases=shared IRQ=94 RCC=HCLK+RNGSEL "
        "AHB2-gate ResetFabric virtual-init=3868-hclk entropy=explicit-substitute"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
