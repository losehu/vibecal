#!/usr/bin/env python3
"""Verify production STM32U575 RAMCFG bus/clock/reset/GTZC/NMI wiring."""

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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5RAMCFG.cs"
CLOCK = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
RESET = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
GTZC = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5GTZCController.cs"
NMI = ROOT / "simulator/renode/peripherals/STMCAL_ARMv8MNMIInput.cs"
HEADER = ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

RAMCFG_NS = 0x40026000
RAMCFG_S = 0x50026000
RCC_S = 0x56020C00
TZSC1_S = 0x50032400
TZIC1_S = 0x50032800
SRAM4_NS = 0x28000000
SRAM4_S = 0x38000000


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
        "RAMCFGClockEnable -> ramcfgS@0",
        "[86] -> ramcfgS@[2]",
        "[214] -> ramcfgS@[3]",
        "ramcfgS: STMCAL.STM32U5_RAMCFG @ sysbus 0x50026000",
        "ramcfgNS: STMCAL.STM32U5_RAMCFG @ sysbus 0x40026000",
        "clockProvider: rcc",
        "sharedRamcfg: ramcfgS",
        "IRQ -> nvic@5",
        "NMI -> nmiInput@0",
        "SecurityIllegalAccess -> tzic1S@86",
    )
    missing = [item for item in required if item not in platform]
    if missing:
        raise AssertionError(f"production RAMCFG topology drift: {missing}")
    if platform.count("ramcfgS: STMCAL.STM32U5_RAMCFG") != 1:
        raise AssertionError("production must instantiate one physical RAMCFG")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for name, base in (("RAMCFG", RAMCFG_NS), ("SEC_RAMCFG", RAMCFG_S)):
        item = by_name[name]
        assert item["base"] == base and item["size"] == 0x1000
        assert item["hand_written"] is True
        offsets = {register["offset"] for register in item["registers"]}
        assert {0x140, 0x148, 0x168}.isdisjoint(offsets)
    generated = GENERATED_REPL.read_text(encoding="utf-8") + GENERATED_CS.read_text(
        encoding="utf-8"
    )
    if "STM32U575_RAMCFG_SVDWindow" in generated:
        raise AssertionError("generated RAMCFG window remains")

    evidence = (
        (MODEL, "bus.WriteBytes(memory.ZeroBuffer, memory.NonSecureBase"),
        (MODEL, "memory.ScheduledEraseCycles = memory.Size / 4U"),
        (MODEL, "IsCycleAccurate() => false"),
        (CLOCK, "RAMCFGClockEnable.Set((ahb1 & (1U << 17)) != 0)"),
        (RESET, '"RAMCFGRST", Target("RAMCFG", 0x50026000)'),
        (GTZC, "PrivilegeOutputBase + eventInput"),
        (GTZC, "UpdateAttributeOutputsLocked(index)"),
        (NMI, "nvic.SetPendingIRQ(2)"),
    )
    for path, needle in evidence:
        if needle not in path.read_text(encoding="utf-8"):
            raise AssertionError(f"RAMCFG integration evidence missing: {needle}")
    header = HEADER.read_text(encoding="utf-8")
    for needle in (
        "RCC_AHB1RSTR_RAMCFGRST_Pos          (17UL)",
        "RCC_AHB1ENR_RAMCFGEN_Pos            (17UL)",
        "RAMCFG_IRQn               = 5",
        "GTZC_TZSC1_SECCFGR3_RAMCFG_Pos",
    ):
        if needle not in header:
            raise AssertionError(f"CMSIS RAMCFG contract drift: {needle}")


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ':name: STM32U575 production RAMCFG integration regression',
        'mach create "stm32u575-ramcfg-platform"',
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
    number("ramcfgS GetHClockFrequency", 4_000_000)
    boolean("ramcfgS GetClockEnabled", False)
    gpio("rcc RAMCFGClockEnable", "unset")
    read(RAMCFG_S, 0)
    number("ramcfgS GetClockGatedAccessCount", 1)

    write(RCC_S + 0x88, 1 << 17)
    boolean("ramcfgS GetClockEnabled", True)
    gpio("rcc RAMCFGClockEnable", "set")
    read(RAMCFG_S + 0x00, 0)
    read(RAMCFG_NS + 0x40, 0)
    read(RAMCFG_S + 0x100, 0)
    boolean("ramcfgS GetSecureOnly", False)
    boolean("ramcfgS GetPrivilegedOnly", False)

    # Live TZSC1 SECCFGR3/PRIVCFGR3 bit22 levels feed the target, and an NS
    # secure violation latches the matching TZIC1 SR3 bit22.
    write(TZIC1_S + 0x08, 1 << 22)
    write(TZSC1_S + 0x18, 1 << 22)
    boolean("ramcfgS GetSecureOnly", True)
    read(RAMCFG_NS + 0x40, 0)
    number("ramcfgS GetSecurityViolationCount", 1)
    read(TZIC1_S + 0x18, 1 << 22)
    gpio("tzic1S IRQ", "set")
    write(TZIC1_S + 0x28, 1 << 22)
    gpio("tzic1S IRQ", "unset")
    write(TZSC1_S + 0x18, 0)
    write(TZSC1_S + 0x28, 1 << 22)
    boolean("ramcfgS GetSecureOnly", False)
    boolean("ramcfgS GetPrivilegedOnly", True)
    write(TZSC1_S + 0x28, 0)

    # SRAM4 erase is a real 16-KiB SystemBus operation after exactly 4096
    # live HCLKs: 1024 us at reset HCLK.
    write(SRAM4_NS, 0x11223344)
    write(SRAM4_S + 0x3FFC, 0xAABBCCDD)
    write(RAMCFG_S + 0xE8, 0xCA)
    write(RAMCFG_NS + 0xE8, 0x53)
    write(RAMCFG_S + 0xC0, 0x100)
    number("ramcfgS GetScheduledEraseHClockCycles 4", 4096)
    boolean("ramcfgS IsEraseBusy 4", True)
    commands.append('emulation RunFor "0.001023"')
    read(SRAM4_NS, 0x11223344)
    commands.append('emulation RunFor "0.000001"')
    read(SRAM4_NS, 0)
    read(SRAM4_S + 0x3FFC, 0)
    boolean("ramcfgS IsEraseBusy 4", False)
    number("ramcfgS GetSystemBusEraseByteCount", 0x4000)

    # Post-decoder ECC event uses architectural NMI exception 2, while flags
    # and output level clear through the real RAMCFG ICR path.
    write(RAMCFG_S + 0x40, 0x11)
    write(RAMCFG_NS + 0x44, 0x8)
    boolean("ramcfgS ReportDoubleEccDetection 2 0x20031234", True)
    gpio("ramcfgS NMI", "set")
    write(RAMCFG_S + 0x54, 0x2)
    gpio("ramcfgS NMI", "unset")

    # ResetFabric owns held reset for both aliases.
    commands.append("rcc ResetResetFabricCounters")
    write(RCC_S + 0x60, 1 << 17)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    read(RAMCFG_NS + 0x40, 0)
    write(RCC_S + 0x60, 0)
    read(RAMCFG_S + 0x40, 0)
    boolean("ramcfgS GetResetAsserted", False)
    boolean("ramcfgS IsPublicEraseDurationCycleAccurate", True)
    boolean("ramcfgS IsCycleAccurate", False)
    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-ramcfg-platform-") as directory:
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
        raise AssertionError(f"production RAMCFG integration failed:\n{output[-24000:]}")
    clean = ANSI_RE.sub("", output).replace("\r", "")
    numbers = [int(item, 16 if item.lower().startswith("0x") else 10) for item in
               re.findall(r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean)]
    booleans = [item == "True" for item in
                re.findall(r"(?m)^\s*(True|False)\s*$", clean)]
    gpios = re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)
    if numbers != expected_numbers:
        raise AssertionError(f"RAMCFG numbers mismatch\nexpected={expected_numbers}\nactual={numbers}\n{clean[-18000:]}")
    if booleans != expected_booleans:
        raise AssertionError(f"RAMCFG booleans mismatch: {booleans} != {expected_booleans}\n{clean[-12000:]}")
    if gpios != expected_gpios:
        raise AssertionError(f"RAMCFG GPIO mismatch: {gpios} != {expected_gpios}\n{clean[-12000:]}")
    print(
        "u575-ramcfg-platform PASS: physical=1 aliases=2 HCLK=typed "
        "gate=AHB1.17 SystemBus=5-SRAM 4096-cycle-erase GTZC=live "
        "NMI=exception2 IRQ=5 ResetFabric=held"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
