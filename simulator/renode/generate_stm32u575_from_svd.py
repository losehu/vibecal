#!/usr/bin/env python3
"""Generate strict Renode register-window scaffolding from ST's U575 SVD.

This produces a complete address-map baseline: every SVD peripheral gets a
generated programmer's-view register model unless a hand-written behavioral
model overrides it in ``stm32u575rit6q.repl``.  Unlike a RAM placeholder, the
generated model enforces defined offsets, register widths, reset values,
read/write access and reset masks.  It deliberately implements no peripheral
side effects, DMA, IRQs or timing; the fidelity audit therefore continues to
report every generated window as incomplete.  Secure and non-secure views are
registered on the same object so aliases cannot silently diverge.

The ST SVD makes extensive use of peripheral ``derivedFrom``.  Resolving that
inheritance and honoring ``addressBlock`` is essential: otherwise most secure
aliases silently become empty 1 KiB RAM windows and several large peripherals
are truncated.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import xml.etree.ElementTree as ET
from dataclasses import asdict, dataclass, replace
from pathlib import Path


def find_default_svd() -> Path:
    configured = os.environ.get("STM32U575_SVD")
    if configured:
        return Path(configured).expanduser()

    plugin_root = Path("/Applications/STM32CubeIDE.app/Contents/Eclipse/plugins")
    pattern = (
        "com.st.stm32cube.ide.mcu.productdb.debug_*/resources/cmsis/"
        "STMicroelectronics_CMSIS_SVD/STM32U575.svd"
    )
    candidates = sorted(plugin_root.glob(pattern), reverse=True)
    if candidates:
        return candidates[0]

    return Path("STM32U575.svd")


DEFAULT_SVD = find_default_svd()

DEFAULT_OUT_DIR = Path(__file__).resolve().parent / "generated"

HAND_WRITTEN = {
    "ADC1",
    "ADC12",
    "CRC",
    "CORDIC",
    "DCACHE",
    "GPDMA1",
    "GTZC1_MPCBB1",
    "GTZC1_MPCBB2",
    "GTZC1_MPCBB3",
    "GTZC1_TZIC",
    "GTZC1_TZSC",
    "GTZC2_MPCBB4",
    "GTZC2_TZIC",
    "GTZC2_TZSC",
    "ICache",
    "IWDG",
    "OCTOSPI1",
    "EXTI",
    "FLASH",
    "GPIOA",
    "GPIOB",
    "GPIOC",
    "GPIOD",
    "GPIOE",
    "GPIOF",
    "GPIOG",
    "GPIOH",
    "GPIOI",
    "HASH",
    "I2C1",
    "I2C2",
    "I2C3",
    "I2C4",
    "LPTIM1",
    "LPTIM2",
    "LPTIM3",
    "LPTIM4",
    "LPDMA1",
    "PWR",
    "RAMCFG",
    "RCC",
    "RNG",
    "RTC",
    "TAMP",
    "WWDG",
    "SPI1",
    "SPI2",
    "SPI3",
    "SYSCFG",
    "TIM1",
    "TIM2",
    "TIM3",
    "TIM4",
    "TIM5",
    "TIM6",
    "TIM7",
    "TIM8",
    "TIM15",
    "TIM16",
    "TIM17",
    "SEC_ADC1",
    "SEC_ADC12",
    "SEC_CRC",
    "SEC_CORDIC",
    "SEC_DCACHE",
    "SEC_EXTI",
    "SEC_FLASH",
    "SEC_GPDMA1",
    "SEC_GTZC1_MPCBB1",
    "SEC_GTZC1_MPCBB2",
    "SEC_GTZC1_MPCBB3",
    "SEC_GTZC1_TZIC",
    "SEC_GTZC1_TZSC",
    "SEC_GTZC2_MPCBB4",
    "SEC_GTZC2_TZIC",
    "SEC_GTZC2_TZSC",
    "SEC_ICache",
    "SEC_IWDG",
    "SEC_OCTOSPI1",
    "SEC_GPIOA",
    "SEC_GPIOB",
    "SEC_GPIOC",
    "SEC_GPIOD",
    "SEC_GPIOE",
    "SEC_GPIOF",
    "SEC_GPIOG",
    "SEC_GPIOH",
    "SEC_GPIOI",
    "SEC_HASH",
    "SEC_I2C1",
    "SEC_I2C2",
    "SEC_I2C3",
    "SEC_I2C4",
    "SEC_LPTIM1",
    "SEC_LPTIM2",
    "SEC_LPTIM3",
    "SEC_LPTIM4",
    "SEC_LPDMA1",
    "SEC_PWR",
    "SEC_RAMCFG",
    "SEC_RCC",
    "SEC_RNG",
    "SEC_RTC",
    "SEC_TAMP",
    "SEC_WWDG",
    "SEC_SPI1",
    "SEC_SPI2",
    "SEC_SPI3",
    "SEC_SYSCFG",
    "SEC_TIM1",
    "SEC_TIM2",
    "SEC_TIM3",
    "SEC_TIM4",
    "SEC_TIM5",
    "SEC_TIM6",
    "SEC_TIM7",
    "SEC_TIM8",
    "SEC_TIM15",
    "SEC_TIM16",
    "SEC_TIM17",
    "SEC_USART1",
    "SEC_USART2",
    "SEC_USART3",
    "SEC_UART4",
    "SEC_UART5",
    "SEC_LPUART1",
    "USART1",
    "USART2",
    "USART3",
    "UART4",
    "UART5",
    "LPUART1",
}

# ST's CMSIS-SVD 2.2 file named ``STM32U575.svd`` contains three security
# accelerators that are not present in the STM32U575 product line.  They are
# STM32U585-class blocks: the U575-specific CMSIS device header declares no
# PKA/OTFDEC base, clock, reset, interrupt or peripheral pointer, and DS13737's
# U575 feature list contains HASH/RNG but not PKA or OTFDEC.  Treating those
# SVD records as 1-KiB/8-KiB register RAM makes the simulated address map less
# accurate, not more complete.  Keep the raw parser lossless, then apply this
# explicit exact-part filter to every production artifact.
STM32U575_LINE_EXCLUDED_LOGICAL_PERIPHERALS = frozenset(
    {"PKA", "OTFDEC1", "OTFDEC2"}
)


@dataclass(frozen=True)
class RegisterInfo:
    name: str
    offset: int
    size: int
    reset: int
    access: str
    reset_mask: int


@dataclass(frozen=True)
class InterruptInfo:
    name: str
    value: int
    description: str


@dataclass(frozen=True)
class PeripheralInfo:
    name: str
    repl_name: str
    base: int
    size: int
    description: str
    registers: list[RegisterInfo]
    interrupts: list[InterruptInfo]
    hand_written: bool
    derived_from: str | None


# Exact-part corrections where STM32U575.svd 2.2 disagrees with RM0456 Rev 7.
# Keep these as narrow, reviewable overrides: the raw parser remains lossless
# and the production inventory records the public U575 programmer's view.
STM32U575_EXACT_REGISTER_RESET_OVERRIDES = {
    ("RCC", 0x20): 0x00000000,  # RCC_CFGR2; 0x6000 is the U59x+ reset
    ("RNG", 0x00): 0x00800D00,  # RNG_CR
    ("RNG", 0x10): 0x000072AC,  # RNG_HTCR
    # STM32U575.svd 2.2 carries the U59x+ SYSCFG reset image.  The U575
    # programmer's view in RM0456 and stm32u575xx.h uses these narrower values.
    ("SYSCFG", 0x04): 0x00000000,  # SYSCFG_CFGR1
    ("SYSCFG", 0x1C): 0x0000000A,  # SYSCFG_CCCSR
    ("SYSCFG", 0x24): 0x00007878,  # SYSCFG_CCCR
}

# Family-superset SVD registers that are absent from the exact U575 CMSIS
# TypeDef/reference-manual view.  Filtering them is more faithful than
# presenting writable storage for hardware which does not exist on this die.
STM32U575_EXACT_REMOVED_REGISTER_OFFSETS = {
    # U575 implements RAMCFG memory instances M1..M5 for SRAM1/2/3/4 and
    # BKPSRAM.  The SVD's M6 template belongs to parts with another SRAM bank.
    "RAMCFG": frozenset({0x140, 0x148, 0x168}),
    # OTG_HS PHY control/tuning belong to later U59x-class parts.  U575 has
    # the OTG_FS block and SYSCFG_TypeDef ends at RSSCMDR (0x2C).
    "SYSCFG": frozenset({0x74, 0x7C}),
}

STM32U575_EXACT_ADDED_REGISTERS = {
    # RNG_NSCR exists at 0x0C in RM0456 48.7.4 but is absent from SVD 2.2.
    "RNG": (
        RegisterInfo(
            name="NSCR",
            offset=0x0C,
            size=32,
            reset=0x0003FFFF,
            access="read-write",
            reset_mask=0xFFFFFFFF,
        ),
    ),
}


def parse_int(value: str | None, default: int = 0) -> int:
    if value is None:
        return default
    text = value.strip()
    # ST writes interrupt numbers as 001, 061, etc. Python's base-0 parser
    # rejects those strings even though CMSIS-SVD treats them as decimal.
    if re.fullmatch(r"[+-]?0[0-9]+", text):
        return int(text, 10)
    return int(text, 0)


def clean_name(name: str) -> str:
    name = re.sub(r"[^0-9A-Za-z_]", "_", name)
    if name[0].isdigit():
        name = f"p_{name}"
    return name[0].lower() + name[1:]


def csharp_type_name(name: str) -> str:
    identifier = re.sub(r"[^0-9A-Za-z_]", "_", name)
    if identifier[0].isdigit():
        identifier = f"P_{identifier}"
    return f"STM32U575_{identifier}_SVDWindow"


def csharp_string(value: str) -> str:
    return value.replace("\\", "\\\\").replace('"', '\\"')


def expand_dim_values(node: ET.Element) -> list[tuple[str, int]]:
    """Return (name, extra_offset) pairs for an SVD register/cluster array."""
    name = node.findtext("name") or ""
    dim = parse_int(node.findtext("dim"), 1)
    if dim <= 1:
        return [(name, 0)]

    increment = parse_int(node.findtext("dimIncrement"))
    raw_indices = (node.findtext("dimIndex") or "").strip()
    if raw_indices:
        indices: list[str] = []
        for part in raw_indices.split(","):
            part = part.strip()
            match = re.fullmatch(r"(-?\d+)-(-?\d+)", part)
            if match:
                first, last = (int(value) for value in match.groups())
                step = 1 if last >= first else -1
                indices.extend(str(value) for value in range(first, last + step, step))
            else:
                indices.append(part)
    else:
        indices = [str(index) for index in range(dim)]
    if len(indices) != dim:
        raise ValueError(f"{name}: dim={dim} but dimIndex has {len(indices)} entries")

    def format_name(index: str) -> str:
        return name.replace("%s", index) if "%s" in name else f"{name}{index}"

    return [(format_name(index), position * increment) for position, index in enumerate(indices)]


def parse_registers(
    registers_node: ET.Element | None,
    *,
    default_size: int = 32,
    default_reset: int = 0,
    default_access: str = "",
    default_reset_mask: int = 0xFFFFFFFF,
) -> list[RegisterInfo]:
    if registers_node is None:
        return []

    result: list[RegisterInfo] = []

    def walk(container: ET.Element, prefix: str = "", base_offset: int = 0) -> None:
        for child in container:
            tag = child.tag.rsplit("}", 1)[-1]
            if tag == "register":
                register_offset = parse_int(child.findtext("addressOffset"))
                size = parse_int(child.findtext("size"), default_size)
                reset = parse_int(child.findtext("resetValue"), default_reset)
                access = child.findtext("access") or default_access
                reset_mask = parse_int(
                    child.findtext("resetMask"), default_reset_mask
                )
                for name, extra_offset in expand_dim_values(child):
                    result.append(
                        RegisterInfo(
                            name=f"{prefix}{name}",
                            offset=base_offset + register_offset + extra_offset,
                            size=size,
                            reset=reset,
                            access=access,
                            reset_mask=reset_mask,
                        )
                    )
            elif tag == "cluster":
                cluster_offset = parse_int(child.findtext("addressOffset"))
                for name, extra_offset in expand_dim_values(child):
                    walk(
                        child,
                        prefix=f"{prefix}{name}.",
                        base_offset=base_offset + cluster_offset + extra_offset,
                    )

    walk(registers_node)
    return result


def inferred_peripheral_size(registers: list[RegisterInfo]) -> int:
    max_end = 0
    for register in registers:
        max_end = max(max_end, register.offset + max(1, (register.size + 7) // 8))
    return max_end


def load_peripherals(svd: Path) -> list[PeripheralInfo]:
    root = ET.parse(svd).getroot()
    peripherals: list[PeripheralInfo] = []
    peripheral_nodes = {
        peripheral.findtext("name"): peripheral
        for peripheral in root.find("peripherals").findall("peripheral")
        if peripheral.findtext("name") is not None
    }
    resolved: dict[
        str, tuple[str, list[RegisterInfo], int, list[InterruptInfo]]
    ] = {}

    device_size = parse_int(root.findtext("size"), 32)
    device_reset = parse_int(root.findtext("resetValue"), 0)
    device_access = root.findtext("access") or ""
    device_reset_mask = parse_int(root.findtext("resetMask"), 0xFFFFFFFF)

    def resolve(
        name: str, stack: tuple[str, ...] = ()
    ) -> tuple[str, list[RegisterInfo], int, list[InterruptInfo]]:
        if name in resolved:
            return resolved[name]
        if name in stack:
            raise ValueError(f"cyclic SVD peripheral inheritance: {' -> '.join((*stack, name))}")

        peripheral = peripheral_nodes[name]
        parent_name = peripheral.get("derivedFrom")
        parent_description = ""
        parent_registers: list[RegisterInfo] = []
        parent_size = 0
        parent_interrupts: list[InterruptInfo] = []
        if parent_name:
            if parent_name not in peripheral_nodes:
                raise ValueError(f"{name}: unknown derivedFrom peripheral {parent_name}")
            parent_description, parent_registers, parent_size, parent_interrupts = resolve(
                parent_name, (*stack, name)
            )

        description = " ".join(
            ((peripheral.findtext("description") or parent_description)).split()
        )
        peripheral_default_size = parse_int(peripheral.findtext("size"), device_size)
        peripheral_default_reset = parse_int(
            peripheral.findtext("resetValue"), device_reset
        )
        peripheral_default_access = peripheral.findtext("access") or device_access
        peripheral_default_reset_mask = parse_int(
            peripheral.findtext("resetMask"), device_reset_mask
        )
        registers_node = peripheral.find("registers")
        registers = (
            parse_registers(
                registers_node,
                default_size=peripheral_default_size,
                default_reset=peripheral_default_reset,
                default_access=peripheral_default_access,
                default_reset_mask=peripheral_default_reset_mask,
            )
            if registers_node is not None
            else list(parent_registers)
        )

        address_block = peripheral.find("addressBlock")
        if address_block is not None and address_block.findtext("size") is not None:
            size = parse_int(address_block.findtext("size"))
        elif parent_size:
            size = parent_size
        else:
            size = inferred_peripheral_size(registers)
        if size <= 0:
            raise ValueError(f"{name}: no usable addressBlock or registers")

        interrupt_nodes = peripheral.findall("interrupt")
        if interrupt_nodes:
            interrupts = [
                InterruptInfo(
                    name=interrupt.findtext("name") or "",
                    value=parse_int(interrupt.findtext("value")),
                    description=" ".join(
                        (interrupt.findtext("description") or "").split()
                    ),
                )
                for interrupt in interrupt_nodes
            ]
        elif name.startswith("SEC_") and name.removeprefix("SEC_") in peripheral_nodes:
            interrupts = list(resolve(name.removeprefix("SEC_"), (*stack, name))[3])
        else:
            interrupts = list(parent_interrupts)

        address_offset = (
            parse_int(address_block.findtext("offset"))
            if address_block is not None
            else 0
        )
        usage = (
            (address_block.findtext("usage") or "registers")
            if address_block is not None
            else "registers"
        )
        if address_offset != 0 or usage != "registers":
            raise ValueError(
                f"{name}: unsupported addressBlock offset/usage "
                f"0x{address_offset:X}/{usage}"
            )

        resolved[name] = (description, registers, size, interrupts)
        return resolved[name]

    for peripheral in peripheral_nodes.values():
        name = peripheral.findtext("name")
        if name is None:
            continue
        base = parse_int(peripheral.findtext("baseAddress"))
        # DCB is part of the Arm CoreSight/NVIC system window already owned by
        # Renode's Cortex-M/NVIC model.  DBGMCU at 0xE0044000 is an STM32 block
        # and must remain in the generated inventory.
        if name == "DCB":
            continue
        description, registers, size, interrupts = resolve(name)

        peripherals.append(
            PeripheralInfo(
                name=name,
                repl_name=clean_name(name),
                base=base,
                size=size,
                description=description,
                registers=registers,
                interrupts=interrupts,
                hand_written=name in HAND_WRITTEN,
                derived_from=peripheral.get("derivedFrom"),
            )
        )

    peripherals.sort(key=lambda peripheral: (peripheral.base, peripheral.name))
    for current, following in zip(peripherals, peripherals[1:]):
        if current.base + current.size > following.base:
            raise ValueError(
                f"overlapping SVD address blocks: {current.name} "
                f"[0x{current.base:X},0x{current.base + current.size:X}) and "
                f"{following.name} @ 0x{following.base:X}"
            )
    return peripherals


def filter_exact_stm32u575(
    peripherals: list[PeripheralInfo],
) -> list[PeripheralInfo]:
    """Apply the public exact-U575 line filter and narrow SVD corrections."""

    present = {item.name.removeprefix("SEC_") for item in peripherals}
    missing_from_source = STM32U575_LINE_EXCLUDED_LOGICAL_PERIPHERALS - present
    if missing_from_source:
        raise ValueError(
            "STM32U575 SVD exact-part exclusions disappeared from the source: "
            + ", ".join(sorted(missing_from_source))
        )
    filtered = [
        item
        for item in peripherals
        if item.name.removeprefix("SEC_")
        not in STM32U575_LINE_EXCLUDED_LOGICAL_PERIPHERALS
    ]
    corrected: list[PeripheralInfo] = []
    for item in filtered:
        canonical = item.name.removeprefix("SEC_")
        removed_offsets = STM32U575_EXACT_REMOVED_REGISTER_OFFSETS.get(
            canonical, frozenset()
        )
        registers = [
            replace(
                register,
                reset=STM32U575_EXACT_REGISTER_RESET_OVERRIDES.get(
                    (canonical, register.offset), register.reset
                ),
            )
            for register in item.registers
            if register.offset not in removed_offsets
        ]
        existing_offsets = {register.offset for register in registers}
        for register in STM32U575_EXACT_ADDED_REGISTERS.get(canonical, ()):
            if register.offset not in existing_offsets:
                registers.append(register)
        registers.sort(key=lambda register: register.offset)
        corrected.append(replace(item, registers=registers))
    return corrected


def write_json(peripherals: list[PeripheralInfo], path: Path) -> None:
    payload = [asdict(peripheral) for peripheral in peripherals]
    path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


def write_repl(peripherals: list[PeripheralInfo], path: Path) -> None:
    lines = [
        "// Auto-generated by generate_stm32u575_from_svd.py.",
        "// Strict SVD register views only; no peripheral side effects or timing.",
        "// Entries marked hand_written=true are modeled in stm32u575rit6q.repl.",
        "",
    ]
    groups: dict[str, list[PeripheralInfo]] = {}
    for peripheral in peripherals:
        if not peripheral.hand_written:
            canonical_name = peripheral.name.removeprefix("SEC_")
            groups.setdefault(canonical_name, []).append(peripheral)

    ordered_groups = sorted(groups.items(), key=lambda item: min(p.base for p in item[1]))
    for group_index, (canonical_name, instances) in enumerate(ordered_groups):
        instances.sort(key=lambda peripheral: peripheral.base)
        sizes = {peripheral.size for peripheral in instances}
        register_layouts = {tuple(peripheral.registers) for peripheral in instances}
        if len(sizes) != 1 or len(register_layouts) != 1:
            raise ValueError(f"{canonical_name}: secure/non-secure SVD aliases disagree")

        repl_name = clean_name(canonical_name)
        type_name = csharp_type_name(canonical_name)
        if len(instances) == 1:
            peripheral = instances[0]
            lines.extend(
                [
                    f"{repl_name}: STMCAL.{type_name} @ sysbus 0x{peripheral.base:08X}",
                    f"    // {peripheral.name}: {peripheral.description}",
                ]
            )
        else:
            lines.append(f"{repl_name}: STMCAL.{type_name} @ {{")
            for index, peripheral in enumerate(instances):
                terminator = ";" if index + 1 < len(instances) else ""
                lines.append(f"        sysbus 0x{peripheral.base:08X}{terminator}")
            lines.extend(
                [
                    "    }",
                    f"    // {' / '.join(p.name for p in instances)}: {instances[0].description}",
                ]
            )
        if group_index == 0:
            lines.extend(
                [
                    "    preinit:",
                    "        include @stm32u575_svd_windows.cs",
                ]
            )
        lines.append("")
    path.write_text("\n".join(lines), encoding="utf-8")


def effective_registers(peripheral: PeripheralInfo) -> list[dict[str, object]]:
    """Merge SVD alternate-register views at a shared byte offset.

    Without the peripheral's mode semantics an alternate view cannot be
    selected correctly.  The generated register shell therefore exposes the
    union of readable/writable directions and marks conflicting reset values
    as ambiguous instead of silently choosing one.
    """
    by_offset: dict[int, list[RegisterInfo]] = {}
    for register in peripheral.registers:
        by_offset.setdefault(register.offset, []).append(register)

    result: list[dict[str, object]] = []
    for offset, registers in sorted(by_offset.items()):
        resets = {register.reset & register.reset_mask for register in registers}
        accesses = {register.access or "read-write" for register in registers}
        register_mask = 0
        for register in registers:
            register_mask |= register.reset_mask
        readable = any(access != "write-only" for access in accesses)
        writable = any(access != "read-only" for access in accesses)
        if readable and writable:
            access = "ReadWrite"
        elif readable:
            access = "ReadOnly"
        else:
            access = "WriteOnly"
        width = max(register.size for register in registers)
        if width not in (8, 16, 32):
            raise ValueError(
                f"{peripheral.name}+0x{offset:X}: unsupported {width}-bit register"
            )
        result.append(
            {
                "offset": offset,
                "width": width,
                "reset": next(iter(resets)) if len(resets) == 1 else 0,
                "mask": register_mask,
                "access": access,
                "ambiguous": len(resets) != 1,
                "name": " / ".join(register.name for register in registers),
            }
        )
    return result


def write_csharp(peripherals: list[PeripheralInfo], path: Path) -> None:
    groups: dict[str, list[PeripheralInfo]] = {}
    for peripheral in peripherals:
        if not peripheral.hand_written:
            groups.setdefault(peripheral.name.removeprefix("SEC_"), []).append(peripheral)

    lines = [
        "// Auto-generated by generate_stm32u575_from_svd.py.",
        "// Programmer's-view register constraints only: no hardware behavior or timing.",
        "using System;",
        "using System.Collections.Generic;",
        "using Antmicro.Renode.Logging;",
        "using Antmicro.Renode.Peripherals.Bus;",
        "",
        "namespace Antmicro.Renode.Peripherals.STMCAL",
        "{",
        "    public abstract class STM32U575_SVDWindowBase : IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize",
        "    {",
        "        protected STM32U575_SVDWindowBase(string peripheralName, long size, RegisterDescriptor[] descriptors)",
        "        {",
        "            this.peripheralName = peripheralName;",
        "            Size = size;",
        "            this.descriptors = descriptors;",
        "            values = new uint[descriptors.Length];",
        "            reported = new HashSet<string>();",
        "            Reset();",
        "        }",
        "",
        "        public void Reset()",
        "        {",
        "            lock(locker)",
        "            {",
        "                for(var index = 0; index < descriptors.Length; index++)",
        "                {",
        "                    values[index] = descriptors[index].Reset & descriptors[index].Mask;",
        "                }",
        "                readCount = 0;",
        "                writeCount = 0;",
        "                unsupportedAccessCount = 0;",
        "                ambiguousAccessCount = 0;",
        "                reported.Clear();",
        "            }",
        "        }",
        "",
        "        public byte ReadByte(long offset) { return (byte)Read(offset, 1); }",
        "        public ushort ReadWord(long offset) { return (ushort)Read(offset, 2); }",
        "        public uint ReadDoubleWord(long offset) { return Read(offset, 4); }",
        "        public void WriteByte(long offset, byte value) { Write(offset, 1, value); }",
        "        public void WriteWord(long offset, ushort value) { Write(offset, 2, value); }",
        "        public void WriteDoubleWord(long offset, uint value) { Write(offset, 4, value); }",
        "        public uint GetReadCount() { lock(locker) { return readCount; } }",
        "        public uint GetWriteCount() { lock(locker) { return writeCount; } }",
        "        public uint GetUnsupportedAccessCount() { lock(locker) { return unsupportedAccessCount; } }",
        "        public uint GetAmbiguousAccessCount() { lock(locker) { return ambiguousAccessCount; } }",
        "",
        "        public long Size { get; private set; }",
        "",
        "        private uint Read(long offset, int accessBytes)",
        "        {",
        "            lock(locker)",
        "            {",
        "                readCount++;",
        "                var index = FindDescriptor(offset, accessBytes);",
        "                if(index < 0)",
        "                {",
        "                    unsupportedAccessCount++;",
        "                    ReportOnce(\"read-hole-\" + offset.ToString(\"X\"), \"Read from undefined {0} offset 0x{1:X}\", peripheralName, offset);",
        "                    return 0;",
        "                }",
        "                var descriptor = descriptors[index];",
        "                if(descriptor.Access == RegisterAccess.WriteOnly)",
        "                {",
        "                    unsupportedAccessCount++;",
        "                    ReportOnce(\"read-wo-\" + descriptor.Offset.ToString(\"X\"), \"Read from write-only {0}.{1}\", peripheralName, descriptor.Name);",
        "                    return 0;",
        "                }",
        "                ReportAmbiguousOnce(descriptor);",
        "                var shift = offset > descriptor.Offset ? (int)((offset - descriptor.Offset) * 8) : 0;",
        "                return (values[index] >> shift) & WidthMask(accessBytes * 8);",
        "            }",
        "        }",
        "",
        "        private void Write(long offset, int accessBytes, uint value)",
        "        {",
        "            lock(locker)",
        "            {",
        "                writeCount++;",
        "                var index = FindDescriptor(offset, accessBytes);",
        "                if(index < 0)",
        "                {",
        "                    unsupportedAccessCount++;",
        "                    ReportOnce(\"write-hole-\" + offset.ToString(\"X\"), \"Write to undefined {0} offset 0x{1:X}: 0x{2:X8}\", peripheralName, offset, value);",
        "                    return;",
        "                }",
        "                var descriptor = descriptors[index];",
        "                if(descriptor.Access == RegisterAccess.ReadOnly)",
        "                {",
        "                    unsupportedAccessCount++;",
        "                    ReportOnce(\"write-ro-\" + descriptor.Offset.ToString(\"X\"), \"Write to read-only {0}.{1}\", peripheralName, descriptor.Name);",
        "                    return;",
        "                }",
        "                ReportAmbiguousOnce(descriptor);",
        "                var shift = offset > descriptor.Offset ? (int)((offset - descriptor.Offset) * 8) : 0;",
        "                var accessMask = WidthMask(accessBytes * 8) << shift;",
        "                var writableMask = accessMask & descriptor.Mask & WidthMask(descriptor.Width);",
        "                values[index] = (values[index] & ~writableMask) | ((value << shift) & writableMask);",
        "            }",
        "        }",
        "",
        "        private int FindDescriptor(long offset, int accessBytes)",
        "        {",
        "            for(var index = 0; index < descriptors.Length; index++)",
        "            {",
        "                var descriptor = descriptors[index];",
        "                var registerBytes = descriptor.Width / 8;",
        "                if(offset == descriptor.Offset && accessBytes >= registerBytes)",
        "                {",
        "                    return index;",
        "                }",
        "                if(offset >= descriptor.Offset && offset + accessBytes <= descriptor.Offset + registerBytes)",
        "                {",
        "                    return index;",
        "                }",
        "            }",
        "            return -1;",
        "        }",
        "",
        "        private void ReportAmbiguousOnce(RegisterDescriptor descriptor)",
        "        {",
        "            if(descriptor.AmbiguousReset)",
        "            {",
        "                ambiguousAccessCount++;",
        "                ReportOnce(\"ambiguous-\" + descriptor.Offset.ToString(\"X\"), \"{0}.{1} has mode-dependent alternate views; behavior is not modeled\", peripheralName, descriptor.Name);",
        "            }",
        "        }",
        "",
        "        private void ReportOnce(string key, string format, params object[] args)",
        "        {",
        "            if(reported.Add(key))",
        "            {",
        "                this.NoisyLog(format, args);",
        "            }",
        "        }",
        "",
        "        private static uint WidthMask(int width)",
        "        {",
        "            return width >= 32 ? 0xFFFFFFFFU : (1U << width) - 1U;",
        "        }",
        "",
        "        protected enum RegisterAccess { ReadOnly, WriteOnly, ReadWrite }",
        "",
        "        protected sealed class RegisterDescriptor",
        "        {",
        "            public RegisterDescriptor(long offset, int width, uint reset, uint mask, RegisterAccess access, bool ambiguousReset, string name)",
        "            {",
        "                Offset = offset; Width = width; Reset = reset; Mask = mask; Access = access; AmbiguousReset = ambiguousReset; Name = name;",
        "            }",
        "            public long Offset { get; private set; }",
        "            public int Width { get; private set; }",
        "            public uint Reset { get; private set; }",
        "            public uint Mask { get; private set; }",
        "            public RegisterAccess Access { get; private set; }",
        "            public bool AmbiguousReset { get; private set; }",
        "            public string Name { get; private set; }",
        "        }",
        "",
        "        private readonly object locker = new object();",
        "        private readonly string peripheralName;",
        "        private readonly RegisterDescriptor[] descriptors;",
        "        private readonly uint[] values;",
        "        private readonly HashSet<string> reported;",
        "        private uint readCount;",
        "        private uint writeCount;",
        "        private uint unsupportedAccessCount;",
        "        private uint ambiguousAccessCount;",
        "    }",
    ]

    for canonical_name, instances in sorted(
        groups.items(), key=lambda item: min(peripheral.base for peripheral in item[1])
    ):
        instances.sort(key=lambda peripheral: peripheral.base)
        peripheral = next(
            (item for item in instances if item.name == canonical_name), instances[0]
        )
        type_name = csharp_type_name(canonical_name)
        lines.extend(
            [
                "",
                f"    public sealed class {type_name} : STM32U575_SVDWindowBase",
                "    {",
                f"        public {type_name}() : base(\"{csharp_string(canonical_name)}\", 0x{peripheral.size:X}, new RegisterDescriptor[]",
                "        {",
            ]
        )
        for register in effective_registers(peripheral):
            lines.append(
                "            new RegisterDescriptor("
                f"0x{int(register['offset']):X}, {int(register['width'])}, "
                f"0x{int(register['reset']) & 0xFFFFFFFF:08X}U, "
                f"0x{int(register['mask']) & 0xFFFFFFFF:08X}U, "
                f"RegisterAccess.{register['access']}, "
                f"{str(bool(register['ambiguous'])).lower()}, "
                f'\"{csharp_string(str(register["name"]))}\"),'
            )
        lines.extend(["        }) { }", "    }"])

    lines.extend(["}", ""])
    path.write_text("\n".join(lines), encoding="utf-8")


def write_reset_script(peripherals: list[PeripheralInfo], path: Path) -> None:
    """Reset every generated programmer's-view model deterministically."""
    groups: dict[str, list[PeripheralInfo]] = {}
    for peripheral in peripherals:
        if not peripheral.hand_written:
            groups.setdefault(
                peripheral.name.removeprefix("SEC_"), []
            ).append(peripheral)

    lines = [
        "# Auto-generated by generate_stm32u575_from_svd.py.",
        "# These models constrain register access but still have no side effects/timing.",
        "",
        "macro resetSvdWindows",
        '"""',
    ]
    for canonical_name, instances in sorted(
        groups.items(), key=lambda item: min(p.base for p in item[1])
    ):
        lines.append(f"    {clean_name(canonical_name)} Reset")
    lines.extend(['"""', ""])
    path.write_text("\n".join(lines), encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--svd", type=Path, default=DEFAULT_SVD)
    parser.add_argument("--out-dir", type=Path, default=DEFAULT_OUT_DIR)
    args = parser.parse_args()

    if not args.svd.is_file():
        parser.error(
            f"STM32U575 SVD not found at {args.svd}; pass --svd or set STM32U575_SVD"
        )

    peripherals = filter_exact_stm32u575(load_peripherals(args.svd))
    args.out_dir.mkdir(parents=True, exist_ok=True)
    write_json(peripherals, args.out_dir / "stm32u575_peripherals.json")
    write_repl(peripherals, args.out_dir / "stm32u575_svd_windows.repl")
    write_csharp(peripherals, args.out_dir / "stm32u575_svd_windows.cs")
    write_reset_script(peripherals, args.out_dir / "stm32u575_svd_resets.resc")
    print(f"generated {len(peripherals)} peripherals into {args.out_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
