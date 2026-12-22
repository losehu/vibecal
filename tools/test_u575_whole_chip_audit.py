#!/usr/bin/env python3
"""Regression for the conservative whole-chip U575 coverage gate."""

from __future__ import annotations

import audit_u575_whole_chip as audit


def main() -> int:
    report = audit.build_report()
    assert report["scope"] == "whole-stm32u575-plus-stmcal-board"
    assert report["verdict"] == "public-observable-functional-partial"
    assert report["whole_chip_complete_functional"] is False
    assert report["whole_chip_cycle_accurate"] is False
    assert report["svd"]["instances"] == 191
    assert report["svd"]["logical_peripherals"] == 96
    assert report["svd"]["logical_counts"] == {
        "register-window": 30,
        "behavioral-partial": 66,
        "complete-functional": 0,
        "cycle-accurate": 0,
    }
    assert len(report["domains"]) == 14
    assert report["missing_evidence_files"] == []
    assert report["production_shortcut_findings"] == []
    assert audit.requirement_failures(
        report, no_shortcuts=True, complete=False, cycle=False
    ) == []
    assert audit.requirement_failures(
        report, no_shortcuts=True, complete=True, cycle=True
    ) == [
        "whole-chip complete-functional gate unmet",
        "whole-chip cycle-accurate gate unmet",
    ]
    print(
        "U575 whole-chip audit PASS: 14 domains, no production hooks, "
        "30 window/66 partial, complete=false, cycle=false"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
