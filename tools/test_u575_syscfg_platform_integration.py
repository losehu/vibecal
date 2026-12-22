#!/usr/bin/env python3
"""Verify production STM32U575 SYSCFG clock/reset/security integration."""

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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5SYSCFG.cs"
CLOCK = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
RESET = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
HEADER = ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

SYSCFG_NS = 0x46000400
SYSCFG_S = 0x56000400
RCC_S = 0x56020C00
TZIC2_S = 0x56023400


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
        "HSIReady -> syscfgS@24",
        "SYSCFGClockEnable -> syscfgS@22",
        "syscfgS: STMCAL.STM32U5_SYSCFG @ sysbus 0x56000400",
        "syscfgNS: STMCAL.STM32U5_SYSCFG @ sysbus 0x46000400",
        "clockProvider: rcc",
        "sharedSyscfg: syscfgS",
        "FpuIRQ -> nvic@95",
        "SecurityIllegalAccess -> tzic2S@32",
    )
    missing = [item for item in required if item not in platform]
    if missing:
        raise AssertionError(f"production SYSCFG topology drift: {missing}")
    if platform.count("syscfgS: STMCAL.STM32U5_SYSCFG") != 1:
        raise AssertionError("production must instantiate one physical SYSCFG state")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for name, base in (("SYSCFG", SYSCFG_NS), ("SEC_SYSCFG", SYSCFG_S)):
        item = by_name[name]
        assert item["base"] == base and item["size"] == 0x400
        assert item["hand_written"] is True
        offsets = {register["offset"] for register in item["registers"]}
        assert 0x74 not in offsets and 0x7C not in offsets
    generated = GENERATED_REPL.read_text(encoding="utf-8") + GENERATED_CS.read_text(
        encoding="utf-8"
    )
    if "STM32U575_SYSCFG_SVDWindow" in generated:
        raise AssertionError("generated SYSCFG window remains")

    evidence = (
        (MODEL, "ISTM32U5HClockConsumer"),
        (MODEL, "HasOtgHsPhyRegisters => false"),
        (MODEL, "IsCycleAccurate => false"),
        (CLOCK, "SYSCFGClockEnable.Set((apb3 & (1U << 1)) != 0)"),
        (CLOCK, "HSIReady.Set(ready)"),
        (RESET, '"SYSCFGRST", Target("SYSCFG", 0x56000400)'),
    )
    for path, needle in evidence:
        if needle not in path.read_text(encoding="utf-8"):
            raise AssertionError(f"SYSCFG integration evidence missing: {needle}")
    header = HEADER.read_text(encoding="utf-8")
    for needle in (
        "RCC_APB3RSTR_SYSCFGRST_Pos          (1UL)",
        "RCC_APB3ENR_SYSCFGEN_Pos            (1UL)",
        "FPU_IRQn                  = 95",
    ):
        if needle not in header:
            raise AssertionError(f"CMSIS SYSCFG contract drift: {needle}")


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ':name: STM32U575 production SYSCFG integration regression',
        'mach create "stm32u575-syscfg-platform"',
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
    number("syscfgS HclkFrequency", 4_000_000)
    boolean("syscfgS ClockEnabled", False)
    gpio("rcc SYSCFGClockEnable", "unset")
    read(SYSCFG_S, 0)
    number("syscfgS ClockGatedAccessCount", 1)

    write(RCC_S + 0xA8, 1 << 1)
    boolean("syscfgS ClockEnabled", True)
    gpio("rcc SYSCFGClockEnable", "set")
    read(SYSCFG_S + 0x00, 0)
    read(SYSCFG_NS + 0x04, 0)
    read(SYSCFG_S + 0x08, 0x1F)
    read(SYSCFG_NS + 0x1C, 0xA)
    read(SYSCFG_S + 0x24, 0x7878)
    read(SYSCFG_S + 0x74, 0)
    number("syscfgS UnsupportedAccessCount", 1)

    # HSI becomes ready after RCC's five virtual microseconds.  The enabled
    # compensation cell then consumes exactly four live reset-HCLK cycles.
    gpio("rcc HSIReady", "unset")
    write(SYSCFG_S + 0x1C, 1)
    write(RCC_S + 0x00, 0x00000135)
    commands.append('emulation RunFor "0.000004999"')
    gpio("rcc HSIReady", "unset")
    commands.append('emulation RunFor "0.000000001"')
    gpio("rcc HSIReady", "set")
    commands.append('emulation RunFor "0.000000999"')
    read(SYSCFG_S + 0x1C, 0x1)
    commands.append('emulation RunFor "0.000000001"')
    read(SYSCFG_NS + 0x1C, 0x101)
    number("syscfgS CompensationScheduleCount", 1)

    # Live HPRE=/2 retimes the next four-cycle compensation boundary to 2 us.
    write(RCC_S + 0x20, 0x8)
    number("syscfgS HclkFrequency", 2_000_000)
    write(SYSCFG_S + 0x1C, 0)
    write(SYSCFG_NS + 0x1C, 1)
    commands.append('emulation RunFor "0.000001"')
    read(SYSCFG_S + 0x1C, 0x1)
    commands.append('emulation RunFor "0.000001"')
    read(SYSCFG_S + 0x1C, 0x101)

    # Hardware FPU exception input drives the exact IRQ95 output.
    commands.append("syscfgS OnGPIO 0 true")
    gpio("syscfgS FpuIRQ", "set")
    commands.append("syscfgS OnGPIO 0 false")
    gpio("syscfgS FpuIRQ", "unset")

    # A protected NS access is RAZ and reaches GTZC2 TZIC SR2 bit 0.
    write(TZIC2_S + 0x04, 1)
    write(SYSCFG_S + 0x00, 1)
    read(SYSCFG_NS + 0x1C, 0)
    read(TZIC2_S + 0x14, 1)
    gpio("tzic2S IRQ", "set")
    write(TZIC2_S + 0x24, 1)
    gpio("tzic2S IRQ", "unset")

    # ResetFabric holds both aliases inaccessible and restores exact reset.
    commands.append("rcc ResetResetFabricCounters")
    write(SYSCFG_S + 0x04, 0x000F0300)
    write(RCC_S + 0x80, 1 << 1)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    read(SYSCFG_NS + 0x04, 0)
    write(RCC_S + 0x80, 0)
    read(SYSCFG_S + 0x04, 0)
    read(SYSCFG_NS + 0x08, 0x1F)
    boolean("syscfgS IsCycleAccurate", False)
    boolean("syscfgS TimingIsPartial", True)
    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-syscfg-platform-") as directory:
        temporary = Path(directory)
        script = temporary / "test.resc"
        expected_numbers, expected_booleans, expected_gpios = make_script(script)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(temporary / "bundle")
        result = subprocess.run(
            [args.renode, "--plain", "--disable-xwt", "--console", "--config",
             str(config), str(script), "-e", "quit"],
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
    fatal = ("There was an error executing command", "Errors during compilation or loading",
             "Fatal error:", "Unhandled exception", "No such command or device")
    if result.returncode != 0 or any(item in output for item in fatal):
        raise AssertionError(f"production SYSCFG integration failed:\n{output[-24000:]}")
    clean = ANSI_RE.sub("", output).replace("\r", "")
    numbers = [int(item, 16 if item.lower().startswith("0x") else 10) for item in
               re.findall(r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean)]
    booleans = [item == "True" for item in
                re.findall(r"(?m)^\s*(True|False)\s*$", clean)]
    gpios = re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)
    if numbers != expected_numbers:
        raise AssertionError(f"SYSCFG numbers mismatch\nexpected={expected_numbers}\nactual={numbers}\n{clean[-18000:]}")
    if booleans != expected_booleans:
        raise AssertionError(f"SYSCFG booleans mismatch: {booleans} != {expected_booleans}\n{clean[-12000:]}")
    if gpios != expected_gpios:
        raise AssertionError(f"SYSCFG GPIO mismatch: {gpios} != {expected_gpios}\n{clean[-12000:]}")
    print(
        "u575-syscfg-platform PASS: exact-part aliases=2 HCLK=typed "
        "gate=APB3.1 HSI=5us compensation=4-HCLK GTZC2=SR2.0 "
        "ResetFabric=held IRQ=95"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
