#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 SPI1/SPI2/SPI3 model.

There is no CPU or firmware hook in this fixture.  Every received value comes
from Renode's real ``ISPIPeripheral.Transmit`` path to a DummySPISlave, while
the positional oracle checks reset values, S/NS aliases, FIFO packing, IRQ
levels, access widths, RCC inputs and the documented SPI3 implementation
limits.  The model's non-timed ISPIPeripheral boundary is checked explicitly;
passing this test is not promoted to an SCK-edge or cycle-accuracy claim.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_spi_test.resc"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5SPI.cs"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


EXPECTED_NUMBERS = [
    0x400, 0x1, 0x0, 0x70007, 0x0, 0x1002, 0x107, 0x400000,
    0x40012, 0x901F, 0xD4C3B2A1, 0x101A, 0x4, 0x4, 0x4, 0x0,
    0x0, 0x0, 0x0, 0x1002, 0x5A, 0x1, 0x1, 0x1234, 0x2, 0x2,
    0xBEEF, 0x1, 0x2, 0x1, 0x0, 0x2, 0x400000, 0x0, 0x70007,
    0x0, 0x2, 0x70007, 0x400000, 0x3, 0x70007, 0x3FF, 0x8, 0x1,
    0x0, 0x1, 0x7001F, 0x0,
]

EXPECTED_GPIOS = ["unset", "set", "unset", "unset", "set", "unset"]
EXPECTED_BOOLEANS = [True, False, True, True]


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

    for required in (SCRIPT, MODEL):
        if not required.is_file():
            parser.error(f"missing SPI regression input: {required}")

    model_source = MODEL.read_text(encoding="utf-8")
    required_evidence = (
        "NullRegistrationPointPeripheralContainer<ISPIPeripheral>",
        "Configuration1Reset = 0x00070007U",
        "? 0x3FFU : 0xFFFFU",
        "UntimedFrameCount",
        "Slave mode,",
        "TI framing, hardware CRC",
    )
    missing = [item for item in required_evidence if item not in model_source]
    if missing:
        raise AssertionError(
            "SPI fidelity boundary or U575 evidence disappeared: "
            + ", ".join(missing)
        )

    with tempfile.TemporaryDirectory(prefix="stmcal-spi-test-") as directory:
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
        "No such command or device",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode SPI regression failed (exit={result.returncode}):\n"
            f"{output[-12000:]}"
        )

    numbers = parse_numbers(output)
    gpios = parse_gpios(output)
    booleans = parse_booleans(output)
    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"SPI numeric oracle mismatch:\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\n{output[-12000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"SPI GPIO oracle mismatch: expected={EXPECTED_GPIOS}, "
            f"actual={gpios}\n{output[-12000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"SPI boolean oracle mismatch: expected={EXPECTED_BOOLEANS}, "
            f"actual={booleans}\n{output[-12000:]}"
        )

    print(
        "u575-spi PASS: SPI1/2 full-featured SPI3=8-byte/10-bit "
        "aliases=shared ISPIPeripheral=real packing=8/16/32 IRQ=level "
        "RCC=gate/reset timing-boundary=machine-readable"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
