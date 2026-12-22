#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 DCACHE1 model.

The fixture has no CPU and no firmware callbacks. Cache observations arise
only from reads/writes through STM32U5_DCACHEPort, which forwards misses,
write-through traffic, cleans and dirty evictions to a real SystemBus slave.
The full literal oracle is executed three times and must be identical.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_dcache_test.resc"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_dcache_test.repl"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5DCACHE.cs"
BACKING = (
    ROOT / "simulator/renode/tests/STMCAL_STM32U5DCACHEFaultingMemory.cs"
)
SVD_MODEL = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
HAL_SOURCE = (
    ROOT / "Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_dcache.c"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


# Literal monitor transcript. The test executes it three times before comparing
# this oracle, so a stable-but-wrong state transition cannot hide in one run.
EXPECTED_NUMBERS: tuple[int, ...] = (
    1024, 1000000, 0, 1, 128, 1, 2, 0, 22, 0, 1610678272,
    1610678304, 2147483648, 1, 1, 1, 287454020, 287454020, 1, 1,
    2864434397, 3735928559, 1, 0, 1, 1, 3342593, 8, 3735928559, 8,
    16, 3735928559, 0, 1, 1, 0, 0, 0, 0, 3735928559, 0, 3735928559,
    1, 16909060, 16909060, 1, 8, 3203334916, 1, 0, 0, 3735928559,
    2, 1, 0, 195948557, 1, 2, 0, 3405691582, 0, 3405691582, 1,
    3405667006, 3405667006, 1, 1, 1, 1, 305419896, 2271560481, 1,
    1, 1, 286331153, 572662306, 858993459, 2863311530, 1, 3, 2, 0,
    0, 324508639, 20, 1, 324508639, 610839776, 0, 0, 2882400001,
    3342848, 0, 0, 2882400001, 2882400001, 2000000, 3, 2, 0, 0,
    128, 1, 2, 2, 0, 1, 1, 0, 2, 1437217740, 1437217740, 1, 0,
    128, 0, 128, 1, 2, 128, 128, 2, 11, 11, 66, 15, 13, 1, 4, 0,
    122,
)
EXPECTED_GPIOS: tuple[str, ...] = (
    "unset", "set", "unset", "unset", "set", "unset", "set",
    "unset", "set", "unset", "unset", "set", "unset", "unset",
)
EXPECTED_BOOLEANS: tuple[bool, ...] = (
    True, True, True, True, False, True, False, True, False, True,
    False, True, False, False,
)

FIDELITY_STATUS = (
    "behavioral-partial: exact U575 register/cache policies and real "
    "SystemBus data; replacement seed, refill/stall/physical-line details "
    "and maintenance latency are explicit approximations; hit-under-miss "
    "and ES0499 corrupt data value are not fabricated"
)
TIMING_STATUS = (
    "virtual HCLK: deterministic 128-cycle tag-index scan; RM0456 publishes "
    "no completion latency, so every command increments "
    "MaintenanceTimingApproximationCount"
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
                "max-tb-size = 134217728",
                "",
            )
        ),
        encoding="utf-8",
    )


def clean_output(output: str) -> str:
    return ANSI_RE.sub("", output).replace("\r", "")


def parse_numbers(output: str) -> tuple[int, ...]:
    clean = clean_output(output)
    return tuple(
        int(match.group(1), 16 if match.group(1).lower().startswith("0x") else 10)
        for match in re.finditer(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
        )
    )


def parse_gpios(output: str) -> tuple[str, ...]:
    return tuple(
        re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean_output(output))
    )


def parse_booleans(output: str) -> tuple[bool, ...]:
    return tuple(
        value == "True"
        for value in re.findall(
            r"(?m)^\s*(True|False)\s*$", clean_output(output)
        )
    )


def require_text(path: Path, fragments: tuple[str, ...], label: str) -> None:
    text = path.read_text(encoding="utf-8")
    missing = [fragment for fragment in fragments if fragment not in text]
    if missing:
        raise AssertionError(f"{label} evidence missing: {missing}")


def check_static_evidence() -> None:
    source = MODEL.read_text(encoding="utf-8")
    required_source = (
        "ISTM32U5HClockConsumer",
        "STM32U5_GTZC_TZSC",
        "STM32U5_GTZC_TZIC",
        "Dcache1AttributeInput = 2 * 32 + 7",
        "Dcache1IllegalAccessEventInput = 2 * 32 + 7",
        "WayCount = 2",
        "SetCount = 128",
        "LineSize = 16",
        "ControlReadableMask",
        "CommandAddressMask = 0xFFFFFFF0U",
        "FillLineLocked",
        "TryWriteBackLineLocked",
        "SaturatingIncrement",
        "MaintenanceOperation.CleanInvalidateRange",
        "bus.ReadDoubleWord",
        "bus.WriteDoubleWord",
        "IsCycleAccurate() => false",
        "SupportsHitUnderMiss() => false",
        "GetEs0499UnrepresentableCorruptionCount",
    )
    missing = [item for item in required_source if item not in source]
    if missing:
        raise AssertionError(
            "DCACHE implementation/fidelity evidence disappeared: "
            + ", ".join(missing)
        )
    forbidden = (
        r"\bDateTime\b",
        r"\bStopwatch\b",
        r"Environment[.]TickCount",
        r"Thread[.]Sleep",
        r"ReportHit|ReportMiss|InjectCache|FirmwareState",
    )
    hits = [pattern for pattern in forbidden if re.search(pattern, source)]
    if hits:
        raise AssertionError(
            "DCACHE contains host-time/firmware-cache shortcut: "
            + ", ".join(hits)
        )

    require_text(
        PLATFORM,
        (
            "0x40031400",
            "0x50031400",
            "cachedAddressBase: 0x60010000",
            "backingAddressBase: 0x20010000",
            "clockProvider: hclkProvider",
            "accessController: tzscS",
            "violationController: gtzcIrq",
        ),
        "standalone platform",
    )
    require_text(
        SCRIPT,
        (
            "sysbus ReadDoubleWord 0x60010000",
            "sysbus ReadDoubleWord 0x20010000",
            "backing SetWriteFaultEnabled true",
            "hclkProvider SetHClockFrequency 2000000",
            "dcacheS NotifyStop2Or3Exit",
        ),
        "standalone traffic regression",
    )
    require_text(
        BACKING,
        (
            "ISTM32U5HClockProvider",
            "injected downstream AHB write failure",
        ),
        "standalone backing/provider",
    )

    inventory = json.loads(SVD_MODEL.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    expected_registers = [
        ("DCACHE_CR", 0x00, 0x0, ""),
        ("DCACHE_SR", 0x04, 0x1, "read-only"),
        ("DCACHE_IER", 0x08, 0x0, "read-write"),
        ("DCACHE_FCR", 0x0C, 0x0, "write-only"),
        ("DCACHE_RHMONR", 0x10, 0x0, "read-only"),
        ("DCACHE_RMMONR", 0x14, 0x0, "read-only"),
        ("DCACHE_WHMONR", 0x20, 0x0, "read-only"),
        ("DCACHE_WMMONR", 0x24, 0x0, "read-only"),
        ("DCACHE_CMDRSADDRR", 0x28, 0x0, "read-write"),
        ("DCACHE_CMDREADDRR", 0x2C, 0x0, "read-write"),
    ]
    for name, base in (("DCACHE", 0x40031400), ("SEC_DCACHE", 0x50031400)):
        item = by_name[name]
        assert item["base"] == base and item["size"] == 0x400
        actual = [
            (reg["name"], reg["offset"], reg["reset"], reg["access"])
            for reg in item["registers"]
        ]
        assert actual == expected_registers
        assert item["interrupts"] == [
            {
                "name": "DCACHE1",
                "value": 111,
                "description": "Data cache global interrupt",
            }
        ]

    header = DEVICE_HEADER.read_text(encoding="utf-8")
    required_header = (
        "DCACHE1_IRQn              = 111",
        "DCACHE1_BASE_NS          (AHB1PERIPH_BASE_NS + 0x11400UL)",
        "DCACHE1_BASE_S          (AHB1PERIPH_BASE_S + 0x11400UL)",
        "DCACHE_CR_HBURST_Pos",
        "DCACHE_CR_WMISSMRST_Pos",
        "DCACHE_CR_STARTCMD_Pos",
        "DCACHE_SR_CMDENDF_Pos",
        "DCACHE_IER_CMDENDIE_Pos",
        "DCACHE_CMDRSADDRR_CMDSTARTADDR_Msk",
        "DCACHE_CMDREADDRR_CMDENDADDR_Msk",
        "RCC_AHB1ENR_DCACHE1EN_Pos           (30UL)",
        "GTZC_TZSC1_SECCFGR3_DCACHE1_REG_Pos",
        "GTZC_TZSC1_PRIVCFGR3_DCACHE1_REG_Pos",
        "GTZC_TZIC1_IER3_DCACHE1_REG_Pos",
    )
    missing = [fragment for fragment in required_header if fragment not in header]
    if missing:
        raise AssertionError(f"STM32U575 CMSIS evidence missing: {missing}")
    if "RCC_AHB1RSTR_DCACHE1RST" in header:
        raise AssertionError("U575 unexpectedly acquired a DCACHE1 RCC reset bit")

    require_text(
        HAL_SOURCE,
        (
            "DCACHE_COMMAND_INVALIDATE              DCACHE_CR_CACHECMD_1",
            "DCACHE_COMMAND_CLEAN                   DCACHE_CR_CACHECMD_0",
            "WRITE_REG(hdcache->Instance->CMDRSADDRR, op_addr)",
            "WRITE_REG(hdcache->Instance->CMDREADDRR, (op_addr + dSize - 1U))",
        ),
        "STM32U5 HAL command sequence",
    )


def run_once(renode: str, directory: Path, index: int) -> str:
    run_directory = directory / f"run-{index}"
    run_directory.mkdir()
    config = run_directory / "renode.config"
    make_config(config, run_directory / "history")
    environment = os.environ.copy()
    environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
        directory / "bundle"
    )
    result = subprocess.run(
        [
            renode,
            "--plain",
            "--disable-xwt",
            "--console",
            "--config",
            str(config),
            str(SCRIPT),
            "-e",
            "quit",
        ],
        cwd=ROOT,
        env=environment,
        capture_output=True,
        text=True,
        check=False,
        timeout=45,
    )
    output = result.stdout + result.stderr
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode DCACHE run {index} failed (exit={result.returncode}):\n"
            f"{output[-24000:]}"
        )
    for required in (FIDELITY_STATUS, TIMING_STATUS):
        if required not in clean_output(output):
            raise AssertionError(
                f"DCACHE run {index} omitted fidelity boundary: {required}"
            )
    return output


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    parser.add_argument("--dump-observations", action="store_true")
    args = parser.parse_args()

    for required in (
        SCRIPT, PLATFORM, MODEL, BACKING, SVD_MODEL, DEVICE_HEADER, HAL_SOURCE
    ):
        if not required.is_file():
            parser.error(f"missing DCACHE regression input: {required}")
    check_static_evidence()

    with tempfile.TemporaryDirectory(prefix="stmcal-dcache-test-") as temp:
        directory = Path(temp)
        outputs = [run_once(args.renode, directory, index) for index in range(3)]

    observations = [
        (parse_numbers(output), parse_gpios(output), parse_booleans(output))
        for output in outputs
    ]
    if observations[1:] != observations[:-1]:
        raise AssertionError(
            "DCACHE literal oracle is nondeterministic across three runs:\n"
            + "\n".join(repr(observation) for observation in observations)
        )
    numbers, gpios, booleans = observations[0]
    if args.dump_observations:
        print(f"EXPECTED_NUMBERS = {numbers!r}")
        print(f"EXPECTED_GPIOS = {gpios!r}")
        print(f"EXPECTED_BOOLEANS = {booleans!r}")
    if args.show_output:
        print(outputs[0])

    if not EXPECTED_NUMBERS or not EXPECTED_GPIOS or not EXPECTED_BOOLEANS:
        raise AssertionError("DCACHE literal oracle constants are not populated")
    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"DCACHE numeric oracle changed:\nactual={numbers}\n"
            f"expected={EXPECTED_NUMBERS}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"DCACHE GPIO oracle changed: {gpios} != {EXPECTED_GPIOS}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"DCACHE boolean oracle changed: {booleans} != {EXPECTED_BOOLEANS}"
        )

    print(
        "STM32U575 DCACHE1 standalone regression passed: exact register/IRQ "
        "semantics, real SystemBus cache traffic and triple literal oracle"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
