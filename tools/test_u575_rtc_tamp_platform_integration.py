#!/usr/bin/env python3
"""Verify production STM32U575 RTC/TAMP backup-domain integration.

The standalone RTC/TAMP regression owns detailed calendar, alarm, wake-up,
timestamp, tamper-filter and errata coverage.  This companion loads the full
chip with the CPU halted and proves that firmware-visible accesses traverse
PWR.DBPR, RCC.BDCR/APB3, one physical backup domain, both TrustZone aliases,
the real virtual-time oscillator transition and the production IRQ topology.
It never calls the RTC test-only clock setters.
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
PLATFORM = ROOT / "simulator/renode/stm32u575rit6q.repl"
INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
GENERATED_REPL = ROOT / "simulator/renode/generated/stm32u575_svd_windows.repl"
GENERATED_CS = ROOT / "simulator/renode/generated/stm32u575_svd_windows.cs"
MODEL = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5RTCTAMP.cs"
CLOCK_POWER = ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
CLOCK_INTERFACES = (
    ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
)
DEVICE_HEADER = (
    ROOT / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
)
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

PWR_S = 0x56020800
PWR_NS = 0x46020800
RCC_S = 0x56020C00
RTC_S = 0x56007800
RTC_NS = 0x46007800
TAMP_S = 0x56007C00
TAMP_NS = 0x46007C00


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


def parse(output: str, pattern: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(pattern, clean, re.MULTILINE)


def check_static_topology() -> None:
    platform = PLATFORM.read_text(encoding="utf-8")
    required = (
        "BackupDomainWriteEnable -> backupDomain@3",
        "backupDomain: STMCAL.STM32U5_BackupDomain @ none",
        "clockProvider: rcc",
        "rtcS: STMCAL.STM32U5_RTC @ sysbus 0x56007800",
        "rtcNS: STMCAL.STM32U5_RTC @ sysbus 0x46007800",
        "tampS: STMCAL.STM32U5_TAMP @ sysbus 0x56007C00",
        "tampNS: STMCAL.STM32U5_TAMP @ sysbus 0x46007C00",
        "domain: backupDomain",
        "IRQ -> nvic@3",
        "IRQ -> nvic@2",
        "tampIrq: Miscellaneous.CombinedInput @ none",
        "IRQ -> tampIrq@1",
        "IRQ -> tampIrq@0",
        "-> nvic@4",
    )
    missing = [item for item in required if item not in platform]
    if missing:
        raise AssertionError("production RTC/TAMP topology mismatch: " + ", ".join(missing))
    if platform.count("backupDomain: STMCAL.STM32U5_BackupDomain") != 1:
        raise AssertionError("production must instantiate one physical backup domain")

    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    by_name = {item["name"]: item for item in inventory}
    expected = (
        ("RTC", RTC_NS, {2, 3}),
        ("SEC_RTC", RTC_S, {2, 3}),
        ("TAMP", TAMP_NS, {4}),
        ("SEC_TAMP", TAMP_S, {4}),
    )
    for name, base, irqs in expected:
        item = by_name[name]
        if item["base"] != base or item["size"] != 0x400:
            raise AssertionError(f"{name} SVD mapping changed: {item}")
        if not item["hand_written"]:
            raise AssertionError(f"{name} is still a generated window")
        if {irq["value"] for irq in item["interrupts"]} != irqs:
            raise AssertionError(f"{name} IRQ mapping changed")

    generated = GENERATED_REPL.read_text(encoding="utf-8") + "\n" + (
        GENERATED_CS.read_text(encoding="utf-8")
    )
    for name in ("RTC", "TAMP"):
        if f"STM32U575_{name}_SVDWindow" in generated:
            raise AssertionError(f"generated {name} register window remains")

    model = MODEL.read_text(encoding="utf-8")
    clock_power = CLOCK_POWER.read_text(encoding="utf-8")
    interfaces = CLOCK_INTERFACES.read_text(encoding="utf-8")
    evidence = (
        (model, "ISTM32U5BackupDomainClockConsumer"),
        (model, "clockProvider.RegisterBackupDomainClockConsumer(this)"),
        (model, "CanAccessBusLocked"),
        (interfaces, "interface ISTM32U5BackupDomainClockProvider"),
        (clock_power, "ISTM32U5BackupDomainClockProvider"),
        (clock_power, "Ignoring RCC.BDCR write while PWR.DBPR.DBP is clear"),
        (clock_power, "SynchronizeBackupDomainClockConsumerLocked()"),
        (clock_power, "RtcApbEnable = 1U << 21"),
        (clock_power, "Apb3Disable = 1U << 17"),
        (clock_power, "BackupDomainWriteEnable.Set"),
    )
    absent = [needle for source, needle in evidence if needle not in source]
    if absent:
        raise AssertionError("RTC/TAMP integration evidence missing: " + ", ".join(absent))
    forbidden = ("DateTime.Now", "DateTime.UtcNow", "Stopwatch", "Thread.Sleep")
    found = [token for token in forbidden if token in model]
    if found:
        raise AssertionError(f"host-time shortcut in production RTC/TAMP: {found}")

    header = DEVICE_HEADER.read_text(encoding="utf-8")
    header_evidence = {
        "RCC_BDCR_RTCSEL_Pos": 8,
        "RCC_BDCR_RTCEN_Pos": 15,
        "RCC_BDCR_BDRST_Pos": 16,
        "RCC_APB3ENR_RTCAPBEN_Pos": 21,
        "RCC_CFGR3_APB3DIS_Pos": 17,
        "PWR_DBPR_DBP_Pos": 0,
    }
    missing_header = [
        name
        for name, bit in header_evidence.items()
        if not re.search(rf"^#define\s+{name}\s+\({bit}UL\)", header, re.MULTILINE)
    ]
    if missing_header:
        raise AssertionError("U575 backup-domain header drift: " + ", ".join(missing_header))


def make_script(path: Path) -> tuple[list[int], list[bool], list[str]]:
    commands = [
        ":name: STM32U575 production RTC/TAMP integration regression",
        'mach create "stm32u575-rtc-tamp-platform"',
        f"machine LoadPlatformDescription @{PLATFORM}",
        "cpu IsHalted true",
    ]
    numbers: list[int] = []
    booleans: list[bool] = []
    gpios: list[str] = []

    def number(command: str, expected: int) -> None:
        commands.append(command)
        numbers.append(expected)

    def boolean(command: str, expected: bool) -> None:
        commands.append(command)
        booleans.append(expected)

    def gpio(command: str, expected: str) -> None:
        commands.append(command)
        gpios.append(expected)

    def write(address: int, value: int) -> None:
        commands.append(f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}")

    def read(address: int, expected: int) -> None:
        number(f"sysbus ReadDoubleWord 0x{address:08X}", expected)

    # RCC registers one typed consumer. At reset RTCEN and RTCAPBEN are clear,
    # so even the reset ICSR value is invisible on the gated APB interface.
    number("rcc HasAttachedBackupDomainClockConsumer", 1)
    number("rcc GetEffectiveRtcClockFrequency", 0)
    number("rtcS GetTypedClockContractViolationCount", 0)
    boolean("rcc GetRtcEnabled", False)
    boolean("rcc GetRtcApbClockEnabled", False)
    boolean("rtcS GetClockRunning", False)
    boolean("rtcS GetRtcApbClockEnableLevel", False)
    read(RTC_NS + 0x0C, 0)

    # RTCAPBEN is RCC_APB3ENR bit 21. Once open, both aliases expose the one
    # physical reset state. RCC.BDCR remains independently protected by DBP.
    write(RCC_S + 0xA8, 1 << 21)
    boolean("rcc GetRtcApbClockEnabled", True)
    boolean("rtcS GetRtcApbClockEnableLevel", True)
    read(RTC_S + 0x0C, 0x7)
    write(RCC_S + 0xF0, 0x00008200)
    read(RCC_S + 0xF0, 0)
    number("rcc GetBackupDomainWriteProtectionViolationCount", 1)

    # PWR.DBPR drives the backup-domain DBP input. There is no monitor-side
    # SetDbpWriteEnabled call in this production test.
    write(PWR_S + 0x28, 1)
    boolean("pwr BackupDomainWriteEnabled", True)
    boolean("rtcS GetDbpWriteEnabled", True)
    write(TAMP_S + 0x100, 0x11223344)
    read(TAMP_NS + 0x100, 0x11223344)

    # RTCSEL=LSI plus RTCEN forces the real RCC LSI startup. No RTCCLK edge is
    # generated before the public 100-us ready boundary.
    write(RCC_S + 0xF0, 0x00008200)
    number("rtcS GetClockSource", 2)
    number("rcc GetEffectiveRtcClockFrequency", 0)
    boolean("rtcS GetRtcEnableLevel", True)
    boolean("rtcS GetClockRunning", False)
    gpio("rcc LSIReady", "unset")
    commands.append('emulation RunFor "0.000099"')
    number("rcc GetEffectiveRtcClockFrequency", 0)
    number("rtcS GetKernelEdgeCount", 0)
    commands.append('emulation RunFor "0.000001"')
    number("rcc GetEffectiveRtcClockFrequency", 32000)
    number("rtcS GetKernelClockFrequency", 32000)
    boolean("rtcS GetClockRunning", True)
    gpio("rcc LSIReady", "set")
    commands.append('emulation RunFor "0.000032"')
    number("rtcS GetKernelEdgeCount", 1)

    # RTCSEL locks after its first non-zero selection. Trying LSE cannot alter
    # the running LSI domain until BDRST is asserted.
    write(RCC_S + 0xF0, 0x00008101)
    number("rtcS GetClockSource", 2)
    number("rcc GetEffectiveRtcClockFrequency", 32000)

    # Clearing DBP through the non-secure PWR alias immediately protects both
    # RTC/TAMP aliases without destroying retained data.
    write(PWR_NS + 0x28, 0)
    boolean("pwr BackupDomainWriteEnabled", False)
    boolean("rtcS GetDbpWriteEnabled", False)
    write(TAMP_NS + 0x100, 0xA5A5A5A5)
    read(TAMP_S + 0x100, 0x11223344)
    number("rtcS GetDbpWriteViolationCount", 1)
    write(PWR_NS + 0x28, 1)

    # CFGR3.APB3DIS closes the interface while the RTCCLK state keeps running;
    # reopening it reveals the same retained word.
    write(RCC_S + 0x24, 1 << 17)
    boolean("rtcS GetRtcApbClockEnableLevel", False)
    boolean("rtcS GetClockRunning", True)
    read(TAMP_NS + 0x100, 0)
    write(RCC_S + 0x24, 0)
    boolean("rtcS GetRtcApbClockEnableLevel", True)
    read(TAMP_NS + 0x100, 0x11223344)

    # BDRST is the only backup-domain reset path. It stops access and erases
    # retained state, then permits a fresh RTCSEL choice after deassertion.
    write(RCC_S + 0xF0, 1 << 16)
    boolean("rtcS GetBackupDomainResetAsserted", True)
    boolean("rtcS GetClockRunning", False)
    read(TAMP_NS + 0x100, 0)
    write(RCC_S + 0xF0, 0)
    boolean("rtcS GetBackupDomainResetAsserted", False)
    read(TAMP_NS + 0x100, 0)
    write(RCC_S + 0xF0, 0x00008200)
    commands.append('emulation RunFor "0.000100"')
    number("rtcS GetClockSource", 2)
    boolean("rtcS GetClockRunning", True)

    # A real external TAMP1 edge reaches the shared physical status and the
    # non-secure attribution output. Static checks above prove both TAMP
    # outputs converge on architectural NVIC IRQ4.
    write(TAMP_S + 0x2C, 1)
    write(TAMP_S + 0x00, 1)
    commands.append("tampS OnGPIO 0 true")
    read(TAMP_S + 0x30, 1)
    read(TAMP_NS + 0x34, 1)
    gpio("tampNS IRQ", "set")
    gpio("tampS IRQ", "unset")
    number("rtcS GetConfirmedTamperCount", 1)
    write(TAMP_NS + 0x3C, 1)
    gpio("tampNS IRQ", "unset")
    number("rtcS GetTypedClockContractViolationCount", 0)

    commands.append("quit")
    path.write_text("\n".join(commands) + "\n", encoding="utf-8")
    return numbers, booleans, gpios


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()
    check_static_topology()

    with tempfile.TemporaryDirectory(prefix="stmcal-rtc-tamp-platform-") as directory:
        temporary = Path(directory)
        script = temporary / "test.resc"
        expected_numbers, expected_booleans, expected_gpios = make_script(script)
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
            timeout=60,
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
            f"production RTC/TAMP integration failed (exit={result.returncode}):\n"
            f"{output[-24000:]}"
        )

    numbers = [
        int(item, 16 if item.lower().startswith("0x") else 10)
        for item in parse(output, r"^\s*(0x[0-9A-Fa-f]+|-?[0-9]+)\s*$")
    ]
    booleans = [
        item == "True" for item in parse(output, r"^\s*(True|False)\s*$")
    ]
    gpios = parse(output, r"^GPIO:\s*(set|unset)\s*$")
    if numbers != expected_numbers:
        raise AssertionError(
            f"production RTC/TAMP numeric mismatch:\nexpected={expected_numbers}\n"
            f"actual={numbers}\n{output[-20000:]}"
        )
    if booleans != expected_booleans:
        raise AssertionError(
            f"production RTC/TAMP boolean mismatch:\nexpected={expected_booleans}\n"
            f"actual={booleans}\n{output[-20000:]}"
        )
    if gpios != expected_gpios:
        raise AssertionError(
            f"production RTC/TAMP GPIO mismatch:\nexpected={expected_gpios}\n"
            f"actual={gpios}\n{output[-20000:]}"
        )
    print(
        "u575-rtc-tamp-platform PASS: physical=1 aliases=4 DBP=live "
        "RTCAPB=live RTCSEL=locked LSI=100us RTCCLK=virtual BDRST=retained "
        "IRQ=2/3/4"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
