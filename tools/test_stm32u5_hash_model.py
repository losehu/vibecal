#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 HASH model.

The fixture has no CPU and no firmware hooks.  Known cryptographic vectors are
fed only through HASH_DIN; completion is driven only by Renode virtual time.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_hash_test.resc"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_hash_test.repl"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5HASH.cs"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


# Positional monitor oracles are populated below.  They intentionally include
# register/status/timing diagnostics as well as all digest words.
EXPECTED_NUMBERS = [
    0x400, 0xF4240, 0x0, 0x0, 0x0, 0x1, 0x2, 0x20,
    0x110001, 0x108200, 0x0, 0x208, 0x52, 0x208, 0x110003,
    0xA9993E36, 0xA9993E36, 0x4706816A, 0xBA3E2571, 0x7850C26C,
    0x9CD0D89D, 0x0, 0x42, 0x90015098, 0x3CD24FB0, 0xD6963F7D,
    0x28E17F72, 0x0, 0x0, 0x0, 0x0, 0x42, 0x23097D22,
    0x3405D822, 0x8642A477, 0xBDA255B3, 0x2AADBCE4, 0xBDA0B3F7,
    0xE36C9DA7, 0x0, 0x42, 0x208, 0x0, 0xBA7816BF, 0x8F01CFEA,
    0x414140DE, 0x5DAE2223, 0xB00361A3, 0x96177A9C, 0xB410FF61,
    0xF20015AD, 0xE314EC0E, 0x5963F2F9, 0xF74FF4E8, 0x84CF1F09,
    0xABAF4FDE, 0x9024F4CD, 0x4A47807F, 0x8DA9F096, 0x4969F1D4,
    0xA3750459, 0xC7B81007, 0x8F2FFD71, 0xBCBA3B50, 0x7F5F491B,
    0x25D055EF, 0x1DA1D038, 0x5C277429, 0x30332461, 0x33D86325,
    0xF99849EA, 0x99C8564B, 0x7D36D448, 0xDB9C5E81, 0x70EA9A91,
    0x1396D7F0, 0x6FD559C4, 0x3A9C1C23, 0xB97B7529, 0x432CD3F3,
    0xD4265F20, 0xEB2B7718, 0x5B6155F7, 0x9A6EB6CA, 0xD1C1017A,
    0x060C4CC9, 0xD1BE5C94, 0x04397E4D, 0x05C8E6C9, 0x1F6347DB,
    0x8591C1A9, 0x1, 0x42, 0xE3B0C442, 0x98FC1C14, 0x9AFBF4C8,
    0x996FB924, 0x27AE41E4, 0x649B934C, 0xA495991B, 0x7852B855,
    0x84, 0x1C08, 0xB35439A4, 0xAC6F0948, 0xB6D6F9E3,
    0xC6AF0F5F, 0x590CE20F, 0x1BDE7090, 0xEF797068, 0x6EC6738A,
    0x1, 0x411A0, 0x8208, 0x42, 0x8208, 0x108201, 0x1, 0x42,
    0x574C61E5, 0xF2AAD36E, 0xC528ECF4, 0xC6DE4479, 0x3F9DAB06,
    0xB38D1C5A, 0x41F8A9D6, 0x4B4ED53B, 0x1, 0x0, 0x110001,
    0x0, 0x0, 0x2, 0x208, 0xBA7816BF, 0x100200, 0x0, 0x1,
    0x5, 0x1, 0x2, 0x0, 0x3, 0x0, 0x0, 0x1,
]
EXPECTED_GPIOS = [
    "unset", "unset", "set", "unset", "unset", "set", "set",
    "unset", "set", "unset",
]
EXPECTED_BOOLEANS = [
    True, False, False, False, True, False, False, True, True, False,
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


def check_static_evidence() -> None:
    source = MODEL.read_text(encoding="utf-8")
    required_source = (
        "IDoubleWordPeripheral",
        "ControlAlgorithmLow = 1U << 7",
        "ControlAlgorithmHigh = 1U << 18",
        "Sha1CyclesPerBlock = 82",
        "OtherCyclesPerBlock = 66",
        "BitHash.Compute",
        "HMAC, DMA payload ",
        "transfer and context swap unsupported",
        "IsCycleAccurate() => false",
    )
    missing = [item for item in required_source if item not in source]
    if missing:
        raise AssertionError(
            "HASH implementation/fidelity evidence disappeared: "
            + ", ".join(missing)
        )
    platform = PLATFORM.read_text(encoding="utf-8")
    for evidence in ("0x420C0400", "0x520C0400", "hclkFrequency: 1000000"):
        if evidence not in platform:
            raise AssertionError(f"HASH platform evidence missing: {evidence}")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    parser.add_argument("--dump-observations", action="store_true")
    args = parser.parse_args()

    for required in (SCRIPT, PLATFORM, MODEL):
        if not required.is_file():
            parser.error(f"missing HASH regression input: {required}")
    check_static_evidence()

    with tempfile.TemporaryDirectory(prefix="stmcal-hash-test-") as directory:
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
            f"Renode HASH regression failed (exit={result.returncode}):\n"
            f"{output[-20000:]}"
        )

    required_boundaries = (
        "behavioral-partial: normal HASH complete",
        "HMAC, DMA payload transfer and context swap unsupported",
        "final-block latency is bounded but not exact in public RM0456",
        "virtual HCLK: SHA1=82 cycles/block",
    )
    missing_boundaries = [x for x in required_boundaries if x not in output]
    if missing_boundaries:
        raise AssertionError(
            f"HASH machine-readable fidelity boundaries missing: {missing_boundaries}"
        )

    numbers = parse_numbers(output)
    gpios = parse_gpios(output)
    booleans = parse_booleans(output)
    if args.dump_observations:
        print("EXPECTED_NUMBERS = [")
        for index in range(0, len(numbers), 8):
            print("    " + ", ".join(hex(x) for x in numbers[index:index + 8]) + ",")
        print("]")
        print(f"EXPECTED_GPIOS = {gpios!r}")
        print(f"EXPECTED_BOOLEANS = {booleans!r}")
        return 0

    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"HASH numeric oracle mismatch:\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\n{output[-18000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"HASH GPIO oracle mismatch: expected={EXPECTED_GPIOS}, "
            f"actual={gpios}\n{output[-12000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"HASH Boolean oracle mismatch: expected={EXPECTED_BOOLEANS}, "
            f"actual={booleans}\n{output[-12000:]}"
        )

    print(
        "u575-hash PASS: normal MD5/SHA1/SHA224/SHA256, DATATYPE=0..3, "
        "bit-NBLW, FIFO/block timing, S/NS aliases and IRQ; "
        "HMAC/DMA/context=explicit-partial"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
