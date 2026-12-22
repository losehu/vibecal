#!/usr/bin/env python3
"""Strict STM32U575 RCC reset-fabric topology and platform regression."""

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
FABRIC = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
HEADER = ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
HAL_RCC_HEADER = (
    ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_rcc.h"
)
INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

RCC = 0x56020C00
RSTR_OFFSETS = {
    "AHB1RSTR": 0x60,
    "AHB2RSTR1": 0x64,
    "AHB2RSTR2": 0x68,
    "AHB3RSTR": 0x6C,
    "APB1RSTR1": 0x74,
    "APB1RSTR2": 0x78,
    "APB2RSTR": 0x7C,
    "APB3RSTR": 0x80,
}
EXPECTED_MASKS = {
    0x60: 0x0007100F,
    0x64: 0x182655FF,
    0x68: 0x00000111,
    0x6C: 0x00000661,
    0x74: 0x017E403F,
    0x78: 0x00800222,
    0x7C: 0x00677800,
    0x80: 0x0010F8E2,
}
HAL_DEINIT_MASKS = {
    0x60: 0x0007100F,
    0x64: 0x19BF55FF,
    0x68: 0x00000111,
    0x6C: 0x00000661,
    0x74: 0x027E403F,
    0x78: 0x00800222,
    0x7C: 0x00677800,
}


def parse_header_lines() -> set[tuple[int, int, str]]:
    source = HEADER.read_text(encoding="utf-8")
    result: set[tuple[int, int, str]] = set()
    for register, offset in RSTR_OFFSETS.items():
        pattern = re.compile(
            rf"^#define RCC_{register}_([A-Z0-9_]+RST)_Pos\s+\((\d+)UL\)",
            re.MULTILINE,
        )
        result.update(
            (offset, int(bit), name) for name, bit in pattern.findall(source)
        )
    return result


def parse_fabric_lines() -> set[tuple[int, int, str]]:
    source = FABRIC.read_text(encoding="utf-8")
    return {
        (int(offset, 16), int(bit), name)
        for offset, bit, name in re.findall(
            r'new ResetLine\((0x[0-9A-Fa-f]+),\s*(\d+),\s*"([^"]+)"',
            source,
        )
    }


def check_static_contract() -> None:
    header_lines = parse_header_lines()
    fabric_lines = parse_fabric_lines()
    if fabric_lines != header_lines:
        missing = sorted(header_lines - fabric_lines)
        extra = sorted(fabric_lines - header_lines)
        raise AssertionError(
            f"reset fabric/header mismatch: missing={missing}, extra={extra}"
        )
    if len(header_lines) != 70:
        raise AssertionError(f"unexpected U575 RSTR line count: {len(header_lines)}")

    observed_masks = {
        offset: sum(1 << bit for line_offset, bit, _ in fabric_lines
                    if line_offset == offset)
        for offset in RSTR_OFFSETS.values()
    }
    if observed_masks != EXPECTED_MASKS:
        raise AssertionError(
            f"reset masks differ: {observed_masks} != {EXPECTED_MASKS}"
        )

    hal_rcc = HAL_RCC_HEADER.read_text(encoding="utf-8")
    register_for_offset = {value: key for key, value in RSTR_OFFSETS.items()}
    for offset, mask in HAL_DEINIT_MASKS.items():
        register = register_for_offset[offset]
        expected_write = f"WRITE_REG(RCC->{register}, 0x{mask:08X}U)"
        if expected_write not in hal_rcc:
            raise AssertionError(
                f"HAL_DeInit bulk reset mask changed or is absent: {expected_write}"
            )

    platform = PLATFORM.read_text(encoding="utf-8")
    required = (
        "resetFabric: STMCAL.STM32U5_ResetFabric @ none",
        "resetFabric: resetFabric",
        "include @peripherals/STMCAL_STM32U5ResetFabric.cs",
        "SPI1ClockEnable -> spi1@0",
        "SPI2ClockEnable -> spi2@0",
        "SPI3ClockEnable -> spi3@0",
        "I2C1ClockEnable -> i2c1@0",
        "I2C2ClockEnable -> i2c2@0",
        "I2C3ClockEnable -> i2c3@0",
        "I2C4ClockEnable -> i2c4@0",
        "TIM1ClockEnable -> tim1S@0",
        "TIM17ClockEnable -> tim17S@0",
    )
    missing_topology = [item for item in required if item not in platform]
    if missing_topology:
        raise AssertionError(
            "production reset topology missing: " + ", ".join(missing_topology)
        )
    forbidden = re.findall(
        r"(?m)^\s*(?:CRC|SPI[123]|I2C[1-4]|TIM(?:[1-8]|1[5-7]))Reset\s*->", platform
    )
    if forbidden:
        raise AssertionError(
            "production topology would double-reset through named GPIOs: "
            + ", ".join(item.strip() for item in forbidden)
        )

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    mapped_bases = {int(item["base"]) for item in inventory}
    fabric_source = FABRIC.read_text(encoding="utf-8")
    target_addresses = {
        int(address, 16)
        for address in re.findall(
            r'Target\("[^"]+",\s*(0x[0-9A-Fa-f]+)\)', fabric_source
        )
    }
    unresolved_static = sorted(target_addresses - mapped_bases)
    if unresolved_static:
        raise AssertionError(
            "reset targets absent from exact-U575 inventory: "
            + ", ".join(f"0x{address:08X}" for address in unresolved_static)
        )

    held_reset_contract = (
        "machine.SystemBus.SetPeripheralEnabled(peripheral, false)",
        "machine.SystemBus.SetPeripheralEnabled(peripheral, true)",
        "target.Address - SecureAliasOffset",
        "private void AssertLine(ResetLine line)",
        "private void ReleaseLine(ResetLine line)",
    )
    missing_held_reset = [
        item for item in held_reset_contract if item not in fabric_source
    ]
    if missing_held_reset:
        raise AssertionError(
            "reset fabric lacks held-reset bus isolation: "
            + ", ".join(missing_held_reset)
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


def make_script(path: Path) -> list[int]:
    commands = [
        ":name: STM32U575 production RCC reset-fabric regression",
        'mach create "stm32u575-reset-fabric"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "logLevel 3 sysbus",
        "cpu IsHalted true",
    ]
    expected: list[int] = []

    def number(command: str, value: int) -> None:
        commands.append(command)
        expected.append(value)

    def write(address: int, value: int) -> None:
        commands.append(f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}")

    def read(address: int, value: int) -> None:
        number(f"sysbus ReadDoubleWord 0x{address:08X}", value)

    def reset_line(offset: int, mask: int) -> None:
        write(RCC + offset, mask)

    def release_line(offset: int) -> None:
        write(RCC + offset, 0)

    for offset, mask in EXPECTED_MASKS.items():
        number(f"rcc GetResetFabricImplementedMask 0x{offset:X}", mask)
    number("rcc HasResetFabric", 1)
    number("rcc GetResetFabricPropagatedResetCount", 0)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    number("rcc GetUnsupportedResetBitWriteCount", 0)
    number("rcc GetVendorHalReservedResetWriteCount", 0)

    # A generated dual-aliased register window is one physical peripheral.
    # Assertion restores it once, then SystemBus blocks both aliases for the
    # entire level-high period. Writes issued through either alias while held
    # must not survive deassertion; release exposes the reset image and restores
    # normal bus access. Rewriting the asserted bit is not a second edge.
    write(0x40021000, 0x12345678)
    read(0x40021000, 0x12345678)
    read(0x50021000, 0x12345678)
    reset_line(0x60, 1 << 1)
    read(0x40021000, 0)
    read(0x50021000, 0)
    number("rcc GetResetFabricHeldTargetCount", 1)
    number("rcc GetResetFabricHeldPeripheralCount", 1)
    write(0x40021000, 0xAAAAAAAA)
    write(0x50021000, 0x55555555)
    read(0x40021000, 0)
    read(0x50021000, 0)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    reset_line(0x60, 1 << 1)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    number("rcc GetResetFabricHeldTargetCount", 1)
    release_line(0x60)
    number("rcc GetResetFabricHeldTargetCount", 0)
    number("rcc GetResetFabricHeldPeripheralCount", 0)
    number("rcc GetResetFabricReleaseRefreshCount", 1)
    read(0x40021000, 0x50)
    read(0x50021000, 0x50)
    write(0x50021000, 0x89ABCDEF)
    read(0x40021000, 0x89ABCDEF)

    # Hand-written USART and GPIO physical instances reset through the same
    # address-resolved path, rather than dedicated production reset GPIOs.
    write(0x50004400, 0x12345678)
    read(0x50004400, 0x12345678)
    reset_line(0x74, 1 << 17)
    read(0x50004400, 0)
    write(0x50004400, 0xA5A5A5A5)
    read(0x50004400, 0)
    number("rcc GetResetFabricPropagatedResetCount", 2)
    release_line(0x74)
    read(0x50004400, 0)
    write(0x50004400, 0x87654321)
    read(0x50004400, 0x87654321)

    write(0x52020014, 0x0000A55A)
    read(0x52020014, 0x0000A55A)
    reset_line(0x64, 1 << 0)
    read(0x52020014, 0)
    number("rcc GetResetFabricPropagatedResetCount", 3)
    release_line(0x64)

    # ADC12RST owns both ADC1 and the common register block.
    write(RCC + 0x8C, 1 << 10)
    write(0x5202800C, 0x00000123)
    write(0x52028308, 0x00400000)
    read(0x5202800C, 0x80000123)
    read(0x52028308, 0x00400000)
    reset_line(0x64, 1 << 10)
    read(0x5202800C, 0)
    read(0x52028308, 0)
    number("rcc GetResetFabricPropagatedResetCount", 5)
    release_line(0x64)
    read(0x5202800C, 0x80000000)
    read(0x52028308, 0)

    # Shared header lines must reset every physical target in the domain.
    write(0x5202C00C, 0x11)
    write(0x5202C40C, 0x22)
    read(0x5202C00C, 0x11)
    read(0x5202C40C, 0x22)
    reset_line(0x64, 1 << 12)
    read(0x5202C00C, 0)
    read(0x5202C40C, 0)
    number("rcc GetResetFabricPropagatedResetCount", 7)
    release_line(0x64)

    write(0x5000A420, 0x111)
    write(0x5000AC20, 0x222)
    read(0x5000A420, 0x111)
    read(0x5000AC20, 0x222)
    reset_line(0x78, 1 << 9)
    read(0x5000A420, 0)
    read(0x5000AC20, 0)
    number("rcc GetResetFabricPropagatedResetCount", 9)
    release_line(0x78)

    write(RCC + 0x90, 1 << 4)
    write(0x520D1408, 0x1)
    write(0x520CF000, 0x123)
    read(0x520D1408, 0x1)
    read(0x520CF000, 0x123)
    reset_line(0x68, 1 << 4)
    read(0x520D1408, 0)
    read(0x520CF000, 0)
    number("rcc GetResetFabricPropagatedResetCount", 11)
    release_line(0x68)

    # LPTIM uses distinct Secure and Non-secure bus frontend objects over one
    # shared physical state. The fabric must discover and lock both objects;
    # seeing ARR's reset value through an unlocked alias is explicitly not
    # sufficient. Writes through both aliases are attempted during hold and
    # must disappear, while the physical reset is still counted only once.
    write(RCC + 0xA8, 1 << 11)
    write(0x46004410, 1)
    commands.append('emulation RunFor "0.000001"')
    write(0x46004418, 7)
    read(0x56004418, 7)
    reset_line(0x80, 1 << 11)
    number("rcc GetResetFabricPropagatedResetCount", 12)
    number("rcc GetResetFabricHeldTargetCount", 1)
    number("rcc GetResetFabricHeldPeripheralCount", 2)
    read(0x46004418, 0)
    read(0x56004418, 0)
    write(0x46004418, 0x1111)
    write(0x56004418, 0x2222)
    read(0x46004418, 0)
    read(0x56004418, 0)
    reset_line(0x80, 1 << 11)
    number("rcc GetResetFabricPropagatedResetCount", 12)
    number("rcc GetResetFabricHeldPeripheralCount", 2)
    # Diagnostic counter clearing is not a fabric/machine reset and must not
    # release an asserted hardware reset line.
    commands.append("rcc ResetResetFabricCounters")
    number("rcc GetResetFabricPropagatedResetCount", 0)
    number("rcc GetResetFabricHeldTargetCount", 1)
    number("rcc GetResetFabricHeldPeripheralCount", 2)
    read(0x46004418, 0)
    read(0x56004418, 0)
    release_line(0x80)
    number("rcc GetResetFabricHeldTargetCount", 0)
    number("rcc GetResetFabricHeldPeripheralCount", 0)
    number("rcc GetResetFabricReleaseRefreshCount", 1)
    read(0x46004418, 1)
    read(0x56004418, 1)
    write(0x56004410, 1)
    commands.append('emulation RunFor "0.000001"')
    write(0x46004418, 9)
    read(0x56004418, 9)

    # Assert every implemented bit in all eight groups. Exactly 70 header
    # lines resolve to 77 physical Reset() calls because seven domains have a
    # second target. Rewriting the asserted images must not add any call.
    for offset in EXPECTED_MASKS:
        release_line(offset)
    commands.append("rcc ResetResetFabricCounters")
    number("rcc GetResetFabricPropagatedResetCount", 0)
    for offset, mask in EXPECTED_MASKS.items():
        reset_line(offset, mask)
    for offset, mask in EXPECTED_MASKS.items():
        read(RCC + offset, mask)
    number("rcc GetResetFabricPropagatedResetCount", 77)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    number("rcc GetResetFabricHeldTargetCount", 77)
    number("rcc GetResetFabricHeldPeripheralCount", 92)
    number("rcc GetUnsupportedResetBitWriteCount", 0)

    for offset, mask in EXPECTED_MASKS.items():
        reset_line(offset, mask)
    number("rcc GetResetFabricPropagatedResetCount", 77)
    for offset in EXPECTED_MASKS:
        release_line(offset)
    for offset in EXPECTED_MASKS:
        read(RCC + offset, 0)
    number("rcc GetResetFabricHeldTargetCount", 0)
    number("rcc GetResetFabricHeldPeripheralCount", 0)
    number("rcc GetResetFabricReleaseRefreshCount", 77)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    number("rcc GetUnsupportedResetBitWriteCount", 0)

    # Execute the exact masks used by ST's HAL_DeInit. Its bulk macros include
    # six package/variant-reserved bits not exposed as individual U575 reset
    # definitions. They are accepted and counted but never routed to a made-up
    # target; all 66 real targets selected by the seven HAL writes still reset.
    commands.append("rcc ResetResetFabricCounters")
    for offset, mask in HAL_DEINIT_MASKS.items():
        reset_line(offset, mask)
        release_line(offset)
    number("rcc GetResetFabricPropagatedResetCount", 66)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    number("rcc GetResetFabricHeldTargetCount", 0)
    number("rcc GetResetFabricHeldPeripheralCount", 0)
    number("rcc GetResetFabricReleaseRefreshCount", 66)
    number("rcc GetUnsupportedResetBitWriteCount", 0)
    number("rcc GetVendorHalReservedResetWriteCount", 6)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return expected


def parse_numbers(output: str) -> list[int]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return [
        int(item, 16 if item.lower().startswith("0x") else 10)
        for item in re.findall(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
        )
    ]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_contract()

    with tempfile.TemporaryDirectory(prefix="stmcal-reset-fabric-") as directory:
        temporary = Path(directory)
        script = temporary / "test.resc"
        expected = make_script(script)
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
            f"production reset-fabric regression failed "
            f"(exit={result.returncode}):\n{output[-18000:]}"
        )
    actual = parse_numbers(output)
    if actual != expected:
        raise AssertionError(
            "reset-fabric observations differ:\n"
            f"expected={expected}\nactual={actual}\n{output[-18000:]}"
        )

    print(
        "u575-reset-fabric PASS: header-lines=70 groups=8 targets=77 "
        "edge=once held-bus=blocked aliases=physical release=reset-image "
        "shared-domains=reset unresolved=0 unsupported=0"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
