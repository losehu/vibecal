#!/usr/bin/env python3
"""Conservative whole-chip coverage gate for the STM32U575 simulator.

The SVD audit measures programmer-visible peripheral instances only. This file
adds the domains that an actual whole-chip claim must also cover: CPU,
TrustZone, interconnect, memories, boot/provisioning, board devices, analog/PVT
and timing. A passing firmware path is evidence for a path, never an automatic
promotion to complete-functional or cycle-accurate.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from dataclasses import asdict, dataclass
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))

import audit_u575_model as svd_audit  # noqa: E402


@dataclass(frozen=True)
class Domain:
    name: str
    level: str
    evidence: tuple[str, ...]
    missing: tuple[str, ...]


DOMAINS = (
    Domain(
        "cortex-m33-core-and-scs",
        "behavioral-partial",
        ("tools/test_u575_mpcbb.py", "tools/test_u575_boot_modes.py"),
        (
            "exact ST Cortex-M33 integration/configuration model",
            "instruction/pipeline/cache/bus per-cycle conformance",
            "complete debug, trace, FPU/DSP and exception differential suite",
        ),
    ),
    Domain(
        "trustzone-idau-sau-gtzc-mpcbb",
        "behavioral-partial",
        ("tools/test_u575_mpcbb.py", "tools/test_u575_gtzc.py"),
        (
            "all-peripheral TZSC enforcement",
            "fetch-versus-data attribution metadata for SRWILADIS",
            "secure attribution for every non-CPU bus master",
        ),
    ),
    Domain(
        "bus-interconnect-and-address-map",
        "behavioral-partial",
        ("tools/test_renode_chip_model.py", "tools/test_u575_svd_generator.py"),
        (
            "STM32U575 bus-matrix arbitration and buffering RTL",
            "cycle-exact wait states, contention and fault ordering",
        ),
    ),
    Domain(
        "embedded-flash-and-cache",
        "behavioral-partial",
        (
            "tools/test_u575_flash.py",
            "tools/test_u575_dcache.py",
            "tools/test_u575_dcache_platform_integration.py",
            "tools/test_renode_chip_model.py",
        ),
        (
            "asynchronous program/erase BSY timing over voltage and PVT",
            "ECC codewords, complete option/protection/RDP/HDP/WRP behavior",
            "private replacement seed, physical cache SRAM and exact refill, "
            "HREADY/stall/hit-under-miss timing",
        ),
    ),
    Domain(
        "sram-backup-system-memory-otp",
        "behavioral-partial",
        (
            "tools/test_u575_mpcbb.py",
            "tools/test_u575_ramcfg.py",
            "tools/test_u575_ramcfg_platform_integration.py",
            "tools/test_renode_chip_model.py",
        ),
        (
            "licensed Boot ROM/RSS and target OTP/option contents",
            "physical SRAM ECC codewords/parity and memory-macro/PVT timing",
            "target-side SRAM2 write-protection fault enforcement",
        ),
    ),
    Domain(
        "clock-power-reset",
        "behavioral-partial",
        (
            "tools/test_renode_chip_model.py",
            "tools/test_stm32u5_clock_power_model.py",
            "tools/test_u575_reset_fabric.py",
            "tools/test_u575_watchdogs.py",
            "tools/test_u575_watchdog_platform_integration.py",
            "tools/test_stm32u5_adc_model.py",
            "tools/test_u575_syscfg.py",
            "tools/test_u575_syscfg_platform_integration.py",
        ),
        (
            "remaining peripheral clock muxes, low-power/autonomous gates and "
            "clock-security paths",
            "oscillator/PLL/regulator analog startup and lock model",
            "voltage/frequency/PVT-dependent behavior",
        ),
    ),
    Domain(
        "backup-domain-rtc-tamp",
        "behavioral-partial",
        (
            "tools/test_u575_rtc_tamp.py",
            "tools/test_u575_rtc_tamp_platform_integration.py",
        ),
        (
            "smooth-calibration pulse placement and analog LSE accuracy/PVT",
            "undisclosed active-tamper PRNG polynomial and exact output stream",
            "tamper-pad analog filtering/metastability and probabilistic errata",
        ),
    ),
    Domain(
        "interrupts-dma-and-serial",
        "behavioral-partial",
        (
            "tools/test_renode_chip_model.py",
            "tools/test_u575_gtzc.py",
            "tools/test_stm32u5_spi_model.py",
            "tools/test_u575_spi_platform_integration.py",
            "tools/test_stm32u5_i2c_model.py",
            "tools/test_u575_i2c_platform_integration.py",
            "tools/test_stm32u5_hash_model.py",
            "tools/test_u575_hash_platform_integration.py",
            "tools/test_stm32u5_rng_model.py",
            "tools/test_u575_rng_platform_integration.py",
            "tools/test_u575_lpdma.py",
            "tools/test_u575_lpdma_platform_integration.py",
            "tools/test_u575_cordic.py",
            "tools/test_u575_cordic_platform_integration.py",
            "tools/test_u575_syscfg.py",
        ),
        (
            "remaining GPDMA request sources, GPDMA/LPDMA arbitration, "
            "linked lists/triggers and LPDMA Stop autonomy",
            "complete USART protocol modes, shifter and baud timing",
            "SPI slave/TI/CRC/autonomous modes and SCK/NSS edge timing",
            "I2C target/SMBus/PEC modes and SCL/SDA edge/electrical timing",
            "HASH HMAC sequencing, DMA payload/acknowledge, context swap and "
            "non-public final-block cycle timing",
            "RNG analog entropy/noise-health behavior and exact PVT timing",
            "CORDIC private rounding points, blocking AHB wait states and "
            "pipeline overlap timing",
            "SYSCFG compensation-cell analog PVT trim/latency and RSS/CPU-lock "
            "cross-block enforcement",
        ),
    ),
    Domain(
        "general-basic-and-advanced-timers",
        "behavioral-partial",
        (
            "tools/test_u575_timers.py",
            "tools/test_u575_timer_platform_integration.py",
            "tools/test_u575_lptim.py",
            "tools/test_u575_lptim_platform_integration.py",
            "tools/audit_u575_runtime.py",
        ),
        (
            "PWM/complementary outputs, dead time and break signal paths",
            "input capture/filter, encoder/slave and external-clock modes",
            "DMA/TRGO routing and fractional dithering",
            "LPTIM asynchronous pad filtering/capture/encoder waveforms",
        ),
    ),
    Domain(
        "all-svd-digital-peripherals",
        "register-window",
        (
            "tools/audit_u575_model.py",
            "tools/audit_u575_runtime.py",
            "tools/test_u575_crc.py",
        ),
        ("every remaining SVD register-window state machine and erratum",),
    ),
    Domain(
        "analog-and-mixed-signal",
        "register-window",
        ("tools/test_stm32u5_adc_model.py",),
        (
            "ADC modes outside tested single regular conversion",
            "ADC4, DAC, COMP, OPAMP, VREFBUF, RNG analog/noise behavior",
            "USB/UCPD PHY and all AMS/SPICE/PVT models",
        ),
    ),
    Domain(
        "board-keypad-lcd-and-external-flash",
        "behavioral-partial",
        (
            "tools/test_u575_boot_modes.py",
            "tools/test_renode_chip_model.py",
            "tools/test_stm32u5_octospi_model.py",
        ),
        (
            "physical pad/trace signal integrity and LCD analog timing",
            "complete W25Q128 command/protection/SFDP/XIP behavior",
        ),
    ),
    Domain(
        "boot-provisioning-and-exact-die",
        "required-assets-unavailable",
        ("simulator/renode/U575_FIDELITY.md",),
        (
            "exact part revision and option-byte provisioning",
            "ST Boot ROM/RSS image and die-specific OTP/UID",
        ),
    ),
    Domain(
        "whole-chip-cycle-and-pvt",
        "required-assets-unavailable",
        ("simulator/renode/U575_FIDELITY.md",),
        (
            "ST RTL or gate netlist plus SDF/UPF and memory macros",
            "matching Arm core implementation cycle model",
            "AMS/SPICE/PVT models and ST per-cycle validation vectors",
        ),
    ),
)


PRODUCTION_FILES = (
    ROOT / "simulator/renode/stmcal_setup.resc",
    ROOT / "simulator/renode/stm32u575rit6q.repl",
    ROOT / "simulator/renode_bridge.py",
    ROOT / "simulator/stmcal_sim.py",
)
FORBIDDEN_HOOK_TOKENS = (
    "AddHook",
    "RegisterBlockHook",
    "SetHookAtBlockBegin",
    "TryAddImplementationDefinedExemptionRegion",
    "SetTimerClockFrequency",
)
OLD_SHORTCUT_ADDRESSES = ("0x30002498", "0x30001554")


def find_shortcuts() -> list[dict[str, str]]:
    findings: list[dict[str, str]] = []
    files = list(PRODUCTION_FILES)
    files.extend(sorted((ROOT / "simulator/renode/peripherals").glob("*.cs")))
    for path in files:
        text = path.read_text(encoding="utf-8")
        for token in FORBIDDEN_HOOK_TOKENS:
            if token in text:
                findings.append({"file": str(path.relative_to(ROOT)), "token": token})

    setup = (ROOT / "simulator/renode/stmcal_setup.resc").read_text(
        encoding="utf-8"
    )
    if re.search(r"\bsysbus\s+Write(?:Byte|Word|DoubleWord)\b", setup):
        findings.append(
            {
                "file": "simulator/renode/stmcal_setup.resc",
                "token": "firmware-state bus write in setup",
            }
        )

    platform = (ROOT / "simulator/renode/stm32u575rit6q.repl").read_text(
        encoding="utf-8"
    )
    if re.search(r"(?m)^\s*timerClockFrequency\s*:", platform):
        findings.append(
            {
                "file": "simulator/renode/stm32u575rit6q.repl",
                "token": "fixed production TIMx kernel frequency",
            }
        )

    bridge_text = (ROOT / "simulator/renode_bridge.py").read_text(encoding="utf-8")
    for address in OLD_SHORTCUT_ADDRESSES:
        if address.lower() in bridge_text.lower():
            findings.append(
                {"file": "simulator/renode_bridge.py", "token": address}
            )
    return findings


def build_report() -> dict[str, object]:
    peripherals = json.loads(svd_audit.INVENTORY.read_text(encoding="utf-8"))
    svd_report = svd_audit.build_report(peripherals)
    missing_evidence = sorted(
        evidence
        for domain in DOMAINS
        for evidence in domain.evidence
        if not (ROOT / evidence).is_file()
    )
    shortcuts = find_shortcuts()
    complete = all(domain.level == "complete-functional" for domain in DOMAINS)
    cycle = all(domain.level == "cycle-accurate" for domain in DOMAINS)
    return {
        "scope": "whole-stm32u575-plus-stmcal-board",
        "verdict": "public-observable-functional-partial",
        "whole_chip_complete_functional": complete,
        "whole_chip_cycle_accurate": cycle,
        "svd": {
            "instances": svd_report["svd_instances"],
            "logical_peripherals": svd_report["logical_peripherals"],
            "logical_counts": svd_report["logical_counts"],
        },
        "domains": [asdict(domain) for domain in DOMAINS],
        "missing_evidence_files": missing_evidence,
        "production_shortcut_findings": shortcuts,
    }


def requirement_failures(
    report: dict[str, object], *, no_shortcuts: bool, complete: bool, cycle: bool
) -> list[str]:
    failures: list[str] = []
    if report["missing_evidence_files"]:
        failures.append("coverage evidence files are missing")
    if no_shortcuts and report["production_shortcut_findings"]:
        failures.append("production firmware-state hooks or setup writes detected")
    if complete and not report["whole_chip_complete_functional"]:
        failures.append("whole-chip complete-functional gate unmet")
    if cycle and not report["whole_chip_cycle_accurate"]:
        failures.append("whole-chip cycle-accurate gate unmet")
    return failures


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--require-no-shortcuts", action="store_true")
    parser.add_argument("--require-complete-functional", action="store_true")
    parser.add_argument("--require-cycle-accurate", action="store_true")
    args = parser.parse_args()

    report = build_report()
    if args.json:
        print(json.dumps(report, indent=2))
    else:
        counts = report["svd"]["logical_counts"]
        print(f"Whole-chip verdict: {report['verdict']}")
        print(
            "SVD logical peripherals: "
            f"{counts['register-window']} window, "
            f"{counts['behavioral-partial']} partial, "
            f"{counts['complete-functional']} complete, "
            f"{counts['cycle-accurate']} cycle"
        )
        print(f"Coverage domains: {len(report['domains'])}")
        print(f"Production shortcut findings: {len(report['production_shortcut_findings'])}")
        print(f"Missing evidence files: {len(report['missing_evidence_files'])}")

    failures = requirement_failures(
        report,
        no_shortcuts=args.require_no_shortcuts,
        complete=args.require_complete_functional,
        cycle=args.require_cycle_accurate,
    )
    for failure in failures:
        print(f"FAIL: {failure}", file=sys.stderr)
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
