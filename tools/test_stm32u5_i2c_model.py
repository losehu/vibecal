#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 I2C1..I2C4 model.

The fixture has no CPU and no firmware state hook. Data crosses Renode's real
``SimpleContainer<II2CPeripheral>`` path to deterministic Echo/Dummy targets.
The positional oracle checks U575 reset/mask semantics, 7/10-bit addressing,
AUTOEND/RELOAD, W1C flags, IRQ/DMA levels, S/NS sharing and RCC gate/reset
inputs. It also asserts the model's explicit non-cycle-accurate SCL/SDA
boundary; a passing result is not promoted to pin- or cycle-accuracy.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_i2c_test.resc"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_i2c_test.repl"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5I2C.cs"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


# Exact positional monitor transcript. Keeping numeric, GPIO and Boolean
# streams separate makes accidental extra output fail loudly.
EXPECTED_NUMBERS = [
    0x400, 0x1, 0x0, 0x0, 0x1, 0x0, 0xC1000000, 0x07FF9FFF,
    0xF0FFFFFF, 0x87FF, 0x87FE, 0x8FFF9FFF, 0x3F00C0, 0x8003,
    0x21, 0x1, 0x1, 0x3, 0x1, 0x3, 0x8005, 0x11, 0x22, 0x33,
    0x21, 0x6, 0xA1, 0xB2, 0x8081, 0x0, 0xC3, 0xD4, 0x21,
    0x2AA, 0x1, 0x1, 0x2, 0x5A, 0xC3, 0x21, 0x8041, 0x21,
    0xAB, 0x2, 0x1, 0x21, 0x31, 0x1, 0x1, 0x1, 0x101, 0x1,
    0x201, 0x1, 0x0, 0x2, 0xF0123456, 0x0, 0x0, 0x2, 0x3,
    0x4, 0xF0000052, 0xF0000033, 0xF0000044, 0x0,
]
EXPECTED_GPIOS = [
    "set", "set", "set", "unset", "set", "set", "unset",
    "set", "set", "unset", "unset", "set", "set", "unset", "unset",
    "set", "unset", "set", "unset", "set", "unset", "unset",
]
EXPECTED_BOOLEANS = [True, True, False, False, False]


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


def check_static_evidence() -> None:
    source = MODEL.read_text(encoding="utf-8")
    required_source = (
        "SimpleContainer<II2CPeripheral>",
        "Control1Mask = 0xC1FFDFFFU",
        "StatusMask = 0x00FFBFFFU",
        "AutonomousControlMask = 0x003F00C0U",
        "TryGetByAddress(currentTargetAddress, out currentTarget)",
        "GetUntimedAddressPhaseCount",
        "IsCycleAccurate()",
        "Target mode, SMBus/PEC",
    )
    missing = [item for item in required_source if item not in source]
    if missing:
        raise AssertionError(
            "I2C U575 evidence or fidelity boundary disappeared: "
            + ", ".join(missing)
        )

    platform = PLATFORM.read_text(encoding="utf-8")
    for number, nonsecure, secure in (
        (1, "0x40005400", "0x50005400"),
        (2, "0x40005800", "0x50005800"),
        (3, "0x46002800", "0x56002800"),
        (4, "0x40008400", "0x50008400"),
    ):
        for evidence in (f"i2cNumber: {number}", nonsecure, secure):
            if evidence not in platform:
                raise AssertionError(f"I2C{number} platform evidence missing: {evidence}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    for required in (SCRIPT, PLATFORM, MODEL):
        if not required.is_file():
            parser.error(f"missing I2C regression input: {required}")
    check_static_evidence()

    with tempfile.TemporaryDirectory(prefix="stmcal-i2c-test-") as directory:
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
            f"Renode I2C regression failed (exit={result.returncode}):\n"
            f"{output[-16000:]}"
        )

    numbers = parse_numbers(output)
    gpios = parse_gpios(output)
    booleans = parse_booleans(output)
    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"I2C numeric oracle mismatch:\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\n{output[-16000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"I2C GPIO oracle mismatch: expected={EXPECTED_GPIOS}, "
            f"actual={gpios}\n{output[-16000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"I2C Boolean oracle mismatch: expected={EXPECTED_BOOLEANS}, "
            f"actual={booleans}\n{output[-16000:]}"
        )

    print(
        "u575-i2c PASS: instances=1/2/3/4 aliases=shared "
        "II2CPeripheral=real address=7/10-bit AUTOEND/RELOAD=exact-state "
        "IRQ=event+error DMA=TX/RX/EVC RCC=gate/reset "
        "timing-boundary=machine-readable"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
