#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 RAMCFG model.

The oracle is intentionally literal.  Erase data reaches ordinary mapped
SRAM only through Renode SystemBus transactions, and elapsed work advances
only on virtual HCLK.  The full observation tuple is reproduced three times.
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
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5RAMCFG.cs"
PROVIDER = (
    ROOT / "simulator/renode/tests/STMCAL_STM32U5RAMCFGTestProvider.cs"
)
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_ramcfg_test.repl"
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_ramcfg_test.resc"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
MANIFEST = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
HAL_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_ramcfg.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


EXPECTED_NUMBERS = (
    4096, 0x40026000, 0x50026000, 5,
    0x60, 0x00020000, 0x88, 0x00020000, 0xB0, 0x00020000,
    0, 1, 2, 3, 1_000_000,
    0x30000, 0x10000, 0x80000, 0x4000, 0x800,
    0x20000000, 0x20030000, 0x20040000, 0x28000000, 0x40036400,
    0x30000000, 0x30030000, 0x30040000, 0x38000000, 0x50036400,
    0, 0, 0, 0, 0, 0, 0, 0,
    0x00070011, 26, 0x11, 1, 0x11, 1, 0x10,
    0x80000003, 0x80000001,
    0, 0, 3,
    1, 0, 1, 0x20032344,
    2, 0x20033444, 0x20034554, 8, 1,
    1, 0x20045678, 2, 0x40036410, 6, 1, 1,
    0, 1, 1, 0x100, 0x100, 0x1000,
    0x11223344, 2_000_000, 0x11223344,
    0, 0, 0, 0, 0, 1, 0x4000, 0x1000,
    0x200, 0xDEADBEEF, 0, 0, 2, 0x4800,
    0xC000, 0x11111111, 0, 0,
    0x4000, 0x33333333, 0, 0,
    0x20000, 0x55555555, 0, 0,
    5, 0xC4800, 0x31200,
    1, 0, 0, 3, 0, 0xA5A5A5A5,
    0, 2, 0, 2, 0x70000,
    1, 1, 1, 1,
    0, 2, 1,
)

EXPECTED_BOOLEANS = (
    True,
    True, True, True, True, False, False, True,
    True, True, True, True, False, True, False,
    True, True, True, True, False, True, False, False, False, False, False,
    True, True, False, False, False, True, True, True, False,
)

EXPECTED_GPIOS = (
    "unset", "unset",
    "unset", "set", "unset", "set", "unset",
    "unset", "set", "unset",
)

EXPECTED_TEXT = (
    "behavioral-partial: exact U575 register/key/flag/IRQ semantics",
    "virtual HCLK: SRAM1=49152, SRAM2=16384, SRAM3=131072, "
    "SRAM4=4096 and BKPSRAM=512 cycles; clock gating pauses",
    "SRAM2/SRAM3/BKPSRAM post-decoder events implement flags",
)


def require_fragments(path: Path, fragments: tuple[str, ...], label: str) -> None:
    text = path.read_text(encoding="utf-8")
    missing = [fragment for fragment in fragments if fragment not in text]
    if missing:
        raise AssertionError(f"{label} evidence missing: {missing}")


def check_static_contracts() -> None:
    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in manifest}
    ramcfg = by_name["RAMCFG"]
    secure = by_name["SEC_RAMCFG"]
    assert ramcfg["base"] == 0x40026000
    assert ramcfg["size"] == 0x1000
    assert secure["base"] == 0x50026000
    assert secure["size"] == 0x1000
    assert secure["derived_from"] == "RAMCFG"
    assert ramcfg["interrupts"] == [
        {
            "name": "RAMCFG",
            "value": 5,
            "description": "RAM configuration global interrupt",
        }
    ]

    # RM0456 defines x=1..5 as SRAM1/2/3/4/BKPSRAM on U575.  Check the
    # exact-part subset without accepting the family SVD's extra M6 template.
    registers = {(item["name"], item["offset"], item["reset"])
                 for item in ramcfg["registers"]}
    required_registers = {
        ("M1CR", 0x00, 0), ("M1ISR", 0x08, 0),
        ("M1ERKEYR", 0x28, 0),
        ("M2CR", 0x40, 0), ("M2IER", 0x44, 0),
        ("M2ISR", 0x48, 0), ("M2SEAR", 0x4C, 0),
        ("M2DEAR", 0x50, 0), ("M2ICR", 0x54, 0),
        ("M2WPR1", 0x58, 0), ("M2WPR2", 0x5C, 0),
        ("M2ECCKEYR", 0x64, 0), ("M2ERKEYR", 0x68, 0),
        ("M3CR", 0x80, 0), ("M3IER", 0x84, 0),
        ("M3ISR", 0x88, 0), ("M3SEAR", 0x8C, 0),
        ("M3DEAR", 0x90, 0), ("M3ICR", 0x94, 0),
        ("M3ECCKEYR", 0xA4, 0), ("M3ERKEYR", 0xA8, 0),
        ("M4CR", 0xC0, 0), ("M4ISR", 0xC8, 0),
        ("M4ERKEYR", 0xE8, 0),
        ("M5CR", 0x100, 0), ("M5IER", 0x104, 0),
        ("M5ISR", 0x108, 0), ("M5SEAR", 0x10C, 0),
        ("M5DEAR", 0x110, 0), ("M5ICR", 0x114, 0),
        ("M5ECCKEYR", 0x124, 0), ("M5ERKEYR", 0x128, 0),
    }
    assert required_registers <= registers, "RAMCFG U575 SVD subset drift"

    require_fragments(
        DEVICE_HEADER,
        (
            "RAMCFG_IRQn               = 5",
            "#define SRAM1_SIZE               (0x30000UL)",
            "#define SRAM2_SIZE               (0x10000UL)",
            "#define SRAM3_SIZE               (0x80000UL)",
            "#define SRAM4_SIZE               (0x04000UL)",
            "#define SRAM1_BASE_NS            (0x20000000UL)",
            "#define SRAM2_BASE_NS            (0x20030000UL)",
            "#define SRAM3_BASE_NS            (0x20040000UL)",
            "#define SRAM4_BASE_NS            (0x28000000UL)",
            "#define RAMCFG_BASE_NS           (AHB1PERIPH_BASE_NS + 0x06000UL)",
            "#define RAMCFG_BKPRAM_BASE_NS    (RAMCFG_BASE_NS + 0x0100UL)",
            "RCC_AHB1RSTR_RAMCFGRST_Pos          (17UL)",
            "RCC_AHB1ENR_RAMCFGEN_Pos            (17UL)",
            "RCC_AHB1SMENR_RAMCFGSMEN_Pos        (17UL)",
            "RAMCFG_CR_ECCE_Pos                  (0UL)",
            "RAMCFG_CR_ALE_Pos                   (4UL)",
            "RAMCFG_CR_SRAMER_Pos                (8UL)",
            "RAMCFG_CR_WSC_Pos                   (16UL)",
            "RAMCFG_IER_ECCNMI_Pos               (3UL)",
            "RAMCFG_ISR_SRAMBUSY_Pos             (8UL)",
            "GTZC_TZSC1_SECCFGR3_RAMCFG_Pos",
            "GTZC_TZSC1_PRIVCFGR3_RAMCFG_Pos",
        ),
        "STM32U575 CMSIS",
    )
    require_fragments(
        HAL_HEADER,
        (
            "#define RAMCFG_ERASE_KEY1  (0xCAU)",
            "#define RAMCFG_ERASE_KEY2  (0x53U)",
            "#define RAMCFG_ECC_KEY1    (0xAEU)",
            "#define RAMCFG_ECC_KEY2    (0x75U)",
            "RAMCFG_IT_NMIERR",
            "HAL_RAMCFG_EnableWriteProtection",
            "HAL_RAMCFG_Erase",
        ),
        "STM32U5 HAL RAMCFG",
    )
    require_fragments(
        CLOCK_INTERFACES,
        (
            "interface ISTM32U5HClockConsumer",
            "void UpdateHClockFrequency(ulong frequency)",
            "interface ISTM32U5HClockProvider",
            "ulong GetHClockFrequency()",
            "RegisterHClockConsumer(ISTM32U5HClockConsumer consumer)",
        ),
        "typed HCLK contract",
    )

    source = MODEL.read_text(encoding="utf-8")
    required_source = (
        "class STM32U5_RAMCFG",
        "ISTM32U5HClockConsumer",
        "ISTM32U5HClockProvider",
        "machine.GetSystemBus(owner)",
        "bus.WriteBytes(memory.ZeroBuffer, memory.NonSecureBase",
        "new LimitTimer(machine.ClockSource",
        "memory.ScheduledEraseCycles = memory.Size / 4U",
        "private const int MemoryCount = 5",
        "private const uint EccKey1 = 0xAEU",
        "private const uint EccKey2 = 0x75U",
        "private const uint EraseKey1 = 0xCAU",
        "private const uint EraseKey2 = 0x53U",
        "SecurityIllegalAccess.Blink()",
        "RepeatedEccFlagSuppressCount++",
        "UnknownEccCodewordRejectCount++",
        "ParityFaultRejectCount++",
        "PvtTimingRejectCount++",
        "ConcurrentEraseRejectCount++",
        "IsPublicEraseDurationCycleAccurate() => true",
        "IsCycleAccurate() => false",
    )
    missing_source = [item for item in required_source if item not in source]
    assert not missing_source, f"RAMCFG source contract drift: {missing_source}"

    forbidden_patterns = (
        r"\bDateTime\b", r"\bStopwatch\b", r"\bThread\.Sleep\b",
        r"\bTask\.Delay\b", r"\bEnvironment\.TickCount\b",
        r"PatchFirmware", r"SetFirmwareState", r"firmwareAddress",
        r"cpu\.PC", r"SetRegisterUnsafe",
    )
    hits = [pattern for pattern in forbidden_patterns
            if re.search(pattern, source)]
    assert not hits, f"RAMCFG shortcut/host-time path found: {hits}"

    platform = PLATFORM.read_text(encoding="utf-8")
    assert platform.index("STMCAL_STM32U5ClockInterfaces.cs") < platform.index(
        "STMCAL_STM32U5RAMCFG.cs"
    )
    for fragment in (
        "address: 0x20000000; size: 0x30000",
        "address: 0x30000000; size: 0x30000",
        "address: 0x40036400; size: 0x00800",
        "address: 0x50036400; size: 0x00800",
        "clockProvider: hclkProvider",
        "sharedRamcfg: ramcfgS",
        "secureAlias: false",
        "privilegedAccess: false",
    ):
        assert fragment in platform, f"standalone wiring drift: {fragment}"
    provider = PROVIDER.read_text(encoding="utf-8")
    for fragment in (
        "ISTM32U5HClockProvider",
        "RegisterHClockConsumer",
        "consumer?.UpdateHClockFrequency(frequency)",
    ):
        assert fragment in provider, f"test HCLK provider drift: {fragment}"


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
    with tempfile.TemporaryDirectory(prefix="stmcal-ramcfg-test-") as directory:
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
            f"Renode RAMCFG regression failed (exit={result.returncode}):\n"
            f"{output[-16000:]}"
        )
    numbers = parse_numbers(output)
    booleans = parse_booleans(output)
    gpios = parse_gpios(output)
    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"RAMCFG numeric oracle mismatch\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\noutput tail:\n{output[-12000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"RAMCFG boolean oracle mismatch\nexpected={EXPECTED_BOOLEANS}\n"
            f"actual={booleans}\noutput tail:\n{output[-12000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"RAMCFG GPIO oracle mismatch\nexpected={EXPECTED_GPIOS}\n"
            f"actual={gpios}\noutput tail:\n{output[-12000:]}"
        )
    missing_text = [text for text in EXPECTED_TEXT if text not in output]
    if missing_text:
        raise AssertionError(f"RAMCFG fidelity text missing: {missing_text}")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    parser.add_argument("--repeat", type=int, default=3)
    args = parser.parse_args()
    if args.repeat < 3:
        raise AssertionError("strict RAMCFG regression requires at least 3 repeats")

    check_static_contracts()
    observations = [
        run_once(args.renode, args.show_output) for _ in range(args.repeat)
    ]
    if any(item != observations[0] for item in observations[1:]):
        raise AssertionError("RAMCFG virtual-time observations are nondeterministic")
    print(
        "PASS: STM32U575 RAMCFG exact register/ECC/key/IRQ behavior, "
        "real-SystemBus erase and virtual-HCLK timing reproduced "
        f"{args.repeat} times; non-public codeword/PVT/arbitration paths "
        "remain explicit refusals"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
