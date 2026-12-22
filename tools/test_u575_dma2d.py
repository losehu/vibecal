#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 DMA2D model.

The fixture contains no CPU and no firmware-state hooks.  Pixel, CLUT and
destination traffic crosses Renode's SystemBus, and progress is driven only by
virtual HCLK.  Three fresh Renode processes must produce the same literal
observation stream.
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
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_dma2d_test.resc"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_dma2d_test.repl"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5DMA2D.cs"
GTZC_MODEL = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5GTZCController.cs"
)
PROVIDER = ROOT / "simulator/renode/tests/STMCAL_STM32U5SYSCFGTestProvider.cs"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
MANIFEST = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")
LOG_RE = re.compile(
    r"\d{2}:\d{2}:\d{2}\.\d+ \[[A-Z]+\][^\r\n]*(?:\r?\n)?"
)


# Filled from the independent .resc observation stream.  Nothing here is
# calculated from model constants at runtime.
EXPECTED_NUMBERS: tuple[int, ...] = (
    0xC00, 0x4002B000, 0x5002B000, 0x76,
    0x60, 0x40000, 0x88, 0x40000, 0xB0, 0x40000,
    0x0, 0x1, 0x18, 0x28, 0x8, 0x18, 0x28, 0x20, 0x45, 0x45,
    0xB, 0x5, 0x6, 0x100, 0x1, 0xF4240,
    0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0,
    0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0, 0x0,
    0x0, 0x0, 0x80402010, 0x2, 0x1234, 0x80402010, 0x1,
    0xFFFF, 0xFFFF, 0x62000, 0x20, 0x0, 0x1, 0x2,
    0x0, 0x0, 0x0, 0x11223344, 0x55667788, 0x4,
    0x99AABBCC, 0xDDEEFF00, 0x6, 0x600, 0x4, 0x1, 0x8,
    0x4, 0x4, 0x8, 0x0, 0x2, 0x0,
    0x33441122, 0x5566,
    0xFF563412, 0xFFFF0000, 0xFFFF0000, 0xFF00FF00,
    0xC0112233,
    0x80402010, 0xAA402010, 0x77402010,
    0xFF102030, 0x80402010, 0x40112233, 0x11112233, 0xFF112233,
    0x0, 0x8, 0x100, 0x18, 0x80112233, 0xFF445566,
    0x1, 0x2, 0x2, 0xFF302010, 0xFF605040,
    0x0, 0x20, 0x0, 0x1, 0x1,
    0x0, 0x80112233, 0x100, 0x0, 0x1,
    0xFF80007F, 0xFF80007F, 0xFF80007F,
    0xF800F800, 0xF800, 0xF800, 0x4,
    0x33, 0x22, 0x11, 0xFC00, 0xF0F0, 0x7F332211,
    0xF800, 0x7E0,
    0x3, 0x0, 0xAABBCCDD, 0x20001500, 0x20,
    0x0, 0x20, 0x1, 0x5, 0x1,
    0x7A120, 0x0, 0xCAFEBABE,
    0x5, 0x0, 0xBADF00D, 0x5, 0x2,
    0x0, 0x0, 0x12345678, 0x1, 0x0, 0x0, 0x0, 0x0,
    0x20, 0x20, 0x11223344, 0x20, 0x0, 0x20, 0x11223344,
    0x2, 0x2, 0x45,
)
EXPECTED_BOOLEANS: tuple[bool, ...] = (
    False, True, True, True, True, True, True, True, True, True,
    False, True, False, True, False, True, False, True, False,
    True, True, False, True, True, False, True, False, False,
    True, True, False, False,
)
EXPECTED_GPIOS: tuple[str, ...] = (
    "set", "unset", "unset", "set", "set", "set", "unset",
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
    output = ANSI_RE.sub("", output).replace("\r", "")
    # Renode INFO output can be emitted in the middle of a monitor result when
    # asynchronous logging is enabled.  Removing the complete timestamped
    # record rejoins the untouched result fragments (e.g. 0x0BAD + F00D).
    return LOG_RE.sub("", output)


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
        "class STM32U5_DMA2D",
        "ISTM32U5HClockConsumer",
        "machine.GetSystemBus(owner)",
        "bus.ReadByte(address, owner)",
        "bus.WriteByte(address, value, owner)",
        "bus.WhatIsAt(address, owner)",
        "WorkMode.OneShot",
        "ModeMemoryToMemory = 0",
        "ModePfc = 1",
        "ModeBlend = 2",
        "ModeRegisterToMemory = 3",
        "ModeFixedForeground = 4",
        "ModeFixedBackground = 5",
        "FormatArgb8888 = 0",
        "FormatRgb888 = 1",
        "FormatRgb565 = 2",
        "FormatArgb1555 = 3",
        "FormatArgb4444 = 4",
        "FormatL8 = 5",
        "FormatAl44 = 6",
        "FormatAl88 = 7",
        "FormatL4 = 8",
        "FormatA8 = 9",
        "FormatA4 = 10",
        "PixelByteOffset(currentPixel, format)",
        "interruptStatus &= ~(value & accessMask",
        "TransferComplete.Blink()",
        "ClutTransferComplete.Blink()",
        "TransferWatermark.Blink()",
        "AhbDeadTimeMask",
        "TimingApproximationCount++",
        "BusArbitrationApproximationCount++",
        "ProductionTriggersAvailable => false",
        "TimingIsPartial => true",
        "IsCycleAccurate => false",
        "ClutResetValueSpecified => false",
        "CortexM.ContextState",
        "accessController.CanAccessPeripheral(",
        "violationController.ReportIllegalAccess(",
        "GtzcDma2dEventInput = 2 * 32 + 5",
        "ModelsRegisterFirewall => true",
        "ModelsMasterSecurityAttributes => false",
    )
    missing = [item for item in required_model if item not in source]
    if missing:
        raise AssertionError(f"DMA2D model contract drift: {missing}")

    forbidden = (
        r"\bDateTime\b",
        r"\bStopwatch\b",
        r"\bThread\.Sleep\b",
        r"\bTask\.Delay\b",
        r"firmwareState",
        r"PatchFirmware",
        r"InjectFirmware",
        r"framebufferShadow",
        r"Dictionary<.*(?:pixel|memory)",
    )
    hits = [pattern for pattern in forbidden if re.search(pattern, source, re.I)]
    if hits:
        raise AssertionError(f"DMA2D shortcut/host-time hook found: {hits}")

    interfaces = CLOCK_INTERFACES.read_text(encoding="utf-8")
    for fragment in (
        "interface ISTM32U5HClockConsumer",
        "void UpdateHClockFrequency(ulong frequency)",
        "interface ISTM32U5HClockProvider",
    ):
        if fragment not in interfaces:
            raise AssertionError(f"typed HCLK interface drift: {fragment}")

    provider = PROVIDER.read_text(encoding="utf-8")
    for fragment in (
        "class STM32U5_HClockTestProvider",
        "ISTM32U5HClockProvider",
        "consumer.UpdateHClockFrequency(frequency)",
    ):
        if fragment not in provider:
            raise AssertionError(f"test HCLK provider drift: {fragment}")

    header = DEVICE_HEADER.read_text(encoding="utf-8")
    required_header = (
        "DMA2D_IRQn                = 118",
        "DMA2D_BASE_NS            (AHB1PERIPH_BASE_NS + 0x0B000UL)",
        "DMA2D_BASE_S            (AHB1PERIPH_BASE_S + 0x0B000UL)",
        "RCC_AHB1RSTR_DMA2DRST_Pos           (18UL)",
        "RCC_AHB1ENR_DMA2DEN_Pos             (18UL)",
        "RCC_AHB1SMENR_DMA2DSMEN_Pos         (18UL)",
        "DMA2D_CR_MODE_Msk",
        "DMA2D_ISR_CEIF_Msk",
        "DMA2D_FGPFCCR_ALPHA_Msk",
        "DMA2D_OPFCCR_SB_Msk",
        "DMA2D_NLR_PL_Msk",
        "DMA2D_AMTCR_DT_Msk",
        "GTZC_TZSC1_SECCFGR3_DMA2D_Pos",
        "GTZC_TZSC1_PRIVCFGR3_DMA2D_Pos",
        "GTZC_TZIC1_IER3_DMA2D_Pos",
        "GTZC_TZIC1_SR3_DMA2D_Pos",
        "GTZC_TZIC1_FCR3_DMA2D_Pos",
    )
    missing_header = [item for item in required_header if item not in header]
    if missing_header:
        raise AssertionError(f"STM32U575 CMSIS contract drift: {missing_header}")

    type_end = header.find("} DMA2D_TypeDef;")
    type_start = header.rfind("typedef struct", 0, type_end)
    if type_end < 0 or type_start < 0:
        raise AssertionError("STM32U575 DMA2D_TypeDef disappeared")
    type_body = header[type_start:type_end]
    exact_fields = (
        "CR", "ISR", "IFCR", "FGMAR", "FGOR", "BGMAR", "BGOR",
        "FGPFCCR", "FGCOLR", "BGPFCCR", "BGCOLR", "FGCMAR",
        "BGCMAR", "OPFCCR", "OCOLR", "OMAR", "OOR", "NLR", "LWR",
        "AMTCR", "RESERVED", "FGCLUT", "BGCLUT",
    )
    actual_fields = tuple(
        re.findall(
            r"(?:uint32_t\s+)([A-Z][A-Z0-9_]*)\s*(?:\[\d+\])?;",
            type_body,
        )
    )
    if actual_fields != exact_fields:
        raise AssertionError(
            f"U575 DMA2D_TypeDef changed: {actual_fields} != {exact_fields}"
        )

    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in manifest}
    for name, base in (("DMA2D", 0x4002B000), ("SEC_DMA2D", 0x5002B000)):
        item = by_name[name]
        if item["base"] != base or item["size"] != 0xC00:
            raise AssertionError(f"{name} exact-part SVD window drift: {item}")
        if item["interrupts"] != [
            {"name": "DMA2D", "value": 118, "description": "DMA2D global interrupt"}
        ]:
            raise AssertionError(f"{name} IRQ contract drift")

    platform = PLATFORM.read_text(encoding="utf-8")
    if platform.index("STMCAL_STM32U5ClockInterfaces.cs") > platform.index(
        "STMCAL_STM32U5DMA2D.cs"
    ):
        raise AssertionError("typed clock interface must compile before DMA2D")
    if platform.index("STMCAL_STM32U5GTZCController.cs") > platform.index(
        "STMCAL_STM32U5DMA2D.cs"
    ):
        raise AssertionError("GTZC controller must compile before DMA2D")
    for fragment in (
        "0x5002B000", "0x4002B000", "sharedDma2d: dma2dS",
        "clockProvider: hclkProvider", "Memory.MappedMemory",
        "accessController: tzscS", "violationController: gtzcIrq",
        "privilegedAccess: false", "0x50032800", "0x50032400",
    ):
        if fragment not in platform:
            raise AssertionError(f"standalone platform drift: {fragment}")

    script = SCRIPT.read_text(encoding="utf-8")
    for fragment in (
        "0x00000001", "0x00010001", "0x00020001", "0x00030001",
        "0x00040001", "0x00050001", "0x0000000A", "0x00000301",
        "SetClockEnabled false", "SetReset true", "SetHClockFrequency 500000",
        "0x50032418", "0x50032428", "0x50032808", "0x50032818",
        "0x50032828", "dma2dUnprivileged ReadDoubleWord 0xC",
    ):
        if fragment not in script:
            raise AssertionError(f"DMA2D dynamic coverage drift: {fragment}")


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
        timeout=60,
    )
    output = result.stdout + result.stderr
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(item in output for item in fatal_markers):
        raise AssertionError(
            f"Renode DMA2D regression failed (exit={result.returncode}):\n"
            f"{output[-24000:]}"
        )
    return output


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    parser.add_argument("--dump-observations", action="store_true")
    args = parser.parse_args()

    for path in (
        SCRIPT, PLATFORM, MODEL, GTZC_MODEL, PROVIDER, CLOCK_INTERFACES, MANIFEST,
        DEVICE_HEADER,
    ):
        if not path.is_file():
            parser.error(f"missing DMA2D regression input: {path}")
    check_static_contracts()

    observations: list[
        tuple[tuple[int, ...], tuple[bool, ...], tuple[str, ...]]
    ] = []
    outputs: list[str] = []
    with tempfile.TemporaryDirectory(prefix="stmcal-dma2d-test-") as directory:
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
            "DMA2D virtual-time observations were not stable across three runs:\n"
            f"run1={observations[0]}\nrun2={observations[1]}\n"
            f"run3={observations[2]}"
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
            f"DMA2D numeric oracle mismatch:\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\n{outputs[0][-22000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"DMA2D Boolean oracle mismatch: expected={EXPECTED_BOOLEANS}, "
            f"actual={booleans}\n{outputs[0][-16000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"DMA2D GPIO oracle mismatch: expected={EXPECTED_GPIOS}, "
            f"actual={gpios}\n{outputs[0][-16000:]}"
        )

    output = clean_output(outputs[0])
    required_boundaries = (
        "silicon burst packing, FIFO/PFC pipeline, target wait states and matrix arbitration are unpublished",
        "Renode SystemBus does not attach an Arm security attribute",
        "GPDMA trigger interconnects are documented as U59x/5Ax-only",
    )
    missing_boundaries = [item for item in required_boundaries if item not in output]
    if missing_boundaries:
        raise AssertionError(
            f"DMA2D fidelity/ownership boundary disappeared: {missing_boundaries}"
        )

    print(
        "STM32U575 DMA2D standalone regression passed: exact register/alias "
        "behavior, all 6 modes, 11 input and 5 output formats, CLUT, real "
        "SystemBus traffic, IRQ/W1C, offsets, suspend/abort, RCC inputs and "
        "documented HCLK lower bounds were stable across 3 independent runs."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
