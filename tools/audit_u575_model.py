#!/usr/bin/env python3
"""Audit STM32U575 Renode fidelity without promoting register storage to behavior.

The categories in this module are deliberately conservative. A hand-written
class is not automatically a complete peripheral model, and successful
firmware execution is not evidence of whole-peripheral or cycle accuracy.
"""

from __future__ import annotations

import argparse
import json
import sys
from collections import Counter
from pathlib import Path
from typing import Iterable


ROOT = Path(__file__).resolve().parents[1]
INVENTORY = ROOT / "simulator/renode/generated/stm32u575_peripherals.json"
AUDIT_SCOPE = "exact-stm32u575-line-logical-peripherals-only"

# Ordered from the weakest to the strongest claim. The logical classification
# of secure/non-secure aliases is the weaker classification of either view.
FIDELITY_CLASSES = (
    "register-window",
    "behavioral-partial",
    "complete-functional",
    "cycle-accurate",
)
FIDELITY_RANK = {name: rank for rank, name in enumerate(FIDELITY_CLASSES)}

# These hand-written models implement a limited, explicitly tested subset of
# firmware-visible behavior. None implements every programmer-visible state
# machine, access rule, interrupt/DMA/clock/reset interaction and documented
# erratum of the exact STM32U575 revision.
BEHAVIORAL_PARTIAL_MODELS = frozenset(
    {
        "ADC1",
        "ADC12",
        "CRC",
        "CORDIC",
        "DCACHE",
        "EXTI",
        "FLASH",
        "GPDMA1",
        "GTZC1_MPCBB1",
        "GTZC1_MPCBB2",
        "GTZC1_MPCBB3",
        "GTZC1_TZIC",
        "GTZC1_TZSC",
        "GTZC2_MPCBB4",
        "GTZC2_TZIC",
        "GTZC2_TZSC",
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
        "ICache",
        "I2C1",
        "I2C2",
        "I2C3",
        "I2C4",
        "LPTIM1",
        "LPTIM2",
        "LPTIM3",
        "LPTIM4",
        "LPDMA1",
        "IWDG",
        "OCTOSPI1",
        "PWR",
        "RAMCFG",
        "RCC",
        "RNG",
        "RTC",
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
        "TAMP",
        "USART1",
        "USART2",
        "USART3",
        "UART4",
        "UART5",
        "LPUART1",
        "WWDG",
    }
)

# These sets must remain empty until the corresponding evidence criteria in
# U575_FIDELITY.md are met. Merely adding a hand-written model is insufficient.
COMPLETE_FUNCTIONAL_MODELS: frozenset[str] = frozenset()
CYCLE_ACCURATE_MODELS: frozenset[str] = frozenset()


def _validate_classification_sets() -> None:
    declared = {
        "behavioral-partial": BEHAVIORAL_PARTIAL_MODELS,
        "complete-functional": COMPLETE_FUNCTIONAL_MODELS,
        "cycle-accurate": CYCLE_ACCURATE_MODELS,
    }
    items = tuple(declared.items())
    for index, (left_name, left) in enumerate(items):
        for right_name, right in items[index + 1 :]:
            overlap = left & right
            if overlap:
                names = ", ".join(sorted(overlap))
                raise RuntimeError(
                    f"fidelity declarations overlap ({left_name}/{right_name}): "
                    f"{names}"
                )


_validate_classification_sets()


def canonical_name(name: str) -> str:
    """Collapse the SVD secure alias onto its logical peripheral name."""

    return name.removeprefix("SEC_")


def classify(peripheral: dict[str, object]) -> str:
    """Return the strongest explicitly evidenced classification for an instance.

    Unknown and generated models intentionally fall back to ``register-window``.
    This prevents a new ``hand_written`` inventory entry from silently becoming
    a functional-completeness claim.
    """

    if not bool(peripheral["hand_written"]):
        return "register-window"

    name = canonical_name(str(peripheral["name"]))
    if name in CYCLE_ACCURATE_MODELS:
        return "cycle-accurate"
    if name in COMPLETE_FUNCTIONAL_MODELS:
        return "complete-functional"
    if name in BEHAVIORAL_PARTIAL_MODELS:
        return "behavioral-partial"
    return "register-window"


def _logical_class(classes: Iterable[str]) -> str:
    observed = tuple(classes)
    if not observed:
        raise ValueError("a logical peripheral must have at least one address instance")
    unknown = set(observed) - set(FIDELITY_CLASSES)
    if unknown:
        raise ValueError(f"unknown fidelity classifications: {sorted(unknown)}")
    return min(observed, key=FIDELITY_RANK.__getitem__)


def build_report(peripherals: list[dict[str, object]]) -> dict[str, object]:
    """Build a stable, four-category fidelity report from an SVD inventory."""

    if not peripherals:
        raise ValueError("the SVD peripheral inventory is empty")

    instance_classes = [classify(peripheral) for peripheral in peripherals]
    instance_counter = Counter(instance_classes)

    aliases: dict[str, set[str]] = {}
    unclassified_handwritten: set[str] = set()
    declared_models = (
        BEHAVIORAL_PARTIAL_MODELS
        | COMPLETE_FUNCTIONAL_MODELS
        | CYCLE_ACCURATE_MODELS
    )
    for peripheral, instance_class in zip(peripherals, instance_classes):
        name = canonical_name(str(peripheral["name"]))
        aliases.setdefault(name, set()).add(instance_class)
        if bool(peripheral["hand_written"]) and name not in declared_models:
            unclassified_handwritten.add(name)

    logical_classes = {
        name: _logical_class(classes) for name, classes in aliases.items()
    }
    logical_counter = Counter(logical_classes.values())
    by_class = {
        category: sorted(
            name for name, observed in logical_classes.items() if observed == category
        )
        for category in FIDELITY_CLASSES
    }

    return {
        "scope": AUDIT_SCOPE,
        "svd_instances": len(peripherals),
        "logical_peripherals": len(logical_classes),
        "instance_counts": {
            category: instance_counter.get(category, 0)
            for category in FIDELITY_CLASSES
        },
        "logical_counts": {
            category: logical_counter.get(category, 0)
            for category in FIDELITY_CLASSES
        },
        "logical_peripherals_by_class": by_class,
        "unclassified_handwritten_logical_peripherals": sorted(
            unclassified_handwritten
        ),
    }


def requirement_failures(
    report: dict[str, object],
    *,
    require_no_register_windows: bool = False,
    require_complete_functional: bool = False,
    require_cycle_accurate: bool = False,
) -> list[str]:
    """Return unmet requested gates; an empty list means all gates passed."""

    counts = report["logical_counts"]
    assert isinstance(counts, dict)
    logical_total = int(report["logical_peripherals"])
    register_windows = int(counts["register-window"])
    behavioral_partial = int(counts["behavioral-partial"])
    cycle_accurate = int(counts["cycle-accurate"])

    failures = []
    if require_no_register_windows and register_windows:
        failures.append(
            f"{register_windows} logical peripherals remain register-window only"
        )
    if require_complete_functional and (register_windows or behavioral_partial):
        failures.append(
            "complete-functional gate unmet: "
            f"{register_windows} register-window and "
            f"{behavioral_partial} behavioral-partial peripherals remain"
        )
    if require_cycle_accurate and cycle_accurate != logical_total:
        failures.append(
            "cycle-accurate gate unmet: "
            f"{cycle_accurate}/{logical_total} logical peripherals qualify"
        )
    return failures


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--json", action="store_true", help="emit machine-readable output")
    parser.add_argument(
        "--require-no-register-windows",
        "--require-no-placeholders",
        dest="require_no_register_windows",
        action="store_true",
        help=(
            "fail while any SVD peripheral is register-window only "
            "(--require-no-placeholders is a compatibility alias)"
        ),
    )
    parser.add_argument(
        "--require-complete-functional",
        action="store_true",
        help=(
            "fail unless every inventoried logical peripheral is at least "
            "complete-functional"
        ),
    )
    parser.add_argument(
        "--require-cycle-accurate",
        action="store_true",
        help="fail unless every inventoried logical peripheral is cycle-accurate",
    )
    args = parser.parse_args()

    if not INVENTORY.is_file():
        parser.error("generated inventory missing; run generate_stm32u575_from_svd.py")

    peripherals = json.loads(INVENTORY.read_text(encoding="utf-8"))
    report = build_report(peripherals)

    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print(f"Audit scope: {report['scope']} (not a whole-chip verdict)")
        print(f"SVD address instances: {report['svd_instances']}")
        print(f"Logical peripherals: {report['logical_peripherals']}")
        counts = report["logical_counts"]
        assert isinstance(counts, dict)
        for category in FIDELITY_CLASSES:
            print(f"  {category}: {counts[category]}")
        by_class = report["logical_peripherals_by_class"]
        assert isinstance(by_class, dict)
        register_windows = by_class["register-window"]
        if register_windows:
            print(
                f"Register-window logical peripherals ({len(register_windows)}):"
            )
            print("  " + ", ".join(register_windows))
        unclassified = report["unclassified_handwritten_logical_peripherals"]
        if unclassified:
            print("Unclassified hand-written models (conservatively register-window):")
            print("  " + ", ".join(unclassified))

    failures = requirement_failures(
        report,
        require_no_register_windows=args.require_no_register_windows,
        require_complete_functional=args.require_complete_functional,
        require_cycle_accurate=args.require_cycle_accurate,
    )
    for failure in failures:
        print(f"FAIL: {failure}", file=sys.stderr)
    return int(bool(failures))


if __name__ == "__main__":
    raise SystemExit(main())
