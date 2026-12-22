#!/usr/bin/env python3
"""Verify production STM32U575 LPDMA1 clock/reset/bus/request topology."""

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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5LPDMA.cs"
CLOCK_POWER = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
RESET_FABRIC = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
DMA_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
DEVICE_HEADER = ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

LPDMA_NS = 0x46025000
LPDMA_S = 0x56025000
RCC_S = 0x56020C00
SRAM4_NS = 0x28000000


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
        "LPDMA1ClockEnable -> lpdma1S@32",
        "lpdma1S: STMCAL.STM32U5_LPDMA1 @ sysbus 0x56025000",
        "lpdma1NS: STMCAL.STM32U5_LPDMA1 @ sysbus 0x46025000",
        "sharedDma: lpdma1S",
        "clockProvider: rcc",
        "IRQ0 -> nvic@114",
        "IRQ1 -> nvic@115",
        "IRQ2 -> nvic@116",
        "IRQ3 -> nvic@117",
        "DMARequest -> lpdma1S@0",
        "RxDMARequest -> gpdma1@10 | lpdma1S@2",
        "TxDMARequest -> gpdma1@11 | lpdma1S@3",
        "RxDMARequest -> gpdma1@18 | lpdma1S@4",
        "TxDMARequest -> gpdma1@19 | lpdma1S@5",
        "EventDMARequest -> gpdma1@20 | lpdma1S@6",
        "Capture1DMA -> gpdma1@105 | lpdma1S@11",
        "Capture2DMA -> gpdma1@106 | lpdma1S@12",
        "UpdateDMA -> gpdma1@107 | lpdma1S@13",
        "Capture1DMA -> gpdma1@111 | lpdma1S@14",
        "Capture2DMA -> gpdma1@112 | lpdma1S@15",
        "UpdateDMA -> gpdma1@113 | lpdma1S@16",
    )
    missing = [item for item in required if item not in platform]
    if missing:
        raise AssertionError("production LPDMA topology mismatch: " + ", ".join(missing))
    if platform.count("lpdma1S: STMCAL.STM32U5_LPDMA1") != 1:
        raise AssertionError("production must have one physical LPDMA state")
    if re.search(r"(?m)^\s*LPDMA1Reset\s*->", platform):
        raise AssertionError("LPDMA reset must be owned only by ResetFabric")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for name, base in (("LPDMA1", LPDMA_NS), ("SEC_LPDMA1", LPDMA_S)):
        item = by_name[name]
        if item["base"] != base or item["size"] != 0x1000:
            raise AssertionError(f"{name} mapping drift: {item}")
        if not item["hand_written"]:
            raise AssertionError(f"{name} is still generated")
        if {irq["value"] for irq in item["interrupts"]} != {114, 115, 116, 117}:
            raise AssertionError(f"{name} IRQ map drift")
    generated = GENERATED_REPL.read_text(encoding="utf-8") + "\n" + (
        GENERATED_CS.read_text(encoding="utf-8")
    )
    if "STM32U575_LPDMA1_SVDWindow" in generated:
        raise AssertionError("generated LPDMA1 window remains")

    model = MODEL.read_text(encoding="utf-8")
    clock = CLOCK_POWER.read_text(encoding="utf-8")
    reset = RESET_FABRIC.read_text(encoding="utf-8")
    evidence = (
        (model, "IGPIOReceiver, ISTM32U5HClockConsumer"),
        (model, "clockProvider.RegisterHClockConsumer(this)"),
        (model, "machine.GetSystemBus(owner)"),
        (model, "MinimumSingleHclkCycles = 2"),
        (clock, "LPDMA1ClockEnable.Set((ahb3 & (1U << 9)) != 0)"),
        (reset, '"LPDMA1RST", Target("LPDMA1", 0x56025000)'),
    )
    absent = [needle for source, needle in evidence if needle not in source]
    if absent:
        raise AssertionError("LPDMA implementation evidence missing: " + ", ".join(absent))

    header = DEVICE_HEADER.read_text(encoding="utf-8")
    for name, bit in (
        ("RCC_AHB3RSTR_LPDMA1RST_Pos", 9),
        ("RCC_AHB3ENR_LPDMA1EN_Pos", 9),
    ):
        if not re.search(rf"^#define\s+{name}\s+\({bit}UL\)", header, re.MULTILINE):
            raise AssertionError(f"CMSIS {name} drift")
    dma_header = DMA_HEADER.read_text(encoding="utf-8")
    expected_requests = {
        "LPUART1_RX": 0,
        "SPI3_RX": 2,
        "SPI3_TX": 3,
        "I2C3_RX": 4,
        "I2C3_TX": 5,
        "I2C3_EVC": 6,
        "LPTIM1_IC1": 11,
        "LPTIM1_IC2": 12,
        "LPTIM1_UE": 13,
        "LPTIM3_IC1": 14,
        "LPTIM3_IC2": 15,
        "LPTIM3_UE": 16,
    }
    for name, request in expected_requests.items():
        if not re.search(
            rf"^#define\s+LPDMA1_REQUEST_{name}\s+{request}U\b",
            dma_header,
            re.MULTILINE,
        ):
            raise AssertionError(f"HAL LPDMA request drift: {name}={request}")


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production LPDMA integration regression",
        'mach create "stm32u575-lpdma-platform"',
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

    # One typed RCC HCLK consumer backs both bus frontends. AHB3ENR bit 9 is
    # the independent operation clock gate.
    number("rcc GetHClockFrequency", 4_000_000)
    number("lpdma1S HclkFrequency", 4_000_000)
    boolean("lpdma1S ClockEnabled", False)
    gpio("rcc LPDMA1ClockEnable", "unset")
    write(RCC_S + 0x94, 1 << 9)
    boolean("lpdma1S ClockEnabled", True)
    gpio("rcc LPDMA1ClockEnable", "set")

    # A software-requested direct single crosses the real SRAM4 SystemBus.
    # At reset HCLK=4 MHz, the documented two-HCLK minimum is 500 ns.
    write(SRAM4_NS + 0x00, 0x11223344)
    write(SRAM4_NS + 0x100, 0)
    write(LPDMA_S + 0x90, 0x00020002)
    write(LPDMA_NS + 0x94, 0x00000200)
    write(LPDMA_S + 0x98, 4)
    write(LPDMA_NS + 0x9C, SRAM4_NS)
    write(LPDMA_S + 0xA0, SRAM4_NS + 0x100)
    write(LPDMA_NS + 0x64, 0x00000701)
    commands.append('emulation RunFor "0.000000499"')
    read(SRAM4_NS + 0x100, 0)
    commands.append('emulation RunFor "0.000000001"')
    read(SRAM4_NS + 0x100, 0x11223344)
    gpio("lpdma1S IRQ0", "set")
    number("lpdma1S CompletedSingleCount", 1)
    number("lpdma1S CompletedBlockCount", 1)
    write(LPDMA_S + 0x5C, 0x00007F00)
    gpio("lpdma1S IRQ0", "unset")

    # HPRE=/2 retimes the same physical DMA to 2 MHz through the typed RCC
    # provider. Gating after one of two cycles freezes, then resumes, the
    # pending atomic single without a monitor-side frequency setter.
    write(RCC_S + 0x20, 0x00000008)
    number("rcc GetHClockFrequency", 2_000_000)
    number("lpdma1S HclkFrequency", 2_000_000)
    write(SRAM4_NS + 0x04, 0x55667788)
    write(SRAM4_NS + 0x104, 0)
    write(LPDMA_S + 0x90, 0x00020002)
    write(LPDMA_S + 0x94, 0x00000200)
    write(LPDMA_S + 0x98, 4)
    write(LPDMA_S + 0x9C, SRAM4_NS + 0x04)
    write(LPDMA_S + 0xA0, SRAM4_NS + 0x104)
    write(LPDMA_S + 0x64, 0x00000101)
    commands.append('emulation RunFor "0.000000500"')
    write(RCC_S + 0x94, 0)
    boolean("lpdma1S ClockEnabled", False)
    commands.append('emulation RunFor "0.000010"')
    read(SRAM4_NS + 0x104, 0)
    write(RCC_S + 0x94, 1 << 9)
    commands.append('emulation RunFor "0.000000500"')
    read(SRAM4_NS + 0x104, 0x55667788)
    gpio("lpdma1S IRQ0", "set")

    # ResetFabric resolves the secure physical frontend exactly once and locks
    # both aliases for the complete asserted interval.
    commands.append("rcc ResetResetFabricCounters")
    write(RCC_S + 0x6C, 1 << 9)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    read(LPDMA_NS + 0x60, 0)
    write(LPDMA_S + 0x98, 0x1234)
    read(LPDMA_NS + 0x98, 0)
    write(RCC_S + 0x6C, 0)
    read(LPDMA_S + 0x60, 1)
    write(LPDMA_NS + 0x98, 4)
    read(LPDMA_S + 0x98, 4)
    boolean("lpdma1S ResetAsserted", False)
    number("lpdma1S BehavioralGapEventCount", 0)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-lpdma-platform-") as directory:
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
            f"production LPDMA integration failed (exit={result.returncode}):\n"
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
            f"production LPDMA numeric mismatch:\nexpected={expected_numbers}\n"
            f"actual={numbers}\n{output[-20000:]}"
        )
    if booleans != expected_booleans:
        raise AssertionError(
            f"production LPDMA boolean mismatch:\nexpected={expected_booleans}\n"
            f"actual={booleans}\n{output[-20000:]}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"production LPDMA GPIO mismatch:\nexpected={expected_gpios}\n"
            f"actual={gpios}\n{output[-20000:]}"
        )
    print(
        "u575-lpdma-platform PASS: physical=1 aliases=2 HCLK=typed gate=AHB3.9 "
        "SystemBus=SRAM4 2-HCLK=pause/resume ResetFabric=held IRQ=114..117 "
        "requests=0,2..6,11..16"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
