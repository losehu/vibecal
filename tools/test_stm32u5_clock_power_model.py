#!/usr/bin/env python3
"""Run the standalone STM32U575 RCC/PWR virtual-time regression."""

from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "simulator/renode/tests/stm32u5_clock_power_test.resc"
ANSI_RE = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")

EXPECTED_OBSERVATIONS = [
    0x00008000,  # PWR.VOSR reset through NS
    0x00008000,  # PWR.VOSR reset through S
    0x00008000,  # PWR.SVMSR.ACTVOSRDY reset
    0x00000035,  # RCC.CR reset through NS
    0x00000035,  # RCC.CR reset through S
    0x00000000,  # RCC.CFGR1 reset
    0x00000000,  # U575 RCC.CFGR2 reset (U59x family value is 0x00006000)
    0x003D0900,  # reset MSIS SYSCLK = 4 MHz
    0x00070000,  # VOS1/BOOST request; no ready flags
    0x00070000,
    0x00070000,
    0x00070000,  # polling did not advance state
    0x00070000,  # tBOOST - one 1-us timer tick
    0x00074000,  # BOOSTRDY at 10 us
    0x00074000,  # tVOS request - one tick
    0x0007C000,  # VOSRDY at 20 us
    0x00000000,  # ACTVOS still not applied at 24 us
    0x00038000,  # ACTVOS=VOS1 + ACTVOSRDY at 25 us
    0x09896800,  # VOS1 maximum supported SYSCLK = 160 MHz
    0x40000000,  # SVMCR.ASV shared across aliases
    0x00000135,
    0x00000135,
    0x00000135,
    0x00000135,
    0x00000135,
    0x00000135,  # HSIRDY remains clear through polling and at 4 us
    0x00000535,  # HSIRDY at 5 us
    0x00000008,  # HSIRDYF
    0x00000000,  # cross-alias CICR W1C
    0x00010535,  # HSEON, not ready
    0x00010535,  # tHSE - one tick
    0x00030535,  # HSERDY at 1000 us
    0x01030535,
    0x01030535,
    0x01030535,
    0x01030535,  # PLL1RDY remains clear through polling and at 99 us
    0x03030535,  # PLL1RDY at 100 us
    0x00000050,  # HSE+PLL1 ready flags (HSI flag was W1C-cleared)
    0x00000010,  # PLL1 flag W1C, HSE flag remains
    0x00000003,
    0x00000003,
    0x00000003,  # SW=PLL while SWS remains MSIS; reads are inert
    0x0000000F,  # SWS=PLL at 1-us mux boundary
    0x09896800,  # HSE/M5*N64/R2 = 160 MHz SYSCLK
    0x00006458,  # HPRE=/2, PPRE1=/4, PPRE2=/2
    0x00000050,  # PPRE3=/4
    0x04C4B400,  # HCLK = 80 MHz
    0x01312D00,  # PCLK1 = 20 MHz
    0x02625A00,  # PCLK2 = 40 MHz
    0x01312D00,  # PCLK3 = 20 MHz
    0x02625A00,  # TIM2CLK = 2 * PCLK1 = 40 MHz
    0x04C4B400,  # TIM1CLK = 2 * PCLK2 = 80 MHz
    0xC0000401,  # GPIOA + ADC12 bus gates
    0x00004000,  # ADCDACSEL=HSI
    0x00F42400,  # ADC kernel clock = ready HSI16 = 16 MHz
    0xA5A5A5A5,  # reset target contents before assertion
    0x00000001,  # exactly one Reset() propagation
    0x00000400,  # ADC12RST shared through the other alias
    0xA5A5A5A5,  # MappedMemory retains contents, independent of call proof
    0x00000000,  # ADC12RST deasserted through NS alias
    0x03030005,  # illegal CR=MSISON preserves active PLL1+HSE ON/RDY
    0x0000000F,  # SWS remains PLL1 before the requested switch boundary
    0x09896800,  # active SYSCLK path remains 160 MHz, never zero
    0x03030005,  # CFGR writes did not disturb the protected CR path
    0x0000000C,  # SW=MSIS requested while SWS still reports PLL1
    0x00040407,  # active PLL1 configuration/output clear was rejected
    0x09896800,  # still 160 MHz immediately before mux completion
    0x00000000,  # SWS becomes MSIS at the one-us mux boundary
    0x003D0900,  # new SYSCLK is the ready 4-MHz MSIS
    0x00000000,  # reserved RCC read value
    0x00000001,  # explicit RCC unsupported-access counter
    0x00000000,  # reserved PWR read value
    0x00000001,  # explicit PWR unsupported-access counter
    0x00000002,  # CR path-disable and active PLL config were both rejected
    0x00000000,  # no VOS/BOOST frequency-envelope violation
    0x00000000,  # all asserted reset bits had propagation outputs
    0x00000000,  # no RCC mirror-only behavior used
    0x00000000,  # no PWR mirror-only behavior used
]


def check_board_hse_consistency() -> None:
    """Keep firmware, CubeMX metadata, and the silicon model on one crystal."""
    expected_define = "#define HSE_VALUE              25000000UL"
    for relative in (
        "Secure/Core/Inc/stm32u5xx_hal_conf.h",
        "NonSecure/Core/Inc/stm32u5xx_hal_conf.h",
    ):
        contents = (ROOT / relative).read_text(encoding="utf-8")
        if expected_define not in contents:
            raise AssertionError(f"{relative} does not declare the 25-MHz board HSE")

    ioc = (ROOT / "stmcal.ioc").read_text(encoding="utf-8")
    if "RCC.HSE_VALUE=25000000" not in ioc:
        raise AssertionError("stmcal.ioc does not declare the 25-MHz board HSE")

    model = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
    ).read_text(encoding="utf-8")
    if "ulong hseFrequency = 25000000" not in model:
        raise AssertionError("RCC model does not default to the 25-MHz board HSE")


def check_lptim_rcc_contract() -> None:
    header = (
        ROOT
        / "Drivers/CMSIS/Device/ST/STM32U5xx/Include/stm32u575xx.h"
    ).read_text(encoding="utf-8")
    hal_rcc_ex = (
        ROOT / "Drivers/STM32U5xx_HAL_Driver/Inc/stm32u5xx_hal_rcc_ex.h"
    ).read_text(encoding="utf-8")
    model = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
    ).read_text(encoding="utf-8")

    required_header = (
        "RCC_CCIPR1_LPTIM2SEL_Pos            (18UL)",
        "RCC_CCIPR3_LPTIM34SEL_Pos           (8UL)",
        "RCC_CCIPR3_LPTIM1SEL_Pos            (10UL)",
        "RCC_BDCR_LSIPREDIV_Pos              (28UL)",
        "RCC_APB1ENR2_LPTIM2EN_Pos           (5UL)",
        "RCC_APB3ENR_LPTIM1EN_Pos            (11UL)",
        "RCC_APB3ENR_LPTIM3EN_Pos            (12UL)",
        "RCC_APB3ENR_LPTIM4EN_Pos            (13UL)",
    )
    missing_header = [item for item in required_header if item not in header]
    if missing_header:
        raise AssertionError(f"U575 LPTIM RCC header drift: {missing_header}")

    required_sources = (
        "RCC_LPTIM1CLKSOURCE_MSIK       0x00000000U",
        "RCC_LPTIM1CLKSOURCE_LSI        RCC_CCIPR3_LPTIM1SEL_0",
        "RCC_LPTIM1CLKSOURCE_HSI        RCC_CCIPR3_LPTIM1SEL_1",
        "RCC_LPTIM1CLKSOURCE_LSE        RCC_CCIPR3_LPTIM1SEL",
        "RCC_LPTIM2CLKSOURCE_PCLK1      0x00000000U",
        "RCC_LPTIM2CLKSOURCE_LSI        RCC_CCIPR1_LPTIM2SEL_0",
        "RCC_LPTIM2CLKSOURCE_HSI        RCC_CCIPR1_LPTIM2SEL_1",
        "RCC_LPTIM2CLKSOURCE_LSE        RCC_CCIPR1_LPTIM2SEL",
        "RCC_LPTIM34CLKSOURCE_MSIK       0x00000000U",
        "RCC_LPTIM34CLKSOURCE_LSI        RCC_CCIPR3_LPTIM34SEL_0",
        "RCC_LPTIM34CLKSOURCE_HSI        RCC_CCIPR3_LPTIM34SEL_1",
        "RCC_LPTIM34CLKSOURCE_LSE        (RCC_CCIPR3_LPTIM34SEL_0 | RCC_CCIPR3_LPTIM34SEL_1)",
    )
    missing_sources = [
        item for item in required_sources if item not in hal_rcc_ex
    ]
    if missing_sources:
        raise AssertionError(f"U575 LPTIM RCC source drift: {missing_sources}")

    required_model = (
        "ISTM32U5RNGClockProvider, ISTM32U5LPTIMClockProvider",
        "GetLPTIMKernelClockFrequency",
        "GetLPTIMApbClockFrequency",
        "RegisterLPTIMClockConsumer",
        "GetAttachedLPTIMClockConsumerCount",
        "GetAttachedLPTIMClockConsumerMask",
        "private const uint LsiPredivider = 1U << 28",
        "public GPIO LPTIM1ClockEnable",
        "public GPIO LPTIM2ClockEnable",
        "public GPIO LPTIM3ClockEnable",
        "public GPIO LPTIM4ClockEnable",
    )
    missing_model = [item for item in required_model if item not in model]
    if missing_model:
        raise AssertionError(f"typed LPTIM RCC model drift: {missing_model}")
    if "public GPIO LPTIM1Reset" in model:
        raise AssertionError("LPTIM reset must remain exclusively in ResetFabric")


def make_config(
    path: Path, history: Path, *, synchronous_logging: bool = False
) -> None:
    path.write_text(
        "\n".join(
            (
                "[general]",
                "terminal = Termsharp",
                "compiler-cache-enabled = False",
                "serialization-mode = Generated",
                "use-synchronous-logging = "
                + ("True" if synchronous_logging else "False"),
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


def parse_hex_results(output: str) -> list[int]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return [
        int(match.group(1), 16)
        for match in re.finditer(r"(?m)^\s*(0x[0-9A-Fa-f]+)\s*$", clean)
    ]


def parse_gpio_levels(output: str) -> list[str]:
    clean = ANSI_RE.sub("", output).replace("\r", "")
    return re.findall(r"(?m)^GPIO:\s*(set|unset)\s*$", clean)


class TypedLptimClockScript:
    def __init__(self, platform: Path) -> None:
        self.commands = [
            ":name: STM32U575 RCC typed LPTIM clock regression",
            'mach create "stm32u575-rcc-lptim-clock-test"',
            f"machine LoadPlatformDescription @{platform}",
        ]
        self.expected: list[tuple[str, int]] = []
        self.expected_gpios: list[tuple[str, str]] = []

    def command(self, command: str) -> None:
        self.commands.append(command)

    def number(self, command: str, expected: int, label: str) -> None:
        self.commands.append(command)
        self.expected.append((label, expected))

    def gpio(self, command: str, expected: str, label: str) -> None:
        self.commands.append(command)
        self.expected_gpios.append((label, expected))

    def run_us(self, microseconds: int) -> None:
        self.commands.append(f'emulation RunFor "0.{microseconds:06d}"')

    def save(self, path: Path) -> None:
        path.write_text("\n".join(self.commands) + "\n", encoding="utf-8")


def compare_labeled(
    kind: str,
    observed: list[int] | list[str],
    expected: list[tuple[str, int]] | list[tuple[str, str]],
    output: str,
) -> None:
    values = [value for _, value in expected]
    if observed == values:
        return
    lines = [f"typed LPTIM {kind} observations differ:"]
    for index in range(max(len(observed), len(expected))):
        label = expected[index][0] if index < len(expected) else "<extra>"
        want = expected[index][1] if index < len(expected) else "<none>"
        got = observed[index] if index < len(observed) else "<missing>"
        if want != got:
            lines.append(f"  [{index}] {label}: expected={want!r} got={got!r}")
            if len(lines) >= 24:
                break
    raise AssertionError("\n".join(lines) + f"\noutput tail:\n{output[-12000:]}")


def run_typed_lptim_clock_regression(
    renode: str, show_output: bool
) -> None:
    interfaces = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockInterfaces.cs"
    ).resolve()
    reset_fabric = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ResetFabric.cs"
    ).resolve()
    clock_power = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5ClockPower.cs"
    ).resolve()
    lptim_model = (
        ROOT / "simulator/renode/peripherals/STMCAL_STM32U5LPTIM.cs"
    ).resolve()

    with tempfile.TemporaryDirectory(
        prefix="stmcal-rcc-lptim-clock-test-"
    ) as directory:
        temporary = Path(directory)
        platform = temporary / "typed_lptim_clock.repl"
        script_path = temporary / "typed_lptim_clock.resc"
        config = temporary / "renode.config"
        platform.write_text(
            f"""rcc: STMCAL.STM32U5_RCCClockStateMachine @ sysbus 0x56020C00
    hsiStartupMicroseconds: 2
    lseStartupMicroseconds: 3
    lsiStartupMicroseconds: 2
    preinit:
        include @{interfaces}
        include @{reset_fabric}
        include @{clock_power}
        include @{lptim_model}

lptim1: STMCAL.STM32U5_LPTIM @ sysbus 0x56004400
    timerNumber: 1
    clockProvider: rcc

lptim2: STMCAL.STM32U5_LPTIM @ sysbus 0x50009400
    timerNumber: 2
    clockProvider: rcc

lptim3: STMCAL.STM32U5_LPTIM @ sysbus 0x56004800
    timerNumber: 3
    clockProvider: rcc

lptim4: STMCAL.STM32U5_LPTIM @ sysbus 0x56004C00
    timerNumber: 4
    clockProvider: rcc
""",
            encoding="utf-8",
        )

        script = TypedLptimClockScript(platform)
        four_mhz = 4_000_000
        for command, expected, label in (
            ("rcc GetAttachedLPTIMClockConsumerCount", 4, "consumer count"),
            ("rcc GetAttachedLPTIMClockConsumerMask", 0x1E, "consumer mask"),
        ):
            script.number(command, expected, label)
        for number in range(1, 5):
            script.number(
                f"rcc GetLPTIMKernelClockFrequency {number}",
                four_mhz,
                f"LPTIM{number} reset kernel",
            )
            script.number(
                f"rcc GetLPTIMApbClockFrequency {number}",
                four_mhz,
                f"LPTIM{number} reset APB",
            )
            script.number(
                f"lptim{number} KernelClockFrequency",
                four_mhz,
                f"LPTIM{number} initial callback kernel",
            )
            script.number(
                f"lptim{number} ApbClockFrequency",
                four_mhz,
                f"LPTIM{number} initial callback APB",
            )
            script.gpio(
                f"rcc LPTIM{number}ClockEnable",
                "unset",
                f"LPTIM{number} reset APB gate",
            )

        # PPRE1=/4 and PPRE3=/2. LPTIM2 selection 00 follows PCLK1;
        # LPTIM1/3/4 remain on the independent 4-MHz MSIK kernel clock.
        script.command("sysbus WriteDoubleWord 0x56020C20 0x00006050")
        script.command("sysbus WriteDoubleWord 0x56020C24 0x00000040")
        kernels = (four_mhz, 1_000_000, four_mhz, four_mhz)
        apbs = (2_000_000, 1_000_000, 2_000_000, 2_000_000)
        for number, (kernel, apb) in enumerate(zip(kernels, apbs), 1):
            script.number(
                f"rcc GetLPTIMKernelClockFrequency {number}",
                kernel,
                f"LPTIM{number} prescaled kernel",
            )
            script.number(
                f"rcc GetLPTIMApbClockFrequency {number}",
                apb,
                f"LPTIM{number} prescaled APB",
            )
            script.number(
                f"lptim{number} KernelClockFrequency",
                kernel,
                f"LPTIM{number} prescaler callback kernel",
            )
            script.number(
                f"lptim{number} ApbClockFrequency",
                apb,
                f"LPTIM{number} prescaler callback APB",
            )

        # Select not-ready HSI16 for LPTIM1/2 and not-ready LSE for the
        # shared LPTIM3/4 mux. The typed callback must publish real 0 Hz.
        script.command("sysbus WriteDoubleWord 0x56020CE0 0x00080000")
        script.command("sysbus WriteDoubleWord 0x56020CE8 0x00000B00")
        for number in range(1, 5):
            script.number(
                f"lptim{number} KernelClockFrequency",
                0,
                f"LPTIM{number} not-ready source",
            )

        script.command("sysbus WriteDoubleWord 0x56020C00 0x00000135")
        script.run_us(1)
        script.number(
            "lptim1 KernelClockFrequency", 0, "HSI not ready at 1 us"
        )
        script.number(
            "lptim2 KernelClockFrequency", 0, "HSI LPTIM2 not ready at 1 us"
        )
        script.run_us(1)
        script.number(
            "lptim1 KernelClockFrequency", 16_000_000, "HSI ready callback"
        )
        script.number(
            "lptim2 KernelClockFrequency",
            16_000_000,
            "HSI ready callback LPTIM2",
        )
        script.command("sysbus WriteDoubleWord 0x56020C00 0x00000035")
        script.number(
            "lptim1 KernelClockFrequency", 0, "HSI disable callback"
        )
        script.number(
            "lptim2 KernelClockFrequency", 0, "HSI disable callback LPTIM2"
        )

        script.command("sysbus WriteDoubleWord 0x56020CF0 0x00000001")
        script.run_us(2)
        script.number(
            "lptim3 KernelClockFrequency", 0, "LSE not ready at 2 us"
        )
        script.run_us(1)
        script.number(
            "lptim3 KernelClockFrequency", 32_768, "LSE ready callback"
        )
        script.number(
            "lptim4 KernelClockFrequency",
            32_768,
            "shared LPTIM34 LSE callback",
        )

        # All three mux fields select LSI. Readiness and LSIPREDIV=/128 are
        # independent dynamic changes with no CCIPR rewrite.
        script.command("sysbus WriteDoubleWord 0x56020CE0 0x00040000")
        script.command("sysbus WriteDoubleWord 0x56020CE8 0x00000500")
        for number in range(1, 5):
            script.number(
                f"lptim{number} KernelClockFrequency",
                0,
                f"LPTIM{number} LSI not ready",
            )
        script.command("sysbus WriteDoubleWord 0x56020CF0 0x04000001")
        script.run_us(1)
        script.number(
            "lptim1 KernelClockFrequency", 0, "LSI not ready at 1 us"
        )
        script.run_us(1)
        for number in range(1, 5):
            script.number(
                f"lptim{number} KernelClockFrequency",
                32_000,
                f"LPTIM{number} LSI ready callback",
            )
        # RM0456 requires LSI to be disabled before LSIPREDIV is changed.
        script.command("sysbus WriteDoubleWord 0x56020CF0 0x00000001")
        for number in range(1, 5):
            script.number(
                f"lptim{number} KernelClockFrequency",
                0,
                f"LPTIM{number} LSI stopped before LSIPREDIV",
            )
        script.command("sysbus WriteDoubleWord 0x56020CF0 0x10000001")
        script.command("sysbus WriteDoubleWord 0x56020CF0 0x14000001")
        script.run_us(1)
        script.number(
            "lptim1 KernelClockFrequency",
            0,
            "divided LSI not ready at 1 us",
        )
        script.run_us(1)
        for number in range(1, 5):
            script.number(
                f"lptim{number} KernelClockFrequency",
                250,
                f"LPTIM{number} LSIPREDIV callback",
            )
        script.command("sysbus WriteDoubleWord 0x56020CF0 0x10000001")
        for number in range(1, 5):
            script.number(
                f"lptim{number} KernelClockFrequency",
                0,
                f"LPTIM{number} LSI disable callback",
            )

        # Restore reset muxes, then switch the ready MSIK to range 2 (16 MHz)
        # using ICSCR1.MSIRGSEL/MSIKRANGE.
        script.command("sysbus WriteDoubleWord 0x56020CE0 0x00000000")
        script.command("sysbus WriteDoubleWord 0x56020CE8 0x00000000")
        script.command("sysbus WriteDoubleWord 0x56020C08 0x42800000")
        for number, expected in ((1, 16_000_000), (2, 1_000_000),
                                 (3, 16_000_000), (4, 16_000_000)):
            script.number(
                f"lptim{number} KernelClockFrequency",
                expected,
                f"LPTIM{number} MSIK range callback",
            )

        # RCC reset keeps structural registrations and immediately republishes
        # reset-tree frequencies. With MSIRGSEL=0, CSR.MSIKSRANGE then supplies
        # the live 12-MHz MSIK range while MSISSRANGE remains 4 MHz.
        script.command("rcc Reset")
        script.number(
            "rcc GetAttachedLPTIMClockConsumerCount",
            4,
            "consumer count survives RCC reset",
        )
        for number in range(1, 5):
            script.number(
                f"lptim{number} KernelClockFrequency",
                four_mhz,
                f"LPTIM{number} reset callback",
            )
        script.command("sysbus WriteDoubleWord 0x56020CF4 0x00004300")
        for number, expected in ((1, 12_000_000), (2, four_mhz),
                                 (3, 12_000_000), (4, 12_000_000)):
            script.number(
                f"lptim{number} KernelClockFrequency",
                expected,
                f"LPTIM{number} CSR MSIK range callback",
            )

        # ENR gates are exported separately from kernel/APB frequencies.
        script.command("sysbus WriteDoubleWord 0x56020CA0 0x00000020")
        script.command("sysbus WriteDoubleWord 0x56020CA8 0x00003800")
        for number in range(1, 5):
            script.gpio(
                f"rcc LPTIM{number}ClockEnable",
                "set",
                f"LPTIM{number} APB gate asserted",
            )
        script.command("sysbus WriteDoubleWord 0x56020CA0 0x00000000")
        script.command("sysbus WriteDoubleWord 0x56020CA8 0x00000000")
        for number in range(1, 5):
            script.gpio(
                f"rcc LPTIM{number}ClockEnable",
                "unset",
                f"LPTIM{number} APB gate deasserted",
            )

        script.save(script_path)
        make_config(
            config, temporary / "history", synchronous_logging=True
        )
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(
            temporary / "bundle"
        )
        result = subprocess.run(
            [
                renode,
                "--plain",
                "--disable-xwt",
                "--console",
                "--config",
                str(config),
                str(script_path),
                "-e",
                "quit",
            ],
            cwd=ROOT,
            env=environment,
            capture_output=True,
            text=True,
            check=False,
            timeout=45,
        )

    output = result.stdout + result.stderr
    if show_output:
        print(output)
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            "Renode RCC typed LPTIM clock regression failed "
            f"(exit={result.returncode}):\n{output[-16000:]}"
        )
    compare_labeled(
        "numeric", parse_hex_results(output), script.expected, output
    )
    compare_labeled(
        "GPIO",
        parse_gpio_levels(output),
        script.expected_gpios,
        output,
    )


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--renode", default=shutil.which("renode") or "renode")
    parser.add_argument("--show-output", action="store_true")
    args = parser.parse_args()

    if not SCRIPT.is_file():
        parser.error(f"missing RCC/PWR regression script: {SCRIPT}")

    check_board_hse_consistency()
    check_lptim_rcc_contract()

    with tempfile.TemporaryDirectory(prefix="stmcal-clock-power-test-") as directory:
        temporary = Path(directory)
        config = temporary / "renode.config"
        make_config(config, temporary / "history")
        environment = os.environ.copy()
        environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = str(temporary / "bundle")
        result = subprocess.run(
            [
                args.renode,
                "--plain",
                "--disable-xwt",
                "--console",
                "--config",
                str(config),
                str(SCRIPT),
                "-e",
                "quit",
            ],
            cwd=ROOT,
            env=environment,
            capture_output=True,
            text=True,
            check=False,
            timeout=45,
        )

    output = result.stdout + result.stderr
    if args.show_output:
        print(output)
    fatal_markers = (
        "There was an error executing command",
        "Errors during compilation or loading",
        "Fatal error:",
        "Unhandled exception",
        "No such command or device",
    )
    if result.returncode != 0 or any(marker in output for marker in fatal_markers):
        raise AssertionError(
            f"Renode RCC/PWR regression failed (exit={result.returncode}):\n{output[-10000:]}"
        )

    observations = parse_hex_results(output)
    if observations != EXPECTED_OBSERVATIONS:
        raise AssertionError(
            "RCC/PWR observations differ:\n"
            f" expected={[f'0x{x:X}' for x in EXPECTED_OBSERVATIONS]}\n"
            f" observed={[f'0x{x:X}' for x in observations]}\n"
            f" output tail:\n{output[-10000:]}"
        )

    gpio_levels = parse_gpio_levels(output)
    expected_gpio_levels = ["set", "unset", "set", "unset", "set", "unset"]
    if gpio_levels != expected_gpio_levels:
        raise AssertionError(
            f"RCC/PWR GPIO levels differ: expected={expected_gpio_levels}, "
            f"observed={gpio_levels}\n{output[-8000:]}"
        )

    run_typed_lptim_clock_regression(args.renode, args.show_output)

    print(
        "stm32u5-clock-power PASS: reads-inert HSI=5us HSE=1000us "
        "PLL1=100us mux=1us VOS=20/25us BOOST=10us SYSCLK=160MHz "
        "TIMxCLK=APB-x2 active-PLL-SystemInit=protected ADC=HSI16 "
        "LPTIM=typed-mux-ready-range-prediv APB-gates=exact "
        "reset=propagated aliases=shared"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
