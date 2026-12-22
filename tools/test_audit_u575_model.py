#!/usr/bin/env python3
"""Regression checks for conservative STM32U575 fidelity classification."""

from __future__ import annotations

import json

import audit_u575_model as audit


def check_current_inventory() -> None:
    peripherals = json.loads(audit.INVENTORY.read_text(encoding="utf-8"))
    report = audit.build_report(peripherals)

    assert report["scope"] == "exact-stm32u575-line-logical-peripherals-only"
    assert report["svd_instances"] == 191
    assert report["logical_peripherals"] == 96
    assert report["logical_counts"] == {
        "register-window": 30,
        "behavioral-partial": 66,
        "complete-functional": 0,
        "cycle-accurate": 0,
    }
    assert report["instance_counts"] == {
        "register-window": 59,
        "behavioral-partial": 132,
        "complete-functional": 0,
        "cycle-accurate": 0,
    }

    by_class = report["logical_peripherals_by_class"]
    assert len(by_class["register-window"]) == 30
    assert len(by_class["behavioral-partial"]) == 66
    assert set(by_class["behavioral-partial"]) == set(
        audit.BEHAVIORAL_PARTIAL_MODELS
    )
    assert by_class["complete-functional"] == []
    assert by_class["cycle-accurate"] == []
    assert audit.COMPLETE_FUNCTIONAL_MODELS == frozenset()
    assert audit.CYCLE_ACCURATE_MODELS == frozenset()
    assert report["unclassified_handwritten_logical_peripherals"] == []

    for name in (
        "ADC1", "ADC12", "CRC", "CORDIC", "DCACHE", "FLASH", "GPDMA1", "GTZC1_MPCBB3", "GTZC1_TZIC",
        "GTZC1_TZSC", "GTZC2_MPCBB4", "GTZC2_TZIC", "GTZC2_TZSC",
        "RCC", "PWR", "ICache", "OCTOSPI1", "GPIOA", "USART1",
        "SPI1", "SPI2", "SPI3", "I2C1", "I2C2", "I2C3", "I2C4",
        "HASH",
        "LPTIM1",
        "LPTIM2",
        "LPTIM3",
        "LPTIM4",
        "LPDMA1",
        "RTC",
        "TAMP",
        "RAMCFG",
        "SYSCFG",
    ):
        assert name in by_class["behavioral-partial"]
    for family_only_name in ("PKA", "OTFDEC1", "OTFDEC2"):
        assert family_only_name not in by_class["register-window"]
        assert family_only_name not in by_class["behavioral-partial"]

    assert audit.requirement_failures(
        report, require_no_register_windows=True
    ) == ["30 logical peripherals remain register-window only"]
    assert audit.requirement_failures(
        report, require_complete_functional=True
    ) == [
        "complete-functional gate unmet: 30 register-window and "
        "66 behavioral-partial peripherals remain"
    ]
    assert audit.requirement_failures(report, require_cycle_accurate=True) == [
        "cycle-accurate gate unmet: 0/96 logical peripherals qualify"
    ]


def check_conservative_fallback_and_alias_floor() -> None:
    assert audit.classify({"name": "MADE_UP", "hand_written": True}) == (
        "register-window"
    )
    assert audit.classify({"name": "SEC_RCC", "hand_written": True}) == (
        "behavioral-partial"
    )

    # A logical peripheral is no stronger than its weakest address alias.
    report = audit.build_report(
        [
            {"name": "RCC", "hand_written": True},
            {"name": "SEC_RCC", "hand_written": False},
        ]
    )
    assert report["logical_counts"] == {
        "register-window": 1,
        "behavioral-partial": 0,
        "complete-functional": 0,
        "cycle-accurate": 0,
    }


def main() -> int:
    check_current_inventory()
    check_conservative_fallback_and_alias_floor()
    print("U575 fidelity audit PASS: 30 window, 66 partial, 0 complete, 0 cycle")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
