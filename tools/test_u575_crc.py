#!/usr/bin/env python3
"""Strict regression for the production STM32U575 CRC topology.

The production platform intentionally reuses Renode's STM32 CRC engine in its
WBA configuration.  This test keeps the CPU halted and compares its results
with an independent bit-serial reference for every U575 polynomial width,
every input-reversal mode, output reversal and all three legal DR write widths.
It also proves that the S/NS aliases share one engine and that RCC AHB1 reset
bit 12 reaches the engine's real Reset() entry point.

Renode's official engine has no clock-enable input.  RCC CRCEN is nevertheless
modeled and regression-tested as a live GPIO; bus suppression while CRCEN=0 is
an explicit production boundary, not silently claimed as implemented.
"""

from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
PLATFORM = ROOT / "simulator/renode/stm32u575rit6q.repl"
ANSI_RE = re.compile(r"\x1b\[[0-9;?]*[ -/]*[@-~]")

CRC_NS = 0x40023000
CRC_S = 0x50023000
RCC_S = 0x56020C00


def reverse_bits(value: int, width: int) -> int:
    result = 0
    for _ in range(width):
        result = (result << 1) | (value & 1)
        value >>= 1
    return result


def reverse_input(value: int, byte_count: int, mode: int) -> int:
    """Apply U575 CR.REV_IN to the width of the actual DR transaction."""

    bit_count = byte_count * 8
    value &= (1 << bit_count) - 1
    if mode == 0:
        return value
    if mode == 1:  # bit reversal independently in every byte
        result = 0
        for shift in range(0, bit_count, 8):
            result |= reverse_bits((value >> shift) & 0xFF, 8) << shift
        return result
    if mode == 2:  # bit reversal independently in every halfword
        if byte_count == 1:
            return reverse_bits(value, 8)
        result = 0
        for shift in range(0, bit_count, 16):
            result |= reverse_bits((value >> shift) & 0xFFFF, 16) << shift
        return result
    if mode == 3:  # reversal over the complete access width
        return reverse_bits(value, bit_count)
    raise ValueError(f"invalid REV_IN mode {mode}")


def crc_feed(
    current: int,
    value: int,
    byte_count: int,
    *,
    polynomial: int,
    width: int,
    reverse_mode: int = 0,
) -> int:
    """STM32's non-reflected, MSB-first polynomial division."""

    mask = (1 << width) - 1
    current &= mask
    value = reverse_input(value, byte_count, reverse_mode)
    for bit in range(byte_count * 8 - 1, -1, -1):
        feedback = ((current >> (width - 1)) & 1) ^ ((value >> bit) & 1)
        current = (current << 1) & mask
        if feedback:
            current ^= polynomial & mask
    return current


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


def add_write(commands: list[str], width: int, address: int, value: int) -> None:
    operation = {1: "WriteByte", 2: "WriteWord", 4: "WriteDoubleWord"}[width]
    commands.append(f"sysbus {operation} 0x{address:08X} 0x{value:X}")


def add_read(
    commands: list[str], expected: list[tuple[str, int]], address: int,
    value: int, label: str,
) -> None:
    commands.append(f"sysbus ReadDoubleWord 0x{address:08X}")
    expected.append((label, value & 0xFFFFFFFF))


def configure_and_feed(
    commands: list[str], expected: list[tuple[str, int]], *,
    base: int, width: int, polynomial: int, initial: int,
    reverse_mode: int, reverse_output: bool,
    feeds: tuple[tuple[int, int], ...], label: str,
) -> None:
    poly_encoding = {32: 0, 16: 1, 8: 2, 7: 3}[width]
    control = (poly_encoding << 3) | (reverse_mode << 5)
    if reverse_output:
        control |= 1 << 7
    add_write(commands, 4, base + 0x14, polynomial)
    add_write(commands, 4, base + 0x10, initial)
    add_write(commands, 4, base + 0x08, control | 1)

    result = initial & ((1 << width) - 1)
    for byte_count, value in feeds:
        add_write(commands, byte_count, base, value)
        result = crc_feed(
            result, value, byte_count,
            polynomial=polynomial, width=width, reverse_mode=reverse_mode,
        )
    if reverse_output:
        result = reverse_bits(result, width)
    add_read(commands, expected, base, result, label)


def build_script(path: Path) -> tuple[list[tuple[str, int]], list[str]]:
    commands = [
        ":name: STM32U575 production CRC regression",
        'mach create "stm32u575-crc"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "cpu IsHalted true",
        # Held-reset bus-lock warnings otherwise interleave with hexadecimal
        # monitor output in Renode 1.16.1; the reset behavior is asserted by
        # the numeric oracle below, not by scraping log text.
        "logLevel 3 sysbus",
    ]
    expected: list[tuple[str, int]] = []
    expected_gpios: list[str] = []

    # Reset map, register widths and one physical state behind both aliases.
    add_read(commands, expected, CRC_NS + 0x00, 0xFFFFFFFF, "DR reset NS")
    add_read(commands, expected, CRC_S + 0x10, 0xFFFFFFFF, "INIT reset S")
    add_read(commands, expected, CRC_NS + 0x14, 0x04C11DB7, "POL reset NS")
    add_write(commands, 4, CRC_S + 0x04, 0x89ABCDEF)
    add_read(commands, expected, CRC_NS + 0x04, 0x89ABCDEF, "32-bit IDR shared")

    # Default CRC-32, then mixed access sizes accumulated across the aliases.
    configure_and_feed(
        commands, expected, base=CRC_NS, width=32,
        polynomial=0x04C11DB7, initial=0xFFFFFFFF,
        reverse_mode=0, reverse_output=False,
        feeds=((4, 0x12345678),), label="CRC32 dword",
    )
    add_write(commands, 4, CRC_S + 0x08, 1)
    mixed = 0xFFFFFFFF
    for base, byte_count, value in (
        (CRC_NS, 1, 0xA5),
        (CRC_S, 2, 0x1234),
        (CRC_NS, 4, 0x89ABCDEF),
    ):
        add_write(commands, byte_count, base, value)
        mixed = crc_feed(
            mixed, value, byte_count,
            polynomial=0x04C11DB7, width=32,
        )
    add_read(commands, expected, CRC_S, mixed, "byte+word+dword aliases")

    # All four polynomial sizes with non-default polynomial and INIT values.
    for width, polynomial, initial, value in (
        (32, 0x1EDC6F41, 0x13579BDF, 0x0BADF00D),
        (16, 0x1021, 0x1D0F, 0xBEEF),
        (8, 0x07, 0xA5, 0x5A),
        (7, 0x09, 0x55, 0x6D),
    ):
        configure_and_feed(
            commands, expected, base=CRC_S, width=width,
            polynomial=polynomial, initial=initial,
            reverse_mode=0, reverse_output=False,
            feeds=((max(1, min(4, width // 8)), value),),
            label=f"CRC{width} programmable",
        )

    # All REV_IN encodings on the same word, plus REV_OUT for each CRC width.
    for reverse_mode in range(4):
        configure_and_feed(
            commands, expected, base=CRC_NS, width=32,
            polynomial=0x04C11DB7, initial=0xFFFFFFFF,
            reverse_mode=reverse_mode, reverse_output=False,
            feeds=((4, 0x1A2B3C4D),), label=f"REV_IN={reverse_mode}",
        )
    for width, polynomial in ((32, 0x04C11DB7), (16, 0x1021), (8, 0x07), (7, 0x09)):
        configure_and_feed(
            commands, expected, base=CRC_S, width=width,
            polynomial=polynomial, initial=(1 << width) - 1,
            reverse_mode=3, reverse_output=True,
            feeds=((4, 0xC001D00D),), label=f"CRC{width} REV_OUT",
        )

    # AHB1 CRCEN is bit 12. The live GPIO is observable even though the stock
    # CRC model has no gate input; accesses below intentionally lock that gap.
    commands.append("rcc CRCClockEnable")
    expected_gpios.append("unset")
    add_write(commands, 4, RCC_S + 0x88, 1 << 12)
    commands.append("rcc CRCClockEnable")
    expected_gpios.append("set")
    add_write(commands, 4, RCC_S + 0x88, 0)
    commands.append("rcc CRCClockEnable")
    expected_gpios.append("unset")
    configure_and_feed(
        commands, expected, base=CRC_NS, width=8,
        polynomial=0x07, initial=0,
        reverse_mode=0, reverse_output=False,
        feeds=((1, 0x42),), label="documented gate boundary",
    )

    # RCC AHB1RSTR.CRCRST resets the engine once, then bus-isolates every alias
    # for the complete asserted level. The reset image becomes visible only
    # after deassertion re-enables the physical target.
    add_write(commands, 4, CRC_S + 0x04, 0xDEADBEEF)
    add_write(commands, 4, CRC_NS + 0x10, 0x12345678)
    add_write(commands, 4, CRC_S + 0x14, 0x1EDC6F41)
    add_write(commands, 4, RCC_S + 0x60, 1 << 12)
    add_read(commands, expected, CRC_NS + 0x00, 0, "held reset DR blocked")
    add_read(commands, expected, CRC_S + 0x04, 0, "RCC reset IDR")
    add_read(commands, expected, CRC_NS + 0x08, 0, "RCC reset CR")
    add_read(commands, expected, CRC_S + 0x10, 0, "held reset INIT blocked")
    add_read(commands, expected, CRC_NS + 0x14, 0, "held reset POL blocked")
    # Writes through either alias remain blocked; rewriting the same high RSTR
    # value neither releases the target nor creates a second assertion edge.
    add_write(commands, 4, CRC_S + 0x04, 0xA5A55A5A)
    add_write(commands, 4, CRC_NS + 0x10, 0x2468ACE0)
    add_write(commands, 4, RCC_S + 0x60, 1 << 12)
    add_read(commands, expected, CRC_NS + 0x04, 0,
             "held reset blocks IDR write")
    add_read(commands, expected, CRC_S + 0x10, 0,
             "held reset blocks INIT write")
    add_write(commands, 4, RCC_S + 0x60, 0)
    add_read(commands, expected, CRC_NS + 0x00, 0xFFFFFFFF,
             "released reset DR")
    add_read(commands, expected, CRC_S + 0x04, 0, "released reset IDR")
    add_read(commands, expected, CRC_NS + 0x08, 0, "released reset CR")
    add_read(commands, expected, CRC_S + 0x10, 0xFFFFFFFF,
             "released reset INIT")
    add_read(commands, expected, CRC_NS + 0x14, 0x04C11DB7,
             "released reset POL")
    add_write(commands, 4, CRC_S + 0x04, 0xA5A55A5A)
    add_write(commands, 4, CRC_NS + 0x10, 0x2468ACE0)
    add_read(commands, expected, CRC_NS + 0x04, 0xA5A55A5A,
             "released IDR writable")
    add_read(commands, expected, CRC_S + 0x10, 0x2468ACE0,
             "released INIT writable")
    add_write(commands, 4, RCC_S + 0x60, 1 << 12)
    add_read(commands, expected, CRC_NS + 0x04, 0,
             "second held reset IDR blocked")
    add_read(commands, expected, CRC_S + 0x10, 0,
             "second held reset INIT blocked")
    add_write(commands, 4, RCC_S + 0x60, 0)
    add_read(commands, expected, CRC_NS + 0x04, 0,
             "second released reset IDR")
    add_read(commands, expected, CRC_S + 0x10, 0xFFFFFFFF,
             "second released reset INIT")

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


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    block = re.search(
        r"(?ms)^crc: STMCAL\.STM32U5_CRC @ \{.*?"
        r"^\s*include @peripherals/STMCAL_STM32U5CRC\.cs$",
        platform,
    )
    assert block is not None, "production CRC must use the U575 official-engine adapter"
    text = block.group(0)
    assert text.count("0x40023000") == 1
    assert text.count("0x50023000") == 1
    assert "target: crc" not in platform
    assert "CRCReset -> crcResetReceiver@0" not in platform
    assert "resetFabric: STMCAL.STM32U5_ResetFabric @ none" in platform
    assert "resetFabric: resetFabric" in platform
    assert "CRCClockEnable" in platform
    adapter = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5CRC.cs"
    ).read_text(encoding="utf-8")
    assert "new STM32_CRC(STM32Series.WBA, configurablePoly: true)" in adapter
    assert "engine.WriteDoubleWord(offset, value)" in adapter


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-crc-") as directory:
        temporary = Path(directory)
        script = temporary / "crc.resc"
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
        "No such command or device",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode CRC regression failed (exit={result.returncode}):\n{output[-12000:]}"
        )

    observations = parse_numbers(output)
    values = [value for _, value in expected]
    if observations != values:
        lines = ["CRC observations differ:"]
        for index in range(max(len(expected), len(observations))):
            label, wanted = expected[index] if index < len(expected) else ("extra", 0)
            got = observations[index] if index < len(observations) else None
            marker = "" if got == wanted else "  <--"
            lines.append(
                f" {index:02d} {label}: expected=0x{wanted:08X} "
                f"observed={'missing' if got is None else f'0x{got:08X}'}{marker}"
            )
        lines.append(output[-12000:])
        raise AssertionError("\n".join(lines))

    gpio_levels = parse_gpios(output)
    if gpio_levels != expected_gpios:
        raise AssertionError(
            f"CRC gate GPIO levels differ: expected={expected_gpios}, "
            f"observed={gpio_levels}\n{output[-8000:]}"
        )

    print(
        "u575-crc PASS: official=STM32_CRC/WBA aliases=shared "
        "DR=8/16/32-bit POLYSIZE=7/8/16/32 REV_IN=all REV_OUT=yes "
        "IDR=32-bit RCC-reset=held-alias-isolation "
        "CRCEN=observable(gate-boundary)"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
