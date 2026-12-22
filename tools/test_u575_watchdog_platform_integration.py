#!/usr/bin/env python3
"""Strict full-platform STM32U575 IWDG/WWDG integration regression."""

from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_watchdogs_platform_test.resc"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

# Filled after the first platform execution; every observation remains
# positional so an omitted, duplicated, or reordered boundary is a failure.
EXPECTED_NUMBERS = [
    0x0, 0xFFF, 0x7F, 0x3D0900, 0x3D0900, 0x0, 0x0, 0xFFF,
    0x7F, 0x7F, 0x7E, 0x1E8480, 0x1E8480, 0x3D0900, 0x3D0900,
    0xFFF, 0x0, 0xFFF, 0x08000000, 0xFFF, 0xFFF, 0x2, 0x0, 0x0,
    0x1, 0x20000000, 0x2C004400, 0x0, 0x2, 0x40000000, 0x4C004400,
]
EXPECTED_BOOLEANS = [
    False, False, False, True, True, False, False, False,
]
EXPECTED_GPIOS = ["set", "unset", "unset"]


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


def parse_observations(output: str) -> tuple[list[int], list[bool], list[str]]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    numbers = [
        int(value, 16 if value.lower().startswith("0x") else 10)
        for value in re.findall(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean
        )
    ]
    booleans = [
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", clean)
    ]
    gpios = re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    with tempfile.TemporaryDirectory(prefix="stmcal-watchdogs-platform-") as directory:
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
        "No action for reset",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode watchdog platform regression failed (exit={result.returncode}):\n"
            f"{output[-16000:]}"
        )

    observed = parse_observations(output)
    expected = (EXPECTED_NUMBERS, EXPECTED_BOOLEANS, EXPECTED_GPIOS)
    if observed != expected:
        raise AssertionError(
            "watchdog platform observations differ:\n"
            f" expected={expected}\n observed={observed}\n"
            f" output tail:\n{output[-12000:]}"
        )

    print(
        "u575-watchdog-platform PASS: default=quiescent PCLK1=live "
        "LSI=forced/ready RCC_CSR=IWDG+WWDG-preserved"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
