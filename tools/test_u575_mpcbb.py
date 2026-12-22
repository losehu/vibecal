#!/usr/bin/env python3
"""Strict STM32U575 MPCBB and protected-SRAM regression.

The CPU checks execute real Thumb instructions from the custom SRAM target.
They deliberately avoid firmware addresses, PC callbacks, and guest-state
injection: the only host operations are the same reset/debug writes a probe
would perform while the core is paused.
"""

from __future__ import annotations

import re
import sys
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from simulator.renode_bridge import RenodeBackend, _last_hex_value


MPCBB = (
    ("mpcbb1", 0x40032C00, 0x50032C00, 12, "sram1", 0x20000000, 0x30000000, 0x30000),
    ("mpcbb2", 0x40033000, 0x50033000, 4, "sram2", 0x20030000, 0x30030000, 0x10000),
    ("mpcbb3", 0x40033400, 0x50033400, 32, "sram3", 0x20040000, 0x30040000, 0x80000),
    ("mpcbb4", 0x46023800, 0x56023800, 1, "sram4", 0x28000000, 0x38000000, 0x4000),
)

CR = 0x000
CFGLOCKR1 = 0x010
SECCFGR = 0x100
PRIVCFGR = 0x200
GLOCK = 1 << 0
INVSECSTATE = 1 << 30
SRWILADIS = 1 << 31

SRAM1_NS = 0x20000000
SRAM1_S = 0x30000000
CODE_OFFSET = 0x200
TARGET_OFFSET = 0x400


def read_u32(backend: RenodeBackend, address: int) -> int:
    return _last_hex_value(
        backend._command(f"sysbus ReadDoubleWord 0x{address:08X}")
    )


def write_u32(backend: RenodeBackend, address: int, value: int) -> None:
    backend._command(
        f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}"
    )


def monitor_integer(backend: RenodeBackend, command: str) -> int:
    output = backend._command(command)
    hexadecimal = re.findall(r"0x([0-9A-Fa-f]+)", output)
    if hexadecimal:
        return int(hexadecimal[-1], 16)
    decimal = re.findall(r"(?<![A-Za-z0-9_])-?[0-9]+(?![A-Za-z0-9_])", output)
    if decimal:
        return int(decimal[-1], 10)
    raise AssertionError(f"no integer result for {command!r}: {output!r}")


def check_programmer_view(backend: RenodeBackend) -> None:
    for name, nonsecure, secure, superblocks, memory, ns_ram, s_ram, size in MPCBB:
        backend._command(f"{name} Reset")
        backend._command(f"{memory} Reset")

        assert monitor_integer(backend, f"{name} Size") == 0x400
        assert monitor_integer(backend, f"{name} BlockCount") == superblocks * 32
        assert monitor_integer(backend, f"{name} ProtectedMemorySize") == size
        assert monitor_integer(backend, f"{memory} Size") == size

        assert read_u32(backend, secure + CR) == 0
        assert read_u32(backend, nonsecure + CFGLOCKR1) == 0
        assert read_u32(backend, secure + 0x004) == 0
        assert read_u32(backend, secure + 0x014) == 0
        assert read_u32(backend, secure + SECCFGR) == 0xFFFFFFFF
        assert read_u32(backend, nonsecure + PRIVCFGR) == 0xFFFFFFFF
        assert read_u32(
            backend, secure + SECCFGR + 4 * (superblocks - 1)
        ) == 0xFFFFFFFF
        assert read_u32(
            backend, secure + PRIVCFGR + 4 * (superblocks - 1)
        ) == 0xFFFFFFFF
        if superblocks < 32:
            assert read_u32(
                backend, secure + SECCFGR + 4 * superblocks
            ) == 0
            assert read_u32(
                backend, secure + PRIVCFGR + 4 * superblocks
            ) == 0

        # Both aliases are one register object and one physical SRAM array.
        write_u32(backend, nonsecure + SECCFGR, 0x13579BDF)
        assert read_u32(backend, secure + SECCFGR) == 0x13579BDF
        write_u32(backend, ns_ram, 0xA55A1234)
        assert read_u32(backend, s_ram) == 0xA55A1234
        write_u32(backend, ns_ram + size - 4, 0x5AA5FEDC)
        assert read_u32(backend, s_ram + size - 4) == 0x5AA5FEDC


def check_sticky_locks(backend: RenodeBackend) -> None:
    name, nonsecure, secure, superblocks, *_ = MPCBB[0]
    backend._command(f"{name} Reset")

    write_u32(backend, secure + CR, SRWILADIS | INVSECSTATE | GLOCK)
    write_u32(backend, secure + CR, 0)
    assert read_u32(backend, secure + CR) == SRWILADIS | INVSECSTATE | GLOCK

    backend._command(f"{name} Reset")
    write_u32(backend, secure + CFGLOCKR1, 1)
    write_u32(backend, secure + CFGLOCKR1, 2)
    write_u32(backend, secure + CFGLOCKR1, 0)
    assert read_u32(backend, secure + CFGLOCKR1) == 3
    write_u32(backend, secure + SECCFGR, 0)
    write_u32(backend, secure + PRIVCFGR, 0)
    assert read_u32(backend, secure + SECCFGR) == 0xFFFFFFFF
    assert read_u32(backend, secure + PRIVCFGR) == 0xFFFFFFFF

    # U575 MPCBB1 implements exactly twelve lock bits.
    backend._command(f"{name} Reset")
    write_u32(backend, secure + CFGLOCKR1, 0xFFFFFFFF)
    assert read_u32(backend, secure + CFGLOCKR1) == (1 << superblocks) - 1


def install_store_loop(
    backend: RenodeBackend, code_address: int, target_address: int
) -> None:
    # ldr r0, [pc, #4]; movs r1, #0x5a; str r1, [r0]; b .; .word target
    write_u32(backend, code_address + 0, 0x215A4801)
    write_u32(backend, code_address + 4, 0xE7FE6001)
    write_u32(backend, code_address + 8, target_address)


def install_secure_to_nonsecure_transition(backend: RenodeBackend) -> None:
    # Assembled for Armv8-M Mainline. It initializes MSP_NS and enters the
    # nonsecure alias with architectural BXNS; changing a Renode state flag is
    # not a valid replacement for the exception-return/security transition.
    secure_code = SRAM1_S + CODE_OFFSET
    write_u32(backend, secure_code + 0x00, 0xF3804802)  # ldr r0; msr prefix
    write_u32(backend, secure_code + 0x04, 0x48028888)  # msr MSP_NS; ldr r0
    write_u32(backend, secure_code + 0x08, 0xE7FE4704)  # bxns r0; b .
    write_u32(backend, secure_code + 0x0C, SRAM1_NS + 0x1000)  # MSP_NS
    # BXNS uses bit 0 as the Security-state selector: zero performs the
    # Secure-to-Nonsecure transition (unlike ordinary BX Thumb-state use).
    write_u32(backend, secure_code + 0x10, SRAM1_NS + TARGET_OFFSET)

    # Nonsecure code in block 2 attempts a word store to secure block 3.
    nonsecure_code = SRAM1_NS + TARGET_OFFSET
    secure_target_through_ns_alias = SRAM1_NS + 0x600
    install_store_loop(
        backend, nonsecure_code, secure_target_through_ns_alias
    )


def run_from(backend: RenodeBackend, pc: int, *, secure: bool, control: int = 0) -> None:
    # Debug-probe writes replace code between cases. Renode 1.16.1 ArrayMemory
    # does not invalidate already translated blocks, so explicitly perform the
    # equivalent translation/I-cache maintenance before resuming the core.
    backend._command("cpu ClearTranslationCache")
    backend._command(f"cpu SecureState {'true' if secure else 'false'}")
    backend._command(f"cpu Control 0x{control:X}")
    backend._command("cpu PRIMASK 1")
    backend._command(f"cpu PC 0x{pc:08X}")
    backend._command("start")
    time.sleep(0.05)
    backend._command("pause")


def reset_sram1_case(backend: RenodeBackend) -> None:
    backend._command("mpcbb1 Reset")
    backend._command("sram1 Reset")
    backend._command("cpu SecureState true")
    backend._command("cpu Control 0")


def check_cpu_execution_and_security(backend: RenodeBackend) -> None:
    secure_code = SRAM1_S + CODE_OFFSET
    secure_target = SRAM1_S + TARGET_OFFSET

    # This proves that Renode 1.16.1 recognizes the custom ArrayMemory-derived
    # target as executable and still routes its accesses through the MPCBB
    # checks. A plain IMemory implementation fails this test on that release.
    reset_sram1_case(backend)
    install_store_loop(backend, secure_code, secure_target)
    run_from(backend, secure_code, secure=True)
    assert read_u32(backend, secure_target) == 0x5A
    assert monitor_integer(backend, "sram1 SecurityViolationCount") == 0

    # Enter Nonsecure state architecturally. Block 2 is NS so BXNS can fetch
    # the code; block 3 is secure, so its store through the NS alias is RAZ/WI.
    reset_sram1_case(backend)
    install_secure_to_nonsecure_transition(backend)
    write_u32(backend, MPCBB[0][2] + SECCFGR, 0xFFFFFFFB)
    # The SAU and the U575 fixed IDAU must agree before BXNS. Region 0 marks
    # the full nonsecure SRAM alias as NS (RLAR.ENABLE=1, NSC=0).
    backend._command("cpu SAURegionNumber 0")
    backend._command("cpu SAURegionBaseAddress 0x20000000")
    backend._command("cpu SAURegionLimitAddress 0x2FFFFFE1")
    backend._command("cpu SAUControl 1")
    run_from(backend, secure_code, secure=True)
    assert read_u32(backend, SRAM1_NS + 0x600) == 0
    bxns_violations = monitor_integer(backend, "sram1 SecurityViolationCount")
    assert bxns_violations == 1, (
        f"BXNS violation count={bxns_violations}, "
        f"pc=0x{monitor_integer(backend, 'cpu PC'):08X}, "
        f"sfsr=0x{monitor_integer(backend, 'cpu SecureFaultStatus'):08X}, "
        f"cfsr=0x{monitor_integer(backend, 'cpu FaultStatus'):08X}"
    )

    # Secure data access to a nonsecure target is blocked with SRWILADIS=0.
    reset_sram1_case(backend)
    install_store_loop(backend, secure_code, secure_target)
    write_u32(backend, MPCBB[0][2] + SECCFGR, 0xFFFFFFFB)
    run_from(backend, secure_code, secure=True)
    assert read_u32(backend, secure_target) == 0
    assert monitor_integer(backend, "sram1 SecurityViolationCount") == 1

    # SRWILADIS=1 allows that secure *data* transaction. The peripheral API in
    # Renode 1.16.1 does not expose fetch-vs-data, so the mandated secure-fetch
    # rejection on an NS block remains a separately reported known gap.
    reset_sram1_case(backend)
    install_store_loop(backend, secure_code, secure_target)
    write_u32(backend, MPCBB[0][2] + SECCFGR, 0xFFFFFFFB)
    write_u32(backend, MPCBB[0][2] + CR, SRWILADIS)
    run_from(backend, secure_code, secure=True)
    assert read_u32(backend, secure_target) == 0x5A
    assert monitor_integer(backend, "sram1 SecurityViolationCount") == 0

def check_cpu_privilege(backend: RenodeBackend) -> None:
    code = SRAM1_S + CODE_OFFSET
    target = SRAM1_S + TARGET_OFFSET

    reset_sram1_case(backend)
    install_store_loop(backend, code, target)
    # Code block 1 is unprivileged; target block 2 remains privileged.
    write_u32(backend, MPCBB[0][2] + PRIVCFGR, 0xFFFFFFFD)
    run_from(backend, code, secure=True, control=1)
    assert read_u32(backend, target) == 0
    assert monitor_integer(backend, "sram1 PrivilegeViolationCount") == 1


def main() -> int:
    backend = RenodeBackend(ROOT)
    try:
        backend.start()
        backend._command("pause")
        check_programmer_view(backend)
        check_sticky_locks(backend)
        check_cpu_execution_and_security(backend)
        check_cpu_privilege(backend)
        print(
            "mpcbb PASS: programmer-view aliases locks CPU-execute "
            "security privilege; known-gap=SRWILADIS-fetch-vs-data"
        )
        return 0
    finally:
        backend.close()


if __name__ == "__main__":
    raise SystemExit(main())
