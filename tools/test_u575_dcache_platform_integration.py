#!/usr/bin/env python3
"""Verify production STM32U575 DCACHE1 clock/GTZC/IRQ integration."""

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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5DCACHE.cs"
CLOCK = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
HEADER = ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

DCACHE_NS = 0x40031400
DCACHE_S = 0x50031400
RCC_S = 0x56020C00
TZSC1_S = 0x50032400
TZIC1_S = 0x50032800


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
                f"history-path = {history}",
                "[monitor]",
                "consume-exceptions-from-command = True",
                "break-script-on-exception = True",
                "number-format = Hexadecimal",
                "[plugins]",
                "enabled-plugins =",
                "",
            )
        ),
        encoding="utf-8",
    )


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    required = (
        "DCACHEClockEnable -> dcacheS@0",
        "dcacheS: STMCAL.STM32U5_DCACHE @ sysbus 0x50031400",
        "dcacheNS: STMCAL.STM32U5_DCACHE @ sysbus 0x40031400",
        "clockProvider: rcc",
        "accessController: tzsc1S",
        "violationController: tzic1S",
        "sharedDcache: dcacheS",
        "IRQ -> nvic@111",
        "TZIC1 SR3 bit7",
    )
    missing = [item for item in required if item not in platform]
    if missing:
        raise AssertionError(f"production DCACHE1 topology drift: {missing}")
    if platform.count("dcacheS: STMCAL.STM32U5_DCACHE") != 1:
        raise AssertionError("production must instantiate one physical DCACHE1 state")
    if re.search(r"(?m)^\s*DCACHEReset\s*->", platform):
        raise AssertionError("U575 has no RCC DCACHE1 reset signal")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for name, base in (("DCACHE", DCACHE_NS), ("SEC_DCACHE", DCACHE_S)):
        item = by_name[name]
        assert item["base"] == base and item["size"] == 0x400
        assert item["hand_written"] is True
        assert {irq["value"] for irq in item["interrupts"]} == {111}
    generated = GENERATED_REPL.read_text(encoding="utf-8") + GENERATED_CS.read_text(
        encoding="utf-8"
    )
    if "STM32U575_DCACHE_SVDWindow" in generated:
        raise AssertionError("generated DCACHE1 window remains")

    evidence = (
        (MODEL, "Dcache1AttributeInput = 2 * 32 + 7"),
        (MODEL, "Dcache1IllegalAccessEventInput = 2 * 32 + 7"),
        (MODEL, "bus.ReadDoubleWord"),
        (MODEL, "bus.WriteDoubleWord"),
        (MODEL, "IsCycleAccurate() => false"),
        (CLOCK, "DCACHEClockEnable.Set((ahb1 & (1U << 30)) != 0)"),
    )
    for path, needle in evidence:
        if needle not in path.read_text(encoding="utf-8"):
            raise AssertionError(f"DCACHE1 integration evidence missing: {needle}")

    header = HEADER.read_text(encoding="utf-8")
    for needle in (
        "DCACHE1_IRQn              = 111",
        "RCC_AHB1ENR_DCACHE1EN_Pos           (30UL)",
        "GTZC_TZSC1_SECCFGR3_DCACHE1_REG_Pos",
        "GTZC_TZSC1_PRIVCFGR3_DCACHE1_REG_Pos",
        "GTZC_TZIC1_IER3_DCACHE1_REG_Pos",
        "GTZC_TZIC1_SR3_DCACHE1_REG_Pos",
        "GTZC_TZIC1_FCR3_DCACHE1_REG_Pos",
    ):
        if needle not in header:
            raise AssertionError(f"CMSIS DCACHE1 contract drift: {needle}")
    if "RCC_AHB1RSTR_DCACHE1RST" in header:
        raise AssertionError("U575 unexpectedly acquired a DCACHE1 RCC reset bit")


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ':name: STM32U575 production DCACHE1 integration regression',
        'mach create "stm32u575-dcache-platform"',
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

    # U575 resets AHB1ENR to 0xD0200100, so DCACHE1EN starts set. Prove that
    # clearing exact bit 30 pauses the reset-release invalidation, then resume.
    number("rcc GetHClockFrequency", 4_000_000)
    number("dcacheS GetHClockFrequency", 4_000_000)
    read(RCC_S + 0x88, 0xD0200100)
    boolean("dcacheS GetClockEnabled", True)
    gpio("rcc DCACHEClockEnable", "set")
    read(DCACHE_S + 0x04, 1)
    number("dcacheS GetClockGatedAccessCount", 0)
    number("dcacheS GetScheduledHClockCycles", 128)
    write(RCC_S + 0x88, 0)
    boolean("dcacheS GetClockEnabled", False)
    gpio("rcc DCACHEClockEnable", "unset")
    read(DCACHE_S + 0x04, 0)
    number("dcacheS GetClockGatedAccessCount", 1)
    write(RCC_S + 0x88, 1 << 30)
    boolean("dcacheS GetClockEnabled", True)
    gpio("rcc DCACHEClockEnable", "set")
    read(DCACHE_NS + 0x04, 1)
    commands.append('emulation RunFor "0.000031999"')
    read(DCACHE_S + 0x04, 1)
    commands.append('emulation RunFor "0.000000001"')
    read(DCACHE_NS + 0x04, 2)

    # Both aliases share register state and IRQ 111. Full invalidate consumes
    # the model's explicit 128-HCLK approximation, which is not a silicon claim.
    write(DCACHE_S + 0x0C, 0x2)
    write(DCACHE_NS + 0x08, 0x2)
    read(DCACHE_S + 0x08, 0x2)
    write(DCACHE_S + 0x00, 0x3)
    read(DCACHE_NS + 0x04, 1)
    commands.append('emulation RunFor "0.000032"')
    read(DCACHE_S + 0x04, 2)
    gpio("dcacheS IRQ", "set")
    write(DCACHE_NS + 0x0C, 0x2)
    gpio("dcacheS IRQ", "unset")

    # Live GTZC1 CFGR3 bit 7 protects the register target; violation event 71
    # is exactly IER3/SR3/FCR3 bit 7, not the neighboring fourth register.
    write(TZIC1_S + 0x08, 1 << 7)
    write(TZSC1_S + 0x18, 1 << 7)
    read(DCACHE_NS + 0x00, 0)
    number("dcacheS GetIllegalRegisterAccessCount", 1)
    read(TZIC1_S + 0x18, 1 << 7)
    read(TZIC1_S + 0x1C, 0)
    gpio("tzic1S IRQ", "set")
    write(TZIC1_S + 0x28, 1 << 7)
    gpio("tzic1S IRQ", "unset")
    write(TZSC1_S + 0x18, 0)

    # Typed HCLK retiming preserves remaining cycles: 64 cycles at 4 MHz,
    # then 64 at 2 MHz after HPRE=/2.
    write(DCACHE_S + 0x00, 0x3)
    commands.append('emulation RunFor "0.000016"')
    write(RCC_S + 0x20, 0x8)
    number("rcc GetHClockFrequency", 2_000_000)
    number("dcacheS GetHClockFrequency", 2_000_000)
    commands.append('emulation RunFor "0.000031999"')
    read(DCACHE_NS + 0x04, 1)
    commands.append('emulation RunFor "0.000000001"')
    read(DCACHE_S + 0x04, 2)

    # There is no fabricated RCC peripheral-reset bit. The normal peripheral
    # Reset() path reinitializes the one physical state and starts the public
    # reset-release invalidation sequence behind the still-live RCC clock.
    write(DCACHE_S + 0x0C, 0x2)
    write(DCACHE_NS + 0x08, 0x16)
    write(DCACHE_S + 0x00, 0x00330001)
    commands.append("dcacheS Reset")
    read(DCACHE_NS + 0x00, 0)
    read(DCACHE_S + 0x08, 0)
    read(DCACHE_NS + 0x04, 1)
    number("dcacheS GetScheduledHClockCycles", 128)
    boolean("dcacheS IsCycleAccurate", False)
    boolean("dcacheS SupportsRealSystemBusDataPath", True)
    boolean("dcacheS SupportsHitUnderMiss", False)
    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-dcache-platform-") as directory:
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
        raise AssertionError(f"production DCACHE1 integration failed:\n{output[-24000:]}")
    clean = ANSI_RE.sub("", output).replace("\r", "")
    actual_numbers = [
        int(value, 16 if value.lower().startswith("0x") else 10)
        for value in re.findall(r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean)
    ]
    actual_booleans = [
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", clean)
    ]
    actual_gpios = re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)
    if actual_numbers != expected_numbers:
        raise AssertionError(
            f"DCACHE1 numbers mismatch\nexpected={expected_numbers}\n"
            f"actual={actual_numbers}\n{clean[-18000:]}"
        )
    if actual_booleans != expected_booleans:
        raise AssertionError(
            f"DCACHE1 booleans mismatch: {actual_booleans} != {expected_booleans}\n"
            f"{clean[-12000:]}"
        )
    if actual_gpios != expected_gpios:
        raise AssertionError(
            f"DCACHE1 GPIO mismatch: {actual_gpios} != {expected_gpios}\n"
            f"{clean[-12000:]}"
        )
    print(
        "u575-dcache-platform PASS: physical=1 aliases=2 HCLK=typed "
        "gate=AHB1.30 IRQ=111 GTZC1=CFGR3/TZIC3.bit7 reset=no-fake-RSTR "
        "data-path=standalone-SystemBus boundary=explicit"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
