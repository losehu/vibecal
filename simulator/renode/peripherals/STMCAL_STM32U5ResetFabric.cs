// STM32U575 peripheral reset fabric.
//
// RCC reset bits reset complete physical peripheral instances, not merely the
// RCC register image.  This router keeps that relationship explicit and uses
// the production system-bus topology to reach the object behind each Secure
// alias.  It never reads or patches firmware state.
//
// Renode's IPeripheral interface only exposes the instantaneous Reset() call;
// it has no generic reset-assertion API.  To model a level-sensitive RSTR bit
// for both hand-written and generated peripherals, an assertion therefore:
//   1. calls Reset() once on the physical peripheral, and
//   2. disables that peripheral in SystemBus for the complete asserted period.
//
// SystemBus locking is object-based, so every registration of the same object
// is blocked together.  Some hand-written S/NS models instead use two frontend
// objects over one shared state; the fabric resolves and locks the address
// mirror as well, while still resetting/counting only the primary receiver.
// On deassertion the target is reset once more while every frontend is still
// inaccessible, then re-enabled.  The second reset is deliberately not counted
// as another assertion edge; it guarantees that autonomous state accumulated
// internally during hold cannot become observable after the receiver is freed.

using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_ResetFabric : IPeripheral
    {
        public STM32U5_ResetFabric(IMachine machine)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            this.machine = machine;
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                // A machine reset clears RCC RSTR images.  Do not leave a
                // peripheral bus-locked if the fabric itself is reset while a
                // line was asserted.
                foreach(var peripheral in holdReferences.Keys)
                {
                    machine.SystemBus.SetPeripheralEnabled(peripheral, true);
                }
                heldTargets.Clear();
                holdReferences.Clear();
                ResetCountersLocked();
            }
        }

        public void ResetCounters()
        {
            lock(locker)
            {
                ResetCountersLocked();
            }
        }

        // `registerOffset` is relative to the RCC base. `oldValue` and
        // `newValue` are the already write-masked reset-register images.
        public void ApplyResetRegister(long registerOffset, uint oldValue, uint newValue)
        {
            lock(locker)
            {
                foreach(var line in Lines)
                {
                    if(line.RegisterOffset != registerOffset)
                    {
                        continue;
                    }

                    var wasAsserted = (oldValue & line.Mask) != 0;
                    var isAsserted = (newValue & line.Mask) != 0;
                    if(wasAsserted == isAsserted)
                    {
                        continue;
                    }

                    if(isAsserted)
                    {
                        AssertLine(line);
                    }
                    else
                    {
                        ReleaseLine(line);
                    }
                }
            }
        }

        public uint GetImplementedMask(long registerOffset)
        {
            uint mask = 0;
            foreach(var line in Lines)
            {
                if(line.RegisterOffset == registerOffset)
                {
                    mask |= line.Mask;
                }
            }
            return mask;
        }

        public ulong GetPropagatedResetCount()
        {
            lock(locker)
            {
                return propagatedResetCount;
            }
        }

        public ulong GetUnresolvedTargetCount()
        {
            lock(locker)
            {
                return unresolvedTargetCount;
            }
        }

        public ulong GetHeldTargetCount()
        {
            lock(locker)
            {
                return (ulong)heldTargets.Count;
            }
        }

        public ulong GetHeldPeripheralCount()
        {
            lock(locker)
            {
                return (ulong)holdReferences.Count;
            }
        }

        public ulong GetReleaseRefreshCount()
        {
            lock(locker)
            {
                return releaseRefreshCount;
            }
        }

        private void AssertLine(ResetLine line)
        {
            foreach(var target in line.Targets)
            {
                // A target can only acquire one hold from a given RSTR line.
                // Keeping this guard explicit also makes an externally reset
                // fabric fail closed instead of accumulating duplicate holds.
                if(heldTargets.ContainsKey(target))
                {
                    continue;
                }

                var registration = machine.SystemBus.WhatIsAt(target.Address);
                if(registration == null)
                {
                    unresolvedTargetCount++;
                    this.Log(LogLevel.Warning,
                        "RCC {0} reset target {1} is not mapped at 0x{2:X8}",
                        line.Name, target.Name, target.Address);
                    continue;
                }

                var peripheral = registration.Peripheral;
                var frontends = new List<IPeripheral> { peripheral };
                if(target.Address >= SecureAliasOffset)
                {
                    var mirrorRegistration = machine.SystemBus.WhatIsAt(
                        target.Address - SecureAliasOffset);
                    if(mirrorRegistration != null
                        && !ReferenceEquals(mirrorRegistration.Peripheral,
                            peripheral))
                    {
                        // Some hand-written peripherals use two bus frontend
                        // objects over one shared physical state.  Generated
                        // windows usually register one object twice and are
                        // intentionally de-duplicated here.
                        frontends.Add(mirrorRegistration.Peripheral);
                    }
                }

                peripheral.Reset();
                propagatedResetCount++;
                heldTargets.Add(target, new ResetHold(peripheral,
                    frontends.ToArray()));
                foreach(var frontend in frontends)
                {
                    AcquireHold(frontend);
                }
            }
        }

        private void ReleaseLine(ResetLine line)
        {
            foreach(var target in line.Targets)
            {
                ResetHold hold;
                if(!heldTargets.TryGetValue(target, out hold))
                {
                    // An unresolved target on assertion has no bus hold to
                    // release.  It was already counted and logged there.
                    continue;
                }

                // Keep the bus blocked while refreshing the reset image.  This
                // is observable after re-enable, and prevents autonomous
                // timers/events from leaking state accumulated during hold.
                hold.Primary.Reset();
                releaseRefreshCount++;
                heldTargets.Remove(target);
                foreach(var frontend in hold.Frontends)
                {
                    ReleaseHold(frontend);
                }
            }
        }

        private void AcquireHold(IPeripheral peripheral)
        {
            int references;
            if(!holdReferences.TryGetValue(peripheral, out references))
            {
                machine.SystemBus.SetPeripheralEnabled(peripheral, false);
                references = 0;
            }
            holdReferences[peripheral] = references + 1;
        }

        private void ReleaseHold(IPeripheral peripheral)
        {
            var references = holdReferences[peripheral] - 1;
            if(references == 0)
            {
                holdReferences.Remove(peripheral);
                machine.SystemBus.SetPeripheralEnabled(peripheral, true);
            }
            else
            {
                holdReferences[peripheral] = references;
            }
        }

        private void ResetCountersLocked()
        {
            propagatedResetCount = 0;
            unresolvedTargetCount = 0;
            releaseRefreshCount = 0;
        }

        private sealed class ResetHold
        {
            public ResetHold(IPeripheral primary, IPeripheral[] frontends)
            {
                Primary = primary;
                Frontends = frontends;
            }

            public IPeripheral Primary { get; private set; }
            public IPeripheral[] Frontends { get; private set; }
        }

        private sealed class ResetTarget
        {
            public ResetTarget(string name, ulong address)
            {
                Name = name;
                Address = address;
            }

            public string Name { get; private set; }
            public ulong Address { get; private set; }
        }

        private sealed class ResetLine
        {
            public ResetLine(long registerOffset, int bit, string name,
                params ResetTarget[] targets)
            {
                RegisterOffset = registerOffset;
                Mask = 1U << bit;
                Name = name;
                Targets = targets;
            }

            public long RegisterOffset { get; private set; }
            public uint Mask { get; private set; }
            public string Name { get; private set; }
            public ResetTarget[] Targets { get; private set; }
        }

        private static ResetTarget Target(string name, ulong address)
        {
            return new ResetTarget(name, address);
        }

        // RCC reset offsets and bit assignments are from RM0456 chapter 11 and
        // stm32u575xx.h.  Shared reset lines enumerate every physical target:
        // ADC12 includes its common block, DCMI/PSSI share one line, and the
        // SDMMC/OCTOSPI delay blocks follow their parent reset domains.
        private static readonly ResetLine[] Lines =
        {
            // AHB1RSTR, 0x60
            new ResetLine(0x60, 0, "GPDMA1RST", Target("GPDMA1", 0x50020000)),
            new ResetLine(0x60, 1, "CORDICRST", Target("CORDIC", 0x50021000)),
            new ResetLine(0x60, 2, "FMACRST", Target("FMAC", 0x50021400)),
            new ResetLine(0x60, 3, "MDF1RST", Target("MDF1", 0x50025000)),
            new ResetLine(0x60, 12, "CRCRST", Target("CRC", 0x50023000)),
            new ResetLine(0x60, 16, "TSCRST", Target("TSC", 0x50024000)),
            new ResetLine(0x60, 17, "RAMCFGRST", Target("RAMCFG", 0x50026000)),
            new ResetLine(0x60, 18, "DMA2DRST", Target("DMA2D", 0x5002B000)),

            // AHB2RSTR1, 0x64
            new ResetLine(0x64, 0, "GPIOARST", Target("GPIOA", 0x52020000)),
            new ResetLine(0x64, 1, "GPIOBRST", Target("GPIOB", 0x52020400)),
            new ResetLine(0x64, 2, "GPIOCRST", Target("GPIOC", 0x52020800)),
            new ResetLine(0x64, 3, "GPIODRST", Target("GPIOD", 0x52020C00)),
            new ResetLine(0x64, 4, "GPIOERST", Target("GPIOE", 0x52021000)),
            new ResetLine(0x64, 5, "GPIOFRST", Target("GPIOF", 0x52021400)),
            new ResetLine(0x64, 6, "GPIOGRST", Target("GPIOG", 0x52021800)),
            new ResetLine(0x64, 7, "GPIOHRST", Target("GPIOH", 0x52021C00)),
            new ResetLine(0x64, 8, "GPIOIRST", Target("GPIOI", 0x52022000)),
            new ResetLine(0x64, 10, "ADC12RST",
                Target("ADC1", 0x52028000), Target("ADC12 common", 0x52028300)),
            new ResetLine(0x64, 12, "DCMI_PSSIRST",
                Target("DCMI", 0x5202C000), Target("PSSI", 0x5202C400)),
            new ResetLine(0x64, 14, "OTGRST", Target("OTG_FS", 0x52040000)),
            new ResetLine(0x64, 17, "HASHRST", Target("HASH", 0x520C0400)),
            new ResetLine(0x64, 18, "RNGRST", Target("RNG", 0x520C0800)),
            new ResetLine(0x64, 21, "OCTOSPIMRST", Target("OCTOSPIM", 0x520C4000)),
            new ResetLine(0x64, 27, "SDMMC1RST",
                Target("SDMMC1", 0x520C8000), Target("DLYBSD1", 0x520C8400)),
            new ResetLine(0x64, 28, "SDMMC2RST",
                Target("SDMMC2", 0x520C8C00), Target("DLYBSD2", 0x520C8800)),

            // AHB2RSTR2, 0x68
            new ResetLine(0x68, 0, "FSMCRST", Target("FMC", 0x520D0400)),
            new ResetLine(0x68, 4, "OCTOSPI1RST",
                Target("OCTOSPI1", 0x520D1400), Target("DLYBOS1", 0x520CF000)),
            new ResetLine(0x68, 8, "OCTOSPI2RST",
                Target("OCTOSPI2", 0x520D2400), Target("DLYBOS2", 0x520CF400)),

            // AHB3RSTR, 0x6C
            new ResetLine(0x6C, 0, "LPGPIO1RST", Target("LPGPIO1", 0x56020000)),
            new ResetLine(0x6C, 5, "ADC4RST", Target("ADC4", 0x56021000)),
            new ResetLine(0x6C, 6, "DAC1RST", Target("DAC1", 0x56021800)),
            new ResetLine(0x6C, 9, "LPDMA1RST", Target("LPDMA1", 0x56025000)),
            new ResetLine(0x6C, 10, "ADF1RST", Target("ADF1", 0x56024000)),

            // APB1RSTR1, 0x74
            new ResetLine(0x74, 0, "TIM2RST", Target("TIM2", 0x50000000)),
            new ResetLine(0x74, 1, "TIM3RST", Target("TIM3", 0x50000400)),
            new ResetLine(0x74, 2, "TIM4RST", Target("TIM4", 0x50000800)),
            new ResetLine(0x74, 3, "TIM5RST", Target("TIM5", 0x50000C00)),
            new ResetLine(0x74, 4, "TIM6RST", Target("TIM6", 0x50001000)),
            new ResetLine(0x74, 5, "TIM7RST", Target("TIM7", 0x50001400)),
            new ResetLine(0x74, 14, "SPI2RST", Target("SPI2", 0x50003800)),
            new ResetLine(0x74, 17, "USART2RST", Target("USART2", 0x50004400)),
            new ResetLine(0x74, 18, "USART3RST", Target("USART3", 0x50004800)),
            new ResetLine(0x74, 19, "UART4RST", Target("UART4", 0x50004C00)),
            new ResetLine(0x74, 20, "UART5RST", Target("UART5", 0x50005000)),
            new ResetLine(0x74, 21, "I2C1RST", Target("I2C1", 0x50005400)),
            new ResetLine(0x74, 22, "I2C2RST", Target("I2C2", 0x50005800)),
            new ResetLine(0x74, 24, "CRSRST", Target("CRS", 0x50006000)),

            // APB1RSTR2, 0x78
            new ResetLine(0x78, 1, "I2C4RST", Target("I2C4", 0x50008400)),
            new ResetLine(0x78, 5, "LPTIM2RST", Target("LPTIM2", 0x50009400)),
            new ResetLine(0x78, 9, "FDCAN1RST",
                Target("FDCAN1", 0x5000A400), Target("FDCAN1 RAM", 0x5000AC00)),
            new ResetLine(0x78, 23, "UCPD1RST", Target("UCPD1", 0x5000DC00)),

            // APB2RSTR, 0x7C
            new ResetLine(0x7C, 11, "TIM1RST", Target("TIM1", 0x50012C00)),
            new ResetLine(0x7C, 12, "SPI1RST", Target("SPI1", 0x50013000)),
            new ResetLine(0x7C, 13, "TIM8RST", Target("TIM8", 0x50013400)),
            new ResetLine(0x7C, 14, "USART1RST", Target("USART1", 0x50013800)),
            new ResetLine(0x7C, 16, "TIM15RST", Target("TIM15", 0x50014000)),
            new ResetLine(0x7C, 17, "TIM16RST", Target("TIM16", 0x50014400)),
            new ResetLine(0x7C, 18, "TIM17RST", Target("TIM17", 0x50014800)),
            new ResetLine(0x7C, 21, "SAI1RST", Target("SAI1", 0x50015400)),
            new ResetLine(0x7C, 22, "SAI2RST", Target("SAI2", 0x50015800)),

            // APB3RSTR, 0x80
            new ResetLine(0x80, 1, "SYSCFGRST", Target("SYSCFG", 0x56000400)),
            new ResetLine(0x80, 5, "SPI3RST", Target("SPI3", 0x56002000)),
            new ResetLine(0x80, 6, "LPUART1RST", Target("LPUART1", 0x56002400)),
            new ResetLine(0x80, 7, "I2C3RST", Target("I2C3", 0x56002800)),
            new ResetLine(0x80, 11, "LPTIM1RST", Target("LPTIM1", 0x56004400)),
            new ResetLine(0x80, 12, "LPTIM3RST", Target("LPTIM3", 0x56004800)),
            new ResetLine(0x80, 13, "LPTIM4RST", Target("LPTIM4", 0x56004C00)),
            new ResetLine(0x80, 14, "OPAMPRST", Target("OPAMP", 0x56005000)),
            new ResetLine(0x80, 15, "COMPRST", Target("COMP", 0x56005400)),
            new ResetLine(0x80, 20, "VREFRST", Target("VREFBUF", 0x56007400)),
        };

        private readonly IMachine machine;
        private readonly object locker = new object();
        private readonly Dictionary<ResetTarget, ResetHold> heldTargets =
            new Dictionary<ResetTarget, ResetHold>();
        private readonly Dictionary<IPeripheral, int> holdReferences =
            new Dictionary<IPeripheral, int>();
        private ulong propagatedResetCount;
        private ulong unresolvedTargetCount;
        private ulong releaseRefreshCount;
        private const ulong SecureAliasOffset = 0x10000000UL;
    }
}
