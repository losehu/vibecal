#!/usr/bin/env python3
"""Strict standalone regression for the STM32U575 CORDIC model.

The fixture has no CPU and no firmware hooks.  Arguments reach the model only
through CORDIC_WDATA, completion advances only with Renode virtual HCLK, and
the mathematical checks are independent of the C# integer implementation.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_cordic_test.resc"
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_cordic_test.repl"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5CORDIC.cs"
SVD_MODEL = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
DMA_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
HAL_HEADER = ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_cordic.h"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


EXPECTED_NUMBERS = [
    0x400, 0xF4240, 0x50, 0x0, 0x2, 0x2, 0x7B, 0x65,
    0x66, 0x1, 0x5, 0x1F0050, 0x1F0050, 0x801F0050,
    0x2D413900, 0x801F0050, 0x2D412F00, 0x1F0050,
    0x1, 0x2, 0x7FFFF700, 0x5A7E8C00, 0x2D412D41,
    0x600060, 0x1FFFFE00, 0x5A827200, 0x5A827200,
    0x1FFFFE00, 0x0B46FD00, 0x482AFB00, 0x21599400,
    0x21599400, 0x482AFB00, 0x1058A500, 0x0B171900,
    0x3, 0x3FFFFA00, 0x1, 0x625FFB00, 0x6, 0x5A826E00,
    0x0, 0x30, 0x80000030, 0x7FFFF700, 0x1, 0x0, 0x50,
    0x1, 0x0, 0x0, 0x2, 0x1, 0x2, 0x1, 0x1, 0x0, 0x0,
    0x1, 0x1,
]
EXPECTED_GPIOS = [
    "unset", "unset", "unset", "set", "set", "set", "unset",
    "unset", "set", "set", "set", "set", "unset", "unset",
    "unset", "unset", "unset",
]
EXPECTED_BOOLEANS = [
    True, True, True, True, True, True, True, False,
    True, True, True, False,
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
                "max-tb-size = 134217728",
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


def require_text(path: Path, fragments: tuple[str, ...], label: str) -> None:
    text = path.read_text(encoding="utf-8")
    missing = [fragment for fragment in fragments if fragment not in text]
    if missing:
        raise AssertionError(f"{label} evidence missing: {missing}")


def check_static_evidence() -> None:
    source = MODEL.read_text(encoding="utf-8")
    required_source = (
        "IDoubleWordPeripheral",
        "ISTM32U5HClockConsumer",
        "ControlStatusResetValue = 0x00000050U",
        "ControlStatusWritableMask = 0x007F07FFU",
        "WorkingFractionBits = 72",
        "CoreFractionBits = 23",
        "EngineIterations = 24",
        "IterationsPerCycle = 4",
        "CircularRotate",
        "CircularVector",
        "HyperbolicRotate",
        "HyperbolicVectorAngle",
        "HyperbolicSquareRoot",
        "AtanSeries",
        "AtanhSeries",
        "IntegerSquareRoot",
        "BigInteger",
        "pendingOperation",
        "DMAReadRequest",
        "DMAWriteRequest",
        "IsDocumentedProcessingCycleAccurate() => true",
        "IsCycleAccurate() => false",
    )
    missing = [item for item in required_source if item not in source]
    if missing:
        raise AssertionError(
            "CORDIC implementation/fidelity evidence disappeared: "
            + ", ".join(missing)
        )

    forbidden = (
        r"\bMath\.(?:Sin|Cos|Tan|Atan|Atan2|Sinh|Cosh|Sqrt|Log|Pow)\b",
        r"\b(?:double|float)\s+[A-Za-z_]",
        r"Dictionary\s*<[^>]*uint",
    )
    hits = [pattern for pattern in forbidden if re.search(pattern, source)]
    if hits:
        raise AssertionError(
            "CORDIC result path contains forbidden floating/table shortcut: "
            + ", ".join(hits)
        )

    require_text(
        PLATFORM,
        (
            "0x40021000",
            "0x50021000",
            "hclkFrequency: 1000000",
            "STMCAL_STM32U5ClockInterfaces.cs",
        ),
        "standalone platform",
    )
    inventory = json.loads(SVD_MODEL.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    expected_registers = [
        {"name": "CSR", "offset": 0, "size": 32, "reset": 0x50,
         "access": "", "reset_mask": 0xFFFFFFFF},
        {"name": "WDATA", "offset": 4, "size": 32, "reset": 0,
         "access": "write-only", "reset_mask": 0xFFFFFFFF},
        {"name": "RDATA", "offset": 8, "size": 32, "reset": 0,
         "access": "read-only", "reset_mask": 0xFFFFFFFF},
    ]
    for name, base in (("CORDIC", 0x40021000), ("SEC_CORDIC", 0x50021000)):
        item = by_name[name]
        assert item["base"] == base and item["size"] == 0x400
        assert item["registers"] == expected_registers
        assert item["interrupts"] == [
            {"name": "Cordic", "value": 123,
             "description": "Cordic interrupt"}
        ]
        assert item["hand_written"] is True
    require_text(
        DEVICE_HEADER,
        (
            "CORDIC_IRQn               = 123",
            "#define CORDIC_BASE_NS           (AHB1PERIPH_BASE_NS + 0x01000UL)",
            "#define CORDIC_BASE_S           (AHB1PERIPH_BASE_S + 0x01000UL)",
            "RCC_AHB1RSTR_CORDICRST_Pos          (1UL)",
            "RCC_AHB1ENR_CORDICEN_Pos            (1UL)",
            "CORDIC_CSR_RRDY_Pos                 (31UL)",
            "CORDIC_CSR_ARGSIZE_Pos              (22UL)",
            "CORDIC_CSR_RESSIZE_Pos              (21UL)",
            "CORDIC_CSR_NARGS_Pos                (20UL)",
            "CORDIC_CSR_NRES_Pos                 (19UL)",
            "CORDIC_CSR_DMAWEN_Pos               (18UL)",
            "CORDIC_CSR_DMAREN_Pos               (17UL)",
            "CORDIC_CSR_IEN_Pos                  (16UL)",
        ),
        "STM32U575 CMSIS",
    )
    require_text(
        DMA_HEADER,
        (
            "GPDMA1_REQUEST_CORDIC_READ   101U",
            "GPDMA1_REQUEST_CORDIC_WRITE  102U",
        ),
        "STM32U575 GPDMA selector",
    )
    require_text(
        HAL_HEADER,
        (
            "CORDIC_FUNCTION_COSINE",
            "CORDIC_FUNCTION_SQUAREROOT",
            "CORDIC_PRECISION_15CYCLES",
            "CORDIC_NBWRITE_2",
            "CORDIC_NBREAD_2",
            "CORDIC_INSIZE_16BITS",
            "CORDIC_OUTSIZE_16BITS",
        ),
        "STM32U5 HAL CORDIC encoding",
    )


def signed_q31(raw: int) -> float:
    raw &= 0xFFFFFFFF
    if raw & 0x80000000:
        raw -= 1 << 32
    return raw / float(1 << 31)


def signed_q15(raw: int) -> float:
    raw &= 0xFFFF
    if raw & 0x8000:
        raw -= 1 << 16
    return raw / float(1 << 15)


def assert_close(label: str, actual: float, expected: float,
                 tolerance: float) -> None:
    if not math.isfinite(actual) or abs(actual - expected) > tolerance:
        raise AssertionError(
            f"{label}: actual={actual:.12g}, expected={expected:.12g}, "
            f"tolerance={tolerance:.12g}"
        )


def assert_phase_close(label: str, actual: float, expected: float,
                       tolerance: float) -> None:
    error = min(
        abs(actual - expected),
        abs(actual - expected - 2.0),
        abs(actual - expected + 2.0),
    )
    if not math.isfinite(actual) or error > tolerance:
        raise AssertionError(
            f"{label}: actual={actual:.12g}, expected={expected:.12g}, "
            f"circular tolerance={tolerance:.12g}"
        )


def check_independent_math(numbers: list[int]) -> None:
    """Check fixed-point outputs against host math, not model constants."""

    # Numeric indices are asserted by the full positional oracle below.  These
    # additional checks ensure that an internally consistent but wrong integer
    # implementation cannot bless its own outputs.
    root_half = math.sqrt(0.5)
    samples = (
        ("COS(pi/4)*0.5", 14, root_half / 2.0, 5e-6),
        ("secondary SIN(pi/4)*0.5", 16, root_half / 2.0, 5e-6),
        ("queued COS(0)", 20, 1.0, 1e-3),
        ("queued COS(pi/4), 3 cycles", 21, root_half, 1e-3),
        ("PHASE(0.5,0.5)", 24, 0.25, 5e-6),
        ("PHASE secondary modulus", 25, root_half, 5e-6),
        ("MODULUS primary", 26, root_half, 5e-6),
        ("MODULUS secondary phase", 27, 0.25, 5e-6),
        ("ATAN(2)/(pi*4)", 28, math.atan(2.0) / (math.pi * 4.0), 6e-6),
        ("HCOS(0.5)/2", 29, math.cosh(0.5) / 2.0, 8e-6),
        ("HCOS secondary HSIN", 30, math.sinh(0.5) / 2.0, 8e-6),
        ("HSIN(0.5)/2", 31, math.sinh(0.5) / 2.0, 8e-6),
        ("HSIN secondary HCOS", 32, math.cosh(0.5) / 2.0, 8e-6),
        ("HATAN(0.25)/2", 33, math.atanh(0.25) / 2.0, 8e-6),
        ("LN(2)/8", 34, math.log(2.0) / 8.0, 8e-6),
        ("SQRT(1)/2", 36, 0.5, 6e-6),
        ("SIN(pi/4), 1 cycle", 38, root_half, 0.13),
        ("SIN(pi/4), 6 cycles", 40, root_half, 6e-6),
        ("clock-paused COS(0)", 44, 1.0, 1e-3),
    )
    for label, index, expected, tolerance in samples:
        assert_close(label, signed_q31(numbers[index]), expected, tolerance)

    packed = numbers[22]
    assert_close(
        "packed q1.15 COS(pi/4)*0.5",
        signed_q15(packed), root_half / 2.0, 1e-4,
    )
    assert_close(
        "packed q1.15 secondary SIN(pi/4)*0.5",
        signed_q15(packed >> 16), root_half / 2.0, 1e-4,
    )
    coarse_error = abs(signed_q31(numbers[38]) - root_half)
    precise_error = abs(signed_q31(numbers[40]) - root_half)
    if not precise_error < coarse_error / 100:
        raise AssertionError(
            "PRECISION=6 did not materially improve over PRECISION=1: "
            f"coarse={coarse_error}, precise={precise_error}"
        )


def build_matrix_script(path: Path) -> None:
    commands = [
        ":name: STM32U575 CORDIC precision/scale matrix",
        'mach create "stm32u575-cordic-matrix"',
        f"machine LoadPlatformDescription @{PLATFORM}",
    ]

    # Every legal PRECISION encoding: inspect one nanosecond before and on the
    # documented cycle boundary, then read the sine result.
    for precision in range(1, 16):
        control = (precision << 4) | 1
        before = (precision * 1000 - 1) / 1_000_000_000
        commands.extend(
            (
                "cordic Reset",
                f"sysbus WriteDoubleWord 0x40021000 0x{control:08X}",
                "sysbus WriteDoubleWord 0x50021004 0x20000000",
                "cordic GetScheduledHClockCycles",
                f'emulation RunFor "{before:.9f}"',
                "sysbus ReadDoubleWord 0x50021000",
                # Renode represents seconds rationally but decimal command
                # parsing can land one host tick below the exact edge.  A
                # two-nanosecond final window brackets the one-microsecond
                # HCLK edge while the preceding read proves no early RRDY.
                'emulation RunFor "0.000000002"',
                "sysbus ReadDoubleWord 0x40021000",
                "sysbus ReadDoubleWord 0x50021008",
            )
        )

    # Every valid arctangent scale.  x is always 0.5; ARG1 and RES1 are both
    # divided by 2^n according to RM0456.
    for scale in range(8):
        control = (scale << 8) | (6 << 4) | 4
        argument = 0x40000000 >> scale
        commands.extend(
            (
                "cordic Reset",
                f"sysbus WriteDoubleWord 0x50021000 0x{control:08X}",
                f"sysbus WriteDoubleWord 0x40021004 0x{argument:08X}",
                'emulation RunFor "0.000006"',
                "sysbus ReadDoubleWord 0x50021008",
            )
        )

    # Every valid natural-log scale with one point from its documented range.
    for scale, argument in (
        (1, 0x20000000),  # x=0.5
        (2, 0x40000000),  # x=2
        (3, 0x40000000),  # x=4
        (4, 0x40000000),  # x=8
    ):
        control = (scale << 8) | (6 << 4) | 8
        commands.extend(
            (
                "cordic Reset",
                f"sysbus WriteDoubleWord 0x40021000 0x{control:08X}",
                f"sysbus WriteDoubleWord 0x50021004 0x{argument:08X}",
                'emulation RunFor "0.000006"',
                "sysbus ReadDoubleWord 0x40021008",
            )
        )

    # Every valid square-root scale; ARG1=0.5 represents x=0.5, 1 and 2.
    for scale in range(3):
        control = (scale << 8) | (3 << 4) | 9
        commands.extend(
            (
                "cordic Reset",
                f"sysbus WriteDoubleWord 0x50021000 0x{control:08X}",
                "sysbus WriteDoubleWord 0x40021004 0x40000000",
                'emulation RunFor "0.000003"',
                "sysbus ReadDoubleWord 0x50021008",
            )
        )

    # ARG2 is retained while FUNC is unchanged and reset to +1 when FUNC
    # changes.  First program modulus=0.25, reuse it, then switch away/back.
    commands.extend(
        (
            "cordic Reset",
            "sysbus WriteDoubleWord 0x40021000 0x00100060",
            "sysbus WriteDoubleWord 0x50021004 0x00000000",
            "sysbus WriteDoubleWord 0x40021004 0x20000000",
            'emulation RunFor "0.000006"',
            "sysbus ReadDoubleWord 0x50021008",
            "sysbus WriteDoubleWord 0x40021000 0x00000060",
            "sysbus WriteDoubleWord 0x50021004 0x00000000",
            'emulation RunFor "0.000006"',
            "sysbus ReadDoubleWord 0x40021008",
            "sysbus WriteDoubleWord 0x50021000 0x00000061",
            "sysbus WriteDoubleWord 0x40021000 0x00000060",
            "sysbus WriteDoubleWord 0x50021004 0x00000000",
            'emulation RunFor "0.000006"',
            "sysbus ReadDoubleWord 0x40021008",
        )
    )

    # NARGS=1 on a one-argument function still requires the second write, but
    # ARG2 is ignored by the arctangent calculation.
    commands.extend(
        (
            "cordic Reset",
            "sysbus WriteDoubleWord 0x50021000 0x00100064",
            "sysbus WriteDoubleWord 0x40021004 0x40000000",
            "sysbus WriteDoubleWord 0x50021004 0xDEADBEEF",
            'emulation RunFor "0.000006"',
            "sysbus ReadDoubleWord 0x40021008",
        )
    )

    # NRES=1 on a one-result function retains RRDY through a second read; the
    # unused secondary result is deterministic zero.
    commands.extend(
        (
            "cordic Reset",
            "sysbus WriteDoubleWord 0x40021000 0x00080064",
            "sysbus WriteDoubleWord 0x50021004 0x40000000",
            'emulation RunFor "0.000006"',
            "sysbus ReadDoubleWord 0x40021008",
            "sysbus ReadDoubleWord 0x50021000",
            "sysbus ReadDoubleWord 0x50021008",
            "sysbus ReadDoubleWord 0x40021000",
        )
    )

    # Packed q1.15 also works for a one-argument/one-result function.
    commands.extend(
        (
            "cordic Reset",
            "sysbus WriteDoubleWord 0x50021000 0x00600139",
            "sysbus WriteDoubleWord 0x40021004 0x12344000",
            'emulation RunFor "0.000003"',
            "sysbus ReadDoubleWord 0x50021008",
        )
    )

    # Function-domain sweeps cover circular quadrants/axes, signs in the
    # hyperbolic modes, and representative points throughout log/sqrt ranges.
    for raw_angle in (
        0x80000000, 0xA0000000, 0xC0000000, 0xE0000000,
        0x00000000, 0x20000000, 0x40000000, 0x60000000,
        0x7FFFFFFF,
    ):
        commands.extend(
            (
                "cordic Reset",
                "sysbus WriteDoubleWord 0x40021000 0x00080060",
                f"sysbus WriteDoubleWord 0x50021004 0x{raw_angle:08X}",
                'emulation RunFor "0.000006"',
                "sysbus ReadDoubleWord 0x40021008",
                "sysbus ReadDoubleWord 0x50021008",
            )
        )

    for raw_x, raw_y in (
        (0x40000000, 0x00000000),
        (0x00000000, 0x40000000),
        (0xC0000000, 0x00000000),
        (0x00000000, 0xC0000000),
        (0x40000000, 0x20000000),
        (0xC0000000, 0x20000000),
        (0xC0000000, 0xE0000000),
        (0x40000000, 0xE0000000),
    ):
        commands.extend(
            (
                "cordic Reset",
                "sysbus WriteDoubleWord 0x50021000 0x00180062",
                f"sysbus WriteDoubleWord 0x40021004 0x{raw_x:08X}",
                f"sysbus WriteDoubleWord 0x50021004 0x{raw_y:08X}",
                'emulation RunFor "0.000006"',
                "sysbus ReadDoubleWord 0x40021008",
                "sysbus ReadDoubleWord 0x50021008",
            )
        )

    for raw_half_angle in (
        0xC0000000, 0xE0000000, 0x00000000, 0x20000000, 0x40000000,
    ):
        commands.extend(
            (
                "cordic Reset",
                "sysbus WriteDoubleWord 0x40021000 0x00080165",
                f"sysbus WriteDoubleWord 0x50021004 0x{raw_half_angle:08X}",
                'emulation RunFor "0.000006"',
                "sysbus ReadDoubleWord 0x40021008",
                "sysbus ReadDoubleWord 0x50021008",
            )
        )

    for raw_half_value in (
        0xD0000000, 0xF0000000, 0x00000000, 0x10000000, 0x30000000,
    ):
        commands.extend(
            (
                "cordic Reset",
                "sysbus WriteDoubleWord 0x50021000 0x00000167",
                f"sysbus WriteDoubleWord 0x40021004 0x{raw_half_value:08X}",
                'emulation RunFor "0.000006"',
                "sysbus ReadDoubleWord 0x50021008",
            )
        )

    for scale, raw_argument in (
        (1, 0x08000000),  # x=0.125
        (1, 0x20000000),  # x=0.5
        (2, 0x20000000),  # x=1
        (2, 0x40000000),  # x=2
        (3, 0x40000000),  # x=4
        (4, 0x40000000),  # x=8
        (4, 0x48000000),  # x=9
    ):
        control = (scale << 8) | (6 << 4) | 8
        commands.extend(
            (
                "cordic Reset",
                f"sysbus WriteDoubleWord 0x40021000 0x{control:08X}",
                f"sysbus WriteDoubleWord 0x50021004 0x{raw_argument:08X}",
                'emulation RunFor "0.000006"',
                "sysbus ReadDoubleWord 0x40021008",
            )
        )

    for scale, raw_argument in (
        (0, 0x04000000),  # x=0.03125
        (0, 0x40000000),  # x=0.5
        (1, 0x40000000),  # x=1
        (2, 0x40000000),  # x=2
        (2, 0x48000000),  # x=2.25
    ):
        control = (scale << 8) | (3 << 4) | 9
        commands.extend(
            (
                "cordic Reset",
                f"sysbus WriteDoubleWord 0x50021000 0x{control:08X}",
                f"sysbus WriteDoubleWord 0x40021004 0x{raw_argument:08X}",
                'emulation RunFor "0.000003"',
                "sysbus ReadDoubleWord 0x50021008",
            )
        )
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")


def check_matrix(output: str) -> None:
    numbers = parse_numbers(output)
    if len(numbers) != 145:
        raise AssertionError(
            f"CORDIC precision/scale matrix length changed: {len(numbers)}\n"
            f"{output[-16000:]}"
        )

    target = math.sqrt(0.5)
    published_errors = {
        1: 2.0 ** -3,
        2: 2.0 ** -7,
        3: 2.0 ** -11,
        4: 2.0 ** -15,
        5: 2.0 ** -18,
        6: 2.0 ** -19,
    }
    precision_results: list[float] = []
    for precision in range(1, 16):
        base = (precision - 1) * 4
        control = (precision << 4) | 1
        expected = (
            precision,
            control,
            control | 0x80000000,
        )
        actual = tuple(numbers[base:base + 3])
        if actual != expected:
            raise AssertionError(
                f"PRECISION={precision} timing/status mismatch: "
                f"actual={actual}, expected={expected}"
            )
        result = signed_q31(numbers[base + 3])
        precision_results.append(result)
        tolerance = published_errors.get(precision, 2.0 ** -19)
        tolerance += 2.0 ** -19
        assert_close(
            f"PRECISION={precision} SIN(pi/4)", result, target, tolerance
        )
    if len(set(numbers[4 * index + 3] for index in range(5, 15))) != 1:
        raise AssertionError(
            "24-bit engine should stop gaining precision after six cycles"
        )
    if abs(precision_results[5] - target) >= abs(precision_results[0] - target):
        raise AssertionError("CORDIC precision did not converge from 1 to 6 cycles")

    offset = 60
    atan_value = math.atan(0.5) / math.pi
    for scale in range(8):
        assert_close(
            f"ATAN SCALE={scale}", signed_q31(numbers[offset + scale]),
            atan_value / (2 ** scale), 7e-6,
        )
    offset += 8

    for index, (scale, original) in enumerate(
        ((1, 0.5), (2, 2.0), (3, 4.0), (4, 8.0))
    ):
        assert_close(
            f"LN SCALE={scale}", signed_q31(numbers[offset + index]),
            math.log(original) / (2 ** (scale + 1)), 9e-6,
        )
    offset += 4

    for scale, original in enumerate((0.5, 1.0, 2.0)):
        assert_close(
            f"SQRT SCALE={scale}", signed_q31(numbers[offset + scale]),
            math.sqrt(original) / (2 ** scale), 8e-6,
        )
    offset += 3

    assert_close("programmed ARG2", signed_q31(numbers[offset]), 0.25, 7e-6)
    assert_close("retained ARG2", signed_q31(numbers[offset + 1]), 0.25, 7e-6)
    assert_close("FUNC change resets ARG2", signed_q31(numbers[offset + 2]), 1.0, 7e-6)
    offset += 3

    assert_close(
        "NARGS=1 single-argument trigger", signed_q31(numbers[offset]),
        math.atan(0.5) / math.pi, 7e-6,
    )
    offset += 1

    assert_close(
        "NRES=1 primary", signed_q31(numbers[offset]),
        math.atan(0.5) / math.pi, 7e-6,
    )
    if numbers[offset + 1:offset + 4] != [0x80080064, 0, 0x00080064]:
        raise AssertionError(
            "NRES=1 single-result RRDY/read sequence mismatch: "
            f"{numbers[offset + 1:offset + 4]}"
        )
    offset += 4

    packed_sqrt = numbers[offset]
    assert_close(
        "packed q1.15 SQRT", signed_q15(packed_sqrt), 0.5, 1e-4
    )
    if (packed_sqrt >> 16) != 0:
        raise AssertionError(
            f"packed q1.15 unused RES2 is not zero: 0x{packed_sqrt:08X}"
        )
    offset += 1

    angles = (-1.0, -0.75, -0.5, -0.25, 0.0, 0.25, 0.5, 0.75,
              (2 ** 31 - 1) / (2 ** 31))
    for angle in angles:
        assert_close(
            f"COS sweep angle={angle}", signed_q31(numbers[offset]),
            math.cos(math.pi * angle), 7e-6,
        )
        assert_close(
            f"SIN sweep angle={angle}", signed_q31(numbers[offset + 1]),
            math.sin(math.pi * angle), 7e-6,
        )
        offset += 2

    vectors = (
        (0.5, 0.0), (0.0, 0.5), (-0.5, 0.0), (0.0, -0.5),
        (0.5, 0.25), (-0.5, 0.25), (-0.5, -0.25), (0.5, -0.25),
    )
    for x, y in vectors:
        phase = math.atan2(y, x) / math.pi
        if phase >= 1.0:
            phase = -1.0
        assert_phase_close(
            f"PHASE sweep ({x},{y})", signed_q31(numbers[offset]),
            phase, 1.2e-5,
        )
        assert_close(
            f"MOD sweep ({x},{y})", signed_q31(numbers[offset + 1]),
            math.sqrt(x * x + y * y), 1.2e-5,
        )
        offset += 2

    for value in (-1.0, -0.5, 0.0, 0.5, 1.0):
        assert_close(
            f"HCOS sweep {value}", signed_q31(numbers[offset]),
            math.cosh(value) / 2.0, 1.2e-5,
        )
        assert_close(
            f"HSIN sweep {value}", signed_q31(numbers[offset + 1]),
            math.sinh(value) / 2.0, 1.2e-5,
        )
        offset += 2

    for value in (-0.75, -0.25, 0.0, 0.25, 0.75):
        assert_close(
            f"HATAN sweep {value}", signed_q31(numbers[offset]),
            math.atanh(value) / 2.0, 1.2e-5,
        )
        offset += 1

    for scale, value in (
        (1, 0.125), (1, 0.5), (2, 1.0), (2, 2.0),
        (3, 4.0), (4, 8.0), (4, 9.0),
    ):
        assert_close(
            f"LN sweep {value}", signed_q31(numbers[offset]),
            math.log(value) / (2 ** (scale + 1)), 1.5e-5,
        )
        offset += 1

    for scale, value in (
        (0, 0.03125), (0, 0.5), (1, 1.0), (2, 2.0), (2, 2.25),
    ):
        assert_close(
            f"SQRT sweep {value}", signed_q31(numbers[offset]),
            math.sqrt(value) / (2 ** scale), 1.2e-5,
        )
        offset += 1
    if offset != len(numbers):
        raise AssertionError(
            f"CORDIC matrix parser consumed {offset} of {len(numbers)} values"
        )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    parser.add_argument("--dump-observations", action="store_true")
    args = parser.parse_args()

    for required in (
        SCRIPT, PLATFORM, MODEL, SVD_MODEL, DEVICE_HEADER, DMA_HEADER, HAL_HEADER
    ):
        if not required.is_file():
            parser.error(f"missing CORDIC regression input: {required}")
    check_static_evidence()

    with tempfile.TemporaryDirectory(prefix="stmcal-cordic-test-") as directory:
        temporary = Path(directory)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            temporary / "bundle"
        )
        base_command = [
            args.renode,
            "--plain",
            "--disable-xwt",
            "--console",
            "--config",
            str(config),
        ]
        result = subprocess.run(
            base_command
            + [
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
        matrix_script = temporary / "cordic-matrix.resc"
        build_matrix_script(matrix_script)
        matrix_result = subprocess.run(
            base_command
            + [
                str(matrix_script),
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
    matrix_output = matrix_result.stdout + matrix_result.stderr
    if args.show_output:
        print(output)
        print(matrix_output)
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode CORDIC regression failed (exit={result.returncode}):\n"
            f"{output[-20000:]}"
        )
    if matrix_result.returncode != 0 or any(
        marker in matrix_output for marker in fatal_markers
    ):
        raise AssertionError(
            "Renode CORDIC precision/scale matrix failed "
            f"(exit={matrix_result.returncode}):\n{matrix_output[-20000:]}"
        )

    required_boundaries = (
        "all documented CORDIC functions and processing cycles",
        "integer 24-bit engine",
        "silicon rounding points and blocking AHB wait-state timing remain explicit approximations",
        "virtual HCLK: PRECISION=1..15 schedules exactly that many cycles",
    )
    missing_boundaries = [x for x in required_boundaries if x not in output]
    if missing_boundaries:
        raise AssertionError(
            "CORDIC machine-readable fidelity boundaries missing: "
            f"{missing_boundaries}"
        )

    numbers = parse_numbers(output)
    gpios = parse_gpios(output)
    booleans = parse_booleans(output)
    if args.dump_observations:
        print("EXPECTED_NUMBERS = [")
        for index, value in enumerate(numbers):
            print(f"    0x{value:X},  # {index}")
        print("]")
        print(f"EXPECTED_GPIOS = {gpios!r}")
        print(f"EXPECTED_BOOLEANS = {booleans!r}")
        print("MATRIX_NUMBERS = [")
        for index, value in enumerate(parse_numbers(matrix_output)):
            print(f"    0x{value:X},  # {index}")
        print("]")
        return 0

    if numbers != EXPECTED_NUMBERS:
        raise AssertionError(
            f"CORDIC numeric oracle mismatch:\nexpected={EXPECTED_NUMBERS}\n"
            f"actual={numbers}\n{output[-18000:]}"
        )
    if gpios != EXPECTED_GPIOS:
        raise AssertionError(
            f"CORDIC GPIO oracle mismatch: expected={EXPECTED_GPIOS}, "
            f"actual={gpios}\n{output[-12000:]}"
        )
    if booleans != EXPECTED_BOOLEANS:
        raise AssertionError(
            f"CORDIC Boolean oracle mismatch: expected={EXPECTED_BOOLEANS}, "
            f"actual={booleans}\n{output[-12000:]}"
        )
    check_independent_math(numbers)
    check_matrix(matrix_output)

    print(
        "u575-cordic PASS: 10 integer fixed-point functions, q1.31/q1.15, "
        "all precision/scale encodings, virtual-HCLK boundaries, pending "
        "pipeline, S/NS, RRDY/IRQ/DMA and RCC-facing gate/reset"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
