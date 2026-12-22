#!/usr/bin/env python3
"""Strict virtual-time regression for the STM32U575 RNG model.

Random words are deliberately not fixed in the oracle, but every delivered
word must be nonzero and appear only after the RM0456-derived virtual-time
boundary. All surrounding register, FIFO, IRQ, alias, lock, reset and clock
states are positional exact checks.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_rng_test.resc"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_rng_test.repl"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5RNG.cs"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

# None marks a random data word: the value is required to be nonzero, while
# its entropy bytes remain intentionally outside the deterministic oracle.
EXPECTED_NUMBERS: list[int | None] = [
    0x00800D00, 0x0003FFFF, 0x000072AC, 0,
    6427, 0, 4827, 0, 1, 4,
    None, None, None, 1, None, 0, 854, 0, 0, 1, 2, 8,
    1, None, None, None, None, 0, 0, 0,
    0x0003FFFF, 0x000072AC, 0x00012345, 0x0000AAC7,
    0xC0800D00, 0x00012345, 0x0000AAC7,
    0, 0x00800D00,
    0x22, 0,
    0, 2, 0x40800D2C, 8, 0,
]
EXPECTED_GPIOS = [
    "unset", "unset", "set", "unset", "unset", "set", "unset"
]
EXPECTED_BOOLEANS = [False, True, True, False, False, True]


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


def parse_numbers(output: str) -> list[int]:
    return [
        int(value, 16 if value.lower().startswith("0x") else 10)
        for value in re.findall(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$",
            clean_output(output),
        )
    ]


def check_static_evidence() -> None:
    source = MODEL.read_text(encoding="utf-8")
    required = (
        "InitialHClockCyclesLocked",
        "RefillHClockCyclesLocked",
        "Queue<uint>",
        "ConfigurationLock",
        "ClockErrorDetectionDisable",
        "AnalogEntropySubstitutionCount",
        "LimitTimer",
    )
    missing = [item for item in required if item not in source]
    if missing:
        raise AssertionError("RNG model evidence missing: " + ", ".join(missing))
    platform = PLATFORM.read_text(encoding="utf-8")
    for address in ("0x420C0800", "0x520C0800"):
        if address not in platform:
            raise AssertionError(f"RNG security alias missing: {address}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_evidence()

    with tempfile.TemporaryDirectory(prefix="stmcal-rng-test-") as directory:
        temporary = Path(directory)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(temporary / "bundle")
        result = subprocess.run(
            [
                args.renode, "--plain", "--disable-xwt", "--console",
                "--config", str(config), str(SCRIPT), "-e", "quit",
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
            f"STM32U575 RNG regression failed (exit={result.returncode}):\n"
            f"{output[-18000:]}"
        )

    numbers = parse_numbers(output)
    if len(numbers) != len(EXPECTED_NUMBERS):
        raise AssertionError(
            f"RNG numeric output length {len(numbers)} != "
            f"{len(EXPECTED_NUMBERS)}:\n{numbers}\n{output[-18000:]}"
        )
    mismatches = []
    for index, (actual, expected) in enumerate(zip(numbers, EXPECTED_NUMBERS)):
        if expected is None:
            if actual == 0:
                mismatches.append((index, "nonzero-random", actual))
        elif actual != expected:
            mismatches.append((index, expected, actual))
    if mismatches:
        raise AssertionError(
            f"RNG numeric oracle mismatch: {mismatches}\n{numbers}\n{output[-18000:]}"
        )

    clean = clean_output(output)
    gpios = re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)
    booleans = [
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", clean)
    ]
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"RNG IRQ oracle mismatch: {gpios} != {EXPECTED_GPIOS}\n{output[-18000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"RNG Boolean oracle mismatch: {booleans} != {EXPECTED_BOOLEANS}"
        )

    print(
        "stm32u5-rng PASS: aliases=shared FIFO=4 virtual-init=6427-hclk "
        "virtual-refill=854-hclk IRQ=DRDY/error config-lock=exact "
        "entropy=deterministic-substitute"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
