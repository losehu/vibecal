#!/usr/bin/env python3
"""Standalone STM32U575 GTZC1/GTZC2 TZSC/TZIC regression.

The Renode fixture uses paired secure/non-secure register frontends sharing
one controller state.  Cortex-M33 snippets exercise privilege-sensitive writes,
and real STM32U5_MPCBBMemory violation pulses feed the documented TZIC SRAM1
and SRAM4 inputs.  No firmware PC/address callback or state hook is used.
"""

from __future__ import annotations

import argparse
import os
import re
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from simulator.renode_bridge import (  # noqa: E402
    RenodeMonitorError,
    _last_hex_value,
    _strip_telnet_and_ansi,
)


TZSC1_NS = 0x40032400
TZIC1_NS = 0x40032800
TZSC1_S = 0x50032400
TZIC1_S = 0x50032800
TZSC2_NS = 0x46023000
TZIC2_NS = 0x46023400
TZSC2_S = 0x56023000
TZIC2_S = 0x56023400

CR = 0x00
SECCFGR1 = 0x10
SECCFGR2 = 0x14
SECCFGR3 = 0x18
PRIVCFGR1 = 0x20
PRIVCFGR2 = 0x24
PRIVCFGR3 = 0x28

IER1 = 0x00
IER2 = 0x04
IER3 = 0x08
IER4 = 0x0C
SR1 = 0x10
SR2 = 0x14
SR3 = 0x18
SR4 = 0x1C
FCR1 = 0x20
FCR2 = 0x24
FCR3 = 0x28
FCR4 = 0x2C

GTZC1_ATTRIBUTE_MASKS = (0x000FFFFF, 0x000001FF, 0x007F37FF)
GTZC1_EVENT_MASKS = (0x000FFFFF, 0x000001FF, 0x007F37FF, 0x3F0FC007)
GTZC2_ATTRIBUTE_MASKS = (0x00001BFF,)
GTZC2_EVENT_MASKS = (0x00001BFF, 0x0300C07F)

GTZC1_TZSC_EVENT = 3 * 32 + 14
GTZC1_TZIC_EVENT = 3 * 32 + 15
GTZC1_SRAM1_EVENT = 3 * 32 + 24
GTZC2_TZSC_EVENT = 1 * 32 + 14
GTZC2_TZIC_EVENT = 1 * 32 + 15
GTZC2_SRAM4_EVENT = 1 * 32 + 24

CODE_SRAM = 0x21000000
SRAM1 = 0x20000000
SRAM4 = 0x28000000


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


class GTZCBackend:
    def __init__(self, root: Path, renode: str) -> None:
        self.root = root
        self.renode = renode
        self.temporary = tempfile.TemporaryDirectory(prefix="stmcal-gtzc-")
        self.directory = Path(self.temporary.name)
        self.port = self._free_port()
        self.process: subprocess.Popen[bytes] | None = None
        self.socket: socket.socket | None = None
        self.log_path = self.directory / "renode.log"
        self.log_file = None

    def start(self) -> None:
        platform = self.directory / "gtzc_test.repl"
        script = self.directory / "gtzc_test.resc"
        config = self.directory / "renode.config"
        model = (
            self.root
            / "simulator/renode/peripherals/STMCAL_STM32U5GTZCController.cs"
        ).resolve()
        mpcbb = (
            self.root / "simulator/renode/peripherals/STMCAL_STM32U5GTZC.cs"
        ).resolve()
        mpcbb_memory = (
            self.root
            / "simulator/renode/peripherals/STMCAL_STM32U5MPCBBMemory.cs"
        ).resolve()
        make_config(config, self.directory / "history")
        platform.write_text(
            f"""nvic: IRQControllers.NVIC @ {{
        sysbus new Bus.BusPointRegistration {{ address: 0xE000E000; cpu: cpu }};
        sysbus new Bus.BusMultiRegistration {{ address: 0xE002E000; size: 0x1000; region: \"NonSecure\"; cpu: cpu }}
    }}
    systickFrequency: 160000000
    priorityMask: 0xF0
    IRQ -> cpu@0

cpu: CPU.CortexM @ sysbus
    cpuType: \"cortex-m33\"
    nvic: nvic
    enableTrustZone: true
    IDAUEnabled: true
    numberOfSAURegions: 8
    numberOfIDAURegions: 9

gtzcIrq: Miscellaneous.CombinedInput @ none
    numberOfInputs: 2
    -> nvic@8

codeSram: Memory.MappedMemory @ sysbus 0x21000000
    size: 0x1000

tzic1S: STMCAL.STM32U5_GTZC_TZIC @ sysbus 0x50032800
    instance: 1
    secureAlias: true
    preinit:
        include @{model}
    IRQ -> gtzcIrq@0

tzic1NS: STMCAL.STM32U5_GTZC_TZIC @ sysbus 0x40032800
    instance: 1
    secureAlias: false
    sharedController: tzic1S

tzsc1S: STMCAL.STM32U5_GTZC_TZSC @ sysbus 0x50032400
    instance: 1
    secureAlias: true
    interruptController: tzic1S

tzsc1NS: STMCAL.STM32U5_GTZC_TZSC @ sysbus 0x40032400
    instance: 1
    secureAlias: false
    sharedController: tzsc1S

tzic2S: STMCAL.STM32U5_GTZC_TZIC @ sysbus 0x56023400
    instance: 2
    secureAlias: true
    IRQ -> gtzcIrq@1

tzic2NS: STMCAL.STM32U5_GTZC_TZIC @ sysbus 0x46023400
    instance: 2
    secureAlias: false
    sharedController: tzic2S

tzsc2S: STMCAL.STM32U5_GTZC_TZSC @ sysbus 0x56023000
    instance: 2
    secureAlias: true
    interruptController: tzic2S

tzsc2NS: STMCAL.STM32U5_GTZC_TZSC @ sysbus 0x46023000
    instance: 2
    secureAlias: false
    sharedController: tzsc2S

mpcbb1: STMCAL.STM32U5_MPCBB @ sysbus 0x50032C00
    superblocks: 12
    trustZoneEnabled: true
    preinit:
        include @{mpcbb}

sram1: STMCAL.STM32U5_MPCBBMemory @ sysbus 0x20000000
    size: 0x30000
    controller: mpcbb1
    preinit:
        include @{mpcbb_memory}
    SecurityViolation -> tzic1S@{GTZC1_SRAM1_EVENT}

mpcbb4: STMCAL.STM32U5_MPCBB @ sysbus 0x56023800
    superblocks: 1
    trustZoneEnabled: true

sram4: STMCAL.STM32U5_MPCBBMemory @ sysbus 0x28000000
    size: 0x4000
    controller: mpcbb4
    SecurityViolation -> tzic2S@{GTZC2_SRAM4_EVENT}
""",
            encoding="utf-8",
        )
        script.write_text(
            f""":name: STM32U575 GTZC regression
using sysbus
mach create \"stmcal-u575\"
machine LoadPlatformDescription @{platform}
cpu SetIDAURegion 0 0x00000000 0x07FFFFFF true false
cpu SetIDAURegion 1 0x08000000 0x0BFFFFFF true false
cpu SetIDAURegion 2 0x0C000000 0x0FFFFFFF true true
cpu SetIDAURegion 3 0x10000000 0x1FFFFFFF true false
cpu SetIDAURegion 4 0x20000000 0x2FFFFFFF true false
cpu SetIDAURegion 5 0x30000000 0x3FFFFFFF true true
cpu SetIDAURegion 6 0x40000000 0x4FFFFFFF true false
cpu SetIDAURegion 7 0x50000000 0x5FFFFFFF true true
cpu SetIDAURegion 8 0x60000000 0xDFFFFFFF true false
""",
            encoding="utf-8",
        )

        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            self.directory / "bundle"
        )
        self.log_file = self.log_path.open("wb")
        self.process = subprocess.Popen(
            [
                self.renode,
                "--plain",
                "--disable-xwt",
                "--port",
                str(self.port),
                "--config",
                str(config),
                str(script),
            ],
            cwd=self.root,
            env=environment,
            stdout=self.log_file,
            stderr=subprocess.STDOUT,
        )
        try:
            self.socket = self._connect()
            self._recv_until("(stmcal-u575)", 20.0)
        except Exception:
            detail = self.log_tail()
            raise RenodeMonitorError(
                f"could not start GTZC fixture:\n{detail}"
            )

    def close(self) -> None:
        if self.socket is not None:
            try:
                self.socket.sendall(b"quit\n")
                self.socket.close()
            except OSError:
                pass
            self.socket = None
        if self.process is not None and self.process.poll() is None:
            self.process.terminate()
            try:
                self.process.wait(timeout=2)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait(timeout=2)
        if self.log_file is not None:
            self.log_file.close()
            self.log_file = None
        self.temporary.cleanup()

    def command(self, command: str, timeout: float = 3.0) -> str:
        return self.batch([command], timeout)

    def batch(self, commands: list[str], timeout: float = 3.0) -> str:
        if self.socket is None:
            raise RenodeMonitorError("monitor is not connected")
        self.socket.sendall(("\n".join(commands) + "\n").encode())
        output = self._recv_prompts(len(commands), timeout)
        if "There was an error executing command" in output:
            raise RenodeMonitorError(output)
        return output

    def load_binary(self, name: str, data: bytes, address: int) -> None:
        path = self.directory / name
        path.write_bytes(data)
        self.command(f"sysbus LoadBinary @{path} 0x{address:08X}")

    def log_tail(self, length: int = 8000) -> str:
        if self.log_file is not None:
            self.log_file.flush()
        try:
            return self.log_path.read_text("utf-8", errors="replace")[-length:]
        except OSError:
            return ""

    def _connect(self) -> socket.socket:
        deadline = time.monotonic() + 10
        last_error = None
        while time.monotonic() < deadline:
            try:
                connection = socket.create_connection(
                    ("127.0.0.1", self.port), timeout=0.4
                )
                connection.settimeout(0.4)
                return connection
            except OSError as error:
                last_error = error
                time.sleep(0.1)
        raise RenodeMonitorError(f"monitor connection failed: {last_error}")

    def _recv_until(self, marker: str, timeout: float) -> str:
        deadline = time.monotonic() + timeout
        output = ""
        while time.monotonic() < deadline:
            try:
                chunk = self.socket.recv(65536) if self.socket else b""
            except socket.timeout:
                continue
            if not chunk:
                break
            output += _strip_telnet_and_ansi(chunk)
            if marker in output:
                return output
        raise RenodeMonitorError(f"timeout waiting for {marker}: {output[-500:]}")

    def _recv_prompts(self, count: int, timeout: float) -> str:
        deadline = time.monotonic() + timeout
        output = ""
        while time.monotonic() < deadline:
            try:
                chunk = self.socket.recv(65536) if self.socket else b""
            except socket.timeout:
                continue
            if not chunk:
                break
            output += _strip_telnet_and_ansi(chunk)
            if output.count("(stmcal-u575)") >= count:
                return output
        raise RenodeMonitorError(f"monitor prompt timeout: {output[-500:]}")

    @staticmethod
    def _free_port() -> int:
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            return int(probe.getsockname()[1])


def read_u32(backend: GTZCBackend, address: int) -> int:
    return _last_hex_value(
        backend.command(f"sysbus ReadDoubleWord 0x{address:08X}")
    )


def write_u32(backend: GTZCBackend, address: int, value: int) -> None:
    backend.command(
        f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}"
    )


def monitor_integer(backend: GTZCBackend, command: str) -> int:
    output = backend.command(command)
    hex_values = re.findall(r"0x([0-9A-Fa-f]+)", output)
    if hex_values:
        return int(hex_values[-1], 16)
    decimal = re.findall(r"(?<![A-Za-z0-9_])-?\d+(?![A-Za-z0-9_])", output)
    if decimal:
        return int(decimal[-1])
    raise AssertionError(f"no integer in output for {command!r}: {output!r}")


def monitor_bool(backend: GTZCBackend, command: str) -> bool:
    output = backend.command(command).lower()
    values = re.findall(r"\b(true|false)\b", output)
    if values:
        return values[-1] == "true"
    raise AssertionError(f"no boolean in output for {command!r}: {output!r}")


def irq_is_set(backend: GTZCBackend, name: str) -> bool:
    output = backend.command(f"{name} IRQ").lower()
    if "gpio: set" in output:
        return True
    if "gpio: unset" in output:
        return False
    raise AssertionError(f"missing GPIO level: {output!r}")


def secure_nvic_pending(backend: GTZCBackend, irq: int) -> bool:
    offset = 0x200 + 4 * (irq // 32)
    output = backend.command(f"nvic ReadDoubleWord 0x{offset:X} true")
    return bool(_last_hex_value(output) & (1 << (irq % 32)))


def clear_secure_nvic_pending(backend: GTZCBackend, irq: int) -> None:
    offset = 0x280 + 4 * (irq // 32)
    backend.command(
        f"nvic WriteDoubleWord 0x{offset:X} 0x{1 << (irq % 32):08X} true"
    )


def event_location(event: int) -> tuple[int, int]:
    register = event // 32
    bit = event % 32
    return register, 1 << bit


def check_tzic(backend: GTZCBackend) -> None:
    for instance, secure, nonsecure, name, masks in (
        (1, TZIC1_S, TZIC1_NS, "tzic1S", GTZC1_EVENT_MASKS),
        (2, TZIC2_S, TZIC2_NS, "tzic2S", GTZC2_EVENT_MASKS),
    ):
        backend.command(f"{name} Reset")
        assert monitor_integer(backend, f"{name} Size") == 0x400
        for index, mask in enumerate(masks):
            write_u32(backend, secure + 4 * index, 0xFFFFFFFF)
            assert read_u32(backend, secure + 4 * index) == mask
            assert read_u32(backend, secure + 0x10 + 4 * index) == 0
            assert read_u32(backend, secure + 0x20 + 4 * index) == 0

        self_event = GTZC1_TZIC_EVENT if instance == 1 else GTZC2_TZIC_EVENT
        register, bit = event_location(self_event)
        # TZIC is always secure. Any access through its NS frontend is RAZ/WI
        # and latches the instance's own ILA source.
        assert read_u32(backend, nonsecure) == 0
        assert read_u32(backend, secure + 0x10 + 4 * register) & bit
        assert irq_is_set(backend, name)
        assert secure_nvic_pending(backend, 8)
        write_u32(backend, secure + 0x20 + 4 * register, bit)
        assert read_u32(backend, secure + 0x10 + 4 * register) & bit == 0
        assert not irq_is_set(backend, name)
        clear_secure_nvic_pending(backend, 8)

        # SR latching is independent from IER. Enabling an already-pending
        # source asserts IRQ immediately; disabling IER leaves SR intact.
        write_u32(backend, secure + 4 * register, 0)
        assert read_u32(backend, nonsecure) == 0
        assert read_u32(backend, secure + 0x10 + 4 * register) & bit
        assert not irq_is_set(backend, name)
        write_u32(backend, secure + 4 * register, bit)
        assert irq_is_set(backend, name)
        write_u32(backend, secure + 4 * register, 0)
        assert not irq_is_set(backend, name)
        assert read_u32(backend, secure + 0x10 + 4 * register) & bit
        write_u32(backend, secure + 0x20 + 4 * register, bit)
        assert read_u32(backend, secure + 0x10 + 4 * register) & bit == 0
        clear_secure_nvic_pending(backend, 8)

        # SR is read-only, FCR is write-only, and reserved sources do not
        # fabricate status.
        write_u32(backend, secure + 0x10, 0xFFFFFFFF)
        assert read_u32(backend, secure + 0x10) == 0
        before = monitor_integer(backend, f"{name} UnsupportedEventCount")
        backend.command(f"{name} OnGPIO 31 true")
        assert monitor_integer(backend, f"{name} UnsupportedEventCount") == before + 1


def check_tzsc_alias_masks_and_lock(backend: GTZCBackend) -> None:
    for secure, nonsecure, name, masks in (
        (TZSC1_S, TZSC1_NS, "tzsc1S", GTZC1_ATTRIBUTE_MASKS),
        (TZSC2_S, TZSC2_NS, "tzsc2S", GTZC2_ATTRIBUTE_MASKS),
    ):
        backend.command(f"{name} Reset")
        assert monitor_integer(backend, f"{name} Size") == 0x400
        assert read_u32(backend, secure + CR) == 0
        for index, mask in enumerate(masks):
            write_u32(backend, secure + SECCFGR1 + 4 * index, 0xFFFFFFFF)
            write_u32(backend, secure + PRIVCFGR1 + 4 * index, 0xFFFFFFFF)
            assert read_u32(backend, secure + SECCFGR1 + 4 * index) == mask
            assert read_u32(backend, nonsecure + SECCFGR1 + 4 * index) == mask
            assert read_u32(backend, secure + PRIVCFGR1 + 4 * index) == mask
            assert read_u32(backend, nonsecure + PRIVCFGR1 + 4 * index) == mask

        write_u32(backend, secure + CR, 1)
        write_u32(backend, secure + CR, 0)
        assert read_u32(backend, secure + CR) == 1
        write_u32(backend, secure + SECCFGR1, 0)
        write_u32(backend, secure + PRIVCFGR1, 0)
        assert read_u32(backend, secure + SECCFGR1) == masks[0]
        assert read_u32(backend, secure + PRIVCFGR1) == masks[0]
        assert monitor_integer(backend, f"{name} LockedWriteCount") == 2


def check_tzsc_security_events(backend: GTZCBackend) -> None:
    for tzsc_s, tzsc_ns, tzsc_name, tzic_s, tzic_name, event in (
        (
            TZSC1_S,
            TZSC1_NS,
            "tzsc1S",
            TZIC1_S,
            "tzic1S",
            GTZC1_TZSC_EVENT,
        ),
        (
            TZSC2_S,
            TZSC2_NS,
            "tzsc2S",
            TZIC2_S,
            "tzic2S",
            GTZC2_TZSC_EVENT,
        ),
    ):
        backend.command(f"{tzsc_name} Reset")
        backend.command(f"{tzic_name} Reset")
        register, bit = event_location(event)
        write_u32(backend, tzic_s + 4 * register, bit)

        # Attribute registers are publicly readable, but NS writes are denied.
        assert read_u32(backend, tzsc_ns + SECCFGR1) == 0
        assert read_u32(backend, tzic_s + 0x10 + 4 * register) == 0
        write_u32(backend, tzsc_ns + SECCFGR1, 1)
        assert read_u32(backend, tzsc_s + SECCFGR1) == 0
        assert read_u32(backend, tzic_s + 0x10 + 4 * register) == bit
        assert irq_is_set(backend, tzic_name)
        write_u32(backend, tzic_s + 0x20 + 4 * register, bit)

        # CR is secure-privileged. Unlike the explicit public-read attribute
        # registers, its NS read is RAZ and raises the TZSC security ILA.
        assert read_u32(backend, tzsc_ns + CR) == 0
        assert read_u32(backend, tzic_s + 0x10 + 4 * register) == bit
        write_u32(backend, tzic_s + 0x20 + 4 * register, bit)
        expected_illegal = 2

        # MPCWM registers have the same secure-privileged read policy as CR.
        if tzsc_s == TZSC1_S:
            assert read_u32(backend, tzsc_ns + 0x40) == 0
            assert read_u32(backend, tzic_s + 0x10 + 4 * register) == bit
            write_u32(backend, tzic_s + 0x20 + 4 * register, bit)
            expected_illegal += 1
        assert monitor_integer(
            backend, f"{tzsc_name} IllegalAccessCount"
        ) == expected_illegal

        # Security checks precede CR.LCK. A locked legal write is ignored,
        # while a locked NS write still reports the TZSC security ILA.
        write_u32(backend, tzsc_s + CR, 1)
        write_u32(backend, tzsc_s + SECCFGR1, 1)
        assert read_u32(backend, tzic_s + 0x10 + 4 * register) == 0
        write_u32(backend, tzsc_ns + SECCFGR1, 1)
        assert read_u32(backend, tzic_s + 0x10 + 4 * register) == bit
        assert monitor_integer(
            backend, f"{tzsc_name} IllegalAccessCount"
        ) == expected_illegal + 1


def store_program(target: int, value: int) -> bytes:
    assert 0 <= value <= 0xFF
    # ldr r0,[pc,#4]; movs r1,#value; str r1,[r0]; b .; .word target
    return struct.pack("<HHHHI", 0x4801, 0x2100 | value, 0x6001, 0xE7FE, target)


def configure_sau(backend: GTZCBackend, enabled: bool) -> None:
    backend.batch(
        [
            "cpu SetIDAURegion 4 0x20000000 0x2FFFFFFF true false",
            "cpu SetIDAURegion 5 0x30000000 0x3FFFFFFF true true",
            "cpu SetIDAURegion 6 0x40000000 0x4FFFFFFF true false",
            "cpu SetIDAURegion 7 0x50000000 0x5FFFFFFF true true",
            "cpu SAURegionNumber 0",
            "cpu SAURegionBaseAddress 0x20000000",
            "cpu SAURegionLimitAddress 0x2FFFFFE1",
            "cpu SAURegionNumber 1",
            "cpu SAURegionBaseAddress 0x40000000",
            "cpu SAURegionLimitAddress 0x4FFFFFE1",
            f"cpu SAUControl {1 if enabled else 0}",
        ],
        timeout=5,
    )


def run_store(
    backend: GTZCBackend,
    target: int,
    value: int,
    *,
    secure: bool,
    privileged: bool,
) -> None:
    # Each snippet is a standalone debug-probe launch. Resetting the core
    # avoids carrying a prior infinite-loop translation/run state across cases;
    # peripheral and memory state is deliberately left intact.
    backend.command("cpu Reset")
    backend.load_binary("store.bin", store_program(target, value), CODE_SRAM)
    configure_sau(backend, enabled=not secure)
    backend.command("cpu ClearTranslationCache")
    backend.command(f"cpu SecureState {'true' if secure else 'false'}")
    backend.command(f"cpu Control {0 if privileged else 1}")
    backend.command("cpu PRIMASK 1")
    backend.command(f"cpu PC 0x{CODE_SRAM:08X}")
    backend.command("start")
    time.sleep(0.04)
    backend.command("pause")


def check_cpu_bit_permissions(backend: GTZCBackend) -> None:
    backend.command("tzsc1S Reset")
    backend.command("tzic1S Reset")

    # SEC bit 0 is privilege-protected. Secure-unprivileged code cannot set
    # it, but can set bit 1 once PRIV bit 1 is clear.
    write_u32(backend, TZSC1_S + PRIVCFGR1, 1)
    before = monitor_integer(backend, "tzsc1S RestrictedBitWriteCount")
    run_store(
        backend,
        TZSC1_S + SECCFGR1,
        3,
        secure=True,
        privileged=False,
    )
    assert read_u32(backend, TZSC1_S + SECCFGR1) == 2
    assert monitor_integer(backend, "tzsc1S RestrictedBitWriteCount") == before + 1
    assert read_u32(backend, TZIC1_S + SR4) == 0

    # With SEC0=1 and SEC1=0, a Non-secure privileged write can alter PRIV1,
    # not PRIV0. The attempted secure-bit change also raises TZSC1 ILA.
    backend.command("cpu Reset")
    write_u32(backend, TZSC1_S + SECCFGR1, 1)
    write_u32(backend, TZSC1_S + PRIVCFGR1, 0)
    register, bit = event_location(GTZC1_TZSC_EVENT)
    write_u32(backend, TZIC1_S + 4 * register, bit)
    run_store(
        backend,
        TZSC1_NS + PRIVCFGR1,
        3,
        secure=False,
        privileged=True,
    )
    assert read_u32(backend, TZSC1_S + PRIVCFGR1) == 2
    assert read_u32(backend, TZIC1_S + 0x10 + 4 * register) & bit
    assert monitor_bool(backend, "tzsc1S IsPeripheralSecure 0")
    assert not monitor_bool(
        backend, "tzsc1S CanAccessPeripheral 0 false true"
    )
    assert monitor_bool(
        backend, "tzsc1S CanAccessPeripheral 0 true true"
    )
    assert monitor_bool(backend, "tzsc1S IsPeripheralPrivileged 1")

    # Security denial has priority over privilege denial and CR.LCK. The
    # NS-unprivileged attempt to alter secure PRIV0 remains an ILA, while the
    # register is unchanged because the transaction is also unprivileged.
    write_u32(backend, TZIC1_S + 0x20 + 4 * register, bit)
    write_u32(backend, TZSC1_S + CR, 1)
    run_store(
        backend,
        TZSC1_NS + PRIVCFGR1,
        3,
        secure=False,
        privileged=False,
    )
    assert read_u32(backend, TZSC1_S + PRIVCFGR1) == 2
    assert read_u32(backend, TZIC1_S + 0x10 + 4 * register) & bit


def check_watermarks(backend: GTZCBackend) -> None:
    backend.command("tzsc1S Reset")
    # U575 implements x1 A/B, x2 A/B, x3 A, x4 A and x5 A/B. External
    # resources have 2048 128-KiB units; BKPSRAM has 64 32-byte units.
    regions = (
        (0x40, 0x44, 2048),
        (0x48, 0x4C, 2048),
        (0x50, 0x54, 2048),
        (0x58, 0x5C, 2048),
        (0x60, 0x64, 2048),
        (0x70, 0x74, 64),
        (0x80, 0x84, 2048),
        (0x88, 0x8C, 2048),
    )
    for configuration, watermark, units in regions:
        # Starting in the final unit forces LENGTH to saturate to one.
        write_u32(
            backend,
            TZSC1_S + watermark,
            (0xFFF << 16) | (units - 1),
        )
        assert read_u32(backend, TZSC1_S + watermark) == (
            (1 << 16) | (units - 1)
        )
        write_u32(backend, TZSC1_S + configuration, 0xFFFFFFFF)
        assert read_u32(backend, TZSC1_S + configuration) == 0x303

        # SRLOCK is sticky and freezes its own CFGR/range pair.
        write_u32(backend, TZSC1_S + watermark, 0)
        write_u32(backend, TZSC1_S + configuration, 0)
        assert read_u32(backend, TZSC1_S + watermark) == (
            (1 << 16) | (units - 1)
        )
        assert read_u32(backend, TZSC1_S + configuration) == 0x303

    # x3/x4 have no B sub-region, x6 is absent, and GTZC2 has no MPCWM.
    for offset in (0x68, 0x6C, 0x78, 0x7C, 0x90, 0x94, 0x98, 0x9C):
        write_u32(backend, TZSC1_S + offset, 0xFFFFFFFF)
        assert read_u32(backend, TZSC1_S + offset) == 0
    assert read_u32(backend, TZSC2_S + 0x40) == 0

    # Programming LENGTH=0 automatically disables the corresponding SREN.
    backend.command("tzsc1S Reset")
    write_u32(backend, TZSC1_S + 0x44, 1 << 16)
    write_u32(backend, TZSC1_S + 0x40, 0x301)
    assert read_u32(backend, TZSC1_S + 0x40) == 0x301
    write_u32(backend, TZSC1_S + 0x44, 0)
    assert read_u32(backend, TZSC1_S + 0x40) == 0x300


def check_mpcbb_violation_wiring(backend: GTZCBackend) -> None:
    for tzic_s, tzic_name, source, target in (
        (TZIC1_S, "tzic1S", GTZC1_SRAM1_EVENT, SRAM1),
        (TZIC2_S, "tzic2S", GTZC2_SRAM4_EVENT, SRAM4),
    ):
        backend.command(f"{tzic_name} Reset")
        register, bit = event_location(source)
        write_u32(backend, tzic_s + 4 * register, bit)
        # Both MPCBB instances reset secure. A real Non-secure CPU store is
        # blocked by the SRAM target and emits its SecurityViolation pulse.
        run_store(
            backend,
            target,
            0x5A,
            secure=False,
            privileged=True,
        )
        assert read_u32(backend, target) == 0
        observed_status = read_u32(
            backend, tzic_s + 0x10 + 4 * register
        )
        if observed_status & bit == 0:
            sram_name = "sram1" if target == SRAM1 else "sram4"
            raise AssertionError(
                f"{sram_name} violation did not reach {tzic_name}: "
                f"security_violations={monitor_integer(backend, f'{sram_name} SecurityViolationCount')}, "
                f"tzic_events={monitor_integer(backend, f'{tzic_name} IllegalAccessEventCount')}, "
                f"last_event={monitor_integer(backend, f'{tzic_name} LastEventInput')}, "
                f"unsupported={monitor_integer(backend, f'{tzic_name} UnsupportedEventCount')}, "
                f"status=0x{observed_status:08X}, "
                f"pc=0x{monitor_integer(backend, 'cpu PC'):08X}, "
                f"cfsr=0x{monitor_integer(backend, 'cpu FaultStatus'):08X}, "
                f"sfsr=0x{monitor_integer(backend, 'cpu SecureFaultStatus'):08X}, "
                f"mpcbb_sec=0x{read_u32(backend, (0x50032D00 if target == SRAM1 else 0x56023900)):08X}"
            )
        assert irq_is_set(backend, tzic_name)
        write_u32(backend, tzic_s + 0x20 + 4 * register, bit)
        assert not irq_is_set(backend, tzic_name)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    backend = GTZCBackend(ROOT, args.renode)
    try:
        backend.start()
        assert "1.16.1" in backend.command("version")
        check_tzic(backend)
        check_tzsc_alias_masks_and_lock(backend)
        check_tzsc_security_events(backend)
        check_cpu_bit_permissions(backend)
        check_watermarks(backend)
        check_mpcbb_violation_wiring(backend)
        print(
            "u575-gtzc PASS: TZSC1/2 aliases masks permissions locks "
            "MPCWM TZIC W1C IRQ MPCBB-SRAM wiring"
        )
        return 0
    except Exception:
        if args.show_output:
            print(backend.log_tail(), file=sys.stderr)
        raise
    finally:
        backend.close()


if __name__ == "__main__":
    raise SystemExit(main())
