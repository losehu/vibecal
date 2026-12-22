#!/usr/bin/env python3
"""Strict standalone STM32U575 LPDMA1 regression.

The fixture has no CPU and no firmware-state hooks.  Accepted direct singles
cross Renode's real SystemBus, while virtual HCLK is the only source of elapsed
transfer time.  Unsupported linked-list, trigger, autonomous and concurrent
arbitration paths must be rejected and counted rather than appearing to work.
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
PLATFORM = ROOT / "simulator/renode/tests/stm32u5_lpdma_test.repl"
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_lpdma_test.resc"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5LPDMA.cs"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
MANIFEST = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
DMA_HEADER = (
    ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_dma.h"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")


# Ordered numeric observations from stm32u5_lpdma_test.resc.  Keeping this as
# a literal oracle prevents a model implementation from generating its own
# expected values and accidentally blessing the same defect twice.
EXPECTED_NUMBERS = (
    4096, 4, 32, 16, 13, 16, 114, 115, 116, 117,
    0x46025000, 0x56025000, 0x28000000, 0x38000000, 0x4000, 0x80,
    0x800B880B, 0xC31FCA1F, 0x00C17F05, 0x00007F00,
    0x6C, 0x200, 0x94, 0x200, 0xBC, 0x200, 0xD8, 0x10000000,
    32, 33, 1000000,
    0, 0, 0, 0, 0, 1, 1, 1, 1,
    0xFFFF0000, 0x000B080B, 0xC31FCA1F, 0xFFFF, 0xF801FFFC,
    0x1234,
    0, 0, 0x701, 0, 16, 0x11223344, 12, 0,
    0x55667788, 8, 0x200, 1, 0, 0x99AABBCC, 0xDDEEFF00,
    0, 0x28000010, 0x28000110, 0x101, 0x700, 1, 1, 0,
    4, 1, 4,
    0x80, 0xFFFFFF80, 0xCD, 0xAB,
    0xCAFEBABE,
    0x401, 0x13579BDF, 1, 0x1401, 1, 0x401, 2, 0, 0,
    0, 1, 0, 0xA1B2C3D4, 0x301, 0, 2, 0, 0x301, 4,
    0x000A000A,
    0, 1, 2, 0, 1, 1, 1, 1, 1, 1,
    0, 8, 0x0A0B0C0D, 4, 0x1A1B1C1D, 0x301,
    0x5566AA55, 0x301, 0x1001, 1, 0x1001, 1,
    8, 0x2201, 5, 1, 8, 0x33333333, 0x44444444, 0x2301, 0,
    8, 0, 0x2201, 8, 0x280000A8, 0x280001E8, 1,
    0, 0xFEEDC0DE, 1, 0,
    0x801, 0xAAAAAAAA, 1, 0x1801, 1, 1,
    0x1001, 0, 1, 0x11112222, 4,
    0, 3, 0, 1,
)

EXPECTED_BOOLEANS = (
    True, False, True, False, True, True,
    True, True, False, True, False, False,
)

EXPECTED_GPIOS = (
    "set", "unset", "set", "unset", "set",
    "set", "unset", "set", "set", "set",
)


def check_local_source_contracts() -> None:
    """Tie the model to exact-part SVD, CMSIS and HAL artifacts."""

    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in manifest}
    lpdma = by_name["LPDMA1"]
    assert lpdma["base"] == 0x46025000
    assert lpdma["size"] == 0x1000
    expected_registers: list[tuple[str, int, int]] = [
        ("LPDMA_SECCFGR", 0x00, 0),
        ("LPDMA_PRIVCFGR", 0x04, 0),
        ("LPDMA_RCFGLOCKR", 0x08, 0),
        ("LPDMA_MISR", 0x0C, 0),
        ("LPDMA_SMISR", 0x10, 0),
    ]
    for channel in range(4):
        base = 0x50 + channel * 0x80
        expected_registers.extend(
            (
                (f"LPDMA_C{channel}LBAR", base + 0x00, 0),
                (f"LPDMA_C{channel}FCR", base + 0x0C, 0),
                (f"LPDMA_C{channel}SR", base + 0x10, 1),
                (f"LPDMA_C{channel}CR", base + 0x14, 0),
                (f"LPDMA_C{channel}TR1", base + 0x40, 0),
                (f"LPDMA_C{channel}TR2", base + 0x44, 0),
                (f"LPDMA_C{channel}BR1", base + 0x48, 0),
                (f"LPDMA_C{channel}SAR", base + 0x4C, 0),
                (f"LPDMA_C{channel}DAR", base + 0x50, 0),
                (f"LPDMA_C{channel}LLR", base + 0x7C, 0),
            )
        )
    actual_registers = [
        (item["name"], item["offset"], item["reset"])
        for item in lpdma["registers"]
    ]
    assert actual_registers == expected_registers, "LPDMA SVD register drift"
    assert lpdma["interrupts"] == [
        {
            "name": f"LPDMA1_CH{channel}",
            "value": 114 + channel,
            "description": (
                f"LPDMA1 SmartRun channel {channel} global interrupt"
            ),
        }
        for channel in range(4)
    ]
    secure = by_name["SEC_LPDMA1"]
    assert secure["base"] == 0x56025000
    assert secure["size"] == 0x1000
    assert secure["derived_from"] == "LPDMA1"

    header = DEVICE_HEADER.read_text(encoding="utf-8")
    required_header = (
        "LPDMA1_Channel0_IRQn      = 114",
        "LPDMA1_Channel1_IRQn      = 115",
        "LPDMA1_Channel2_IRQn      = 116",
        "LPDMA1_Channel3_IRQn      = 117",
        "#define SRAM4_SIZE               (0x04000UL)",
        "#define SRAM4_BASE_NS            (0x28000000UL)",
        "#define SRAM4_BASE_S            (0x38000000UL)",
        "#define LPDMA1_BASE_NS           (AHB3PERIPH_BASE_NS + 0x5000UL)",
        "#define LPDMA1_Channel0_BASE_NS  (LPDMA1_BASE_NS + 0x0050UL)",
        "#define LPDMA1_Channel1_BASE_NS  (LPDMA1_BASE_NS + 0x00D0UL)",
        "#define LPDMA1_Channel2_BASE_NS  (LPDMA1_BASE_NS + 0x0150UL)",
        "#define LPDMA1_Channel3_BASE_NS  (LPDMA1_BASE_NS + 0x01D0UL)",
        "RCC_AHB3RSTR_LPDMA1RST_Pos          (9UL)",
        "RCC_AHB3ENR_LPDMA1EN_Pos            (9UL)",
        "RCC_AHB3SMENR_LPDMA1SMEN_Pos        (9UL)",
        "RCC_SRDAMR_LPDMA1AMEN_Pos           (28UL)",
        "DMA_CSR_IDLEF_Pos                   (0UL)",
        "DMA_CSR_TCF_Pos                     (8UL)",
        "DMA_CSR_TOF_Pos                     (14UL)",
        "DMA_CCR_EN_Pos                      (0UL)",
        "DMA_CCR_RESET_Pos                   (1UL)",
        "DMA_CCR_SUSP_Pos                    (2UL)",
        "DMA_CTR1_SDW_LOG2_Pos               (0UL)",
        "DMA_CTR1_DDW_LOG2_Pos               (16UL)",
        "DMA_CTR2_SWREQ_Pos                  (9UL)",
        "DMA_CTR2_BREQ_Pos                   (11UL)",
        "DMA_CBR1_BNDT_Pos                   (0UL)",
    )
    missing_header = [item for item in required_header if item not in header]
    assert not missing_header, f"CMSIS LPDMA contract drift: {missing_header}"

    dma_header = DMA_HEADER.read_text(encoding="utf-8")
    request_names = (
        "LPUART1_RX", "LPUART1_TX", "SPI3_RX", "SPI3_TX",
        "I2C3_RX", "I2C3_TX", "I2C3_EVC", "ADC4", "DAC1_CH1",
        "DAC1_CH2", "ADF1_FLT0", "LPTIM1_IC1", "LPTIM1_IC2",
        "LPTIM1_UE", "LPTIM3_IC1", "LPTIM3_IC2", "LPTIM3_UE",
    )
    for request, name in enumerate(request_names):
        pattern = rf"#define\s+LPDMA1_REQUEST_{name}\s+{request}U\b"
        assert re.search(pattern, dma_header), f"missing request {request}: {name}"
    assert re.search(r"#define\s+LPDMA1_REQUEST_LPTIM1_UE\s+13U\b", dma_header)
    assert re.search(r"#define\s+LPDMA1_REQUEST_LPTIM3_UE\s+16U\b", dma_header)
    assert not re.search(r"#define\s+LPDMA1_REQUEST_\w+\s+(?:1[7-9]|2\d|3[01])U\b", dma_header)

    source = MODEL.read_text(encoding="utf-8")
    required_model = (
        "class STM32U5_LPDMA1",
        "ISTM32U5HClockConsumer",
        "ISTM32U5HClockProvider",
        "GetHClockFrequency",
        "RegisterHClockConsumer",
        "UpdateHClockFrequency",
        "machine.GetSystemBus(owner)",
        "bus.ReadByte(address, owner)",
        "bus.ReadWord(address, owner)",
        "bus.ReadDoubleWord(address, owner)",
        "bus.WriteByte(address, (byte)value, owner)",
        "private const int ChannelCountValue = 4",
        "private const int RequestCountValue = 32",
        "private const uint Transfer1Mask = 0x800B880BU",
        "private const uint Transfer2Mask = 0xC31FCA1FU",
        "private const uint ControlStoredMask = 0x00C17F05U",
        "private const ulong MinimumSingleHclkCycles = 2",
        "RejectedLinkedListCount++",
        "RejectedTriggerCount++",
        "RejectedAutonomousCount++",
        "RejectedArbitrationCount++",
        "TimingIsPartial => true",
        "Sram4NonSecureBase",
        "Sram4SecureBase",
    )
    missing_model = [item for item in required_model if item not in source]
    assert not missing_model, f"LPDMA model contract drift: {missing_model}"
    forbidden_model = (
        "firmwareAddress", "firmwareState", "PatchFirmware", "DmaEngine",
    )
    present_forbidden = [item for item in forbidden_model if item in source]
    assert not present_forbidden, (
        f"LPDMA model contains shortcut hooks: {present_forbidden}"
    )
    interfaces = CLOCK_INTERFACES.read_text(encoding="utf-8")
    for item in (
        "interface ISTM32U5HClockConsumer",
        "void UpdateHClockFrequency(ulong frequency)",
        "interface ISTM32U5HClockProvider",
        "ulong GetHClockFrequency()",
        "RegisterHClockConsumer(ISTM32U5HClockConsumer consumer)",
    ):
        assert item in interfaces, f"shared HCLK interface drift: {item}"
    platform = PLATFORM.read_text(encoding="utf-8")
    assert platform.index("STMCAL_STM32U5ClockInterfaces.cs") < platform.index(
        "STMCAL_STM32U5LPDMA.cs"
    )


def make_config(path: Path, history: Path) -> None:
    path.write_text(
        "\n".join(
            (
                "[general]",
                "terminal = Termsharp",
                "compiler-cache-enabled = False",
                "serialization-mode = Generated",
                "use-synchronous-logging = True",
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


def normalize(output: str) -> str:
    return ANSI_RE.sub("", output).replace("\r", "")


def parse_numbers(output: str) -> tuple[int, ...]:
    return tuple(
        int(item, 16)
        for item in re.findall(r"(?m)^0x([0-9A-Fa-f]+)$", output)
    )


def parse_booleans(output: str) -> tuple[bool, ...]:
    return tuple(
        item == "True"
        for item in re.findall(r"(?m)^(True|False)$", output)
    )


def parse_gpios(output: str) -> tuple[str, ...]:
    return tuple(re.findall(r"(?m)^GPIO: (set|unset)$", output))


def compare(kind: str, actual: tuple[object, ...], expected: tuple[object, ...], output: str) -> None:
    if actual == expected:
        return
    lines = [
        f"{kind} observation mismatch: expected {len(expected)}, got {len(actual)}"
    ]
    for index in range(max(len(actual), len(expected))):
        got = actual[index] if index < len(actual) else "<missing>"
        want = expected[index] if index < len(expected) else "<extra>"
        if got != want:
            lines.append(f"  [{index}] expected={want!r} got={got!r}")
        if len(lines) >= 24:
            break
    raise AssertionError("\n".join(lines) + f"\noutput tail:\n{output[-12000:]}")


def run_once(renode: str, show_output: bool) -> None:
    with tempfile.TemporaryDirectory(prefix="stmcal-lpdma-test-") as directory:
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
    )
    if result.returncode != 0 or any(item in output for item in fatal_markers):
        raise AssertionError(
            f"Renode LPDMA regression failed (exit={result.returncode}):\n"
            f"{output[-16000:]}"
        )

    compare("numeric", parse_numbers(output), EXPECTED_NUMBERS, output)
    compare("boolean", parse_booleans(output), EXPECTED_BOOLEANS, output)
    compare("GPIO", parse_gpios(output), EXPECTED_GPIOS, output)
    required_output = (
        "virtual two-HCLK minimum",
        "behavioral-partial",
        "never report a successful copy",
        "Stop-mode autonomy requires RCC/PWR domain state and was rejected",
        "Ignoring unsupported LPDMA1 GPIO input 34",
    )
    missing_output = [item for item in required_output if item not in output]
    if missing_output:
        raise AssertionError(
            f"LPDMA fidelity declarations missing from output: {missing_output}"
        )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--repeat", type=int, default=1)
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    if args.repeat < 1:
        parser.error("--repeat must be at least 1")
    for required in (
        PLATFORM, SCRIPT, MODEL, CLOCK_INTERFACES, MANIFEST,
        DEVICE_HEADER, DMA_HEADER,
    ):
        if not required.is_file():
            parser.error(f"missing required artifact: {required}")

    check_local_source_contracts()
    for _ in range(args.repeat):
        run_once(args.renode, args.show_output)

    print(
        "u575-lpdma PASS: exact 4-channel S/NS register state, SystemBus "
        "direct blocks, 2-HCLK minimum timing, PAM, IRQ/MISR, request "
        "13/16 blocks, suspend/abort/errors and explicit gap rejection"
        + (f" ({args.repeat} repeats)" if args.repeat > 1 else "")
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
