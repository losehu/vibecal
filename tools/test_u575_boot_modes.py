#!/usr/bin/env python3
"""Cold-boot regressions for the three STMCAL firmware selections.

The startup key is applied only through the board model's external 7x7 switch
matrix.  This test deliberately does not write PC, VTOR, SRAM, or any firmware
variable.  A mode is accepted only when several independent architectural and
board-visible observations agree: the vector-table handoff, a stable PC image
range, completed GPIO keypad scans, and (where applicable) LCD bus frames.
"""

from __future__ import annotations

import argparse
import dataclasses
import struct
import sys
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from simulator.renode_bridge import (  # noqa: E402
    UI_KEY_MATRIX_ADDR,
    UI_LCD_FRAMES_ADDR,
    UI_PERIPHERAL_ADDR,
    FX_KEY_TO_MATRIX,
    RenodeBackend,
    _last_hex_value,
)


FX_KEY_SHIFT = 0x07
FX_KEY_MENU = 0x47

BOOTLOADER_BASE = 0x0C000000
FX991_BASE = 0x0C020000
MICROPYTHON_BASE = 0x0C110000
GPIOB_SECURE = 0x52020400
GPIO_MODER = 0x00
GPIO_ODR = 0x14
BLE_SWITCH_PIN = 15

KEYPAD_SAMPLES_ADDR = UI_PERIPHERAL_ADDR + 0x54
# Bootloader_ReadStartupKeys performs 25 complete 7x7 scans.  Each column read
# reaches the external GPIO resolver, so this lower bound proves that the boot
# decision was made after real matrix scanning rather than merely key injection.
STARTUP_SCAN_MINIMUM = 25 * 7 * 7


@dataclasses.dataclass(frozen=True)
class Image:
    name: str
    path: Path
    base: int
    size: int
    msp: int
    reset: int

    @property
    def end(self) -> int:
        return self.base + self.size

    def contains_pc(self, pc: int) -> bool:
        return self.base <= (pc & ~1) < self.end


@dataclasses.dataclass(frozen=True)
class Snapshot:
    elapsed: float
    pc: int
    vtor: int
    keypad_samples: int
    lcd_frames: int


def load_image(name: str, relative_path: str, base: int) -> Image:
    path = ROOT / relative_path
    data = path.read_bytes()
    if len(data) < 8:
        raise AssertionError(f"{name} image is too small for a vector table: {path}")
    msp, reset = struct.unpack_from("<II", data)
    assert 0x30000000 <= msp <= 0x300C0000, (
        f"{name} has invalid secure MSP 0x{msp:08X}"
    )
    assert reset & 1, f"{name} reset vector is not Thumb: 0x{reset:08X}"
    assert base <= (reset & ~1) < base + len(data), (
        f"{name} reset vector 0x{reset:08X} is outside its image"
    )
    return Image(name, path, base, len(data), msp, reset)


def read_u8(backend: RenodeBackend, address: int) -> int:
    return _last_hex_value(backend._command(f"sysbus ReadByte 0x{address:08X}"))


def read_u32(backend: RenodeBackend, address: int) -> int:
    return _last_hex_value(
        backend._command(f"sysbus ReadDoubleWord 0x{address:08X}")
    )


def read_vtor(backend: RenodeBackend) -> int:
    # This is a read-only monitor observation of the architectural CPU state.
    return _last_hex_value(backend._command("cpu VectorTableOffset"))


def snapshot(backend: RenodeBackend, started_at: float) -> Snapshot:
    pc = backend.read_pc()
    if pc is None:
        raise AssertionError("Renode did not report a Cortex-M33 PC")
    return Snapshot(
        elapsed=time.monotonic() - started_at,
        pc=pc,
        vtor=read_vtor(backend),
        keypad_samples=read_u32(backend, KEYPAD_SAMPLES_ADDR),
        lcd_frames=read_u32(backend, UI_LCD_FRAMES_ADDR),
    )


def describe(value: Snapshot) -> str:
    return (
        f"t={value.elapsed:.2f}s pc=0x{value.pc:08X} "
        f"vtor=0x{value.vtor:08X} scans={value.keypad_samples} "
        f"lcd={value.lcd_frames}"
    )


def wait_for(
    backend: RenodeBackend,
    started_at: float,
    timeout: float,
    description: str,
    predicate,
) -> tuple[Snapshot, list[Snapshot]]:
    deadline = time.monotonic() + timeout
    history: list[Snapshot] = []
    while time.monotonic() < deadline:
        value = snapshot(backend, started_at)
        history.append(value)
        if predicate(value):
            return value, history
        time.sleep(0.05)
    last = describe(history[-1]) if history else "no samples"
    raise AssertionError(f"timeout waiting for {description}: {last}")


def wait_for_nonempty_lcd(
    backend: RenodeBackend,
    started_at: float,
    timeout: float,
    minimum_frames: int,
) -> tuple[Snapshot, bytes]:
    deadline = time.monotonic() + timeout
    last = snapshot(backend, started_at)
    frame = b""
    while time.monotonic() < deadline:
        last = snapshot(backend, started_at)
        frame = backend.read_lcd_framebuffer() or b""
        if last.lcd_frames >= minimum_frames and any(frame):
            return last, frame
        time.sleep(0.05)
    raise AssertionError(
        "timeout waiting for a non-empty pin-driven LCD frame: "
        f"{describe(last)}, nonzero={sum(value != 0 for value in frame)}"
    )


def assert_vectors_loaded(backend: RenodeBackend, image: Image) -> None:
    observed_secure = (read_u32(backend, image.base), read_u32(backend, image.base + 4))
    physical_base = image.base - 0x04000000
    observed_physical = (
        read_u32(backend, physical_base),
        read_u32(backend, physical_base + 4),
    )
    expected = (image.msp, image.reset)
    assert observed_secure == expected, (
        f"{image.name} secure vector mismatch: {observed_secure!r} != {expected!r}"
    )
    assert observed_physical == expected, (
        f"{image.name} physical alias vector mismatch: "
        f"{observed_physical!r} != {expected!r}"
    )


def assert_stable_mode(
    backend: RenodeBackend,
    started_at: float,
    image: Image,
    expected_vtor: int,
    samples: int = 6,
) -> list[Snapshot]:
    observed: list[Snapshot] = []
    for _ in range(samples):
        value = snapshot(backend, started_at)
        observed.append(value)
        assert value.vtor == expected_vtor, (
            f"{image.name} VTOR did not remain stable: {describe(value)}"
        )
        assert image.contains_pc(value.pc), (
            f"{image.name} PC escaped its linked image: {describe(value)}"
        )
        time.sleep(0.05)
    return observed


def assert_external_key(backend: RenodeBackend, code: int) -> None:
    row, column = FX_KEY_TO_MATRIX[code]
    address = UI_KEY_MATRIX_ADDR + row * 7 + column
    assert read_u8(backend, address) == 1, (
        f"startup FX key 0x{code:02X} did not reach external matrix "
        f"row={row} col={column}"
    )


def run_normal(images: dict[str, Image], timeout: float) -> Snapshot:
    backend = RenodeBackend(ROOT)
    started_at = time.monotonic()
    try:
        backend.start()
        assert_vectors_loaded(backend, images["fx991"])
        reached, _ = wait_for(
            backend,
            started_at,
            timeout,
            "normal FX991 application plus a non-empty LCD frame",
            lambda value: (
                value.vtor == FX991_BASE
                and images["fx991"].contains_pc(value.pc)
                and value.keypad_samples >= STARTUP_SCAN_MINIMUM
                and value.lcd_frames >= 2
            ),
        )
        reached, _ = wait_for_nonempty_lcd(backend, started_at, timeout, 2)
        assert_stable_mode(backend, started_at, images["fx991"], FX991_BASE)
        return reached
    finally:
        backend.close()


def run_shift(images: dict[str, Image], timeout: float) -> Snapshot:
    backend = RenodeBackend(ROOT)
    started_at = time.monotonic()
    try:
        backend.start({FX_KEY_SHIFT})
        assert_external_key(backend, FX_KEY_SHIFT)
        assert_vectors_loaded(backend, images["micropython"])
        reached, _ = wait_for(
            backend,
            started_at,
            timeout,
            "SHIFT-selected MicroPython handoff",
            lambda value: (
                value.vtor == MICROPYTHON_BASE
                and images["micropython"].contains_pc(value.pc)
                and value.keypad_samples >= STARTUP_SCAN_MINIMUM
            ),
        )
        assert_stable_mode(
            backend, started_at, images["micropython"], MICROPYTHON_BASE
        )
        return reached
    finally:
        backend.close()


def run_menu(images: dict[str, Image], timeout: float) -> Snapshot:
    backend = RenodeBackend(ROOT)
    started_at = time.monotonic()
    try:
        backend.start({FX_KEY_MENU})
        assert_external_key(backend, FX_KEY_MENU)
        assert_vectors_loaded(backend, images["bootloader"])
        reached, _ = wait_for(
            backend,
            started_at,
            timeout,
            "MENU-selected serial bootloader and its LCD progress frame",
            lambda value: (
                value.vtor == BOOTLOADER_BASE
                and images["bootloader"].contains_pc(value.pc)
                and value.keypad_samples >= STARTUP_SCAN_MINIMUM
                and value.lcd_frames >= 1
            ),
        )
        reached, _ = wait_for_nonempty_lcd(backend, started_at, timeout, 1)
        # Board_BleSwitchOn is unique to the serial-bootloader branches.  Its
        # PB15 output state, followed by LCD progress traffic, proves MENU was
        # consumed by firmware instead of merely observing an early boot PC.
        moder = read_u32(backend, GPIOB_SECURE + GPIO_MODER)
        odr = read_u32(backend, GPIOB_SECURE + GPIO_ODR)
        assert (moder >> (BLE_SWITCH_PIN * 2)) & 0x3 == 0x1, (
            f"MENU did not configure BLE switch PB{BLE_SWITCH_PIN} as output: "
            f"MODER=0x{moder:08X}"
        )
        assert odr & (1 << BLE_SWITCH_PIN), (
            f"MENU did not power the BLE boot bridge: ODR=0x{odr:08X}"
        )
        stable = assert_stable_mode(
            backend, started_at, images["bootloader"], BOOTLOADER_BASE
        )
        assert all(value.vtor not in (FX991_BASE, MICROPYTHON_BASE) for value in stable)
        return reached
    finally:
        backend.close()


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--mode",
        choices=("all", "normal", "shift", "menu"),
        default="all",
    )
    parser.add_argument(
        "--timeout",
        type=float,
        default=120.0,
        help=(
            "host-time limit per boot milestone; production firmware delays "
            "and calculator fast-forward run unmodified in virtual time"
        ),
    )
    args = parser.parse_args()

    images = {
        "bootloader": load_image(
            "bootloader", "build/bootloader/stmcal_bootloader.bin", BOOTLOADER_BASE
        ),
        "fx991": load_image("FX991", "build/app/stmcal_app.bin", FX991_BASE),
        "micropython": load_image(
            "MicroPython", "build/micropython/firmware.bin", MICROPYTHON_BASE
        ),
    }
    runners = {
        "normal": run_normal,
        "shift": run_shift,
        "menu": run_menu,
    }
    selected = runners if args.mode == "all" else {args.mode: runners[args.mode]}
    results: list[str] = []
    for mode, runner in selected.items():
        reached = runner(images, args.timeout)
        results.append(f"{mode}[{describe(reached)}]")

    print("boot-modes PASS: " + "; ".join(results))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
