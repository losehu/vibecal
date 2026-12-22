#!/usr/bin/env python3
"""Run the standalone STM32U575 OCTOSPI1 + W25Q128 Renode regression."""

from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_octospi_w25q128_test.resc"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

EXPECTED_READS = [
    0x00000000,  # CR reset, non-secure alias
    0x00000000,  # CR reset, secure alias
    0x01170108,  # DCR1 visible through secure alias
    0x00020001,  # EN + TCIE visible through secure alias
    0x00000020,  # WREN serial frame BUSY one ns before completion
    0x00000002,  # TCF at exactly eight serial clocks
    0x00000020,  # JEDEC frame still active one ns early
    0x00000306,  # TCF/FTF and three receive bytes at four us
    0x000000EF,
    0x00000040,
    0x00000018,
    0x00000002,  # draining DR leaves TCF until W1C
    0x00000020,  # Page Program serial frame active one ns early
    0x00000002,  # controller TCF; external flash is now WIP
    0x00000001,  # status BUSY at tPP-1 us
    0x00000000,  # status clear after 700-us typical tPP
    0x44332211,  # data programmed through the serial protocol
    0x00000001,  # status BUSY at tSE-1 us
    0xFFFFFFFF,  # 4-KiB sector erase restored bytes to 0xFF
]

EXPECTED_GPIO_LEVELS = [
    "set",    # TC IRQ after WREN
    "unset",  # FCR.CTCF
    "set",    # read TCF IRQ
    "set",    # DMA request while receive FIFO has data
    "unset",  # DR drained
    "unset",  # FCR.CTCF cleared IRQ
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


def parse_reads(output: str) -> list[int]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return [
        int(match.group(1), 16)
        for match in re.finditer(r"(?m)^\s*(0x[0-9A-Fa-f]+)\s*$", clean)
    ]


def parse_gpio_levels(output: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    if not SCRIPT.is_file():
        parser.error(f"missing OCTOSPI regression script: {SCRIPT}")

    with tempfile.TemporaryDirectory(prefix="stmcal-octospi-test-") as directory:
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
            f"Renode OCTOSPI regression failed (exit={result.returncode}):\n{output[-8000:]}"
        )

    reads = parse_reads(output)
    if reads != EXPECTED_READS:
        raise AssertionError(
            "OCTOSPI register observations differ:\n"
            f" expected={[f'0x{x:08X}' for x in EXPECTED_READS]}\n"
            f" observed={[f'0x{x:08X}' for x in reads]}\n"
            f" output tail:\n{output[-8000:]}"
        )

    gpio_levels = parse_gpio_levels(output)
    if gpio_levels != EXPECTED_GPIO_LEVELS:
        raise AssertionError(
            f"OCTOSPI GPIO levels differ: expected={EXPECTED_GPIO_LEVELS}, "
            f"observed={gpio_levels}\n{output[-6000:]}"
        )

    print(
        "stm32u5-octospi PASS: aliases W1C IRQ DMA JEDEC=EF4018 "
        "tPP=700us tSE=45ms data=44332211 erase=FFFFFFFF"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
