#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 SYSCFG model.

There is no CPU and no firmware-state hook in the fixture.  Every register
transition crosses a Renode SystemBus frontend, inputs are hardware GPIOs, and
compensation readiness advances solely on Renode virtual HCLK edges.  The same
literal observation oracle is required on three independent Renode processes.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_syscfg_test.resc"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_syscfg_test.repl"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5SYSCFG.cs"
PROVIDER = ROOT / "simulator/renode/tests/STMCAL_STM32U5SYSCFGTestProvider.cs"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
MANIFEST = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


# Filled from the independent .resc observation stream, never computed from
# model constants.  Values remain in command order to catch swapped registers,
# aliases, events or timing boundaries.
EXPECTED_NUMBERS: tuple[int, ...] = (
    0x400, 0x46000400, 0x56000400, 0x5F,
    0x80, 0x2, 0xA8, 0x2, 0xD0, 0x2,
    0x0, 0x6, 0x7, 0x8, 0x9, 0x10, 0x14, 0x15, 0x16, 0x17,
    0x18, 0x19, 0x1A, 0x0C000000, 0x46022000, 0x56022000,
    0x1,
    0x0, 0x0, 0x1F, 0x0, 0x0, 0x0, 0x0, 0xA, 0x0, 0x7878,
    0x0, 0x0, 0x0, 0x0, 0x0,
    0xB, 0x0, 0x0, 0x0, 0x7878, 0x4,
    0x8, 0xB, 0x1,
    0xE0000, 0x10300, 0x6, 0x10300,
    0x3, 0x0, 0xF,
    0x0, 0x3, 0x3,
    0x5, 0x5, 0x305, 0x7878, 0x7878, 0x2, 0x2, 0x2,
    0x7A120, 0x5, 0x305,
    0x1, 0x1, 0x0, 0x101, 0x1,
    0x10001, 0x1, 0x1, 0x1234, 0x1, 0x0, 0x0,
    0x0, 0x0, 0x1F, 0xF0300, 0x0, 0x2, 0x2,
)
EXPECTED_BOOLEANS: tuple[bool, ...] = (
    False, False, False, False, True, False, True, False,
)
EXPECTED_GPIOS: tuple[str, ...] = (
    "set", "unset", "set", "set", "set", "set", "set", "set",
    "set", "set", "set", "set", "set", "unset", "set", "unset",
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


def clean_output(output: str) -> str:
    return ANSI_RE.sub("", output).replace("\r", "")


def parse_numbers(output: str) -> tuple[int, ...]:
    return tuple(
        int(match.group(1), 16 if match.group(1).lower().startswith("0x") else 10)
        for match in re.finditer(
            r"(?m)^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$",
            clean_output(output),
        )
    )


def parse_booleans(output: str) -> tuple[bool, ...]:
    return tuple(
        value == "True"
        for value in re.findall(
            r"(?m)^\s*(True|False)\s*$", clean_output(output)
        )
    )


def parse_gpios(output: str) -> tuple[str, ...]:
    return tuple(
        re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean_output(output))
    )


def check_static_contracts() -> None:
    source = MODEL.read_text(encoding="utf-8")
    required_model = (
        "class STM32U5_SYSCFG",
        "ISTM32U5HClockConsumer",
        "ISTM32U5HClockProvider",
        "RegisterHClockConsumer(this)",
        "private const uint SecureConfigurationReset = 0x00000000U",
        "private const uint Configuration1Reset = 0x00000000U",
        "private const uint FpuInterruptMaskReset = 0x0000001FU",
        "private const uint CompensationControlReset = 0x0000000AU",
        "private const uint CompensationCodeReset = 0x00007878U",
        "private const uint SecureConfigurationMask = 0x0000000BU",
        "private const uint Configuration1Mask = 0x000F0300U",
        "private const uint MemoryEraseStatusMask = 0x00010001U",
        "nonSecureCpuLock |= value & NonSecureCpuLockMask",
        "secureCpuLock |= value & SecureCpuLockMask",
        "configuration2 |= value & Configuration2Mask",
        "SecurityIllegalAccess.Blink()",
        "WorkMode.OneShot",
        "CompensationReadyHclkCycles",
        "HasMemrmpRegister => false",
        "HasExticrRegisters => false",
        "HasOtgHsPhyRegisters => false",
        "IsCycleAccurate => false",
    )
    missing = [item for item in required_model if item not in source]
    if missing:
        raise AssertionError(f"SYSCFG model contract drift: {missing}")

    forbidden = (
        r"\bDateTime\b",
        r"\bStopwatch\b",
        r"\bThread\.Sleep\b",
        r"\bTask\.Delay\b",
        r"firmwareState",
        r"PatchFirmware",
        r"InjectFirmware",
        r"MappedMemory.*SYSCFG",
    )
    hits = [pattern for pattern in forbidden if re.search(pattern, source)]
    if hits:
        raise AssertionError(f"SYSCFG shortcut/host-time hook found: {hits}")

    interfaces = CLOCK_INTERFACES.read_text(encoding="utf-8")
    for fragment in (
        "interface ISTM32U5HClockConsumer",
        "void UpdateHClockFrequency(ulong frequency)",
        "interface ISTM32U5HClockProvider",
        "ulong GetHClockFrequency()",
        "RegisterHClockConsumer(ISTM32U5HClockConsumer consumer)",
    ):
        if fragment not in interfaces:
            raise AssertionError(f"typed HCLK interface drift: {fragment}")

    provider = PROVIDER.read_text(encoding="utf-8")
    for fragment in (
        "class STM32U5_HClockTestProvider",
        "ISTM32U5HClockProvider",
        "consumer.UpdateHClockFrequency(frequency)",
        "RegistrationCount",
    ):
        if fragment not in provider:
            raise AssertionError(f"test HCLK provider drift: {fragment}")

    header = DEVICE_HEADER.read_text(encoding="utf-8")
    required_header = (
        "FPU_IRQn                  = 95",
        "SYSCFG_BASE_NS           (APB3PERIPH_BASE_NS + 0x0400UL)",
        "#define SYSCFG_BASE_S           (APB3PERIPH_BASE_S + 0x0400UL)",
        "RCC_APB3RSTR_SYSCFGRST_Pos          (1UL)",
        "RCC_APB3ENR_SYSCFGEN_Pos            (1UL)",
        "RCC_APB3SMENR_SYSCFGSMEN_Pos        (1UL)",
        "SYSCFG_SECCFGR_FPUSEC_Pos           (3UL)",
        "SYSCFG_CFGR1_PB6_FMP_Pos            (16UL)",
        "SYSCFG_FPUIMR_FPU_IE_Msk            (0x3FUL",
        "SYSCFG_CNSLCKR_LOCKNSMPU_Pos        (1UL)",
        "SYSCFG_CSLCKR_LOCKSAU_Pos           (2UL)",
        "SYSCFG_CFGR2_ECCL_Pos               (3UL)",
        "SYSCFG_MESR_IPMEE_Pos               (16UL)",
        "SYSCFG_CCCSR_RDY2_Pos               (9UL)",
        "SYSCFG_RSSCMDR_RSSCMD_Msk           (0xFFFFUL",
    )
    missing_header = [x for x in required_header if x not in header]
    if missing_header:
        raise AssertionError(f"STM32U575 CMSIS contract drift: {missing_header}")

    type_end = header.find("} SYSCFG_TypeDef;")
    type_start = header.rfind("typedef struct", 0, type_end)
    if type_end < 0 or type_start < 0:
        raise AssertionError("STM32U575 SYSCFG_TypeDef disappeared")
    type_body = header[type_start:type_end]
    exact_fields = (
        "SECCFGR", "CFGR1", "FPUIMR", "CNSLCKR", "CSLCKR", "CFGR2",
        "MESR", "CCCSR", "CCVR", "CCCR", "RESERVED1", "RSSCMDR",
    )
    actual_fields = tuple(
        re.findall(r"(?:uint32_t\s+)([A-Z][A-Z0-9_]*)\s*(?:\[\d+\])?;", type_body)
    )
    if actual_fields != exact_fields:
        raise AssertionError(
            f"U575 SYSCFG_TypeDef changed: {actual_fields} != {exact_fields}"
        )
    for forbidden_field in ("MEMRMP", "EXTICR", "OTGHSPHY"):
        if forbidden_field in type_body:
            raise AssertionError(
                f"non-U575 SYSCFG field leaked into exact header: {forbidden_field}"
            )

    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in manifest}
    if by_name["SYSCFG"]["base"] != 0x46000400:
        raise AssertionError("nonsecure SYSCFG SVD base drift")
    if by_name["SEC_SYSCFG"]["base"] != 0x56000400:
        raise AssertionError("secure SYSCFG SVD base drift")
    if by_name["SYSCFG"]["size"] != 0x400:
        raise AssertionError("SYSCFG SVD window size drift")

    platform = PLATFORM.read_text(encoding="utf-8")
    if platform.index("STMCAL_STM32U5ClockInterfaces.cs") > platform.index(
        "STMCAL_STM32U5SYSCFG.cs"
    ):
        raise AssertionError("typed clock interface must compile before SYSCFG")
    for fragment in (
        "0x56000400", "0x46000400", "sharedSyscfg: syscfgS",
        "clockProvider: hclkProvider", "compensationReadyHclkCycles: 4",
    ):
        if fragment not in platform:
            raise AssertionError(f"standalone platform drift: {fragment}")


def run_once(renode: str, config: Path, environment: dict[str, str]) -> str:
    result = subprocess.run(
        [
            renode,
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
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(x in output for x in fatal_markers):
        raise AssertionError(
            f"Renode SYSCFG regression failed (exit={result.returncode}):\n"
            f"{output[-20000:]}"
        )
    return output


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    parser.add_argument("--dump-observations", action="store_true")
    args = parser.parse_args()

    for path in (
        SCRIPT, PLATFORM, MODEL, PROVIDER, CLOCK_INTERFACES, MANIFEST,
        DEVICE_HEADER,
    ):
        if not path.is_file():
            parser.error(f"missing SYSCFG regression input: {path}")
    check_static_contracts()

    observations: list[
        tuple[tuple[int, ...], tuple[bool, ...], tuple[str, ...]]
    ] = []
    outputs: list[str] = []
    with tempfile.TemporaryDirectory(prefix="stmcal-syscfg-test-") as directory:
        temporary = Path(directory)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            temporary / "bundle"
        )
        for _ in range(3):
            output = run_once(args.renode, config, environment)
            outputs.append(output)
            observations.append(
                (parse_numbers(output), parse_booleans(output), parse_gpios(output))
            )

    if args.show_output:
        print(outputs[0])
    if observations[1] != observations[0] or observations[2] != observations[0]:
        raise AssertionError(
            "SYSCFG virtual-time observations were not stable across three runs"
        )
    numbers, booleans, gpios = observations[0]
    if args.dump_observations:
        print("EXPECTED_NUMBERS = (")
        for index, value in enumerate(numbers):
            print(f"    0x{value:X},  # {index}")
        print(")")
        print(f"EXPECTED_BOOLEANS = {booleans!r}")
        print(f"EXPECTED_GPIOS = {gpios!r}")
        return 0

    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"SYSCFG numeric oracle mismatch:\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\n{outputs[0][-18000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"SYSCFG Boolean oracle mismatch: expected={EXPECTED_BOOLEANS}, "
            f"actual={booleans}\n{outputs[0][-12000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"SYSCFG GPIO oracle mismatch: expected={EXPECTED_GPIOS}, "
            f"actual={gpios}\n{outputs[0][-12000:]}"
        )

    output = outputs[0]
    required_boundaries = (
        "Cortex-M33 starts at that address and STM32U575 SYSCFG has no MEMRMP",
        "EXTI_EXTICR1..4 at EXTI + 0x60..0x6C; not SYSCFG",
        "public RM0456 does not specify analog PVT convergence cycles",
        "silicon PVT trim generation and pad analog behavior require unpublished AMS/PVT data",
        "RSS command execution, CPU PPB write suppression, timer-break fanout",
    )
    missing_boundaries = [x for x in required_boundaries if x not in output]
    if missing_boundaries:
        raise AssertionError(
            f"SYSCFG fidelity/ownership boundary disappeared: {missing_boundaries}"
        )

    print(
        "STM32U575 SYSCFG standalone regression passed: exact-part register "
        "view, S/NS aliases, field security, privilege, set-only locks, FPU "
        "IRQ95, Class-B signals, virtual-HCLK compensation and held reset "
        "were stable across 3 independent runs."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
