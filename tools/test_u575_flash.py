#!/usr/bin/env python3
"""Strict STM32U575 embedded-Flash regression for Renode 1.16.1.

The fixture intentionally contains only a Cortex-M33, its NVIC, the physical
2-MiB Flash array, the secure/non-secure FLASH register views and one aliased
SRAM.  Programming tests use documented register/key sequences.  The two CPU
checks execute real Thumb instructions: one program runs from SRAM and issues
the Flash bus writes, and another is fetched from the modeled Flash array.

There are no PC callbacks, firmware-address hooks or writes that inject an
expected post-operation Flash value.  Host ``LoadBinary`` is used only where it
is itself the behavior under test, or to install executable test code while the
core is halted (the same operation a debug probe performs).
"""

from __future__ import annotations

import argparse
import os
import re
import shutil
import struct
import subprocess
import sys
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from simulator.renode_bridge import (  # noqa: E402
    RENODE_READY_PROMPT,
    RenodeBackend,
    RenodeMonitorError,
    _last_hex_value,
)


FLASH_NS = 0x08000000
FLASH_S = 0x0C000000
FLASH_SIZE = 0x200000
FLASH_NS_REG = 0x40022000
FLASH_S_REG = 0x50022000
SRAM_NS = 0x20000000

FLASH_ACR = 0x00
FLASH_NSKEYR = 0x08
FLASH_SECKEYR = 0x0C
FLASH_NSSR = 0x20
FLASH_SECSR = 0x24
FLASH_NSCR = 0x28
FLASH_SECCR = 0x2C

KEY1 = 0x45670123
KEY2 = 0xCDEF89AB

SR_EOP = 1 << 0
SR_OPERR = 1 << 1
SR_PGSERR = 1 << 7
SR_WDW = 1 << 17

CR_PG = 1 << 0
CR_PER = 1 << 1
CR_PNB_SHIFT = 3
CR_BWR = 1 << 14
CR_STRT = 1 << 16
CR_EOPIE = 1 << 24
CR_ERRIE = 1 << 25
CR_OPTLOCK = 1 << 30
CR_LOCK = 1 << 31


# Cortex-M33 Thumb program assembled for Armv8-M Mainline.  It unlocks NS
# Flash, selects 128-bit programming, writes four consecutive words to
# 0x08030000, stores a completion marker in SRAM, and loops.  The secure case
# patches only the literal addresses (not instructions or expected results).
SRAM_FLASH_PROGRAM = bytes.fromhex(
    "0a480b4901600b4901600b480b4901600b480c4901600c4941600c498160"
    "0c49c1600c480c490160fee700000820024023016745ab89efcd28200240"
    "01000001000003084433221188776655ccbbaa9900ffeedd000100205a5a"
    "a5a5"
)
PROGRAM_WORDS = (0x11223344, 0x55667788, 0x99AABBCC, 0xDDEEFF00)
PROGRAM_MARKER = 0xA5A55A5A


# ldr r0, [pc, #4]; movs r1, #0x5a; str r1, [r0]; b .; .word marker
FLASH_FETCH_MARKER = SRAM_NS + 0x400
FLASH_FETCH_PROGRAM = bytes.fromhex("01485a210160fee700040020")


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


class FlashBackend(RenodeBackend):
    """Renode monitor bridge that boots the Flash-only test platform."""

    def __init__(self, root_dir: Path, renode: str) -> None:
        super().__init__(root_dir)
        self.renode = renode
        self.log_path = Path(self.temp_dir.name) / "renode.log"
        self._log_file = None

    def start(self, initial_pressed_codes: set[int] | None = None) -> None:
        del initial_pressed_codes
        if self.running:
            return

        temporary = Path(self.temp_dir.name)
        platform = temporary / "stm32u575_flash_test.repl"
        script = temporary / "stm32u575_flash_test.resc"
        config = temporary / "renode.config"
        model = (
            self.root_dir
            / "simulator/renode/peripherals/STMCAL_STM32U5Flash.cs"
        ).resolve()
        make_config(config, temporary / "history")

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

flash: STMCAL.STM32U5_FlashArray @ {{
        sysbus new Bus.BusRangeRegistration {{ address: 0x08000000; size: 0x200000 }};
        sysbus new Bus.BusRangeRegistration {{ address: 0x0C000000; size: 0x200000 }}
    }}
    size: 0x200000
    preinit:
        include @{model}

sram: Memory.MappedMemory @ {{
        sysbus new Bus.BusRangeRegistration {{ address: 0x20000000; size: 0x10000 }};
        sysbus new Bus.BusRangeRegistration {{ address: 0x30000000; size: 0x10000 }}
    }}
    size: 0x10000

flashNS: STMCAL.STM32U5_FlashRegisters @ sysbus 0x40022000
    flash: flash
    secureAlias: false
    IRQ -> nvic@6

flashS: STMCAL.STM32U5_FlashRegisters @ sysbus 0x50022000
    flash: flash
    secureAlias: true
    IRQ -> nvic@7
""",
            encoding="utf-8",
        )
        script.write_text(
            f""":name: STM32U575 Flash regression
using sysbus
mach create \"stmcal-u575\"
machine LoadPlatformDescription @{platform}

# Match the fixed STM32U575 IDAU aliases used by the production platform.
cpu SetIDAURegion 0 0x00000000 0x07FFFFFF true false
cpu SetIDAURegion 1 0x08000000 0x0BFFFFFF true false
cpu SetIDAURegion 2 0x0C000000 0x0FFFFFFF true true
cpu SetIDAURegion 3 0x10000000 0x1FFFFFFF true false
cpu SetIDAURegion 4 0x20000000 0x2FFFFFFF true false
cpu SetIDAURegion 5 0x30000000 0x3FFFFFFF true true
cpu SetIDAURegion 6 0x40000000 0x4FFFFFFF true false
cpu SetIDAURegion 7 0x50000000 0x5FFFFFFF true true
cpu SetIDAURegion 8 0x60000000 0xDFFFFFFF true false

# The SAU must agree with the fixed IDAU before a Non-secure core can fetch
# from SRAM and touch the Non-secure Flash/register aliases.
cpu SAURegionNumber 0
cpu SAURegionBaseAddress 0x08000000
cpu SAURegionLimitAddress 0x0BFFFFE1
cpu SAURegionNumber 1
cpu SAURegionBaseAddress 0x20000000
cpu SAURegionLimitAddress 0x2FFFFFE1
cpu SAURegionNumber 2
cpu SAURegionBaseAddress 0x40000000
cpu SAURegionLimitAddress 0x4FFFFFE1
cpu SAUControl 1

# Renode invokes this macro for a system reset.  Flash.Reset is intentionally
# non-destructive; the register frontends reset controller/key/IRQ state.
macro reset
\"\"\"
    flash Reset
    flashNS Reset
    flashS Reset
    sram Reset
    nvic Reset
    cpu Reset
\"\"\"
""",
            encoding="utf-8",
        )

        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            temporary / "bundle"
        )
        self._log_file = self.log_path.open("wb")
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
            cwd=self.root_dir,
            env=environment,
            stdout=self._log_file,
            stderr=subprocess.STDOUT,
        )
        try:
            self.socket = self._connect()
            self._recv_until(RENODE_READY_PROMPT, timeout=20.0)
        except Exception:
            self._close_log()
            detail = self.log_path.read_text("utf-8", errors="replace")
            raise RenodeMonitorError(
                f"could not start Flash test platform:\n{detail[-6000:]}"
            )

    def close(self) -> None:
        self.stop()
        self._close_log()
        self.temp_dir.cleanup()

    def _close_log(self) -> None:
        if self._log_file is not None:
            self._log_file.close()
            self._log_file = None

    def load_binary(self, name: str, data: bytes, address: int) -> None:
        path = Path(self.temp_dir.name) / name
        path.write_bytes(data)
        self._command(f"sysbus LoadBinary @{path} 0x{address:08X}")

    def log_tail(self, length: int = 6000) -> str:
        if self._log_file is not None:
            self._log_file.flush()
        try:
            return self.log_path.read_text("utf-8", errors="replace")[-length:]
        except OSError:
            return ""


def read_u32(backend: FlashBackend, address: int) -> int:
    return _last_hex_value(
        backend._command(f"sysbus ReadDoubleWord 0x{address:08X}")
    )


def write_u32(backend: FlashBackend, address: int, value: int) -> None:
    backend._command(
        f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}"
    )


def monitor_integer(backend: FlashBackend, command: str) -> int:
    output = backend._command(command)
    hexadecimal = re.findall(r"0x([0-9A-Fa-f]+)", output)
    if hexadecimal:
        return int(hexadecimal[-1], 16)
    decimal = re.findall(r"(?<![A-Za-z0-9_])-?[0-9]+(?![A-Za-z0-9_])", output)
    if decimal:
        return int(decimal[-1], 10)
    raise AssertionError(f"no integer result for {command!r}: {output!r}")


def irq_is_set(backend: FlashBackend, peripheral: str) -> bool:
    output = backend._command(f"{peripheral} IRQ").lower()
    if "gpio: set" in output:
        return True
    if "gpio: unset" in output:
        return False
    raise AssertionError(f"no GPIO level in {peripheral} IRQ output: {output!r}")


def unlock_nonsecure(backend: FlashBackend) -> None:
    write_u32(backend, FLASH_NS_REG + FLASH_NSKEYR, KEY1)
    write_u32(backend, FLASH_NS_REG + FLASH_NSKEYR, KEY2)
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSCR) & CR_LOCK == 0


def check_erased_aliases_host_load_and_reset(backend: FlashBackend) -> None:
    assert monitor_integer(backend, "flash Size") == FLASH_SIZE
    for offset in (0, 4, 0xFFFFC, 0x100000, FLASH_SIZE - 4):
        assert read_u32(backend, FLASH_NS + offset) == 0xFFFFFFFF
        assert read_u32(backend, FLASH_S + offset) == 0xFFFFFFFF

    assert read_u32(backend, FLASH_NS_REG + FLASH_NSCR) == (
        CR_LOCK | CR_OPTLOCK
    )
    assert read_u32(backend, FLASH_S_REG + FLASH_SECCR) == CR_LOCK
    assert read_u32(backend, FLASH_NS_REG + FLASH_SECCR) == 0

    # A monitor narrow write is a guest/debug bus write and must not silently
    # behave like an image loader while PG is clear.
    write_u32(backend, FLASH_NS + 0x1000, 0x00000000)
    assert read_u32(backend, FLASH_NS + 0x1000) == 0xFFFFFFFF
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) & SR_PGSERR
    write_u32(backend, FLASH_NS_REG + FLASH_NSSR, SR_PGSERR)

    host_image = bytes.fromhex("dec0adde785634120df0ad0b55aa11ee")
    backend.load_binary("host-loader.bin", host_image, FLASH_NS + 0x1000)
    assert read_u32(backend, FLASH_NS + 0x1000) == 0xDEADC0DE
    assert read_u32(backend, FLASH_S + 0x1000) == 0xDEADC0DE
    assert read_u32(backend, FLASH_S + 0x100C) == 0xEE11AA55
    assert monitor_integer(backend, "flash ProgramOperationCount") == 0

    backend._command("machine Reset")
    assert read_u32(backend, FLASH_NS + 0x1000) == 0xDEADC0DE
    assert read_u32(backend, FLASH_S + 0x100C) == 0xEE11AA55
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSCR) == (
        CR_LOCK | CR_OPTLOCK
    )
    assert read_u32(backend, FLASH_S_REG + FLASH_SECCR) == CR_LOCK


def check_keys_normal_program_w1c_and_irq(backend: FlashBackend) -> None:
    # A wrong key blocks all retries until reset.
    write_u32(backend, FLASH_NS_REG + FLASH_NSKEYR, 0xDEADBEEF)
    write_u32(backend, FLASH_NS_REG + FLASH_NSKEYR, KEY1)
    write_u32(backend, FLASH_NS_REG + FLASH_NSKEYR, KEY2)
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSCR) & CR_LOCK

    backend._command("flashNS Reset")
    unlock_nonsecure(backend)
    assert read_u32(backend, FLASH_S_REG + FLASH_SECCR) & CR_LOCK

    # Shared register state is visible through both register aliases, while
    # NSCR and SECCR keep their independent lock/control domains.
    write_u32(backend, FLASH_NS_REG + FLASH_ACR, 0x0000790F)
    assert read_u32(backend, FLASH_S_REG + FLASH_ACR) == 0x0000790F

    target = FLASH_NS + 0x2000
    write_u32(backend, FLASH_NS_REG + FLASH_NSCR, CR_PG | CR_EOPIE)
    for index, value in enumerate(PROGRAM_WORDS[:3]):
        write_u32(backend, target + 4 * index, value)
    assert read_u32(backend, target) == 0xFFFFFFFF
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) & SR_WDW
    assert read_u32(backend, FLASH_S_REG + FLASH_SECSR) & SR_WDW
    assert not irq_is_set(backend, "flashNS")

    write_u32(backend, target + 12, PROGRAM_WORDS[3])
    for index, value in enumerate(PROGRAM_WORDS):
        assert read_u32(backend, target + 4 * index) == value
        assert read_u32(backend, FLASH_S + 0x2000 + 4 * index) == value
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == SR_EOP
    assert monitor_integer(backend, "flash ProgramOperationCount") == 1
    assert irq_is_set(backend, "flashNS")
    assert not irq_is_set(backend, "flashS")

    # EOP and error summary/detail flags are W1C and drive a level IRQ.
    write_u32(backend, FLASH_NS_REG + FLASH_NSSR, SR_EOP)
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == 0
    assert not irq_is_set(backend, "flashNS")

    write_u32(backend, FLASH_NS_REG + FLASH_NSCR, CR_ERRIE)
    write_u32(backend, FLASH_NS + 0x2400, 0x01020304)
    assert read_u32(backend, FLASH_NS + 0x2400) == 0xFFFFFFFF
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == (
        SR_OPERR | SR_PGSERR
    )
    assert irq_is_set(backend, "flashNS")
    write_u32(backend, FLASH_NS_REG + FLASH_NSSR, SR_OPERR | SR_PGSERR)
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == 0
    assert not irq_is_set(backend, "flashNS")


def check_burst_and_page_erase(backend: FlashBackend) -> None:
    backend._command("flashNS Reset")
    unlock_nonsecure(backend)

    target = FLASH_NS + 0x8000  # page 4 and 128-byte aligned
    burst_words = tuple(0xA5000000 | index for index in range(32))
    write_u32(backend, FLASH_NS_REG + FLASH_NSCR, CR_PG | CR_BWR)
    for index, value in enumerate(burst_words[:-1]):
        write_u32(backend, target + 4 * index, value)
    assert read_u32(backend, target) == 0xFFFFFFFF
    assert read_u32(backend, target + 120) == 0xFFFFFFFF
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) & SR_WDW

    write_u32(backend, target + 124, burst_words[-1])
    for index, value in enumerate(burst_words):
        assert read_u32(backend, target + 4 * index) == value
    assert monitor_integer(backend, "flash ProgramOperationCount") == 1

    page_number = 4
    erase_control = (
        CR_PER
        | (page_number << CR_PNB_SHIFT)
        | CR_STRT
        | CR_EOPIE
    )
    write_u32(backend, FLASH_NS_REG + FLASH_NSCR, erase_control)
    assert read_u32(backend, target) == 0xFFFFFFFF
    assert read_u32(backend, target + 0x1FFC) == 0xFFFFFFFF
    assert read_u32(backend, FLASH_NS + 0x2000) == PROGRAM_WORDS[0]
    assert monitor_integer(backend, "flash PageEraseOperationCount") == 1
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == SR_EOP
    assert irq_is_set(backend, "flashNS")
    write_u32(backend, FLASH_NS_REG + FLASH_NSSR, SR_EOP)

    # System reset resets controller/key/IRQ state, not embedded Flash bits.
    backend._command("machine Reset")
    assert read_u32(backend, FLASH_NS + 0x2000) == PROGRAM_WORDS[0]
    assert read_u32(backend, target) == 0xFFFFFFFF
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSCR) == (
        CR_LOCK | CR_OPTLOCK
    )
    assert not irq_is_set(backend, "flashNS")


def run_cpu(
    backend: FlashBackend, pc: int, *, secure: bool, marker_address: int
) -> None:
    # A Cortex-M33 system reset resets the programmable SAU.  Re-establish the
    # fixed IDAU plus the three test NS regions just as a debug probe does
    # before launching a bare-metal snippet with no reset handler.
    backend._batch(
        [
            "cpu SetIDAURegion 1 0x08000000 0x0BFFFFFF true false",
            "cpu SetIDAURegion 2 0x0C000000 0x0FFFFFFF true true",
            "cpu SetIDAURegion 4 0x20000000 0x2FFFFFFF true false",
            "cpu SetIDAURegion 5 0x30000000 0x3FFFFFFF true true",
            "cpu SetIDAURegion 6 0x40000000 0x4FFFFFFF true false",
            "cpu SetIDAURegion 7 0x50000000 0x5FFFFFFF true true",
            "cpu SAURegionNumber 0",
            "cpu SAURegionBaseAddress 0x08000000",
            "cpu SAURegionLimitAddress 0x0BFFFFE1",
            "cpu SAURegionNumber 1",
            "cpu SAURegionBaseAddress 0x20000000",
            "cpu SAURegionLimitAddress 0x2FFFFFE1",
            "cpu SAURegionNumber 2",
            "cpu SAURegionBaseAddress 0x40000000",
            "cpu SAURegionLimitAddress 0x4FFFFFE1",
            "cpu SAUControl 1",
        ],
        timeout=5.0,
    )
    if secure:
        # With SAU disabled, its default attribution is Secure.  This lets the
        # secure test execute from the primary SRAM bus registration; Renode
        # 1.16.1 does not make a second MappedMemory alias executable even
        # though data reads and writes through that alias work.
        backend._command("cpu SAUControl 0")
    backend._command("cpu ClearTranslationCache")
    backend._command(f"cpu SecureState {'true' if secure else 'false'}")
    backend._command("cpu Control 0")
    backend._command("cpu PRIMASK 1")
    backend._command(f"cpu PC 0x{pc:08X}")
    backend._command("start")
    time.sleep(0.05)
    backend._command("pause")
    marker = read_u32(backend, marker_address)
    if marker == 0:
        raise AssertionError(
            f"CPU program did not reach marker; pc=0x{monitor_integer(backend, 'cpu PC'):08X}, "
            f"cfsr=0x{monitor_integer(backend, 'cpu FaultStatus'):08X}, "
            f"sfsr=0x{monitor_integer(backend, 'cpu SecureFaultStatus'):08X}"
        )


def secure_program_image() -> bytes:
    image = bytearray(SRAM_FLASH_PROGRAM)
    struct.pack_into("<I", image, 0x2C, FLASH_S_REG + FLASH_SECKEYR)
    struct.pack_into("<I", image, 0x38, FLASH_S_REG + FLASH_SECCR)
    struct.pack_into("<I", image, 0x40, FLASH_S + 0x50000)
    # Use a distinct marker from the NS case; Renode MappedMemory is itself
    # reset-retentive, so sharing the prior marker could mask a fetch fault.
    struct.pack_into("<I", image, 0x54, SRAM_NS + 0x200)
    return bytes(image)


def check_cpu_programming_from_sram(backend: FlashBackend) -> None:
    # Non-secure CPU transaction: the code itself performs KEY1/KEY2, PG and
    # all four Flash writes.  The host never writes the expected target data.
    backend._command("flashNS Reset")
    backend._command("sram Reset")
    backend.load_binary("ns-flash-program.bin", SRAM_FLASH_PROGRAM, SRAM_NS)
    run_cpu(backend, SRAM_NS, secure=False, marker_address=SRAM_NS + 0x100)
    assert read_u32(backend, SRAM_NS + 0x100) == PROGRAM_MARKER
    for index, value in enumerate(PROGRAM_WORDS):
        assert read_u32(backend, FLASH_NS + 0x30000 + 4 * index) == value
        assert read_u32(backend, FLASH_S + 0x30000 + 4 * index) == value
    assert monitor_integer(backend, "flash ProgramOperationCount") == 1
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == SR_EOP
    assert read_u32(backend, FLASH_S_REG + FLASH_SECSR) == 0
    assert irq_is_set(backend, "flashNS")
    assert not irq_is_set(backend, "flashS")
    write_u32(backend, FLASH_NS_REG + FLASH_NSSR, SR_EOP)

    # Secure CPU transaction exercises the secure key/control/status/IRQ
    # domain while programming the same physical array through its S alias.
    backend._command("flashS Reset")
    backend._command("sram Reset")
    backend._command("cpu Reset")
    backend.load_binary("s-flash-program.bin", secure_program_image(), SRAM_NS)
    run_cpu(backend, SRAM_NS, secure=True, marker_address=SRAM_NS + 0x200)
    assert read_u32(backend, SRAM_NS + 0x200) == PROGRAM_MARKER
    secure_observed = tuple(
        read_u32(backend, FLASH_S + 0x50000 + 4 * index)
        for index in range(4)
    )
    if secure_observed != PROGRAM_WORDS:
        raise AssertionError(
            "secure CPU Flash program did not commit: "
            f"words={[f'0x{x:08X}' for x in secure_observed]}, "
            f"seccr=0x{read_u32(backend, FLASH_S_REG + FLASH_SECCR):08X}, "
            f"secsr=0x{read_u32(backend, FLASH_S_REG + FLASH_SECSR):08X}, "
            f"nssr=0x{read_u32(backend, FLASH_NS_REG + FLASH_NSSR):08X}, "
            f"rejected={monitor_integer(backend, 'flash RejectedOperationCount')}, "
            f"pc=0x{monitor_integer(backend, 'cpu PC'):08X}"
        )
    for index, value in enumerate(PROGRAM_WORDS):
        assert read_u32(backend, FLASH_S + 0x50000 + 4 * index) == value
        assert read_u32(backend, FLASH_NS + 0x50000 + 4 * index) == value
    assert monitor_integer(backend, "flash ProgramOperationCount") == 1
    assert read_u32(backend, FLASH_S_REG + FLASH_SECSR) == SR_EOP
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == 0
    assert irq_is_set(backend, "flashS")
    assert not irq_is_set(backend, "flashNS")
    write_u32(backend, FLASH_S_REG + FLASH_SECSR, SR_EOP)
    assert not irq_is_set(backend, "flashS")


def check_real_flash_fetch_and_final_retention(backend: FlashBackend) -> None:
    fetch_address = FLASH_NS + 0x10000
    backend.load_binary(
        "flash-fetch-program.bin", FLASH_FETCH_PROGRAM, fetch_address
    )
    assert read_u32(backend, fetch_address) == 0x215A4801
    assert read_u32(backend, FLASH_S + 0x10000) == 0x215A4801

    # Reset after loading proves that the executable bytes and all earlier
    # programmed units are non-volatile.  The subsequent marker can only be
    # produced if Cortex-M33 fetches and executes from STM32U5_FlashArray.
    backend._command("machine Reset")
    assert read_u32(backend, fetch_address) == 0x215A4801
    assert read_u32(backend, FLASH_NS + 0x2000) == PROGRAM_WORDS[0]
    assert read_u32(backend, FLASH_NS + 0x30000) == PROGRAM_WORDS[0]
    assert read_u32(backend, FLASH_NS + 0x50000) == PROGRAM_WORDS[0]
    assert monitor_integer(backend, "flash ProgramOperationCount") == 0
    assert read_u32(backend, FLASH_FETCH_MARKER) == 0

    run_cpu(
        backend,
        fetch_address,
        secure=False,
        marker_address=FLASH_FETCH_MARKER,
    )
    assert read_u32(backend, FLASH_FETCH_MARKER) == 0x5A
    assert read_u32(backend, FLASH_NS_REG + FLASH_NSSR) == 0


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    backend = FlashBackend(ROOT, args.renode)
    try:
        backend.start()
        version = backend._command("version")
        if "1.16.1" not in version:
            raise AssertionError(
                f"this regression targets Renode 1.16.1, got: {version.strip()}"
            )
        backend._command("pause")
        check_erased_aliases_host_load_and_reset(backend)
        check_keys_normal_program_w1c_and_irq(backend)
        check_burst_and_page_erase(backend)
        check_cpu_programming_from_sram(backend)
        check_real_flash_fetch_and_final_retention(backend)
        print(
            "u575-flash PASS: erased S/NS aliases keys 4x32 burst page-erase "
            "W1C IRQ reset-retention LoadBinary SRAM-program CPU-fetch"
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
