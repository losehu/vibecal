#!/usr/bin/env python3
"""Verify production STM32U575 HASH/RCC/reset/IRQ/DMA topology.

The standalone HASH regression covers the algorithms and register semantics.
This companion loads the complete production platform with the CPU halted and
proves that the generated HASH window is gone, S/NS aliases reach one physical
accelerator, live RCC HCLK/gate and ResetFabric reach it, and IRQ 96 plus
GPDMA1 request 89 are wired. No firmware state is written or patched.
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
GENERATED_REPL = ROOT / "simulator/renode/generated/stm32u575_svd_windows.repl"
GENERATED_CS = ROOT / "simulator/renode/generated/stm32u575_svd_windows.cs"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5HASH.cs"
CLOCK_POWER = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
RESET_FABRIC = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
)
GPDMA_MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5GPDMA.cs"
DMA_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

HASH_NS = 0x420C0400
HASH_S = 0x520C0400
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
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(pattern, clean, re.MULTILINE)


def hash_block(platform: str) -> str:
    match = re.search(
        r"(?ms)^hash: STMCAL\.STM32U5_HASH .*?(?=^// One physical SPI)",
        platform,
    )
    if match is None:
        raise AssertionError("production HASH block is missing")
    return match.group(0)


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    block = hash_block(platform)
    required_block = (
        "address: 0x420C0400; size: 0x400",
        "address: 0x520C0400; size: 0x400",
        "clockProvider: rcc",
        "clockEnabled: false",
        "include @peripherals/STMCAL_STM32U5HASH.cs",
        "IRQ -> nvic@96",
        "DMARequest -> gpdma1@89",
    )
    missing = [item for item in required_block if item not in block]
    if missing:
        raise AssertionError("production HASH topology mismatch: " + ", ".join(missing))
    if "HASHClockEnable -> hash@0" not in platform:
        raise AssertionError("RCC HASHEN is not connected to HASH input 0")
    if re.search(r"(?m)^\s*HASHReset\s*->", platform):
        raise AssertionError("HASH would reset twice instead of ResetFabric only")
    if platform.count("hash: STMCAL.STM32U5_HASH") != 1:
        raise AssertionError("production must instantiate exactly one physical HASH")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    for name, base in (("HASH", HASH_NS), ("SEC_HASH", HASH_S)):
        item = by_name[name]
        if item["base"] != base or item["size"] != 0x400:
            raise AssertionError(f"{name} SVD mapping changed: {item}")
        if not item["hand_written"]:
            raise AssertionError(f"{name} is still classified as generated")
        interrupts = {irq["name"]: irq["value"] for irq in item["interrupts"]}
        if interrupts != {"HASH": 96}:
            raise AssertionError(f"{name} IRQ mismatch: {interrupts}")

    generated = GENERATED_REPL.read_text(encoding="utf-8") + "\n" + (
        GENERATED_CS.read_text(encoding="utf-8")
    )
    if "STM32U575_HASH_SVDWindow" in generated:
        raise AssertionError("generated HASH register window remains")

    model = MODEL.read_text(encoding="utf-8")
    clock_power = CLOCK_POWER.read_text(encoding="utf-8")
    clock_interfaces = CLOCK_INTERFACES.read_text(encoding="utf-8")
    reset_fabric = RESET_FABRIC.read_text(encoding="utf-8")
    gpdma_model = GPDMA_MODEL.read_text(encoding="utf-8")
    static_evidence = (
        (model, "IGPIOReceiver, ISTM32U5HClockConsumer"),
        (model, "clockProvider.RegisterHClockConsumer(this)"),
        (clock_interfaces, "interface ISTM32U5HClockProvider"),
        (clock_power, "HASHClockEnable.Set((ahb2_1 & (1U << 17)) != 0)"),
        (clock_power, "SynchronizeAHBClockConsumersLocked()"),
        (reset_fabric, 'new ResetLine(0x64, 17, "HASHRST", Target("HASH", 0x520C0400))'),
        (gpdma_model, "public bool GetRequestLevel(int number)"),
    )
    absent = [needle for source, needle in static_evidence if needle not in source]
    if absent:
        raise AssertionError("HASH implementation evidence missing: " + ", ".join(absent))

    dma_header = DMA_HEADER.read_text(encoding="utf-8")
    if not re.search(r"^#define GPDMA1_REQUEST_HASH_IN\s+89U", dma_header, re.MULTILINE):
        raise AssertionError("HAL GPDMA1 HASH_IN request is no longer 89")
    device_header = DEVICE_HEADER.read_text(encoding="utf-8")
    header_evidence = (
        "RCC_AHB2RSTR1_HASHRST_Pos           (17UL)",
        "RCC_AHB2ENR1_HASHEN_Pos             (17UL)",
    )
    missing_header = [item for item in header_evidence if item not in device_header]
    if missing_header:
        raise AssertionError("U575 HASH RCC header evidence missing: " + ", ".join(missing_header))


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production HASH topology regression",
        'mach create "stm32u575-hash-platform"',
        f"machine LoadPlatformDescription @{PLATFORM}",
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
        commands.append(f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}")

    def read(address: int, expected: int) -> None:
        number(f"sysbus ReadDoubleWord 0x{address:08X}", expected)

    # Reset HCLK is 4 MHz and is pushed into the physical HASH consumer even
    # while AHB2ENR1.HASHEN remains clear. A gated read cannot fall through to
    # the removed generated window.
    number("rcc GetHClockFrequency", 4_000_000)
    number("hash GetHClockFrequency", 4_000_000)
    boolean("hash GetClockEnabled", False)
    gpio("rcc HASHClockEnable", "unset")
    read(HASH_NS + 0x24, 0)
    number("hash GetClockGatedAccessCount", 1)

    # Exact AHB2ENR1 bit 17 opens both aliases of the same physical device.
    write(RCC_S + 0x8C, 1 << 17)
    gpio("rcc HASHClockEnable", "set")
    boolean("hash GetClockEnabled", True)
    read(HASH_S + 0x24, 1)
    write(HASH_S + 0x00, 0x000400A4)
    read(HASH_NS + 0x00, 0x000400A0)

    # HPRE=/2 changes live HCLK from 4 to 2 MHz and must retime HASH through
    # ISTM32U5HClockProvider, with no test-only SetHClockFrequency call.
    write(RCC_S + 0x20, 0x00006008)
    number("rcc GetHClockFrequency", 2_000_000)
    number("hash GetHClockFrequency", 2_000_000)

    # SHA-256("abc") is fed across S/NS aliases. At 2 MHz the public 66-HCLK
    # delay is 33 us: reads remain inert at cycle 65 and completion occurs on
    # cycle 66, raising the exact shared IRQ output.
    write(HASH_NS + 0x04, 0x00636261)
    write(HASH_S + 0x08, 0x00000018)
    write(HASH_NS + 0x20, 0x00000002)
    write(HASH_S + 0x08, 0x00000100)
    number("hash GetScheduledHClockCycles", 66)
    read(HASH_NS + 0x24, 0x00000208)
    read(HASH_S + 0x310, 0)
    commands.append('emulation RunFor "0.000032999"')
    read(HASH_S + 0x24, 0x00000208)
    commands.append('emulation RunFor "0.000000001"')
    read(HASH_NS + 0x24, 0x00110003)
    gpio("hash IRQ", "set")
    for index, digest_word in enumerate(
        (
            0xBA7816BF, 0x8F01CFEA, 0x414140DE, 0x5DAE2223,
            0xB00361A3, 0x96177A9C, 0xB410FF61, 0xF20015AD,
        )
    ):
        base = HASH_S if index & 1 else HASH_NS
        read(base + 0x310 + index * 4, digest_word)

    # DMAE drives both the HASH output and the actual GPDMA request-89 input;
    # disabling DMAE drops both. Payload/acknowledge remains explicitly partial.
    write(HASH_S + 0x00, 0x000400A8)
    gpio("hash DMARequest", "set")
    boolean("gpdma1 GetRequestLevel 89", True)
    number("hash GetDmaUnsupportedUseCount", 1)
    write(HASH_NS + 0x00, 0x000400A0)
    gpio("hash DMARequest", "unset")
    boolean("gpdma1 GetRequestLevel 89", False)

    # The single RCC assertion edge resolves the Secure physical address and
    # calls Reset() exactly once; there is deliberately no HASHReset GPIO.
    commands.append("rcc ResetResetFabricCounters")
    number("rcc GetResetFabricPropagatedResetCount", 0)
    write(RCC_S + 0x64, 1 << 17)
    number("rcc GetResetFabricPropagatedResetCount", 1)
    number("rcc GetResetFabricUnresolvedTargetCount", 0)
    boolean("hash GetResetAsserted", False)
    read(HASH_NS + 0x00, 0)
    read(HASH_S + 0x24, 0)
    read(HASH_NS + 0x310, 0)
    gpio("hash IRQ", "unset")
    gpio("hash DMARequest", "unset")
    boolean("gpdma1 GetRequestLevel 89", False)
    write(RCC_S + 0x64, 0)
    read(HASH_S + 0x24, 1)

    # Gate closure suppresses accesses without changing the provider clock.
    write(RCC_S + 0x8C, 0)
    gpio("rcc HASHClockEnable", "unset")
    boolean("hash GetClockEnabled", False)
    read(HASH_S + 0x24, 0)
    number("hash GetClockGatedAccessCount", 1)
    write(RCC_S + 0x20, 0x00000000)
    number("rcc GetHClockFrequency", 4_000_000)
    number("hash GetHClockFrequency", 4_000_000)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-hash-platform-") as directory:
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
            f"production HASH topology failed (exit={result.returncode}):\n"
            f"{output[-20000:]}"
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
            f"production HASH numeric mismatch:\nexpected={expected_numbers}\n"
            f"actual={numbers}\n{output[-18000:]}"
        )
    if booleans != expected_booleans:
        raise AssertionError(
            f"production HASH Boolean mismatch:\nexpected={expected_booleans}\n"
            f"actual={booleans}\n{output[-14000:]}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"production HASH GPIO mismatch:\nexpected={expected_gpios}\n"
            f"actual={gpios}\n{output[-14000:]}"
        )

    print(
        "u575-hash-platform PASS: generated=removed aliases=2 physical=1 "
        "HCLK=RCC-dynamic gate=AHB2ENR1.17 reset=ResetFabric "
        "IRQ=96 GPDMA=89 SHA256=66-cycles"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
