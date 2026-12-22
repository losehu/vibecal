#!/usr/bin/env python3
"""Strict standalone STM32U575 RTC/TAMP virtual-time regression.

The fixture has no CPU and no firmware hooks. One physical backup-domain
object backs the secure/non-secure RTC and TAMP aliases, and Renode RTCCLK
edges are the only source of elapsed time.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_rtc_tamp_test.resc"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5RTCTAMP.cs"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

EXPECTED_NUMBERS = [
    0, 8449, 7, 8323327, 65535, 458752, 0, 0, 0, 1,
    135, 135, 199, 31, 2316632, 2368040, 31, 31, 2, 31,
    0, 2376233, 0, 2376233, 64, 65, 1, 65, 1, 64,
    0, 1, 64, 68, 4, 0, 72, 2, 2376233, 26,
    2, 2376233, 3, 2, 2376233, 3, 2376233, 4, 3, 2376233,
    4, 2376233, 5, 4, 2376233, 5, 2376233,
    66, 2, 4294967295, 65, 1, 4294967034, 1, 567,
    287454020, 287454020, 0, 0, 287454020, 2864434397,
    1432778632, 1, 2, 1, 1, 0, 1, 1, 0, 1, 1,
    3405691582, 72, 1, 0, 195948557, 1, 1, 1,
    2097152, 0, 2097152, 1, 2, 1, 1, 1, 0, 0, 1,
    1, 1, 1, 16384, 16384, 32945, 1, 32945, 0,
    65687, 65751, 1, 2,
    305419896, 0, 0, 1, 0, 0, 0,
    1, 0, 19, 22, 1, 0, 0, 0, 0,
]

EXPECTED_GPIOS = [
    "set", "unset", "unset", "set", "set",
    "set", "set", "set", "unset", "unset", "set",
    "unset", "set", "set", "unset", "unset",
]

EXPECTED_BOOLEANS = [
    True, False, True, True, True, False,
    True, True,
    False, False, True,
    False, True, True, True, False, True,
]


def check_exact_part_contracts() -> None:
    manifest = json.loads(
        (
            ROOT
            / "simulator/renode/generated/stm32u575_peripherals.json"
        ).read_text(encoding="utf-8")
    )
    by_name = {item["name"]: item for item in manifest}
    rtc_offsets = {
        0x00: 0,
        0x04: 0x2101,
        0x08: 0,
        0x0C: 0x7,
        0x10: 0x7F00FF,
        0x14: 0xFFFF,
        0x18: 0,
        0x1C: 0,
        0x20: 0,
        0x24: 0,
        0x28: 0,
        0x2C: 0,
        0x30: 0,
        0x34: 0,
        0x38: 0,
        0x40: 0,
        0x44: 0,
        0x48: 0,
        0x4C: 0,
        0x50: 0,
        0x54: 0,
        0x58: 0,
        0x5C: 0,
        0x70: 0,
        0x74: 0,
    }
    tamp_offsets = {
        0x00: 0,
        0x04: 0,
        0x08: 0,
        0x0C: 0,
        0x10: 0x70000,
        0x14: 0,
        0x18: 0,
        0x1C: 0,
        0x20: 0,
        0x24: 0,
        0x2C: 0,
        0x30: 0,
        0x34: 0,
        0x38: 0,
        0x3C: 0,
        0x40: 0,
        0x54: 0,
        **{0x100 + index * 4: 0 for index in range(32)},
    }
    for name, base, offsets, interrupts in (
        ("RTC", 0x46007800, rtc_offsets, [2, 3]),
        ("SEC_RTC", 0x56007800, rtc_offsets, [2, 3]),
        ("TAMP", 0x46007C00, tamp_offsets, [4]),
        ("SEC_TAMP", 0x56007C00, tamp_offsets, [4]),
    ):
        item = by_name[name]
        assert item["base"] == base
        assert item["size"] == 0x400
        assert [entry["value"] for entry in item["interrupts"]] == interrupts
        actual: dict[int, int] = {}
        for register in item["registers"]:
            actual.setdefault(register["offset"], register["reset"])
        assert actual == offsets, (name, actual)

    header = (
        ROOT
        / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
    ).read_text(encoding="utf-8")
    required_header = (
        "RTC_IRQn                  = 2",
        "RTC_S_IRQn                = 3",
        "TAMP_IRQn                 = 4",
        "#define RTC_BKP_NB         32U",
        "#define RTC_TAMP_NB        8U",
        "RCC_BDCR_RTCSEL_Pos                 (8UL)",
        "RCC_BDCR_RTCEN_Pos                  (15UL)",
        "RCC_BDCR_BDRST_Pos                  (16UL)",
        "PWR_DBPR_DBP_Pos                    (0UL)",
        "RTC_ICSR_BIN_Pos                    (8UL)",
        "TAMP_CR1_ITAMP13E_Pos               (28UL)",
    )
    missing = [token for token in required_header if token not in header]
    if missing:
        raise AssertionError(f"CMSIS RTC/TAMP contract drift: {missing}")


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


def clean_output(output: str) -> str:
    return ANSI_RE.sub("", output).replace("\r", "")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    check_exact_part_contracts()
    source = MODEL.read_text(encoding="utf-8")
    required = (
        "single-backup-domain",
        "LimitTimer",
        "OnKernelClockEdge",
        "InitializationEntryRtcCycles = 2",
        "InitializationExitRtcCycles = 4",
        "InitializationEntryDelayRtcCyclesLocked",
        "InitializationExitDelayRtcCyclesLocked",
        "initializationSynchronizationBoundCount",
        "ShadowSynchronizationRtcCycles = 2",
        "ActiveSeedAbsorbApbCycles = 184",
        "ActivePrngCkAtpreCycles = 9",
        "UpdateActiveSeedClockStateLocked",
        "activeSeedClock.Frequency",
        "WorkMode.OneShot",
        "ISTM32U5BackupDomainClockConsumer",
        "UpdateBackupDomainClockState",
        "clockProvider.RegisterBackupDomainClockConsumer(this)",
        "Es0499",
        "GetBehavioralGapEventCount",
    )
    missing = [token for token in required if token not in source]
    if missing:
        raise AssertionError(f"RTC/TAMP static evidence missing: {missing}")
    forbidden = ("DateTime.Now", "DateTime.UtcNow", "Stopwatch", "Thread.Sleep")
    present = [token for token in forbidden if token in source]
    if present:
        raise AssertionError(f"host-time shortcut found in RTC/TAMP: {present}")

    clock_contract = (
        ROOT
        / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
    ).read_text(encoding="utf-8")
    required_clock_contract = (
        "enum STM32U5RtcClockSource",
        "interface ISTM32U5BackupDomainClockConsumer",
        "interface ISTM32U5BackupDomainClockProvider",
        "UpdateBackupDomainClockState(",
        "RegisterBackupDomainClockConsumer(",
    )
    missing = [
        token for token in required_clock_contract
        if token not in clock_contract
    ]
    if missing:
        raise AssertionError(f"typed backup clock contract drift: {missing}")

    with tempfile.TemporaryDirectory(prefix="stmcal-rtc-tamp-test-") as directory:
        temporary = Path(directory)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            temporary / "bundle"
        )
        result = subprocess.run(
            [
                args.renode,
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
            f"STM32U575 RTC/TAMP regression failed (exit={result.returncode}):\n"
            f"{output[-24000:]}"
        )

    clean = clean_output(output)
    numbers = [
        int(value, 16 if value.lower().startswith("0x") else 10)
        for value in re.findall(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
        )
    ]
    if numbers != EXPECTED_NUMBERS:
        mismatches = [
            (index, expected, actual)
            for index, (expected, actual) in enumerate(
                zip(EXPECTED_NUMBERS, numbers)
            )
            if expected != actual
        ]
        raise AssertionError(
            f"RTC/TAMP numeric oracle mismatch: count={len(numbers)}/"
            f"{len(EXPECTED_NUMBERS)} mismatches={mismatches}\n{numbers}"
        )
    gpios = re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"RTC/TAMP IRQ oracle mismatch: {gpios} != {EXPECTED_GPIOS}"
        )
    booleans = [
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", clean)
    ]
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"RTC/TAMP Boolean oracle mismatch: {booleans} != "
            f"{EXPECTED_BOOLEANS}"
        )

    print(
        "stm32u5-rtc-tamp PASS: one-domain S/NS aliases calendar+leap "
        "init=2/4-RTCCLK+LPCAL-bounds shadow=2-RTCCLK "
        "alarms+wut+timestamp IRQ S/NS "
        "Stop/Standby/Shutdown backup-zones erase/potential/filter/internal "
        "active=184-PCLK+CK_ATPRE/ATPER ES0499 virtual-time-only gaps=explicit"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
