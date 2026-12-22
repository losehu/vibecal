#!/usr/bin/env python3
"""Run the standalone STM32U575 ADC1/ADC12 Renode regression.

The test deliberately has no CPU. Renode virtual time drives the ADC's
LimitTimer events, so each check observes a documented time/cycle boundary
without depending on host sleeps, firmware PCs or register-read counts.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_adc_test.resc"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

EXPECTED_READS = [
    0x20000000,  # CR reset, non-secure alias
    0x20000000,  # CR reset, secure alias
    0x00040000,  # CCR /2, observed through secure alias
    0x00000000,  # LDORDY one ns before 17 us
    0x00001000,  # LDORDY at 17 us
    0x90000000,  # offset calibration still active at cycle 884 + 0.992
    0x10000000,  # ADCAL hardware-cleared at cycle 885
    0x00001000,  # ADRDY one ns before tSTAB boundary
    0x00001001,  # ADRDY at tSTAB boundary
    0x00001002,  # EOSMP set, EOC/EOS not early
    0x0000100E,  # EOSMP/EOC/EOS at conversion completion
    0x00000800,  # 1.65 V / 3.3 V * 4096 = 2048
    0x0000100A,  # DR read cleared EOC only
    0x0000101E,  # second uncleared result raised OVR
    0x00000C00,  # OVRMOD=1 overwrote DR with 2.475 V => 3072
    0x0000101A,  # DR read again cleared only EOC
    0x00040000,  # CCR write blocked while ADEN=1
    0x10000000,  # ADDIS caused ADEN/ADDIS hardware-visible clear
    0x00000000,  # CCR writable after ADC disable
]

EXPECTED_IRQ_LEVELS = ["set", "unset", "unset"]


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


def parse_irq_levels(output: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    if not SCRIPT.is_file():
        parser.error(f"missing ADC regression script: {SCRIPT}")

    with tempfile.TemporaryDirectory(prefix="stmcal-adc-test-") as directory:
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
            timeout=30,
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
            f"Renode ADC regression failed (exit={result.returncode}):\n{output[-6000:]}"
        )

    reads = parse_reads(output)
    if reads != EXPECTED_READS:
        raise AssertionError(
            "ADC register observations differ:\n"
            f" expected={[f'0x{x:08X}' for x in EXPECTED_READS]}\n"
            f" observed={[f'0x{x:08X}' for x in reads]}\n"
            f" output tail:\n{output[-6000:]}"
        )

    irq_levels = parse_irq_levels(output)
    if irq_levels != EXPECTED_IRQ_LEVELS:
        raise AssertionError(
            f"ADC IRQ levels differ: expected={EXPECTED_IRQ_LEVELS}, "
            f"observed={irq_levels}\n{output[-4000:]}"
        )

    if "Ignoring ADC12.CCR write while ADC1 is enabled or busy" not in output:
        raise AssertionError("CCR write-while-enabled guard was not exercised")

    print(
        "stm32u5-adc PASS: LDO=17us calibration=885cy enable=409cy "
        "conversion=413cy code=2048 overrun=3072 IRQ=level"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

