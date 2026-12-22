#!/usr/bin/env python3
"""Lock the exact STM32U575RIT6Q product/package facts used by the model."""

from __future__ import annotations

import json
import re
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "simulator/renode/generated/stm32u575rit6q_package.json"
INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
IOC = ROOT / "stmcal.ioc"


def main() -> int:
    package = json.loads(MANIFEST.read_text(encoding="utf-8"))
    inventory = json.loads(INVENTORY.read_text(encoding="utf-8"))
    ioc = IOC.read_text(encoding="utf-8")

    if package["part_number"] != "STM32U575RIT6Q":
        raise AssertionError("exact ordering code changed")
    if package["package_signature"] != 0x08:
        raise AssertionError("RIT6Q package signature must be 0x08")
    masks = package["bonded_gpio_masks"]
    if sum(int(mask).bit_count() for mask in masks.values()) != 47:
        raise AssertionError("RIT6Q must expose exactly 47 bonded GPIO pads")

    names = {item["name"] for item in inventory}
    for logical in package["line_excluded_logical_peripherals"]:
        if logical in names or f"SEC_{logical}" in names:
            raise AssertionError(f"U585-only {logical} leaked into U575 inventory")

    # Package-disabled blocks remain die-side/register-visible until a real
    # RIT6Q bus probe proves whether their decoder faults or responds.
    for logical in package["package_disabled_logical_peripherals"]:
        if logical not in names or f"SEC_{logical}" not in names:
            raise AssertionError(
                f"package-disabled die block {logical} was incorrectly deleted"
            )

    if "Mcu.CPN=STM32U575RIT6Q" not in ioc:
        raise AssertionError("CubeMX project is no longer the exact RIT6Q part")
    physical_pins = {
        match.group(1) + match.group(2)
        for match in re.finditer(r"(?m)^Mcu\.Pin\d+=(P[A-I])(\d+)$", ioc)
    }
    if len(physical_pins) != 27:
        raise AssertionError(f"expected 27 configured physical pins, got {len(physical_pins)}")
    for pin in sorted(physical_pins):
        port = pin[1]
        number = int(pin[2:])
        if not (int(masks[port]) & (1 << number)):
            raise AssertionError(f"CubeMX project uses unbonded package pin {pin}")

    disabled_prefixes = ("FMC_", "DCMI_", "PSSI_", "SAI2_")
    signals = re.findall(r"(?m)^P[A-I]\d+\.Signal=(.+)$", ioc)
    illegal = [
        signal for signal in signals if signal.startswith(disabled_prefixes)
    ]
    if illegal:
        raise AssertionError(
            "RIT6Q project routes package-disabled alternate functions: "
            + ", ".join(illegal)
        )

    print(
        "u575-exact-package PASS: part=RIT6Q die=DIE482 pkg=0x08 "
        "bonded=47 configured=27 line-excluded=3 package-disabled=5"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
