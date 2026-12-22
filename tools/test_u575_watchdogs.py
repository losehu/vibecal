#!/usr/bin/env python3
"""Strict standalone STM32U575 IWDG/WWDG virtual-time regression.

The fixture has no CPU and no firmware hooks. Renode virtual time is the only
source of elapsed watchdog cycles; repeated register reads are observations.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_watchdogs_test.resc"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


# Filled out alongside the behavioral checks in the .resc fixture. Keeping a
# positional oracle catches extra/missing observations as well as bad values.
EXPECTED_NUMBERS = [
    0x400, 0xF4240, 0x20000000, 0x0, 0x0, 0x0, 0x0, 0xFFF,
    0x0, 0xFFF, 0x0, 0x0, 0x1, 0x3, 0x0, 0xFFF,
    0x3, 0x0, 0x1, 0x7, 0x8, 0x1, 0x1, 0x2,
    0x0, 0x7, 0x2, 0xB, 0xB, 0x0, 0x0, 0x5,
    0x8003, 0x5, 0xFFF, 0x1, 0xFFE, 0x5, 0x3, 0x0,
    0x2, 0x2, 0x4000, 0x1, 0x0, 0x1, 0x5, 0x1,
    0x20000000, 0x1, 0x1, 0x1, 0x0, 0xFFF, 0xFFF, 0x0,
    0xFFF, 0x7, 0xFFF, 0x20000000, 0x2, 0x1, 0x0, 0x1,
    0xFFF, 0xFFF, 0x1, 0xFFF, 0xFFE, 0x1, 0x1, 0x2,
    0x0, 0xFFF, 0x0, 0xFFE, 0x1, 0x1, 0x400, 0x0,
    0x40000000, 0x0, 0x7F, 0x7F, 0x0, 0x7F, 0x7F, 0x7F,
    0x7E, 0x7E, 0x7E, 0x7E, 0x7D, 0x7D, 0x7D, 0x7D,
    0x7C, 0x5, 0x7C, 0x7F, 0x7F, 0x0, 0x7F, 0x1,
    0x27F, 0xC2, 0xC1, 0x0, 0xC0, 0x1, 0x1, 0x0,
    0x40000000, 0x1, 0x1, 0x1, 0x0, 0x0, 0x200, 0xFF,
    0x3, 0x1, 0x0, 0xD0, 0xE0, 0x2, 0x1, 0x0,
    0x2, 0xC2, 0xC1, 0x2, 0x0,
]
EXPECTED_GPIOS = [
    "unset", "unset",  # IWDG reset-state LSI-force and reset-cause
    "set", "unset",  # LSI forced after start; reset before refresh
    "set", "set", "unset",  # IRQ, raw wakeup, effective Stop wakeup
    "unset", "set", "set",  # APB-off IRQ, wakeup, APB-on IRQ
    "unset", "unset",  # EWIC IRQ/wakeup acknowledgement
    "unset", "unset", "set", "set",  # timeout request/cause boundary
    "unset", "unset",  # system reset clears request and cause
    "unset", "set", "set",  # early-window request/cause boundary
    "set", "unset", "set",  # LSI start, BDRST stop, BDRST release
    "unset",  # WWDG reset-state cause
    "unset",  # EWIF without EWI leaves IRQ low
    "unset", "unset",  # before WWDG EWI/reset
    "set", "set", "unset",  # EWIF IRQ, rc_w0 one, rc_w0 zero
    "unset", "unset", "set", "set",  # timeout request/cause boundary
    "set", "set",  # invalid T6 reset request/cause
    "set", "set",  # early-window reset request/cause
]
EXPECTED_BOOLEANS = [
    False, False, True, True, True, False, True,
]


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


def parse_booleans(output: str) -> list[bool]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return [
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", clean)
    ]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    if not SCRIPT.is_file():
        parser.error(f"missing watchdog regression script: {SCRIPT}")

    with tempfile.TemporaryDirectory(prefix="stmcal-watchdogs-test-") as directory:
        temporary = Path(directory)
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
    if args.show_output:
        print(output)
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode watchdog regression failed (exit={result.returncode}):\n"
            f"{output[-12000:]}"
        )

    required_boundaries = (
        "ES0499 2.18.1 suppresses effective Stop wakeup",
        "2.18.2 stops the LSI",
        "no RCC_APB1RSTR1.WWDGRST",
        "prescaler phase is not observable",
    )
    missing_boundaries = [
        boundary for boundary in required_boundaries if boundary not in output
    ]
    if missing_boundaries:
        raise AssertionError(
            f"watchdog fidelity declarations missing: {missing_boundaries}"
        )

    numbers = parse_numbers(output)
    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            "watchdog numeric observations differ:\n"
            f" expected={[f'0x{x:X}' for x in EXPECTED_NUMBERS]}\n"
            f" observed={[f'0x{x:X}' for x in numbers]}\n"
            f" output tail:\n{output[-10000:]}"
        )
    gpios = parse_gpios(output)
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"watchdog GPIO observations differ: expected={EXPECTED_GPIOS} "
            f"observed={gpios}\n{output[-8000:]}"
        )
    booleans = parse_booleans(output)
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            "watchdog boolean observations differ: "
            f"expected={EXPECTED_BOOLEANS} observed={booleans}\n"
            f"{output[-8000:]}"
        )

    print(
        "u575-watchdogs PASS: shared S/NS state, virtual-time boundaries, "
        "RCC reset-cause/LSI contracts, and ES0499 behavior"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
