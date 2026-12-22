#!/usr/bin/env python3
"""Prove that the production model exposes the STM32U575RIT6Q pad bond-out.

The GPIO register blocks are die-side resources, so their ODR storage remains
16 bits wide.  IDR and the board-facing output value, however, must only expose
pins physically bonded in the LQFP64 SMPS package.  The expected masks come
from DS13737 Rev 10 Figure 11 and sum to the datasheet's 47-GPIO ordering-table
entry for STM32U575R...Q.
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
PLATFORM = ROOT / "simulator/renode/stm32u575rit6q.repl"
GPIO_SOURCE = ROOT / "simulator/renode/peripherals/STMCAL_GPIOPort.cs"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

PORTS = {
    "A": (0x42020000, 0x52020000, 0xFFFF),
    "B": (0x42020400, 0x52020400, 0xE5FF),
    "C": (0x42020800, 0x52020800, 0xFFCF),
    "D": (0x42020C00, 0x52020C00, 0x0004),
    "E": (0x42021000, 0x52021000, 0x0000),
    "F": (0x42021400, 0x52021400, 0x0000),
    "G": (0x42021800, 0x52021800, 0x0000),
    "H": (0x42021C00, 0x52021C00, 0x000B),
    "I": (0x42022000, 0x52022000, 0x0000),
}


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


def check_static_contract() -> None:
    source = GPIO_SOURCE.read_text(encoding="utf-8")
    required = (
        "return value & bondedPinMask;",
        "registers[(int)Registers.ODR / 4] & bondedPinMask",
        "public uint GetBoardOutputValue()",
    )
    missing = [item for item in required if item not in source]
    if missing:
        raise AssertionError("package GPIO contract missing: " + ", ".join(missing))

    for port, (_, _, mask) in PORTS.items():
        declaration = f"public GPIOPort{port}() : base('{port}', 0x{mask:04X}U)"
        if declaration not in source:
            raise AssertionError(f"GPIO{port} package mask is not locked to 0x{mask:04X}")

    count = sum(mask.bit_count() for _, _, mask in PORTS.values())
    if count != 47:
        raise AssertionError(f"bonded pad total is {count}, expected 47")


def make_script(path: Path) -> list[int]:
    commands = [
        ":name: STM32U575RIT6Q package GPIO regression",
        'mach create "stm32u575-package-gpio"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "cpu IsHalted true",
    ]
    expected: list[int] = []

    def query(command: str, value: int) -> None:
        commands.append(command)
        expected.append(value)

    for port, (nonsecure, secure, mask) in PORTS.items():
        peripheral = f"gpioPort{port}"
        query(f"{peripheral} GetBondedPinMask", mask)

        # Sixteen ODR bits remain stored on the die; only package pads can be
        # observed or handed to the board wiring.
        commands.append(f"sysbus WriteDoubleWord 0x{secure + 0x00:08X} 0x55555555")
        commands.append(f"sysbus WriteDoubleWord 0x{secure + 0x14:08X} 0x0000FFFF")
        query(f"sysbus ReadDoubleWord 0x{nonsecure + 0x14:08X}", 0xFFFF)
        query(f"{peripheral} GetBoardOutputValue", mask)
        query(f"sysbus ReadDoubleWord 0x{nonsecure + 0x10:08X}", mask)

        # Pull-ups on input/analog die bits cannot synthesize package pins.
        commands.append(f"sysbus WriteDoubleWord 0x{nonsecure + 0x00:08X} 0xFFFFFFFF")
        commands.append(f"sysbus WriteDoubleWord 0x{nonsecure + 0x0C:08X} 0x55555555")
        query(f"sysbus ReadDoubleWord 0x{secure + 0x10:08X}", mask)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return expected


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    check_static_contract()
    with tempfile.TemporaryDirectory(prefix="stmcal-u575-package-gpio-") as directory:
        temporary = Path(directory)
        script = temporary / "test.resc"
        expected = make_script(script)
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
                str(script),
                "-e",
                "quit",
            ],
            cwd=ROOT,
            env=environment,
            capture_output=True,
            text=True,
            check=False,
            timeout=90,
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
            f"package GPIO regression failed (exit={result.returncode}):\n{output[-16000:]}"
        )

    clean = ANSI_RE.sub("", output).replace("\r", "")
    values = [
        int(item, 16 if item.lower().startswith("0x") else 10)
        for item in re.findall(r"^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", clean, re.MULTILINE)
    ]
    if values != expected:
        raise AssertionError(
            f"package GPIO values mismatch:\nexpected={expected}\nactual={values}\n{output[-16000:]}"
        )

    print(
        "u575-package-gpio PASS: STM32U575RIT6Q package=0x08 "
        "bonded GPIO=47 masks=A:FFFF B:E5FF C:FFCF D:0004 H:000B"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
