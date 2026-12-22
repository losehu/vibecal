#!/usr/bin/env python3
"""Strict standalone regression for STM32U575 FDCAN1 and Message RAM.

The dynamic oracle uses a real Renode CANHub/ICAN peer.  It checks register
and RAM observations, FIFO/filter behavior, error status, two IRQ lines, and
Tx completion at the final virtual fdcan_ker_ck cycle.  Three fresh Renode
processes must reproduce the complete observation tuple.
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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5FDCAN.cs"
SUPPORT = ROOT / "simulator/renode/tests/STMCAL_STM32U5FDCANTestSupport.cs"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_fdcan_test.repl"
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_fdcan_test.resc"
MANIFEST = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
HAL_SOURCE = (
    ROOT / "Drivers/STM32U5xx_HAL_Driver/Src/stm32u5xx_hal_fdcan.c"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


EXPECTED_NUMBERS = (
    1024, 39, 40, 120, 160, 224, 1_000_000, 4_000_000,
    0x32141218, 0x87654321, 1, 0x06000A03, 0xFFFF, 0x707,
    0x1FFFFFFF, 3, 0x09230123, 0, 4, 1, 0, 1,
    0x00010001, 0x048C0000, 0x00080000, 0x44332211,
    0x88776655, 1,
    0x00010001, 0x401ABCDE, 0x00040000, 0xD4C3B2A1, 2, 1,
    0x00010100, 0x00000208, 0x00400000,
    0x00010001, 0x0C840000, 0xFF390000, 0x03020100,
    0x07060504, 0xDEADBEEF, 4, 0x00003008,
    1, 29, 128, 0, 6, 500,
    1, 0, 1, 1, 0x321, 12, 0x88, 0xCC, 0xCC,
    1, 0x00010001, 0x0C840000, 0xA5790000, 0x680,
    4, 1, 1,
    1, 500, 2, 4, 1, 490, 490, 2_000_000, 490,
    2, 1, 2, 0x100, 3, 4, 2,
    0x03000003, 1, 0x03010103, 1,
    1, 0x100, 0x200, 0x300, 0x01000003, 0x300,
    0x03000003, 3,
    0xCAFEBABE, 0, 0x32141218, 1, 0, 1, 0, 1,
    1, 0xCAFEBABE,
    1, 1, 1, 1,
)

EXPECTED_BOOLEANS = (
    True,
    True, True, False,
    True, True,
    True, True,
    False, False, True, False,
    False, False, False,
    True, True, True, False,
)

EXPECTED_GPIOS = (
    "set", "unset", "unset", "set", "set", "set",
)

EXPECTED_TEXT = (
    "behavioral-partial: exact STM32U575 register/layout/filter/FIFO/IRQ",
    "fixed U575: SID 0x000/28, XID 0x070/8",
    "DLC 9..15 keeps the wire length",
    "virtual fdcan_ker_ck cycles include public ISO classical/FD stuffing",
)


def require_fragments(path: Path, fragments: tuple[str, ...], label: str) -> None:
    text = path.read_text(encoding="utf-8")
    missing = [fragment for fragment in fragments if fragment not in text]
    if missing:
        raise AssertionError(f"{label} evidence missing: {missing}")


def check_static_contracts() -> None:
    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in manifest}
    assert by_name["FDCAN1"]["base"] == 0x4000A400
    assert by_name["FDCAN1"]["size"] == 0x400
    assert by_name["FDCAN1_RAM"]["base"] == 0x4000AC00
    assert by_name["FDCAN1_RAM"]["size"] == 0x400
    assert by_name["SEC_FDCAN1"]["base"] == 0x5000A400
    assert by_name["SEC_FDCAN1_RAM"]["base"] == 0x5000AC00

    require_fragments(
        DEVICE_HEADER,
        (
            "FDCAN1_IT0_IRQn           = 39",
            "FDCAN1_IT1_IRQn           = 40",
            "#define FDCAN1_BASE_NS           (APB1PERIPH_BASE_NS + 0xA400UL)",
            "#define SRAMCAN_BASE_NS          (APB1PERIPH_BASE_NS + 0xAC00UL)",
            "#define FDCAN1_BASE_S           (APB1PERIPH_BASE_S + 0xA400UL)",
            "#define SRAMCAN_BASE_S          (APB1PERIPH_BASE_S + 0xAC00UL)",
            "RCC_APB1RSTR2_FDCAN1RST_Pos         (9UL)",
            "RCC_APB1ENR2_FDCAN1EN_Pos           (9UL)",
            "RCC_APB1SMENR2_FDCAN1SMEN_Pos       (9UL)",
            "RCC_CCIPR1_FDCANSEL_Pos             (24UL)",
            "GTZC_CFGR1_FDCAN1_Pos               (18UL)",
            "FDCAN_RXGFC_LSS_Pos                 (16UL)",
            "FDCAN_RXGFC_LSE_Pos                 (24UL)",
            "FDCAN_TXBRP_TRP_Msk                 (0x7UL",
            "FDCAN_CKDIV_PDIV_Msk                (0xFUL",
        ),
        "STM32U575 CMSIS",
    )
    require_fragments(
        HAL_SOURCE,
        (
            "SRAMCAN_FLS_NBR                  (28U)",
            "SRAMCAN_FLE_NBR                  ( 8U)",
            "SRAMCAN_RF0_NBR                  ( 3U)",
            "SRAMCAN_RF1_NBR                  ( 3U)",
            "SRAMCAN_TEF_NBR                  ( 3U)",
            "SRAMCAN_TFQ_NBR                  ( 3U)",
            "SRAMCAN_RF0_SIZE            (18U * 4U)",
            "SRAMCAN_TEF_SIZE            ( 2U * 4U)",
            "SRAMCAN_TFQ_SIZE            (18U * 4U)",
            "SramCanInstanceBase = SRAMCAN_BASE",
        ),
        "STM32U5 HAL fixed Message RAM",
    )

    source = MODEL.read_text(encoding="utf-8")
    required_source = (
        "class STM32U5_FDCANMessageRAM",
        "class STM32U5_FDCAN1",
        "ISTM32U5FDCANClockConsumer",
        "ICAN",
        "CANMessageFrame.CreateWithExtendedId",
        "private const int StandardFilterOffset = 0x000",
        "private const int ExtendedFilterOffset = 0x070",
        "private const int RxFIFO0Offset = 0x0B0",
        "private const int RxFIFO1Offset = 0x188",
        "private const int TxEventFIFOOffset = 0x260",
        "private const int TxBufferOffset = 0x278",
        "private static uint CalculateCrc15",
        "private static void CountStuffed",
        "fixedStuff = frame.Data.Length <= 16 ? 6UL : 7UL",
        "TxPaddedCcByteCount",
        "RxDiscardedFdByteCount",
        "new LimitTimer(machine.ClockSource",
        "IsPublicDigitalFrameTimingCycleAccurate() => true",
        "IsCycleAccurate() => false",
        "CANHubWireFeedbackUnavailableCount++",
    )
    missing = [item for item in required_source if item not in source]
    if missing:
        raise AssertionError(f"FDCAN source contract drift: {missing}")

    forbidden_patterns = (
        r"\bDateTime\b", r"\bStopwatch\b", r"\bThread\.Sleep\b",
        r"\bTask\.Delay\b", r"\bEnvironment\.TickCount\b",
        r"PatchFirmware", r"SetFirmwareState", r"firmwareAddress",
        r"cpu\.PC", r"SetRegisterUnsafe",
    )
    hits = [pattern for pattern in forbidden_patterns
            if re.search(pattern, source)]
    if hits:
        raise AssertionError(f"FDCAN shortcut/host-time path found: {hits}")

    require_fragments(
        PLATFORM,
        (
            "fdcanRamS: STMCAL.STM32U5_FDCANMessageRAM @ sysbus 0x5000AC00",
            "fdcanRamNS: STMCAL.STM32U5_FDCANMessageRAM @ sysbus 0x4000AC00",
            "sharedRam: fdcanRamS",
            "fdcan1S: STMCAL.STM32U5_FDCAN1 @ sysbus 0x5000A400",
            "fdcan1NS: STMCAL.STM32U5_FDCAN1 @ sysbus 0x4000A400",
            "sharedFdcan1: fdcan1S",
            "clockProvider: fdcanClock",
        ),
        "standalone platform",
    )
    require_fragments(
        SCRIPT,
        (
            'emulation CreateCANHub "fdcanBus"',
            "connector Connect fdcan1S fdcanBus",
            "connector Connect canPeer fdcanBus",
            'emulation RunFor "0.000499"',
            'emulation RunFor "0.0000005"',
        ),
        "real CANHub regression",
    )
    require_fragments(
        SUPPORT,
        (
            "class STM32U5_CANTestPeer",
            "ICAN",
            "FrameSent?.Invoke",
            "class STM32U5_FDCANClockTestProvider",
            "RegisterFDCANClockConsumer",
        ),
        "FDCAN test support",
    )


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
                "max-tb-size = 134217728",
                "",
            )
        ),
        encoding="utf-8",
    )


def normalize(output: str) -> str:
    return ANSI_RE.sub("", output).replace("\r", "")


def parse_numbers(output: str) -> tuple[int, ...]:
    return tuple(
        int(match.group(1), 16 if match.group(1).lower().startswith("0x") else 10)
        for match in re.finditer(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$", output
        )
    )


def parse_booleans(output: str) -> tuple[bool, ...]:
    return tuple(
        value == "True"
        for value in re.findall(r"(?m)^\s*(True|False)\s*$", output)
    )


def parse_gpios(output: str) -> tuple[str, ...]:
    return tuple(re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", output))


def run_once(renode: str, show_output: bool) -> tuple[object, ...]:
    with tempfile.TemporaryDirectory(prefix="stmcal-fdcan-test-") as directory:
        temporary = Path(directory)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            temporary / "bundle"
        )
        result = subprocess.run(
            (
                renode,
                "--plain",
                "--disable-xwt",
                "--console",
                "--config",
                str(config),
                str(SCRIPT),
                "-e",
                "quit",
            ),
            cwd=ROOT,
            env=environment,
            capture_output=True,
            text=True,
            check=False,
            timeout=60,
        )
    output = normalize(result.stdout + result.stderr)
    if show_output:
        print(output)
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(item in output for item in fatal_markers):
        raise AssertionError(
            f"Renode FDCAN regression failed (exit={result.returncode}):\n"
            f"{output[-16000:]}"
        )
    numbers = parse_numbers(output)
    booleans = parse_booleans(output)
    gpios = parse_gpios(output)
    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"FDCAN numeric oracle mismatch\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\noutput tail:\n{output[-14000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"FDCAN boolean oracle mismatch\nexpected={EXPECTED_BOOLEANS}\n"
            f"actual={booleans}\noutput tail:\n{output[-14000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"FDCAN GPIO oracle mismatch\nexpected={EXPECTED_GPIOS}\n"
            f"actual={gpios}\noutput tail:\n{output[-14000:]}"
        )
    missing_text = [text for text in EXPECTED_TEXT if text not in output]
    if missing_text:
        raise AssertionError(f"FDCAN fidelity text missing: {missing_text}")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    parser.add_argument("--repeat", type=int, default=3)
    args = parser.parse_args()
    if args.repeat < 3:
        raise AssertionError("strict FDCAN regression requires at least 3 repeats")

    check_static_contracts()
    observations = [
        run_once(args.renode, args.show_output) for _ in range(args.repeat)
    ]
    if any(item != observations[0] for item in observations[1:]):
        raise AssertionError("FDCAN virtual-time observations are nondeterministic")
    print(
        "PASS: STM32U575 FDCAN1 exact register/RAM/filter/FIFO/IRQ and "
        "virtual-kernel digital CAN/CAN-FD timing reproduced "
        f"{args.repeat} times through a real Renode CANHub; sampled-wire "
        "arbitration/ACK/electrical/oscillator/private-RTL paths remain "
        "explicit counted boundaries"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
