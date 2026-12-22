#!/usr/bin/env python3
"""Report incomplete STM32U575 paths reached by a real firmware run.

The generated shells count accesses they cannot represent faithfully.  This
tool makes those gaps machine-checkable instead of letting a booting firmware
image hide them behind permissive register RAM. Hand-written models also expose
explicit reject/unsupported/security counters; those are audited here too.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from simulator.renode.generate_stm32u575_from_svd import clean_name
from simulator.renode_bridge import RenodeBackend


INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"

FIRMWARE_IMAGES = (
    (
        "bootloader",
        0x0C000000,
        0x0C020000,
        ROOT / "build/bootloader/stmcal_bootloader.elf",
        ROOT / "build/bootloader/stmcal_bootloader.map",
    ),
    (
        "application",
        0x0C020000,
        0x0C110000,
        ROOT / "build/app/stmcal_app.elf",
        ROOT / "build/app/stmcal_app.map",
    ),
    (
        "micropython",
        0x0C110000,
        0x0C200000,
        ROOT / "build/micropython/firmware.elf",
        ROOT / "build/micropython/firmware.map",
    ),
)

# Only counters that indicate a fidelity gap, invalid hardware sequence or
# security failure belong here. Successful Flash operations, ordinary ADC
# conversions and other expected activity are intentionally not failures.
BEHAVIORAL_GAP_COUNTERS = (
    ("RCC.unsupported-access", "rcc GetUnsupportedAccessCount"),
    ("RCC.unsupported-behavior", "rcc GetUnsupportedBehaviorCount"),
    ("RCC.unsupported-reset-bit-write", "rcc GetUnsupportedResetBitWriteCount"),
    (
        "RCC.reset-fabric-unresolved-target",
        "rcc GetResetFabricUnresolvedTargetCount",
    ),
    ("RCC.invalid-clock-configuration", "rcc GetInvalidClockConfigurationCount"),
    ("RCC.power-limit-violation", "rcc GetPowerLimitViolationCount"),
    ("PWR.unsupported-access", "pwr GetUnsupportedAccessCount"),
    ("PWR.unsupported-behavior", "pwr GetUnsupportedBehaviorCount"),
    ("FLASH.rejected-operation", "flash RejectedOperationCount"),
    (
        "FLASH.unsupported-option-or-protection",
        "flash UnsupportedOptionOrProtectionOperationCount",
    ),
    ("FLASH.unsupported-ECC", "flash UnsupportedEccOperationCount"),
    ("FLASH.unsupported-power", "flash UnsupportedPowerOperationCount"),
    ("ADC1.invalid-input", "adc1 GetInvalidInputCount"),
    ("ADC1.clock-gated-access", "adc1 GetClockGatedAccessCount"),
    ("ADC1.unsupported-operation", "adc1 GetUnsupportedOperationCount"),
    ("OCTOSPI1.interface-clock-gated", "octospi1 InterfaceClockGatedAccessCount"),
    ("OCTOSPI1.invalid-board-path", "octospi1 InvalidBoardPathCount"),
    ("OCTOSPI1.unsupported-operation", "octospi1 UnsupportedOperationCount"),
    ("OCTOSPI1.overclocked-flash-transfer", "octospi1 OverclockedFlashTransferCount"),
    ("W25Q128.rejected-command", "octospi1 FlashRejectedCommandCount"),
    ("W25Q128.unsupported-command", "octospi1 FlashUnsupportedCommandCount"),
    (
        "W25Q128.reset-aborted-operation",
        "octospi1 FlashResetAbortedOperationCount",
    ),
    ("MPCBB1.illegal-access", "mpcbb1 IllegalAccessCount"),
    ("MPCBB2.illegal-access", "mpcbb2 IllegalAccessCount"),
    ("MPCBB3.illegal-access", "mpcbb3 IllegalAccessCount"),
    ("MPCBB4.illegal-access", "mpcbb4 IllegalAccessCount"),
    ("MPCBB1.restricted-bit-write", "mpcbb1 RestrictedBitWriteCount"),
    ("MPCBB2.restricted-bit-write", "mpcbb2 RestrictedBitWriteCount"),
    ("MPCBB3.restricted-bit-write", "mpcbb3 RestrictedBitWriteCount"),
    ("MPCBB4.restricted-bit-write", "mpcbb4 RestrictedBitWriteCount"),
    ("SRAM1.security-violation", "sram1 SecurityViolationCount"),
    ("SRAM2.security-violation", "sram2 SecurityViolationCount"),
    ("SRAM3.security-violation", "sram3 SecurityViolationCount"),
    ("SRAM4.security-violation", "sram4 SecurityViolationCount"),
    ("SRAM1.privilege-violation", "sram1 PrivilegeViolationCount"),
    ("SRAM2.privilege-violation", "sram2 PrivilegeViolationCount"),
    ("SRAM3.privilege-violation", "sram3 PrivilegeViolationCount"),
    ("SRAM4.privilege-violation", "sram4 PrivilegeViolationCount"),
    ("GTZC1.TZIC.illegal-access-event", "tzic1S IllegalAccessEventCount"),
    ("GTZC1.TZIC.unsupported-event", "tzic1S UnsupportedEventCount"),
    ("GTZC2.TZIC.illegal-access-event", "tzic2S IllegalAccessEventCount"),
    ("GTZC2.TZIC.unsupported-event", "tzic2S UnsupportedEventCount"),
    ("GTZC1.TZSC.illegal-access", "tzsc1S IllegalAccessCount"),
    ("GTZC1.TZSC.restricted-bit-write", "tzsc1S RestrictedBitWriteCount"),
    ("GTZC1.TZSC.locked-write", "tzsc1S LockedWriteCount"),
    ("GTZC2.TZSC.illegal-access", "tzsc2S IllegalAccessCount"),
    ("GTZC2.TZSC.restricted-bit-write", "tzsc2S RestrictedBitWriteCount"),
    ("GTZC2.TZSC.locked-write", "tzsc2S LockedWriteCount"),
    ("IWDG.write-protection-violation", "iwdgS WriteProtectionViolationCount"),
    ("IWDG.busy-update-violation", "iwdgS BusyUpdateViolationCount"),
    ("IWDG.ignored-refresh", "iwdgS IgnoredRefreshCount"),
    ("IWDG.LSI-PVT-approximation", "iwdgS LsiPvtApproximationCount"),
    (
        "IWDG.synchronization-bound-choice",
        "iwdgS SynchronizationBoundChoiceCount",
    ),
    (
        "IWDG.ES0499-stop-wakeup-suppression",
        "iwdgS Es0499StopWakeupSuppressionCount",
    ),
    (
        "IWDG.ES0499-backup-reset-clock-stop",
        "iwdgS Es0499BackupResetClockStopCount",
    ),
    (
        "IWDG.ES0499-backup-reset-resynchronization",
        "iwdgS Es0499BackupResetResynchronizationCount",
    ),
    (
        "IWDG.unsupported-register-access",
        "iwdgS UnsupportedRegisterAccessCount",
    ),
    (
        "WWDG.prescaler-phase-approximation",
        "wwdgS PrescalerPhaseApproximationCount",
    ),
    (
        "WWDG.unsupported-register-access",
        "wwdgS UnsupportedRegisterAccessCount",
    ),
) + tuple(
    (f"SPI{spi}.{gap_name}", f"spi{spi} {method_name}")
    for spi in (1, 2, 3)
    for gap_name, method_name in (
        ("clock-gated-access", "GetClockGatedAccessCount"),
        ("invalid-access", "GetInvalidAccessCount"),
        ("unsupported-mode", "GetUnsupportedModeUseCount"),
        ("configuration-violation", "GetConfigurationViolationCount"),
    )
) + tuple(
    (f"I2C{i2c}.{gap_name}", f"i2c{i2c} {method_name}")
    for i2c in (1, 2, 3, 4)
    for gap_name, method_name in (
        ("clock-gated-access", "GetClockGatedAccessCount"),
        ("invalid-access", "GetInvalidAccessCount"),
        ("unsupported-feature", "GetUnsupportedFeatureUseCount"),
        ("configuration-violation", "GetConfigurationViolationCount"),
    )
) + tuple(
    (f"TIM{timer}.{gap_name}", f"tim{timer}S {property_name}")
    for timer in (1, 2, 3, 4, 5, 6, 7, 8, 15, 16, 17)
    for gap_name, property_name in (
        ("unsupported-feature", "UnsupportedFeatureWriteCount"),
        ("unsupported-dithering", "UnsupportedDitheringCount"),
        ("unsupported-register-access", "UnsupportedRegisterAccessCount"),
    )
)


def monitor_integer(backend: RenodeBackend, command: str) -> int:
    output = backend._command(command)
    hexadecimal = re.findall(r"0x([0-9A-Fa-f]+)", output)
    if hexadecimal:
        return int(hexadecimal[-1], 16)
    decimal = re.findall(r"(?<![A-Za-z0-9_])-?[0-9]+(?![A-Za-z0-9_])", output)
    if decimal:
        return int(decimal[-1], 10)
    raise RuntimeError(f"no integer result for {command!r}: {output!r}")


def active_firmware_symbol(pc: int, symbol: str) -> tuple[str, int] | None:
    """Resolve a live image symbol from its linker map without a fixed address.

    The bootloader, application and MicroPython images have distinct BSS
    layouts. A fixed `uwTick` address silently reads stale memory after a handoff,
    so runtime evidence must follow the image containing the paused PC.
    """
    for name, start, end, elf_path, map_path in FIRMWARE_IMAGES:
        if not start <= pc < end:
            continue

        # LTO can fold several input sections into one `.ltrans` block, in
        # which case GNU ld's map omits individual local symbols such as
        # `uwTick`. Prefer the ELF symbol table and retain a map-file fallback
        # for stripped builds.
        if elf_path.is_file():
            try:
                from elftools.elf.elffile import ELFFile

                with elf_path.open("rb") as elf_stream:
                    elf = ELFFile(elf_stream)
                    for section in elf.iter_sections():
                        if not hasattr(section, "get_symbol_by_name"):
                            continue
                        matches = section.get_symbol_by_name(symbol) or []
                        if matches:
                            return name, int(matches[0]["st_value"])
            except (ImportError, OSError, ValueError):
                pass

        if map_path.is_file():
            pattern = re.compile(rf"0x([0-9A-Fa-f]+)\s+{re.escape(symbol)}\s*$")
            for line in map_path.read_text(encoding="utf-8", errors="replace").splitlines():
                if match := pattern.search(line):
                    return name, int(match.group(1), 16)
        return None
    return None


def generated_objects() -> list[tuple[str, str]]:
    peripherals = json.loads(INVENTORY.read_text(encoding="utf-8"))
    canonical_names = {
        str(item["name"]).removeprefix("SEC_")
        for item in peripherals
        if not bool(item["hand_written"])
    }
    return [(name, clean_name(name)) for name in sorted(canonical_names)]


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--seconds", type=float, default=2.0)
    parser.add_argument("--json", action="store_true")
    parser.add_argument(
        "--require-clean",
        action="store_true",
        help="fail if firmware reaches an undefined/forbidden or alternate-view access",
    )
    args = parser.parse_args()
    if args.seconds < 0:
        parser.error("--seconds must be non-negative")

    backend = RenodeBackend(ROOT)
    try:
        backend.start()
        time.sleep(args.seconds)
        backend._command("pause")
        pc = backend.read_pc() or 0
        observations: list[dict[str, int | str]] = []
        for peripheral, object_name in generated_objects():
            reads = monitor_integer(backend, f"{object_name} GetReadCount")
            writes = monitor_integer(backend, f"{object_name} GetWriteCount")
            unsupported = monitor_integer(
                backend, f"{object_name} GetUnsupportedAccessCount"
            )
            ambiguous = monitor_integer(
                backend, f"{object_name} GetAmbiguousAccessCount"
            )
            if reads or writes or unsupported or ambiguous:
                observations.append(
                    {
                        "peripheral": peripheral,
                        "reads": reads,
                        "writes": writes,
                        "unsupported": unsupported,
                        "alternate_view": ambiguous,
                    }
                )

        behavioral_gaps = [
            {"name": name, "count": count}
            for name, command in BEHAVIORAL_GAP_COUNTERS
            if (count := monitor_integer(backend, command)) != 0
        ]

        # Keep enough clock/power state in every runtime report to distinguish
        # a genuinely completed clock tree from firmware parked in a HAL
        # timeout. These are read-only observations of the live bus model.
        clock_power_state: dict[str, int | str] = {
            "cpu_performance_mips": monitor_integer(
                backend, "cpu PerformanceInMips"
            ),
            "nvic_systick_frequency": monitor_integer(backend, "nvic Frequency"),
            "nvic_systick_calib_secure": monitor_integer(
                backend, "nvic ReadDoubleWord 0x1C true"
            ),
            "nvic_systick_calib_nonsecure": monitor_integer(
                backend, "nvic ReadDoubleWord 0x1C false"
            ),
            "nvic_systick_ctrl_secure": monitor_integer(
                backend, "nvic ReadDoubleWord 0x10 true"
            ),
            "nvic_systick_load_secure": monitor_integer(
                backend, "nvic ReadDoubleWord 0x14 true"
            ),
            "nvic_systick_value_secure": monitor_integer(
                backend, "nvic ReadDoubleWord 0x18 true"
            ),
            "rcc_attached_clock_consumers": monitor_integer(
                backend, "rcc GetAttachedClockConsumerMask"
            ),
            "rcc_timer_clock_consumer_count": monitor_integer(
                backend, "rcc GetAttachedTimerClockConsumerCount"
            ),
            "rcc_timer_clock_consumer_mask": monitor_integer(
                backend, "rcc GetAttachedTimerClockConsumerMask"
            ),
            "rcc_reset_fabric_attached": monitor_integer(
                backend, "rcc HasResetFabric"
            ),
            "rcc_reset_fabric_propagated": monitor_integer(
                backend, "rcc GetResetFabricPropagatedResetCount"
            ),
            "rcc_reset_fabric_unresolved": monitor_integer(
                backend, "rcc GetResetFabricUnresolvedTargetCount"
            ),
            "rcc_vendor_hal_reserved_reset_writes": monitor_integer(
                backend, "rcc GetVendorHalReservedResetWriteCount"
            ),
            "rcc_bdcr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x56020CF0"
            ),
            "rcc_csr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x56020CF4"
            ),
            "rcc_watchdog_reset_cause_latches": monitor_integer(
                backend, "rcc WatchdogResetCauseLatchCount"
            ),
            "rcc_last_watchdog_reset_cause": monitor_integer(
                backend, "rcc LastWatchdogResetCause"
            ),
            "iwdg_reset_events": monitor_integer(
                backend, "iwdgS ResetEventCount"
            ),
            "iwdg_lsi_force_requests": monitor_integer(
                backend, "iwdgS LsiForceRequestCount"
            ),
            "wwdg_reset_events": monitor_integer(
                backend, "wwdgS ResetEventCount"
            ),
            "wwdg_pclk_frequency": monitor_integer(
                backend, "wwdgS PclkFrequency"
            ),
            "tim2_apb1_kernel_frequency": monitor_integer(
                backend, "tim2S TimerClockFrequency"
            ),
            "tim1_apb2_kernel_frequency": monitor_integer(
                backend, "tim1S TimerClockFrequency"
            ),
            "rcc_cr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x56020C00"
            ),
            "rcc_cfgr1": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x56020C1C"
            ),
            "rcc_pll1cfgr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x56020C28"
            ),
            "rcc_pll1divr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x56020C34"
            ),
            "rcc_pll1fracr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x56020C38"
            ),
            "pwr_vosr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x5602080C"
            ),
            "pwr_svmsr": monitor_integer(
                backend, "sysbus ReadDoubleWord 0x5602083C"
            ),
        }
        active_tick = active_firmware_symbol(pc, "uwTick")
        if active_tick is not None:
            image_name, address = active_tick
            clock_power_state["firmware_image"] = image_name
            clock_power_state["firmware_uwtick_address"] = address
            clock_power_state["firmware_uwtick"] = monitor_integer(
                backend, f"sysbus ReadDoubleWord 0x{address:08X}"
            )

        report = {
            "pc": pc,
            "lcd_frames": backend.read_lcd_frame_count() or 0,
            "observed_generated_peripherals": observations,
            "unsupported_accesses": sum(
                int(item["unsupported"]) for item in observations
            ),
            "alternate_view_accesses": sum(
                int(item["alternate_view"]) for item in observations
            ),
            "behavioral_gap_counters": behavioral_gaps,
            "behavioral_gap_events": sum(
                int(item["count"]) for item in behavioral_gaps
            ),
            "clock_power_state": clock_power_state,
        }
        if args.json:
            print(json.dumps(report, indent=2))
        else:
            print(f"PC: 0x{int(report['pc']):08X}")
            print(f"LCD frames: {report['lcd_frames']}")
            print(f"Touched generated shells: {len(observations)}")
            for item in observations:
                print(
                    "  {peripheral}: reads={reads} writes={writes} "
                    "unsupported={unsupported} alternate-view={alternate_view}".format(
                        **item
                    )
                )
            print(f"Unsupported accesses: {report['unsupported_accesses']}")
            print(f"Alternate-view accesses: {report['alternate_view_accesses']}")
            print(f"Behavioral gap events: {report['behavioral_gap_events']}")
            for item in behavioral_gaps:
                print(f"  {item['name']}: {item['count']}")
            print(
                "Clock/power state: "
                + ", ".join(
                    f"{name}={value}" if isinstance(value, str) else f"{name}=0x{value:X}"
                    for name, value in clock_power_state.items()
                )
            )

        if args.require_clean and (
            report["unsupported_accesses"]
            or report["alternate_view_accesses"]
            or report["behavioral_gap_events"]
        ):
            return 1
        return 0
    finally:
        backend.close()


if __name__ == "__main__":
    raise SystemExit(main())
