#!/usr/bin/env python3
"""End-to-end checks for the pin-accurate STMCAL Renode board model."""

from __future__ import annotations

import argparse
import re
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from simulator.renode_bridge import RenodeBackend, _last_hex_value


GPIOA_SECURE = 0x52020000
GPIOB_SECURE = 0x52020400
GPIOC_SECURE = 0x52020800
GPIOD_SECURE = 0x52020C00
GPIO_MODER = 0x00
GPIO_PUPDR = 0x0C
GPIO_IDR = 0x10
GPIO_ODR = 0x14

OLD_KEY_STATE_ADDRESS = 0x30002498
OLD_LCD_FRAMEBUFFER_ADDRESS = 0x30001554

ICACHE_SECURE = 0x50030400
PWR_SECURE = 0x56020800
USART3_NONSECURE = 0x40004800
USART3_SECURE = 0x50004800
GPDMA1_NONSECURE = 0x40020000
GPDMA1_SECURE = 0x50020000
SYSTEM_MEMORY = 0x0BF90000
FLASH_OTP = 0x0BFA0000
PACKAGE = 0x0BFA0500
UID = 0x0BFA0700
FLASH_SIZE = 0x0BFA07A0
BKPSRAM_NONSECURE = 0x40036400
BKPSRAM_SECURE = 0x50036400

GPDMA_CHANNEL_BASE = 0x50
GPDMA_CHANNEL_STRIDE = 0x80
GPDMA_FCR = 0x0C
GPDMA_SR = 0x10
GPDMA_CR = 0x14
GPDMA_TR1 = 0x40
GPDMA_TR2 = 0x44
GPDMA_BR1 = 0x48
GPDMA_SAR = 0x4C
GPDMA_DAR = 0x50
GPDMA_TR3 = 0x54
GPDMA_BR2 = 0x58
GPDMA_LLR = 0x7C

GPDMA_IDLEF = 1 << 0
GPDMA_TCF = 1 << 8
GPDMA_HTF = 1 << 9
GPDMA_ULEF = 1 << 11
GPDMA_USEF = 1 << 12
GPDMA_SUSPF = 1 << 13
GPDMA_TCIE = 1 << 8
GPDMA_HTIE = 1 << 9
GPDMA_EN = 1 << 0
GPDMA_RESET = 1 << 1

EXPECTED_IDAU_REGIONS = (
    (0x00000000, 0x07FFFFFF, False),
    (0x08000000, 0x0BFFFFFF, False),
    (0x0C000000, 0x0FFFFFFF, True),
    (0x10000000, 0x1FFFFFFF, False),
    (0x20000000, 0x2FFFFFFF, False),
    (0x30000000, 0x3FFFFFFF, True),
    (0x40000000, 0x4FFFFFFF, False),
    (0x50000000, 0x5FFFFFFF, True),
    (0x60000000, 0xDFFFFFFF, False),
)


def read_u32(backend: RenodeBackend, address: int) -> int:
    output = backend._command(f"sysbus ReadDoubleWord 0x{address:08X}")
    return _last_hex_value(output)


def write_u32(backend: RenodeBackend, address: int, value: int) -> None:
    backend._command(f"sysbus WriteDoubleWord 0x{address:08X} 0x{value:08X}")


def read_u16(backend: RenodeBackend, address: int) -> int:
    output = backend._command(f"sysbus ReadWord 0x{address:08X}")
    return _last_hex_value(output)


def read_u8(backend: RenodeBackend, address: int) -> int:
    output = backend._command(f"sysbus ReadByte 0x{address:08X}")
    return _last_hex_value(output)


def gpdma_channel(base: int, channel: int) -> int:
    assert 0 <= channel < 16
    return base + GPDMA_CHANNEL_BASE + channel * GPDMA_CHANNEL_STRIDE


def gpdma_channel_irq(channel: int) -> int:
    assert 0 <= channel < 16
    return 29 + channel if channel < 8 else 80 + channel - 8


def read_secure_nvic_pending(backend: RenodeBackend, irq: int) -> bool:
    offset = 0x200 + (irq // 32) * 4
    output = backend._command(f"nvic ReadDoubleWord 0x{offset:X} true")
    return bool(_last_hex_value(output) & (1 << (irq % 32)))


def clear_secure_nvic_pending(backend: RenodeBackend, irq: int) -> None:
    offset = 0x280 + (irq // 32) * 4
    backend._command(
        f"nvic WriteDoubleWord 0x{offset:X} 0x{1 << (irq % 32):08X} true"
    )


def check_fixed_u575_idau(backend: RenodeBackend) -> None:
    setup = (ROOT / "simulator/renode/stmcal_setup.resc").read_text()
    assert "TryAddImplementationDefinedExemptionRegion" not in setup, (
        "the U575 setup must not bypass TrustZone attribution with exemption regions"
    )
    performance_output = backend._command("cpu PerformanceInMips")
    performance_mips = _last_hex_value(performance_output)
    assert performance_mips == 160, (
        "Renode CPU scheduling must use the configured 160-MIPS nominal rate, "
        f"got {performance_output!r}"
    )

    system_clock = _last_hex_value(backend._command("rcc GetSystemClockFrequency"))
    hclk = _last_hex_value(backend._command("rcc GetHClockFrequency"))
    assert (system_clock, hclk) == (160_000_000, 160_000_000), (
        "firmware must complete the real HSE25/PLL1 clock path before the "
        f"LCD check; SYSCLK={system_clock} HCLK={hclk}"
    )

    # The bootloader branches directly into the application, so its handoff
    # must explicitly restore the RCC reset clock state first.  The RCC model
    # defensively preserves an active PLL path, but relying on that rejection
    # would hide an invalid sequence that is invalid on the physical part too.
    invalid_clock_sequences = _last_hex_value(
        backend._command("rcc GetInvalidClockConfigurationCount")
    )
    power_limit_violations = _last_hex_value(
        backend._command("rcc GetPowerLimitViolationCount")
    )
    assert invalid_clock_sequences == 0, (
        "boot/handoff used an invalid live-clock reconfiguration: "
        f"count={invalid_clock_sequences}"
    )
    assert power_limit_violations == 0, (
        "boot exceeded the modeled STM32U575 voltage/frequency envelope: "
        f"count={power_limit_violations}"
    )

    # Renode exposes the architecturally banked SysTick registers through an
    # explicit security argument.  TENMS is Frequency/100 in this NVIC model;
    # LOAD is programmed by HAL_InitTick from the firmware's SystemCoreClock.
    # Checking both catches the former HSE_VALUE=16-MHz mismatch where the
    # modeled PLL ran at 160 MHz but firmware loaded SysTick for 102.4 MHz.
    systick_calib_secure = _last_hex_value(
        backend._command("nvic ReadDoubleWord 0x1C true")
    )
    systick_load_secure = _last_hex_value(
        backend._command("nvic ReadDoubleWord 0x14 true")
    )
    assert systick_calib_secure & 0x00FFFFFF == 1_600_000, (
        "Secure SysTick did not follow the 160-MHz HCLK: "
        f"CALIB=0x{systick_calib_secure:08X}"
    )
    assert systick_load_secure == 159_999, (
        "firmware did not configure a 1-ms Secure SysTick at 160 MHz: "
        f"LOAD={systick_load_secure}"
    )

    secure_fault_status = _last_hex_value(
        backend._command("cpu SecureFaultStatus")
    )
    assert secure_fault_status == 0, (
        f"unexpected SecureFault after boot: SFSR=0x{secure_fault_status:08X}"
    )

    for index, (expected_base, expected_limit, expected_nsc) in enumerate(
        EXPECTED_IDAU_REGIONS
    ):
        output = backend._command(f"cpu GetIDAURegion {index}")
        enabled_match = re.search(r"Enabled:\s*(True|False)", output, re.IGNORECASE)
        range_match = re.search(
            r"From:\s*0x([0-9a-f]+),\s*To:\s*0x([0-9a-f]+)",
            output,
            re.IGNORECASE,
        )
        nsc_match = re.search(
            r"Is Non-secure Callable:\s*(True|False)", output, re.IGNORECASE
        )
        assert enabled_match and range_match and nsc_match, (
            f"could not parse IDAU region {index}: {output!r}"
        )
        observed_base = int(range_match.group(1), 16)
        observed_limit = int(range_match.group(2), 16)
        observed_nsc = nsc_match.group(1).lower() == "true"
        assert enabled_match.group(1).lower() == "true"
        assert (observed_base, observed_limit, observed_nsc) == (
            expected_base,
            expected_limit,
            expected_nsc,
        ), (
            f"IDAU region {index}: expected "
            f"0x{expected_base:08X}-0x{expected_limit:08X} NSC={expected_nsc}, "
            f"got 0x{observed_base:08X}-0x{observed_limit:08X} "
            f"NSC={observed_nsc}"
        )


def wait_for_lcd(backend: RenodeBackend, timeout: float) -> tuple[int, bytes]:
    deadline = time.monotonic() + timeout
    frame_count = 0
    frame = b""
    while time.monotonic() < deadline:
        time.sleep(0.25)
        frame_count = backend.read_lcd_frame_count() or 0
        frame = backend.read_lcd_framebuffer() or b""
        if frame_count >= 2 and any(frame):
            return frame_count, frame
    raise AssertionError(
        f"no non-empty LCD bus frame within {timeout:.1f}s "
        f"(frames={frame_count}, nonzero={sum(value != 0 for value in frame)})"
    )


def check_lcd_is_not_sram_mirrored(backend: RenodeBackend, frame: bytes) -> None:
    # These were the old shortcut addresses.  Mutating them while the CPU is
    # paused must not affect panel output in the pin-level model.
    write_u32(backend, OLD_LCD_FRAMEBUFFER_ADDRESS, 0xFFFFFFFF)
    write_u32(backend, OLD_KEY_STATE_ADDRESS, 0xFFFFFFFF)
    observed = backend.read_lcd_framebuffer()
    assert observed == frame, "LCD output changed after a direct firmware-SRAM write"


def check_relocated_matrix_lines(backend: RenodeBackend) -> None:
    # Exercise row 3 / column 3, the pair moved to PC2 / PB2 in the current
    # board definition.  All unrelated pins are inputs, PC2 is the sole
    # low-driving row, and PB2 has the same pull-up used by the firmware.
    write_u32(backend, GPIOA_SECURE + GPIO_MODER, 0x00000000)
    write_u32(backend, GPIOC_SECURE + GPIO_MODER, 0x00000010)
    write_u32(backend, GPIOC_SECURE + GPIO_ODR, 0x00000000)
    write_u32(backend, GPIOB_SECURE + GPIO_MODER, 0x00000000)
    write_u32(backend, GPIOB_SECURE + GPIO_PUPDR, 0x00000010)

    backend.set_pressed_codes({0x32})
    pressed = read_u32(backend, GPIOB_SECURE + GPIO_IDR)
    backend.set_pressed_codes(set())
    released = read_u32(backend, GPIOB_SECURE + GPIO_IDR)
    assert pressed & (1 << 2) == 0, f"PB2 did not go low: 0x{pressed:08X}"
    assert released & (1 << 2) != 0, f"PB2 did not return high: 0x{released:08X}"


def check_lcd_i8080_pins(backend: RenodeBackend) -> None:
    lcd_data_b_pins = (4, 5, 6, 7, 8, 10)
    moder_b = (1 << (13 * 2))
    for pin in lcd_data_b_pins:
        moder_b |= 1 << (pin * 2)

    write_u32(backend, GPIOA_SECURE + GPIO_MODER, 1 << (10 * 2))
    write_u32(backend, GPIOB_SECURE + GPIO_MODER, moder_b)
    write_u32(
        backend,
        GPIOC_SECURE + GPIO_MODER,
        (1 << (3 * 2)) | (1 << (12 * 2)) | (1 << (13 * 2)),
    )
    write_u32(backend, GPIOD_SECURE + GPIO_MODER, 1 << (2 * 2))
    write_u32(backend, GPIOD_SECURE + GPIO_ODR, 1 << 2)
    write_u32(backend, GPIOA_SECURE + GPIO_ODR, 1 << 10)
    write_u32(backend, GPIOC_SECURE + GPIO_ODR, 1 << 3)

    def write_bus_byte(value: int, is_data: bool) -> None:
        port_b = (1 << 13) if is_data else 0
        for bit, pin in enumerate(lcd_data_b_pins, start=2):
            if value & (1 << bit):
                port_b |= 1 << pin
        port_c = 1 << 3
        if value & 0x01:
            port_c |= 1 << 12
        if value & 0x02:
            port_c |= 1 << 13
        write_u32(backend, GPIOB_SECURE + GPIO_ODR, port_b)
        write_u32(backend, GPIOC_SECURE + GPIO_ODR, port_c)
        write_u32(backend, GPIOC_SECURE + GPIO_ODR, port_c & ~(1 << 3))
        write_u32(backend, GPIOC_SECURE + GPIO_ODR, port_c)

    write_u32(backend, GPIOA_SECURE + GPIO_ODR, 0)
    write_bus_byte(0xAF, False)
    write_bus_byte(0xB7, False)
    write_bus_byte(0x1B, False)
    write_bus_byte(0x0F, False)
    write_bus_byte(0xA5, True)
    write_u32(backend, GPIOA_SECURE + GPIO_ODR, 1 << 10)

    frame = backend.read_lcd_framebuffer() or b""
    assert len(frame) == 192 * 8
    assert frame[(7 * 192) + 191] == 0xA5, (
        "D991CN did not latch 0xA5 at page 7, column 191 through "
        "CS/RS/WR/D0-D7"
    )


def check_on_key_pad(backend: RenodeBackend) -> None:
    write_u32(backend, GPIOA_SECURE + GPIO_MODER, 0x00000000)
    write_u32(backend, GPIOA_SECURE + GPIO_PUPDR, 1 << (15 * 2))
    backend.set_pressed_codes({0xFF})
    pressed = read_u32(backend, GPIOA_SECURE + GPIO_IDR)
    backend.set_pressed_codes(set())
    released = read_u32(backend, GPIOA_SECURE + GPIO_IDR)
    assert pressed & (1 << 15) == 0, f"PA15 did not go low: 0x{pressed:08X}"
    assert released & (1 << 15) != 0, f"PA15 did not return high: 0x{released:08X}"


def check_shared_alias(
    backend: RenodeBackend, nonsecure: int, secure: int, marker: int
) -> None:
    original = read_u32(backend, nonsecure)
    assert read_u32(backend, secure) == original
    write_u32(backend, nonsecure, marker)
    assert read_u32(backend, secure) == marker, (
        f"secure alias 0x{secure:08X} did not observe write through "
        f"0x{nonsecure:08X}"
    )
    write_u32(backend, secure, marker ^ 0xFFFFFFFF)
    assert read_u32(backend, nonsecure) == (marker ^ 0xFFFFFFFF)
    write_u32(backend, nonsecure, original)


def check_memory_and_peripheral_aliases(backend: RenodeBackend) -> None:
    check_shared_alias(backend, 0x200BFFF0, 0x300BFFF0, 0x13579BDF)
    check_shared_alias(backend, 0x28003FF0, 0x38003FF0, 0x2468ACE0)
    check_shared_alias(
        backend, BKPSRAM_NONSECURE + 0x7F0, BKPSRAM_SECURE + 0x7F0, 0xB4C0FFEE
    )
    backup_original = read_u32(backend, BKPSRAM_NONSECURE)
    write_u32(backend, BKPSRAM_NONSECURE, 0xA55A1234)
    backend._command("backupSram Reset")
    assert read_u32(backend, BKPSRAM_SECURE) == 0xA55A1234
    write_u32(backend, BKPSRAM_NONSECURE, backup_original)
    # Flash aliases share a physical array, but ordinary AHB writes must never
    # act like RAM writes.  Compare bytes already loaded through the host image
    # path here; the dedicated Flash regression drives the KEYR/CR/program/erase
    # state machine from real CPU bus transactions.
    for offset in (0x0, 0x4, 0x100, 0x1FFC):
        assert read_u32(backend, 0x08000000 + offset) == read_u32(
            backend, 0x0C000000 + offset
        )
    # ADC12.CCR is a real shared common register. Exercise its legal PRESC field
    # through both views; ADC1.ISR/CR are state-machine registers and must not be
    # treated as arbitrary alias RAM.
    backend._command("adc1 Reset")
    backend._command("adc12Common Reset")
    write_u32(backend, 0x42028308, 0x00040000)
    assert read_u32(backend, 0x52028308) == 0x00040000
    write_u32(backend, 0x52028308, 0x00000000)
    assert read_u32(backend, 0x42028308) == 0x00000000


def check_immutable_information_memory(backend: RenodeBackend) -> None:
    # RM0456's System Memory/OTP contents are not public. Their exact apertures
    # are represented as immutable unavailable/unprogrammed bytes, never as a
    # writable RAM shortcut.
    assert read_u8(backend, SYSTEM_MEMORY) == 0xFF
    backend._command(f"sysbus WriteByte 0x{SYSTEM_MEMORY:08X} 0x12")
    assert read_u8(backend, SYSTEM_MEMORY) == 0xFF
    assert read_u8(backend, FLASH_OTP) == 0xFF
    backend._command(f"sysbus WriteByte 0x{FLASH_OTP:08X} 0x34")
    assert read_u8(backend, FLASH_OTP) == 0xFF

    # RIT6Q is LQFP64 with internal SMPS (package code 0x08) and 2 MiB Flash.
    # The UID's lot bytes deliberately spell "SIMU575", identifying a
    # configurable simulator instance instead of pretending to be a real die.
    assert read_u16(backend, PACKAGE) == 0x0008
    assert read_u32(backend, UID + 0x0) == 0x00000000
    assert read_u32(backend, UID + 0x4) == 0x4D495300
    assert read_u32(backend, UID + 0x8) == 0x35373555
    assert read_u16(backend, FLASH_SIZE) == 0x0800

    write_u32(backend, UID + 0x4, 0xDEADBEEF)
    assert read_u32(backend, UID + 0x4) == 0x4D495300

    # Only the host-side instance configuration can change the simulated UID.
    backend._command("deviceInformation SetUID 0x11223344 0x55667788 0x99AABBCC")
    assert read_u32(backend, UID + 0x0) == 0x11223344
    assert read_u32(backend, UID + 0x4) == 0x55667788
    assert read_u32(backend, UID + 0x8) == 0x99AABBCC
    backend._command("deviceInformation SetUID 0x00000000 0x4D495300 0x35373555")


def check_u5_usart_registers(backend: RenodeBackend) -> None:
    backend._command("usart3 Reset")
    assert read_u32(backend, USART3_SECURE + 0x1C) == 0x000000C0

    # U5 CR1 has UE/RE/TE at bits 0/2/3. Their acknowledge flags are exposed
    # in ISR at bits 22/21; this is precisely where the legacy STM32 model was
    # register-incompatible.
    write_u32(backend, USART3_SECURE + 0x00, 0x0000000D)
    status = read_u32(backend, USART3_SECURE + 0x1C)
    assert status & 0x00600000 == 0x00600000, f"USART ACK flags: 0x{status:08X}"

    write_u32(backend, USART3_NONSECURE + 0x0C, 0x00000683)
    assert read_u32(backend, USART3_SECURE + 0x0C) == 0x00000683

    write_u32(backend, USART3_SECURE + 0x28, 0x5A)
    assert read_u32(backend, USART3_SECURE + 0x1C) & (1 << 6)
    write_u32(backend, USART3_SECURE + 0x20, 1 << 6)
    assert read_u32(backend, USART3_SECURE + 0x1C) & (1 << 6) == 0

    backend._command("usart3 WriteChar 0xA5")
    assert read_u32(backend, USART3_SECURE + 0x1C) & (1 << 5)
    assert read_u32(backend, USART3_SECURE + 0x24) == 0xA5


def check_gpdma1_registers_and_transfers(backend: RenodeBackend) -> None:
    backend._command("gpdma1 Reset")
    backend._command("nvic Reset")

    # The 16 channel files have the U575 offsets/reset state and both security
    # aliases address one physical controller.
    for channel in range(16):
        ns = gpdma_channel(GPDMA1_NONSECURE, channel)
        secure = gpdma_channel(GPDMA1_SECURE, channel)
        assert read_u32(backend, ns + GPDMA_SR) == GPDMA_IDLEF
        assert read_u32(backend, secure + GPDMA_SR) == GPDMA_IDLEF
        for offset in (
            0x00,
            GPDMA_FCR,
            GPDMA_CR,
            GPDMA_TR1,
            GPDMA_TR2,
            GPDMA_BR1,
            GPDMA_SAR,
            GPDMA_DAR,
            GPDMA_LLR,
        ):
            assert read_u32(backend, ns + offset) == 0
        if channel >= 12:
            assert read_u32(backend, ns + GPDMA_TR3) == 0
            assert read_u32(backend, ns + GPDMA_BR2) == 0

    write_u32(backend, GPDMA1_NONSECURE + 0x00, 1 << 15)
    assert read_u32(backend, GPDMA1_SECURE + 0x00) == 1 << 15
    write_u32(backend, GPDMA1_SECURE + 0x08, 1 << 15)
    write_u32(backend, GPDMA1_NONSECURE + 0x00, 0)
    assert read_u32(backend, GPDMA1_SECURE + 0x00) == 1 << 15
    backend._command("gpdma1 Reset")

    # SECCFGR/PRIVCFGR for an enabled channel are read-only even without the
    # persistent RCFGLOCKR bit. Keep ch0 waiting on an inactive request while
    # checking that rule, then prove the bits become writable after RESET.
    channel0 = gpdma_channel(GPDMA1_NONSECURE, 0)
    write_u32(backend, channel0 + GPDMA_TR1, 1 << 19)
    write_u32(backend, channel0 + GPDMA_TR2, 127)
    write_u32(backend, channel0 + GPDMA_BR1, 1)
    write_u32(backend, channel0 + GPDMA_SAR, 0x200BF700)
    write_u32(backend, channel0 + GPDMA_DAR, 0x200BF710)
    write_u32(backend, channel0 + GPDMA_CR, GPDMA_EN)
    assert read_u32(backend, channel0 + GPDMA_CR) & GPDMA_EN
    write_u32(backend, GPDMA1_NONSECURE + 0x00, 1)
    write_u32(backend, GPDMA1_NONSECURE + 0x04, 1)
    assert read_u32(backend, GPDMA1_SECURE + 0x00) & 1 == 0
    assert read_u32(backend, GPDMA1_SECURE + 0x04) & 1 == 0
    write_u32(backend, channel0 + GPDMA_CR, GPDMA_RESET)
    write_u32(backend, GPDMA1_NONSECURE + 0x00, 1)
    write_u32(backend, GPDMA1_NONSECURE + 0x04, 1)
    assert read_u32(backend, GPDMA1_SECURE + 0x00) & 1
    assert read_u32(backend, GPDMA1_SECURE + 0x04) & 1
    backend._command("gpdma1 Reset")

    # SWREQ memory-to-memory copies must travel through Renode's system bus.
    # Exercise all three legal data widths independently, including address
    # progression, byte-count BNDT, HT/TC flags, masked status and W1C clears.
    source_words = (0x04030201, 0x88776655, 0xD4C3B2A1)
    for channel in range(16):
        # Channels 0/1/2 cover byte/half-word/word. The remaining channels use
        # byte width so every register file and every dedicated IRQ line is
        # exercised by a real completed transfer, not only by reset reads.
        width_code = channel if channel < 3 else 0
        irq = gpdma_channel_irq(channel)
        clear_secure_nvic_pending(backend, irq)
        source = 0x200BF800 + channel * 0x40
        destination = source + 0x20
        for index, value in enumerate(source_words):
            write_u32(backend, source + index * 4, value)
            write_u32(backend, destination + index * 4, 0)

        channel_base = gpdma_channel(GPDMA1_NONSECURE, channel)
        transfer1 = (
            width_code
            | (1 << 3)
            | (width_code << 16)
            | (1 << 19)
        )
        write_u32(backend, channel_base + GPDMA_TR1, transfer1)
        write_u32(backend, channel_base + GPDMA_TR2, 1 << 9)
        write_u32(backend, channel_base + GPDMA_BR1, 12)
        write_u32(backend, channel_base + GPDMA_SAR, source)
        write_u32(backend, channel_base + GPDMA_DAR, destination)
        write_u32(
            backend,
            channel_base + GPDMA_CR,
            GPDMA_EN | GPDMA_TCIE | GPDMA_HTIE,
        )

        assert tuple(
            read_u32(backend, destination + index * 4)
            for index in range(len(source_words))
        ) == source_words
        assert read_u32(backend, channel_base + GPDMA_BR1) & 0xFFFF == 0
        assert read_u32(backend, channel_base + GPDMA_SAR) == source + 12
        assert read_u32(backend, channel_base + GPDMA_DAR) == destination + 12
        status = read_u32(backend, channel_base + GPDMA_SR)
        assert status & (GPDMA_IDLEF | GPDMA_TCF | GPDMA_HTF) == (
            GPDMA_IDLEF | GPDMA_TCF | GPDMA_HTF
        )
        assert read_u32(backend, channel_base + GPDMA_CR) & GPDMA_EN == 0
        assert read_u32(backend, GPDMA1_NONSECURE + 0x0C) & (1 << channel)
        assert read_u32(backend, GPDMA1_NONSECURE + 0x10) == 0
        assert read_secure_nvic_pending(backend, irq), (
            f"GPDMA channel {channel} IRQ{irq} did not reach the secure NVIC"
        )

        write_u32(
            backend,
            channel_base + GPDMA_FCR,
            GPDMA_TCF | GPDMA_HTF,
        )
        assert read_u32(backend, channel_base + GPDMA_FCR) == 0
        assert read_u32(backend, channel_base + GPDMA_SR) == GPDMA_IDLEF
        assert read_u32(backend, GPDMA1_NONSECURE + 0x0C) & (1 << channel) == 0
        clear_secure_nvic_pending(backend, irq)
        assert not read_secure_nvic_pending(backend, irq)

    # Invalid direct settings and unsupported linked-list execution report the
    # architected USEF/ULEF flags instead of silently approximating a copy.
    for channel, transfer1, linked_list, flag in (
        (0, 3 | (1 << 19), 0, GPDMA_USEF),
        (1, 1 << 19, 0x20000000, GPDMA_ULEF),
    ):
        irq = gpdma_channel_irq(channel)
        channel_base = gpdma_channel(GPDMA1_NONSECURE, channel)
        clear_secure_nvic_pending(backend, irq)
        write_u32(backend, channel_base + GPDMA_TR1, transfer1)
        write_u32(backend, channel_base + GPDMA_TR2, 1 << 9)
        write_u32(backend, channel_base + GPDMA_BR1, 4)
        write_u32(backend, channel_base + GPDMA_SAR, 0x200BF700)
        write_u32(backend, channel_base + GPDMA_DAR, 0x200BF710)
        write_u32(backend, channel_base + GPDMA_LLR, linked_list)
        write_u32(backend, channel_base + GPDMA_CR, GPDMA_EN | flag)
        assert read_u32(backend, channel_base + GPDMA_SR) & flag
        assert read_u32(backend, channel_base + GPDMA_CR) & GPDMA_EN == 0
        assert read_u32(backend, GPDMA1_NONSECURE + 0x0C) & (1 << channel)
        assert read_secure_nvic_pending(backend, irq)
        write_u32(backend, channel_base + GPDMA_FCR, flag)
        clear_secure_nvic_pending(backend, irq)
        assert read_u32(backend, channel_base + GPDMA_SR) == GPDMA_IDLEF
        assert not read_secure_nvic_pending(backend, irq)

    # SUSP has its own held flag/IRQ and CxCR.RESET leaves transfer registers
    # programmed while returning the channel execution state to idle.
    channel = 2
    irq = gpdma_channel_irq(channel)
    channel_base = gpdma_channel(GPDMA1_NONSECURE, channel)
    clear_secure_nvic_pending(backend, irq)
    write_u32(backend, channel_base + GPDMA_TR1, 1 << 19)
    write_u32(backend, channel_base + GPDMA_TR2, 127)
    write_u32(backend, channel_base + GPDMA_BR1, 1)
    write_u32(backend, channel_base + GPDMA_SAR, 0x200BF700)
    write_u32(backend, channel_base + GPDMA_DAR, 0x200BF710)
    write_u32(backend, channel_base + GPDMA_CR, GPDMA_EN | GPDMA_SUSPF)
    write_u32(backend, channel_base + GPDMA_CR, (1 << 2) | GPDMA_SUSPF)
    assert read_u32(backend, channel_base + GPDMA_SR) & GPDMA_SUSPF
    assert read_secure_nvic_pending(backend, irq)
    write_u32(backend, channel_base + GPDMA_FCR, GPDMA_SUSPF)
    clear_secure_nvic_pending(backend, irq)
    write_u32(backend, channel_base + GPDMA_CR, GPDMA_RESET)
    assert read_u32(backend, channel_base + GPDMA_SR) == GPDMA_IDLEF
    assert read_u32(backend, channel_base + GPDMA_TR2) == 127

    # USART3_RX is a genuine level handshake on REQSEL=28. Each injected UART
    # byte enters RDR first; DMA then performs a bus read that pops RXNE and a
    # bus write into SRAM. No guest state or firmware buffer is injected.
    backend._command("gpdma1 Reset")
    backend._command("usart3 Reset")
    destination = 0x200BFA00
    write_u32(backend, destination, 0)
    channel = 3
    channel_base = gpdma_channel(GPDMA1_NONSECURE, channel)
    write_u32(backend, USART3_NONSECURE + 0x00, 0x00000005)  # UE | RE
    write_u32(backend, USART3_NONSECURE + 0x08, 1 << 6)  # CR3.DMAR
    write_u32(backend, channel_base + GPDMA_TR1, 1 << 19)  # byte, fixed -> inc
    write_u32(backend, channel_base + GPDMA_TR2, 28)
    write_u32(backend, channel_base + GPDMA_BR1, 2)
    write_u32(backend, channel_base + GPDMA_SAR, USART3_NONSECURE + 0x24)
    write_u32(backend, channel_base + GPDMA_DAR, destination)
    clear_secure_nvic_pending(backend, 32)
    write_u32(backend, channel_base + GPDMA_CR, GPDMA_EN | GPDMA_TCIE)

    backend._command("usart3 WriteChar 0xA5")
    assert read_u8(backend, destination) == 0xA5
    assert read_u32(backend, channel_base + GPDMA_BR1) & 0xFFFF == 1
    assert read_u32(backend, channel_base + GPDMA_SAR) == USART3_NONSECURE + 0x24
    assert read_u32(backend, channel_base + GPDMA_DAR) == destination + 1
    assert read_u32(backend, channel_base + GPDMA_CR) & GPDMA_EN
    assert read_u32(backend, channel_base + GPDMA_SR) & GPDMA_TCF == 0
    assert read_u32(backend, channel_base + GPDMA_SR) & GPDMA_HTF
    assert read_u32(backend, GPDMA1_NONSECURE + 0x0C) & (1 << channel) == 0
    assert read_u32(backend, USART3_NONSECURE + 0x1C) & (1 << 5) == 0
    assert not read_secure_nvic_pending(backend, 32)

    backend._command("usart3 WriteChar 0x5A")
    assert read_u8(backend, destination + 1) == 0x5A
    assert read_u32(backend, channel_base + GPDMA_BR1) & 0xFFFF == 0
    assert read_u32(backend, channel_base + GPDMA_SAR) == USART3_NONSECURE + 0x24
    assert read_u32(backend, channel_base + GPDMA_DAR) == destination + 2
    status = read_u32(backend, channel_base + GPDMA_SR)
    assert status & (GPDMA_IDLEF | GPDMA_TCF) == GPDMA_IDLEF | GPDMA_TCF
    assert read_u32(backend, channel_base + GPDMA_CR) & GPDMA_EN == 0
    assert read_u32(backend, GPDMA1_NONSECURE + 0x0C) & (1 << channel)
    assert read_u32(backend, USART3_NONSECURE + 0x1C) & (1 << 5) == 0
    assert read_secure_nvic_pending(backend, 32)

    write_u32(
        backend,
        channel_base + GPDMA_FCR,
        GPDMA_TCF | GPDMA_HTF,
    )
    assert read_u32(backend, GPDMA1_NONSECURE + 0x0C) & (1 << channel) == 0
    clear_secure_nvic_pending(backend, 32)
    assert not read_secure_nvic_pending(backend, 32)
    write_u32(backend, channel_base + GPDMA_CR, GPDMA_RESET)
    assert read_u32(backend, channel_base + GPDMA_SR) == GPDMA_IDLEF
    assert read_u32(backend, channel_base + GPDMA_TR1) == 1 << 19
    assert read_u32(backend, channel_base + GPDMA_TR2) == 28
    assert read_u32(backend, channel_base + GPDMA_SAR) == USART3_NONSECURE + 0x24
    assert read_u32(backend, channel_base + GPDMA_DAR) == destination + 2


def check_svd_reset_values_and_icache_command(backend: RenodeBackend) -> None:
    backend._command("pwr Reset")
    assert read_u32(backend, PWR_SECURE + 0x0C) == 0x00008000
    assert read_u32(backend, PWR_SECURE + 0x3C) == 0x00008000

    backend._command("gpioPortA Reset")
    assert read_u32(backend, GPIOA_SECURE + GPIO_MODER) == 0xABFFFFFF
    assert read_u32(backend, GPIOA_SECURE + 0x08) == 0x0C000000
    assert read_u32(backend, GPIOA_SECURE + GPIO_PUPDR) == 0x64000000
    assert read_u32(backend, GPIOA_SECURE + 0x30) == 0x0000FFFF

    backend._command("icache Reset")
    assert read_u32(backend, ICACHE_SECURE + 0x04) == 0x00000001
    assert read_u32(backend, ICACHE_SECURE + 0x04) == 0x00000001
    backend._command("cpu IsHalted true")
    backend._command("start")
    time.sleep(0.02)
    backend._command("pause")
    backend._command("cpu IsHalted false")
    assert read_u32(backend, ICACHE_SECURE + 0x04) == 0x00000002
    write_u32(backend, ICACHE_SECURE + 0x0C, 0x00000002)
    write_u32(backend, ICACHE_SECURE + 0x00, 0x00000006)
    assert read_u32(backend, ICACHE_SECURE + 0x04) & 1
    assert read_u32(backend, ICACHE_SECURE + 0x04) & 1
    backend._command("cpu IsHalted true")
    backend._command("start")
    time.sleep(0.02)
    backend._command("pause")
    backend._command("cpu IsHalted false")
    completed = read_u32(backend, ICACHE_SECURE + 0x04)
    assert completed & 1 == 0 and completed & 2


def check_generated_window_reset_baseline(backend: RenodeBackend) -> None:
    # These remain register-window only, but their reset image must be generated
    # from ST's SVD rather than fabricated as all-zero RAM.
    backend._command("runMacro $resetSvdWindows", timeout=10.0)
    # RTC/TAMP are now a clock-gated physical backup-domain model. CRS remains
    # a generated S/NS window and provides a non-zero exact-SVD reset oracle.
    assert read_u32(backend, 0x40006004) == 0x2022BB7F  # CRS_CFGR
    assert read_u32(backend, 0x50006004) == 0x2022BB7F  # same secure view
    # GPDMA1 is now hand-written, so reset it explicitly rather than relying on
    # the generated-window reset macro.
    backend._command("gpdma1 Reset")
    assert read_u32(backend, 0x40020060) == 0x00000001  # GPDMA1_C0SR
    assert read_u32(backend, 0x50020060) == 0x00000001
    assert read_u32(backend, 0xE0044000) == 0x30076482  # DBGMCU_IDCODE

    # Generated SVD views enforce access modes and are no longer writable byte
    # arrays. The now hand-written TIM2 independently keeps EGR write-only and
    # rejects the variant's non-existent RCR register at offset 0x30.
    write_u32(backend, 0xE0044000, 0xDEADBEEF)
    assert read_u32(backend, 0xE0044000) == 0x30076482
    write_u32(backend, 0x40000014, 0x00000001)  # TIM2_EGR is write-only
    assert read_u32(backend, 0x40000014) == 0
    write_u32(backend, 0x40000030, 0xFFFFFFFF)  # undefined TIM2 hole
    assert read_u32(backend, 0x40000030) == 0


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--timeout",
        type=float,
        default=120.0,
        help=(
            "host-time limit for a non-empty LCD frame; the unmodified "
            "bootloader/app execute about 1.25 s of virtual HAL delays plus "
            "the embedded calculator BootFastForward path"
        ),
    )
    args = parser.parse_args()

    backend = RenodeBackend(ROOT)
    try:
        backend.start()
        frame_count, frame = wait_for_lcd(backend, args.timeout)
        pc = backend.read_pc() or 0
        backend._command("pause")
        # The CPU can complete another panel transaction between wait_for_lcd()
        # and pause. Capture the anti-shortcut baseline only after it is paused,
        # so ordinary firmware refreshes cannot masquerade as an SRAM mirror.
        frame = backend.read_lcd_framebuffer() or b""
        assert frame and any(frame), "LCD frame became empty before paused checks"
        check_fixed_u575_idau(backend)
        check_lcd_is_not_sram_mirrored(backend, frame)
        check_lcd_i8080_pins(backend)
        check_relocated_matrix_lines(backend)
        check_on_key_pad(backend)
        check_memory_and_peripheral_aliases(backend)
        check_immutable_information_memory(backend)
        check_u5_usart_registers(backend)
        check_gpdma1_registers_and_transfers(backend)
        check_svd_reset_values_and_icache_command(backend)
        check_generated_window_reset_baseline(backend)
        print(
            "chip-model PASS: "
            f"pc=0x{pc:08X} lcd_frames={frame_count} "
            f"lcd_nonzero_bytes={sum(value != 0 for value in frame)}"
        )
        return 0
    finally:
        backend.close()


if __name__ == "__main__":
    raise SystemExit(main())
