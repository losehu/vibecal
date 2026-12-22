// STM32U575 RCC/PWR programmer-visible clock and power state machines.
//
// Fidelity scope:
// * one physical register file behind the secure and non-secure aliases;
// * virtual-time oscillator startup, PLL lock, SYSCLK switch, VOS, EPOD and
//   regulator-switch events (register reads never advance any state);
// * RCC clock muxes, prescalers, peripheral gates, reset registers, ready
//   interrupt flags and named reset outputs used by the current firmware;
// * PWR voltage scaling, active-VOS, analog-supply control and wakeup W1C.
//
// This is deliberately not advertised as cycle exact. Public STM32U575
// material does not specify a die-internal cycle count for every oscillator,
// PLL, regulator and mux transition, and HSE/LSE startup is board dependent.
// The constructor defaults below are named, configurable, deterministic
// approximations kept within the corresponding STM32 HAL timeout envelope.
// They are observation boundaries, not claims about silicon PVT behavior.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.IRQControllers;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_RCCClockStateMachine : IBytePeripheral,
        IWordPeripheral, IDoubleWordPeripheral, IKnownSize,
        ISTM32U5TimerClockProvider, ISTM32U5WatchdogRccSink,
        ISTM32U5WwdgClockProvider, ISTM32U5HClockProvider,
        ISTM32U5RNGClockProvider, ISTM32U5LPTIMClockProvider,
        ISTM32U5BackupDomainClockProvider
    {
        public STM32U5_RCCClockStateMachine(
            IMachine machine,
            STM32U5_PWRStateMachine pwr = null,
            CortexM cpu = null,
            NVIC nvic = null,
            STM32U5_ResetFabric resetFabric = null,
            ulong hseFrequency = 25000000,
            ulong hsiFrequency = 16000000,
            ulong hsi48Frequency = 48000000,
            ulong lseFrequency = 32768,
            ulong lsiFrequency = 32000,
            ulong msisStartupMicroseconds = 10,
            ulong msikStartupMicroseconds = 10,
            ulong hsiStartupMicroseconds = 5,
            ulong hsi48StartupMicroseconds = 10,
            ulong hseStartupMicroseconds = 1000,
            ulong pll1LockMicroseconds = 100,
            ulong pll2LockMicroseconds = 100,
            ulong pll3LockMicroseconds = 100,
            ulong lseStartupMicroseconds = 500000,
            ulong lsiStartupMicroseconds = 100,
            ulong clockSwitchMicroseconds = 1)
        {
            if(hseFrequency == 0 || hsiFrequency == 0 || hsi48Frequency == 0
                || lseFrequency == 0 || lsiFrequency == 0)
            {
                throw new ConstructionException("RCC source frequencies must be greater than zero");
            }

            this.pwr = pwr;
            this.cpu = cpu;
            this.nvic = nvic;
            this.resetFabric = resetFabric;
            this.hseFrequency = hseFrequency;
            this.hsiFrequency = hsiFrequency;
            this.hsi48Frequency = hsi48Frequency;
            this.lseFrequency = lseFrequency;
            this.lsiFrequency = lsiFrequency;
            startupMicroseconds = new ulong[(int)ClockSource.Count]
            {
                msisStartupMicroseconds,
                msikStartupMicroseconds,
                hsiStartupMicroseconds,
                hsi48StartupMicroseconds,
                hseStartupMicroseconds,
                pll1LockMicroseconds,
                pll2LockMicroseconds,
                pll3LockMicroseconds,
                lseStartupMicroseconds,
                lsiStartupMicroseconds,
            };
            this.clockSwitchMicroseconds = clockSwitchMicroseconds;

            IRQ = new GPIO();
            GPDMA1Reset = new GPIO();
            GPIOAReset = new GPIO();
            GPIOBReset = new GPIO();
            GPIOCReset = new GPIO();
            GPIODReset = new GPIO();
            GPIOEReset = new GPIO();
            GPIOFReset = new GPIO();
            GPIOGReset = new GPIO();
            GPIOHReset = new GPIO();
            GPIOIReset = new GPIO();
            ADC12Reset = new GPIO();
            OCTOSPIMReset = new GPIO();
            OCTOSPI1Reset = new GPIO();
            USART3Reset = new GPIO();
            CRCClockEnable = new GPIO();
            CORDICClockEnable = new GPIO();
            DCACHEClockEnable = new GPIO();
            RAMCFGClockEnable = new GPIO();
            LPDMA1ClockEnable = new GPIO();
            HASHClockEnable = new GPIO();
            RNGClockEnable = new GPIO();
            CRCReset = new GPIO();
            SPI1ClockEnable = new GPIO();
            SPI2ClockEnable = new GPIO();
            SPI3ClockEnable = new GPIO();
            I2C1ClockEnable = new GPIO();
            I2C2ClockEnable = new GPIO();
            I2C3ClockEnable = new GPIO();
            I2C4ClockEnable = new GPIO();
            SPI1Reset = new GPIO();
            SPI2Reset = new GPIO();
            SPI3Reset = new GPIO();
            WWDGClockEnable = new GPIO();
            BackupDomainReset = new GPIO();
            HSIReady = new GPIO();
            LSIReady = new GPIO();
            SYSCFGClockEnable = new GPIO();
            TIM1ClockEnable = new GPIO();
            TIM2ClockEnable = new GPIO();
            TIM3ClockEnable = new GPIO();
            TIM4ClockEnable = new GPIO();
            TIM5ClockEnable = new GPIO();
            TIM6ClockEnable = new GPIO();
            TIM7ClockEnable = new GPIO();
            TIM8ClockEnable = new GPIO();
            TIM15ClockEnable = new GPIO();
            TIM16ClockEnable = new GPIO();
            TIM17ClockEnable = new GPIO();
            LPTIM1ClockEnable = new GPIO();
            LPTIM2ClockEnable = new GPIO();
            LPTIM3ClockEnable = new GPIO();
            LPTIM4ClockEnable = new GPIO();
            TIM1Reset = new GPIO();
            TIM2Reset = new GPIO();
            TIM3Reset = new GPIO();
            TIM4Reset = new GPIO();
            TIM5Reset = new GPIO();
            TIM6Reset = new GPIO();
            TIM7Reset = new GPIO();
            TIM8Reset = new GPIO();
            TIM15Reset = new GPIO();
            TIM16Reset = new GPIO();
            TIM17Reset = new GPIO();

            sourceTimers = new LimitTimer[(int)ClockSource.Count];
            sourceTransitionScheduled = new bool[(int)ClockSource.Count];
            for(var i = 0; i < sourceTimers.Length; i++)
            {
                var capturedSource = (ClockSource)i;
                sourceTimers[i] = CreateTimer(machine, capturedSource.ToString(),
                    delegate { CompleteSourceTransition(capturedSource); });
            }
            clockSwitchTimer = CreateTimer(machine, "sysclkSwitch", CompleteClockSwitch);
            Reset();
        }

        public GPIO IRQ { get; private set; }

        // Active-high reset lines. They can be wired to STM32U5_PeripheralResetReceiver
        // when an existing peripheral does not implement IGPIOReceiver itself.
        public GPIO GPDMA1Reset { get; private set; }
        public GPIO GPIOAReset { get; private set; }
        public GPIO GPIOBReset { get; private set; }
        public GPIO GPIOCReset { get; private set; }
        public GPIO GPIODReset { get; private set; }
        public GPIO GPIOEReset { get; private set; }
        public GPIO GPIOFReset { get; private set; }
        public GPIO GPIOGReset { get; private set; }
        public GPIO GPIOHReset { get; private set; }
        public GPIO GPIOIReset { get; private set; }
        public GPIO ADC12Reset { get; private set; }
        public GPIO OCTOSPIMReset { get; private set; }
        public GPIO OCTOSPI1Reset { get; private set; }
        public GPIO USART3Reset { get; private set; }

        // The official Renode STM32 CRC engine has no GPIO input. RCC still
        // exposes its exact AHB1 gate/reset levels: reset is routed through the
        // generic Reset() adapter, while bus-clock gating is an explicit model
        // boundary documented and tested by the production topology check.
        public GPIO CRCClockEnable { get; private set; }
        public GPIO CORDICClockEnable { get; private set; }
        public GPIO DCACHEClockEnable { get; private set; }
        public GPIO RAMCFGClockEnable { get; private set; }
        public GPIO LPDMA1ClockEnable { get; private set; }
        public GPIO HASHClockEnable { get; private set; }
        public GPIO RNGClockEnable { get; private set; }
        public GPIO CRCReset { get; private set; }

        // U575 SPI APB interface gates and active-high peripheral resets.
        // SPI1 is on APB2, SPI2 on APB1 and the low-power SPI3 on APB3.
        public GPIO SPI1ClockEnable { get; private set; }
        public GPIO SPI2ClockEnable { get; private set; }
        public GPIO SPI3ClockEnable { get; private set; }
        public GPIO SPI1Reset { get; private set; }
        public GPIO SPI2Reset { get; private set; }
        public GPIO SPI3Reset { get; private set; }

        // U575 I2C APB interface-clock gates. I2C1/2 are APB1ENR1,
        // I2C4 is APB1ENR2 and the Stop2-capable I2C3 is APB3ENR.
        // Resets are intentionally not duplicated here: production routes
        // the corresponding RSTR rising edges through ResetFabric.Reset().
        public GPIO I2C1ClockEnable { get; private set; }
        public GPIO I2C2ClockEnable { get; private set; }
        public GPIO I2C3ClockEnable { get; private set; }
        public GPIO I2C4ClockEnable { get; private set; }

        // Watchdog hardware connections. WWDG has a real APB1ENR1 gate but no
        // APB1RSTR1 reset bit on STM32U575. BDRST is exported separately so
        // the IWDG can reproduce ES0499 2.18.2 at the exact RCC write edge.
        public GPIO WWDGClockEnable { get; private set; }
        public GPIO BackupDomainReset { get; private set; }
        public GPIO HSIReady { get; private set; }
        public GPIO LSIReady { get; private set; }
        public GPIO SYSCFGClockEnable { get; private set; }

        // Active-high APB interface-clock gates for timer state machines.
        public GPIO TIM1ClockEnable { get; private set; }
        public GPIO TIM2ClockEnable { get; private set; }
        public GPIO TIM3ClockEnable { get; private set; }
        public GPIO TIM4ClockEnable { get; private set; }
        public GPIO TIM5ClockEnable { get; private set; }
        public GPIO TIM6ClockEnable { get; private set; }
        public GPIO TIM7ClockEnable { get; private set; }
        public GPIO TIM8ClockEnable { get; private set; }
        public GPIO TIM15ClockEnable { get; private set; }
        public GPIO TIM16ClockEnable { get; private set; }
        public GPIO TIM17ClockEnable { get; private set; }

        // Low-power timer APB interface gates. Their independently selected
        // kernel frequencies are delivered through ISTM32U5LPTIMClockProvider.
        // Reset edges remain owned solely by the shared ResetFabric.
        public GPIO LPTIM1ClockEnable { get; private set; }
        public GPIO LPTIM2ClockEnable { get; private set; }
        public GPIO LPTIM3ClockEnable { get; private set; }
        public GPIO LPTIM4ClockEnable { get; private set; }

        // Active-high APB timer reset lines.
        public GPIO TIM1Reset { get; private set; }
        public GPIO TIM2Reset { get; private set; }
        public GPIO TIM3Reset { get; private set; }
        public GPIO TIM4Reset { get; private set; }
        public GPIO TIM5Reset { get; private set; }
        public GPIO TIM6Reset { get; private set; }
        public GPIO TIM7Reset { get; private set; }
        public GPIO TIM8Reset { get; private set; }
        public GPIO TIM15Reset { get; private set; }
        public GPIO TIM16Reset { get; private set; }
        public GPIO TIM17Reset { get; private set; }

        public long Size => RegisterWindowSize;

        public ulong UnsupportedAccessCount
        {
            get { lock(locker) { return unsupportedAccessCount; } }
        }

        public ulong UnsupportedBehaviorCount
        {
            get { lock(locker) { return unsupportedBehaviorCount; } }
        }

        public ulong UnsupportedResetBitWriteCount
        {
            get { lock(locker) { return unsupportedResetBitWriteCount; } }
        }

        public ulong VendorHalReservedResetWriteCount
        {
            get { lock(locker) { return vendorHalReservedResetWriteCount; } }
        }

        public ulong InvalidClockConfigurationCount
        {
            get { lock(locker) { return invalidClockConfigurationCount; } }
        }

        public ulong PowerLimitViolationCount
        {
            get { lock(locker) { return powerLimitViolationCount; } }
        }

        public ulong GetUnsupportedAccessCount()
        {
            return UnsupportedAccessCount;
        }

        public ulong GetUnsupportedBehaviorCount()
        {
            return UnsupportedBehaviorCount;
        }

        public ulong GetBackupDomainWriteProtectionViolationCount()
        {
            lock(locker)
            {
                return backupDomainWriteProtectionViolationCount;
            }
        }

        public ulong GetUnsupportedResetBitWriteCount()
        {
            return UnsupportedResetBitWriteCount;
        }

        public ulong GetVendorHalReservedResetWriteCount()
        {
            return VendorHalReservedResetWriteCount;
        }

        public ulong GetInvalidClockConfigurationCount()
        {
            return InvalidClockConfigurationCount;
        }

        public ulong GetPowerLimitViolationCount()
        {
            return PowerLimitViolationCount;
        }

        public int HasResetFabric()
        {
            return resetFabric == null ? 0 : 1;
        }

        public uint GetResetFabricImplementedMask(long registerOffset)
        {
            return resetFabric == null
                ? 0U : resetFabric.GetImplementedMask(registerOffset);
        }

        public ulong GetResetFabricPropagatedResetCount()
        {
            return resetFabric == null
                ? 0UL : resetFabric.GetPropagatedResetCount();
        }

        public ulong GetResetFabricUnresolvedTargetCount()
        {
            return resetFabric == null
                ? 0UL : resetFabric.GetUnresolvedTargetCount();
        }

        public ulong GetResetFabricHeldTargetCount()
        {
            return resetFabric == null
                ? 0UL : resetFabric.GetHeldTargetCount();
        }

        public ulong GetResetFabricHeldPeripheralCount()
        {
            return resetFabric == null
                ? 0UL : resetFabric.GetHeldPeripheralCount();
        }

        public ulong GetResetFabricReleaseRefreshCount()
        {
            return resetFabric == null
                ? 0UL : resetFabric.GetReleaseRefreshCount();
        }

        public void ResetResetFabricCounters()
        {
            if(resetFabric != null)
            {
                resetFabric.ResetCounters();
            }
        }

        public bool HasAttachedCpu()
        {
            return cpu != null;
        }

        public bool HasAttachedNvic()
        {
            return nvic != null;
        }

        public ulong GetAttachedClockConsumerMask()
        {
            return (cpu != null ? 1UL : 0UL) | (nvic != null ? 2UL : 0UL);
        }

        public ulong GetSystemClockFrequency()
        {
            lock(locker)
            {
                return SystemClockFrequencyLocked();
            }
        }

        public ulong GetHClockFrequency()
        {
            lock(locker)
            {
                return DivideByAhbPrescaler(SystemClockFrequencyLocked(),
                    (int)(registers[(int)Registers.CFGR2 / 4] & 0xFU));
            }
        }

        public void RegisterHClockConsumer(ISTM32U5HClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            lock(locker)
            {
                if(hclkConsumers.Contains(consumer))
                {
                    return;
                }
                hclkConsumers.Add(consumer);
                consumer.UpdateHClockFrequency(HClockFrequencyLocked());
            }
        }

        public ulong GetRNGKernelClockFrequency()
        {
            lock(locker)
            {
                return RNGKernelClockFrequencyLocked();
            }
        }

        public void RegisterRNGClockConsumer(
            ISTM32U5RNGClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            lock(locker)
            {
                if(rngClockConsumer != null
                    && !Object.ReferenceEquals(rngClockConsumer, consumer))
                {
                    throw new ConstructionException(
                        "STM32U5 RNG already has a physical RCC clock consumer");
                }
                rngClockConsumer = consumer;
                consumer.UpdateRNGClockFrequencies(HClockFrequencyLocked(),
                    RNGKernelClockFrequencyLocked());
            }
        }

        public ulong GetAttachedHClockConsumerCount()
        {
            lock(locker)
            {
                return (ulong)hclkConsumers.Count;
            }
        }

        public int HasAttachedRNGClockConsumer()
        {
            lock(locker)
            {
                return rngClockConsumer == null ? 0 : 1;
            }
        }

        public ulong GetPClock1Frequency()
        {
            lock(locker)
            {
                return PClock1FrequencyLocked();
            }
        }

        public ulong GetPClock2Frequency()
        {
            lock(locker)
            {
                return DivideByApbPrescaler(HClockFrequencyLocked(),
                    (int)((registers[(int)Registers.CFGR2 / 4] >> 8) & 0x7U));
            }
        }

        public ulong GetPClock3Frequency()
        {
            lock(locker)
            {
                return DivideByApbPrescaler(HClockFrequencyLocked(),
                    (int)((registers[(int)Registers.CFGR3 / 4] >> 4) & 0x7U));
            }
        }

        // RM0456 timer clock tree: TIM1/8/15/16/17 consume APB2, while
        // TIM2/3/4/5/6/7 consume APB1.  A /1 APB prescaler passes PCLKx;
        // every divided APB setting supplies 2 * PCLKx to the timer kernel.
        public ulong GetTimerClockFrequency(int timerNumber)
        {
            lock(locker)
            {
                return TimerClockFrequencyLocked(timerNumber);
            }
        }

        public void RegisterTimerClockConsumer(
            ISTM32U5TimerClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            lock(locker)
            {
                // Validate the instance number before storing the callback.
                var frequency = TimerClockFrequencyLocked(
                    consumer.TimerNumber);
                ISTM32U5TimerClockConsumer existing;
                if(timerClockConsumers.TryGetValue(consumer.TimerNumber,
                    out existing))
                {
                    if(!Object.ReferenceEquals(existing, consumer))
                    {
                        throw new ConstructionException(String.Format(
                            "STM32U5 TIM{0} already has a physical RCC clock consumer",
                            consumer.TimerNumber));
                    }
                    return;
                }
                timerClockConsumers.Add(consumer.TimerNumber, consumer);
                consumer.UpdateTimerClockFrequency(frequency);
            }
        }

        public ulong GetAttachedTimerClockConsumerCount()
        {
            lock(locker)
            {
                return (ulong)timerClockConsumers.Count;
            }
        }

        public ulong GetAttachedTimerClockConsumerMask()
        {
            lock(locker)
            {
                var result = 0UL;
                foreach(var timerNumber in timerClockConsumers.Keys)
                {
                    result |= 1UL << timerNumber;
                }
                return result;
            }
        }

        public ulong GetLPTIMKernelClockFrequency(int lptimNumber)
        {
            lock(locker)
            {
                return LPTIMKernelClockFrequencyLocked(lptimNumber);
            }
        }

        public ulong GetLPTIMApbClockFrequency(int lptimNumber)
        {
            lock(locker)
            {
                return LPTIMApbClockFrequencyLocked(lptimNumber);
            }
        }

        public void RegisterLPTIMClockConsumer(
            ISTM32U5LPTIMClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            lock(locker)
            {
                var number = consumer.LPTIMNumber;
                // Validate the exact U575 instance before retaining a
                // callback. The APB getter performs the same validation.
                var kernelFrequency =
                    LPTIMKernelClockFrequencyLocked(number);
                var apbFrequency = LPTIMApbClockFrequencyLocked(number);
                ISTM32U5LPTIMClockConsumer existing;
                if(lptimClockConsumers.TryGetValue(number, out existing))
                {
                    if(!Object.ReferenceEquals(existing, consumer))
                    {
                        throw new ConstructionException(String.Format(
                            "STM32U5 LPTIM{0} already has a physical RCC clock consumer",
                            number));
                    }
                    return;
                }
                lptimClockConsumers.Add(number, consumer);
                consumer.UpdateLPTIMClockFrequencies(kernelFrequency,
                    apbFrequency);
            }
        }

        public ulong GetAttachedLPTIMClockConsumerCount()
        {
            lock(locker)
            {
                return (ulong)lptimClockConsumers.Count;
            }
        }

        public ulong GetAttachedLPTIMClockConsumerMask()
        {
            lock(locker)
            {
                var result = 0UL;
                foreach(var lptimNumber in lptimClockConsumers.Keys)
                {
                    result |= 1UL << lptimNumber;
                }
                return result;
            }
        }

        public STM32U5RtcClockSource GetRtcClockSource()
        {
            lock(locker)
            {
                return RtcClockSourceLocked();
            }
        }

        public ulong GetEffectiveRtcClockFrequency()
        {
            lock(locker)
            {
                return EffectiveRtcClockFrequencyLocked();
            }
        }

        public ulong GetPclk3Frequency()
        {
            lock(locker)
            {
                return PClock3FrequencyLocked();
            }
        }

        public bool GetRtcEnabled()
        {
            lock(locker)
            {
                return (registers[(int)Registers.BDCR / 4]
                    & RtcEnable) != 0;
            }
        }

        public bool GetRtcApbClockEnabled()
        {
            lock(locker)
            {
                return RtcApbClockEnabledLocked();
            }
        }

        public bool GetBackupDomainResetAsserted()
        {
            lock(locker)
            {
                return (registers[(int)Registers.BDCR / 4]
                    & BackupDomainResetMask) != 0;
            }
        }

        public void RegisterBackupDomainClockConsumer(
            ISTM32U5BackupDomainClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            lock(locker)
            {
                if(backupDomainClockConsumer != null
                    && !Object.ReferenceEquals(backupDomainClockConsumer,
                        consumer))
                {
                    throw new ConstructionException(
                        "STM32U575 already has a physical RTC/TAMP backup-domain consumer");
                }
                backupDomainClockConsumer = consumer;
                SynchronizeBackupDomainClockConsumerLocked();
            }
        }

        public int HasAttachedBackupDomainClockConsumer()
        {
            lock(locker)
            {
                return backupDomainClockConsumer == null ? 0 : 1;
            }
        }

        public ulong GetWindowWatchdogPclkFrequency()
        {
            return GetPClock1Frequency();
        }

        public void RegisterWindowWatchdogClockConsumer(
            ISTM32U5WwdgClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            lock(locker)
            {
                if(wwdgClockConsumer != null
                    && !Object.ReferenceEquals(wwdgClockConsumer, consumer))
                {
                    throw new ConstructionException(
                        "STM32U575 already has a physical WWDG clock consumer");
                }
                wwdgClockConsumer = consumer;
                consumer.UpdateWindowWatchdogPclkFrequency(
                    PClock1FrequencyLocked());
            }
        }

        public void SetIndependentWatchdogLsiForcedOn(bool forcedOn)
        {
            lock(locker)
            {
                var wasOn = IsOnLocked(ClockSource.Lsi);
                if(iwdgLsiForcedOn == forcedOn)
                {
                    return;
                }
                iwdgLsiForcedOn = forcedOn;
                var isOn = IsOnLocked(ClockSource.Lsi);
                if(wasOn == isOn)
                {
                    return;
                }
                CancelSourceTimerLocked(ClockSource.Lsi);
                if(isOn)
                {
                    if(!IsReadyLocked(ClockSource.Lsi))
                    {
                        ScheduleSourceTimerLocked(ClockSource.Lsi);
                    }
                }
                else
                {
                    SetReadyLocked(ClockSource.Lsi, false);
                }
            }
        }

        public void LatchWatchdogResetCause(uint rccCsrFlag)
        {
            const uint allowed = RccIwdgResetFlag | RccWwdgResetFlag;
            if((rccCsrFlag & ~allowed) != 0 || (rccCsrFlag & allowed) == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rccCsrFlag),
                    "Only RCC_CSR.IWDGRSTF/WWDGRSTF can be latched here");
            }
            lock(locker)
            {
                pendingWatchdogResetFlags |= rccCsrFlag & allowed;
                registers[(int)Registers.CSR / 4] |= rccCsrFlag & allowed;
                lastWatchdogResetCause = rccCsrFlag & allowed;
                watchdogResetCauseLatchCount++;
            }
        }

        public bool IndependentWatchdogLsiForcedOn
        {
            get { lock(locker) { return iwdgLsiForcedOn; } }
        }

        public ulong WatchdogResetCauseLatchCount
        {
            get { lock(locker) { return watchdogResetCauseLatchCount; } }
        }

        public uint LastWatchdogResetCause
        {
            get { lock(locker) { return lastWatchdogResetCause; } }
        }

        public ulong GetADCDACClockFrequency()
        {
            lock(locker)
            {
                if((registers[(int)Registers.AHB2ENR1 / 4] & ADC12Enable) == 0)
                {
                    return 0;
                }
                var selection = (registers[(int)Registers.CCIPR3 / 4] >> 12) & 0x7U;
                switch(selection)
                {
                case 0: return HClockFrequencyLocked();
                case 1: return SystemClockFrequencyLocked();
                case 2: return PllOutputFrequencyLocked(ClockSource.Pll2, PllOutput.R);
                case 3: return IsReadyLocked(ClockSource.Hse) ? hseFrequency : 0;
                case 4: return IsReadyLocked(ClockSource.Hsi) ? hsiFrequency : 0;
                case 5: return IsReadyLocked(ClockSource.Msik) ? MsiFrequencyLocked(false) : 0;
                default: return 0;
                }
            }
        }

        public ulong GetOCTOSPIClockFrequency()
        {
            lock(locker)
            {
                if((registers[(int)Registers.AHB2ENR2 / 4] & OCTOSPI1Enable) == 0)
                {
                    return 0;
                }
                var selection = (registers[(int)Registers.CCIPR2 / 4] >> 20) & 0x3U;
                switch(selection)
                {
                case 0: return SystemClockFrequencyLocked();
                case 1: return IsReadyLocked(ClockSource.Msik) ? MsiFrequencyLocked(false) : 0;
                case 2: return PllOutputFrequencyLocked(ClockSource.Pll1, PllOutput.Q);
                case 3: return PllOutputFrequencyLocked(ClockSource.Pll2, PllOutput.R);
                default: return 0;
                }
            }
        }

        public void Reset()
        {
            lock(locker)
            {
                // RCC_CSR reset flags survive a system reset. A watchdog
                // latches its cause before requesting the machine reset, so
                // retain those hardware-set bits across Renode's Reset().
                var retainedResetFlags = hasCompletedInitialReset
                    ? (registers[(int)Registers.CSR / 4]
                        | pendingWatchdogResetFlags) & RccResetFlagMask
                    : 0U;
                foreach(var timer in sourceTimers)
                {
                    timer.Reset();
                }
                clockSwitchTimer.Reset();
                Array.Clear(sourceTransitionScheduled, 0, sourceTransitionScheduled.Length);
                clockSwitchScheduled = false;
                Array.Clear(registers, 0, registers.Length);

                SetResetValue(Registers.CR, 0x00000035);
                SetResetValue(Registers.ICSCR1, 0x44000000);
                SetResetValue(Registers.ICSCR2, 0x00084210);
                SetResetValue(Registers.ICSCR3, 0x00100000);
                SetResetValue(Registers.CRRCR, 0x00000000);
                SetResetValue(Registers.CFGR1, 0x00000000);
                // RM0456 Rev 7 section 11.8.7 gives 0x00000000 for the
                // STM32U535/545/575/585 line. The family CMSIS-SVD carries
                // the 0x00006000 reset used by U59x/5Ax/5Fx/5Gx instead and
                // must not override the exact U575 reference-manual value.
                SetResetValue(Registers.CFGR2, 0x00000000);
                SetResetValue(Registers.CFGR3, 0x00000000);
                SetResetValue(Registers.PLL1DIVR, 0x01010280);
                SetResetValue(Registers.PLL2DIVR, 0x01010280);
                SetResetValue(Registers.PLL3DIVR, 0x01010280);
                SetResetValue(Registers.AHB1ENR, 0xD0200100);
                SetResetValue(Registers.AHB2ENR1, 0xC0000000);
                SetResetValue(Registers.AHB2ENR2, 0x80000000);
                SetResetValue(Registers.AHB3ENR, 0x80000000);
                SetResetValue(Registers.AHB1SMENR, UInt32.MaxValue);
                SetResetValue(Registers.AHB2SMENR1, UInt32.MaxValue);
                SetResetValue(Registers.AHB2SMENR2, UInt32.MaxValue);
                SetResetValue(Registers.AHB3SMENR, UInt32.MaxValue);
                SetResetValue(Registers.APB1SMENR1, UInt32.MaxValue);
                SetResetValue(Registers.APB1SMENR2, UInt32.MaxValue);
                SetResetValue(Registers.APB2SMENR, UInt32.MaxValue);
                SetResetValue(Registers.APB3SMENR, UInt32.MaxValue);
                SetResetValue(Registers.CSR, 0x0C004400
                    | retainedResetFlags);
                pendingWatchdogResetFlags = 0;

                unsupportedAccessCount = 0;
                unsupportedBehaviorCount = 0;
                backupDomainWriteProtectionViolationCount = 0;
                unsupportedResetBitWriteCount = 0;
                vendorHalReservedResetWriteCount = 0;
                invalidClockConfigurationCount = 0;
                powerLimitViolationCount = 0;
                IRQ.Unset();
                BackupDomainReset.Set(
                    (registers[(int)Registers.BDCR / 4]
                        & BackupDomainResetMask) != 0);
                HSIReady.Set(IsReadyLocked(ClockSource.Hsi));
                LSIReady.Set((registers[(int)Registers.BDCR / 4]
                    & LsiReady) != 0);
                UpdateResetOutputsLocked();
                UpdateClockGateOutputsLocked();
                SynchronizeTimerClockConsumersLocked();
                SynchronizeLPTIMClockConsumersLocked();
                SynchronizeBackupDomainClockConsumerLocked();
                SynchronizeAHBClockConsumersLocked();
                SynchronizeCpuPerformanceLocked();
                hasCompletedInitialReset = true;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!IsDefinedOffset(offset))
                {
                    unsupportedAccessCount++;
                    this.NoisyLog("Read from reserved RCC offset 0x{0:X}", offset);
                    return 0;
                }
                return registers[offset / 4];
            }
        }

        public ushort ReadWord(long offset)
        {
            lock(locker)
            {
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 2, out aligned, out shift))
                {
                    unsupportedAccessCount++;
                    return 0;
                }
                return (ushort)(registers[aligned / 4] >> shift);
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 1, out aligned, out shift))
                {
                    unsupportedAccessCount++;
                    return 0;
                }
                return (byte)(registers[aligned / 4] >> shift);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!IsDefinedOffset(offset))
                {
                    unsupportedAccessCount++;
                    this.NoisyLog("Write to reserved RCC offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }

                switch((Registers)offset)
                {
                case Registers.CR:
                    WriteClockControlLocked(value);
                    break;
                case Registers.CFGR1:
                    WriteClockConfiguration1Locked(value);
                    break;
                case Registers.PLL1CFGR:
                case Registers.PLL1DIVR:
                case Registers.PLL1FRACR:
                    WritePllConfigurationLocked(ClockSource.Pll1, (Registers)offset, value);
                    break;
                case Registers.PLL2CFGR:
                case Registers.PLL2DIVR:
                case Registers.PLL2FRACR:
                    WritePllConfigurationLocked(ClockSource.Pll2, (Registers)offset, value);
                    break;
                case Registers.PLL3CFGR:
                case Registers.PLL3DIVR:
                case Registers.PLL3FRACR:
                    WritePllConfigurationLocked(ClockSource.Pll3, (Registers)offset, value);
                    break;
                case Registers.CIFR:
                    unsupportedBehaviorCount++;
                    this.NoisyLog("Ignoring write to read-only RCC.CIFR: 0x{0:X8}", value);
                    break;
                case Registers.CICR:
                    registers[(int)Registers.CIFR / 4] &= ~value;
                    UpdateInterruptLocked();
                    break;
                case Registers.AHB1RSTR:
                case Registers.AHB2RSTR1:
                case Registers.AHB2RSTR2:
                case Registers.AHB3RSTR:
                case Registers.APB1RSTR1:
                case Registers.APB1RSTR2:
                case Registers.APB2RSTR:
                case Registers.APB3RSTR:
                    WriteResetRegisterLocked((Registers)offset, value);
                    break;
                case Registers.BDCR:
                    WriteBackupDomainControlLocked(value);
                    break;
                case Registers.CSR:
                    WriteControlStatusLocked(value);
                    break;
                case Registers.CIER:
                    registers[offset / 4] = value & ClockInterruptMask;
                    UpdateInterruptLocked();
                    break;
                case Registers.SECCFGR:
                case Registers.PRIVCFGR:
                    if(registers[offset / 4] != value)
                    {
                        unsupportedBehaviorCount++;
                        this.Log(LogLevel.Warning,
                            "RCC security/privilege configuration is stored but access attribution is not enforced");
                    }
                    registers[offset / 4] = value;
                    break;
                default:
                    WriteOrdinaryRegisterLocked((Registers)offset, value);
                    break;
                }
            }
        }

        public void WriteWord(long offset, ushort value)
        {
            WritePartial(offset, value, 2);
        }

        public void WriteByte(long offset, byte value)
        {
            WritePartial(offset, value, 1);
        }

        private void WritePartial(long offset, uint value, int width)
        {
            lock(locker)
            {
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, width, out aligned, out shift))
                {
                    unsupportedAccessCount++;
                    return;
                }
                var mask = (width == 1 ? 0xFFU : 0xFFFFU) << shift;
                var combined = (registers[aligned / 4] & ~mask) | ((value << shift) & mask);
                WriteDoubleWord(aligned, combined);
            }
        }

        private void WriteClockControlLocked(uint value)
        {
            var oldValue = registers[(int)Registers.CR / 4];
            var readyBits = oldValue & ClockControlReadyMask;
            var newValue = (value & ~ClockControlReadyMask) | readyBits;

            // Hardware does not permit disabling the active SYSCLK source. If
            // PLL1 is active, its selected input is part of that same live
            // clock path and cannot be disabled either (RM0456 RCC_CR clock
            // source constraints; ST's HAL also documents that HSE cannot be
            // changed while it feeds SYSCLK through the PLL). This matters for
            // a bootloader-to-application branch: the second image's generic
            // SystemInit writes CR=MSISON before its requested SWS transition
            // has completed. Silicon keeps the old PLL/HSE path alive during
            // that interval, so preserve both ON and RDY here as well.
            var activeSource = SystemClockSourceLocked();
            var activeEnableMask = EnableMask(activeSource);
            var rejectedDisable = false;
            if(activeEnableMask != 0 && (oldValue & activeEnableMask) != 0
                && (newValue & activeEnableMask) == 0)
            {
                newValue |= activeEnableMask;
                rejectedDisable = true;
            }

            var activeInput = IsPll(activeSource)
                ? PllInputSourceLocked(activeSource) : ClockSource.Count;
            var activeInputEnableMask = EnableMask(activeInput);
            if(activeInputEnableMask != 0 && (oldValue & activeInputEnableMask) != 0
                && (newValue & activeInputEnableMask) == 0)
            {
                newValue |= activeInputEnableMask;
                rejectedDisable = true;
            }

            if(rejectedDisable)
            {
                invalidClockConfigurationCount++;
                this.Log(LogLevel.Warning,
                    "Ignoring request to disable active SYSCLK path {0}{1}",
                    activeSource,
                    activeInput == ClockSource.Count ? string.Empty : " fed by " + activeInput);
            }

            registers[(int)Registers.CR / 4] = newValue;
            ReconcileControlSourceLocked(ClockSource.Msis, oldValue, newValue);
            ReconcileControlSourceLocked(ClockSource.Msik, oldValue, newValue);
            ReconcileControlSourceLocked(ClockSource.Hsi, oldValue, newValue);
            ReconcileControlSourceLocked(ClockSource.Hsi48, oldValue, newValue);
            ReconcileControlSourceLocked(ClockSource.Hse, oldValue, newValue);
            ReconcileControlSourceLocked(ClockSource.Pll1, oldValue, newValue);
            ReconcileControlSourceLocked(ClockSource.Pll2, oldValue, newValue);
            ReconcileControlSourceLocked(ClockSource.Pll3, oldValue, newValue);

            if(((oldValue ^ newValue) & (1U << 19)) != 0)
            {
                unsupportedBehaviorCount++;
                this.Log(LogLevel.Warning, "HSE clock security monitoring is not modeled");
            }
        }

        private void WriteClockConfiguration1Locked(uint value)
        {
            var old = registers[(int)Registers.CFGR1 / 4];
            var status = old & SystemClockStatusMask;
            var newValue = (value & ~SystemClockStatusMask) | status;
            registers[(int)Registers.CFGR1 / 4] = newValue;
            if(((old ^ newValue) & ~0x3U) != 0)
            {
                // MCO and wakeup clock fields remain programmer-visible, but
                // no downstream clock sink is attached to them here.
                unsupportedBehaviorCount++;
            }
            TryScheduleClockSwitchLocked();
        }

        private void WritePllConfigurationLocked(ClockSource pll, Registers register, uint value)
        {
            if(IsOnLocked(pll))
            {
                if(register == PllConfigurationRegister(pll))
                {
                    var old = registers[(int)register / 4];
                    const uint outputEnableMask = PllPEnable | PllQEnable | PllREnable;
                    // PLL1R is the SYSCLK-domain output. It remains enabled
                    // until SWS reports a different source; accepting a clear
                    // here would create a clockless core that silicon rejects.
                    if(pll == SystemClockSourceLocked()
                        && (old & PllREnable) != 0 && (value & PllREnable) == 0)
                    {
                        value |= PllREnable;
                    }
                    if(((old ^ value) & ~outputEnableMask) == 0)
                    {
                        // STM32 HAL enables P/Q/R outputs only after the PLL
                        // has locked; these output gates remain writable while
                        // the PLL core itself is running.
                        registers[(int)register / 4] = value;
                        TryScheduleClockSwitchLocked();
                        return;
                    }
                }
                invalidClockConfigurationCount++;
                this.Log(LogLevel.Warning, "Ignoring {0} write while {1} is enabled", register, pll);
                return;
            }
            registers[(int)register / 4] = value;
        }

        private void WriteResetRegisterLocked(Registers register, uint value)
        {
            var oldValue = registers[(int)register / 4];
            var validMask = ModeledResetMask(register);
            var acceptedMask = validMask;
            if(resetFabric != null)
            {
                validMask |= resetFabric.GetImplementedMask((long)register);
                // ST's U575 HAL bulk-reset macros write six bits that the
                // same stm32u575xx.h does not expose as individual reset
                // lines. Silicon ignores these package/variant-reserved bits.
                // Accept them only in a production topology with the exact
                // physical fabric, keep them read-as-zero and out of
                // propagation, and count the boundary separately instead of
                // fabricating targets.
                var vendorReserved = value
                    & VendorHalReservedResetWriteMask(register);
                vendorHalReservedResetWriteCount += CountBits(vendorReserved);
                acceptedMask = validMask
                    | VendorHalReservedResetWriteMask(register);
            }
            var newValue = value & validMask;
            registers[(int)register / 4] = newValue;
            var unsupported = value & ~acceptedMask;
            unsupportedResetBitWriteCount += CountBits(unsupported);
            UpdateResetOutputsLocked();
            if(resetFabric != null)
            {
                resetFabric.ApplyResetRegister((long)register, oldValue,
                    newValue);
            }
        }

        private void WriteBackupDomainControlLocked(uint value)
        {
            var old = registers[(int)Registers.BDCR / 4];
            if(pwr != null && !pwr.BackupDomainWriteEnabled)
            {
                backupDomainWriteProtectionViolationCount++;
                this.Log(LogLevel.Warning,
                    "Ignoring RCC.BDCR write while PWR.DBPR.DBP is clear");
                return;
            }
            var ready = old & (LseReady | LsiReady);
            var newValue = (value & ~(LseReady | LsiReady)) | ready;
            var oldSelection = old & RtcSelectionMask;
            var newSelection = newValue & RtcSelectionMask;
            if(oldSelection != 0 && newSelection != oldSelection
                && (old & BackupDomainResetMask) == 0
                && (newValue & BackupDomainResetMask) == 0
                && (old & LseClockSecurityFailure) == 0)
            {
                // RM0456 11.8.49: RTCSEL locks after the first non-zero
                // selection until BDRST or an LSE CSS failure.
                newValue = (newValue & ~RtcSelectionMask) | oldSelection;
                unsupportedBehaviorCount++;
            }
            registers[(int)Registers.BDCR / 4] = newValue;
            ReconcileBackupSourceLocked(ClockSource.Lse, old, newValue);
            ReconcileBackupSourceLocked(ClockSource.Lsi, old, newValue);
            // LSIPREDIV changes the selected LSI frequency without changing
            // LSIRDY, so it needs an explicit consumer update in addition to
            // ready-edge updates from ReconcileBackupSourceLocked().
            if(((old ^ newValue) & LsiPredivider) != 0)
            {
                SynchronizeLPTIMClockConsumersLocked();
            }
            BackupDomainReset.Set((newValue & BackupDomainResetMask) != 0);
            SynchronizeBackupDomainClockConsumerLocked();
            if((value & BackupDomainResetMask) != 0
                && backupDomainClockConsumer == null)
            {
                unsupportedBehaviorCount++;
                this.Log(LogLevel.Warning,
                    "Backup-domain reset is visible but no RTC/TAMP consumer is attached");
            }
        }

        private void WriteControlStatusLocked(uint value)
        {
            var old = registers[(int)Registers.CSR / 4];
            var resetFlags = old & 0xFE000000U;
            var next = value & ~0xFE800000U;
            if((value & (1U << 23)) == 0)
            {
                next |= resetFlags;
            }
            else
            {
                pendingWatchdogResetFlags = 0;
            }
            registers[(int)Registers.CSR / 4] = next;
            // With RCC_ICSCR1.MSIRGSEL clear, CSR supplies both MSI ranges.
            SynchronizeLPTIMClockConsumersLocked();
        }

        private void WriteOrdinaryRegisterLocked(Registers register, uint value)
        {
            var old = registers[(int)register / 4];
            registers[(int)register / 4] = value;

            // Range changes affect derived frequencies immediately, as on the
            // register-visible clock tree. PLL source/divider changes are
            // separately rejected while their PLL is enabled.
            if(register == Registers.ICSCR1 || register == Registers.CFGR2
                || register == Registers.CFGR3 || register == Registers.CCIPR1
                || register == Registers.CCIPR2 || register == Registers.CCIPR3
                || IsEnableOrSleepEnableRegister(register))
            {
                if(register == Registers.AHB1ENR
                    || register == Registers.AHB2ENR1
                    || register == Registers.AHB3ENR
                    || register == Registers.APB1ENR1
                    || register == Registers.APB1ENR2
                    || register == Registers.APB2ENR
                    || register == Registers.APB3ENR)
                {
                    UpdateClockGateOutputsLocked();
                }
                if(register == Registers.ICSCR1 || register == Registers.CFGR2)
                {
                    SynchronizeTimerClockConsumersLocked();
                    SynchronizeAHBClockConsumersLocked();
                    SynchronizeCpuPerformanceLocked();
                }
                else if(register == Registers.CCIPR2)
                {
                    SynchronizeAHBClockConsumersLocked();
                }
                if(register == Registers.ICSCR1
                    || register == Registers.CFGR2
                    || register == Registers.CFGR3
                    || register == Registers.CCIPR1
                    || register == Registers.CCIPR3)
                {
                    SynchronizeLPTIMClockConsumersLocked();
                }
                if(register == Registers.CFGR2
                    || register == Registers.CFGR3
                    || register == Registers.APB3ENR)
                {
                    SynchronizeBackupDomainClockConsumerLocked();
                }
                return;
            }

            if(old != value && (register == Registers.CRRCR || register == Registers.SRDAMR))
            {
                unsupportedBehaviorCount++;
            }
        }

        private void ReconcileControlSourceLocked(ClockSource source, uint oldValue, uint newValue)
        {
            var mask = EnableMask(source);
            var wasOn = (oldValue & mask) != 0;
            var isOn = (newValue & mask) != 0;
            if(wasOn == isOn)
            {
                return;
            }

            CancelSourceTimerLocked(source);
            if(!isOn)
            {
                SetReadyLocked(source, false);
                ReevaluatePllInputsLocked();
                TryScheduleClockSwitchLocked();
                return;
            }

            if(IsPll(source))
            {
                TryStartPllLockLocked(source, true);
            }
            else
            {
                ScheduleSourceTimerLocked(source);
            }
        }

        private void ReconcileBackupSourceLocked(ClockSource source, uint oldValue, uint newValue)
        {
            var wasOn = IsBackupSourceOnForRegisterLocked(source, oldValue);
            var isOn = IsBackupSourceOnForRegisterLocked(source, newValue);
            if(wasOn == isOn)
            {
                return;
            }
            CancelSourceTimerLocked(source);
            if(isOn)
            {
                ScheduleSourceTimerLocked(source);
            }
            else
            {
                SetReadyLocked(source, false);
            }
        }

        private void TryStartPllLockLocked(ClockSource pll, bool countInvalidInput)
        {
            if(!IsOnLocked(pll) || IsReadyLocked(pll) || sourceTransitionScheduled[(int)pll])
            {
                return;
            }
            var input = PllInputSourceLocked(pll);
            if(input == ClockSource.Count || !IsReadyLocked(input))
            {
                if(countInvalidInput)
                {
                    invalidClockConfigurationCount++;
                    this.Log(LogLevel.Warning, "{0} is enabled without a ready input clock", pll);
                }
                return;
            }
            ScheduleSourceTimerLocked(pll);
        }

        private void ReevaluatePllInputsLocked()
        {
            ReevaluatePllInputLocked(ClockSource.Pll1);
            ReevaluatePllInputLocked(ClockSource.Pll2);
            ReevaluatePllInputLocked(ClockSource.Pll3);
        }

        private void ReevaluatePllInputLocked(ClockSource pll)
        {
            if(!IsOnLocked(pll))
            {
                return;
            }
            var input = PllInputSourceLocked(pll);
            if(input == ClockSource.Count || !IsReadyLocked(input))
            {
                CancelSourceTimerLocked(pll);
                SetReadyLocked(pll, false);
                return;
            }
            TryStartPllLockLocked(pll, false);
        }

        private void ScheduleSourceTimerLocked(ClockSource source)
        {
            var delay = startupMicroseconds[(int)source];
            if(delay == 0)
            {
                CompleteSourceTransitionLocked(source);
                return;
            }
            var timer = sourceTimers[(int)source];
            timer.Enabled = false;
            timer.ClearInterrupt();
            timer.Limit = delay;
            timer.ResetValue();
            sourceTransitionScheduled[(int)source] = true;
            timer.Enabled = true;
        }

        private void CancelSourceTimerLocked(ClockSource source)
        {
            var timer = sourceTimers[(int)source];
            timer.Enabled = false;
            timer.ClearInterrupt();
            sourceTransitionScheduled[(int)source] = false;
        }

        private void CompleteSourceTransition(ClockSource source)
        {
            lock(locker)
            {
                CompleteSourceTransitionLocked(source);
            }
        }

        private void CompleteSourceTransitionLocked(ClockSource source)
        {
            sourceTransitionScheduled[(int)source] = false;
            if(!IsOnLocked(source))
            {
                return;
            }
            if(IsPll(source))
            {
                var input = PllInputSourceLocked(source);
                if(input == ClockSource.Count || !IsReadyLocked(input))
                {
                    return;
                }
            }
            SetReadyLocked(source, true);
            ReevaluatePllInputsLocked();
            TryScheduleClockSwitchLocked();
        }

        private void SetReadyLocked(ClockSource source, bool ready)
        {
            var register = RegisterForSource(source);
            var mask = ReadyMask(source);
            var old = registers[(int)register / 4];
            var next = ready ? old | mask : old & ~mask;
            if(old == next)
            {
                return;
            }
            registers[(int)register / 4] = next;
            if(source == ClockSource.Lsi)
            {
                LSIReady.Set(ready);
            }
            if(source == ClockSource.Hsi)
            {
                HSIReady.Set(ready);
            }
            if(ready)
            {
                registers[(int)Registers.CIFR / 4] |= InterruptFlagMask(source);
            }
            if(source == ClockSource.Hsi48 || source == ClockSource.Hsi)
            {
                SynchronizeAHBClockConsumersLocked();
            }
            if(source == ClockSource.Msik || source == ClockSource.Hsi
                || source == ClockSource.Lse || source == ClockSource.Lsi)
            {
                SynchronizeLPTIMClockConsumersLocked();
            }
            if(source == ClockSource.Lse || source == ClockSource.Lsi
                || source == ClockSource.Hse)
            {
                SynchronizeBackupDomainClockConsumerLocked();
            }
            UpdateInterruptLocked();
        }

        private void TryScheduleClockSwitchLocked()
        {
            var cfgr1 = registers[(int)Registers.CFGR1 / 4];
            var requested = (int)(cfgr1 & 0x3U);
            var current = (int)((cfgr1 >> 2) & 0x3U);
            if(requested == current)
            {
                CancelClockSwitchLocked();
                return;
            }
            var source = SourceForSystemSelection(requested);
            if(!IsSystemSourceAvailableLocked(source))
            {
                CancelClockSwitchLocked();
                return;
            }
            if(clockSwitchScheduled)
            {
                return;
            }
            if(clockSwitchMicroseconds == 0)
            {
                CompleteClockSwitchLocked();
                return;
            }
            clockSwitchTimer.Enabled = false;
            clockSwitchTimer.ClearInterrupt();
            clockSwitchTimer.Limit = clockSwitchMicroseconds;
            clockSwitchTimer.ResetValue();
            clockSwitchScheduled = true;
            clockSwitchTimer.Enabled = true;
        }

        private void CancelClockSwitchLocked()
        {
            clockSwitchTimer.Enabled = false;
            clockSwitchTimer.ClearInterrupt();
            clockSwitchScheduled = false;
        }

        private void CompleteClockSwitch()
        {
            lock(locker)
            {
                CompleteClockSwitchLocked();
            }
        }

        private void CompleteClockSwitchLocked()
        {
            clockSwitchScheduled = false;
            var cfgr1 = registers[(int)Registers.CFGR1 / 4];
            var requested = (int)(cfgr1 & 0x3U);
            var source = SourceForSystemSelection(requested);
            if(!IsSystemSourceAvailableLocked(source))
            {
                return;
            }
            var candidateFrequency = SourceFrequencyLocked(source, PllOutput.R);
            if(pwr != null && !pwr.CanSupportSystemClock(candidateFrequency))
            {
                powerLimitViolationCount++;
                this.Log(LogLevel.Warning,
                    "SYSCLK {0} Hz exceeds the currently ready PWR VOS/BOOST envelope",
                    candidateFrequency);
            }
            registers[(int)Registers.CFGR1 / 4] =
                (cfgr1 & ~SystemClockStatusMask) | ((uint)requested << 2);
            SynchronizeTimerClockConsumersLocked();
            SynchronizeLPTIMClockConsumersLocked();
            SynchronizeBackupDomainClockConsumerLocked();
            SynchronizeAHBClockConsumersLocked();
            SynchronizeCpuPerformanceLocked();
        }

        // Renode advances CPU virtual time from an instruction-rate setting,
        // not from STM32 clock edges. Keeping that nominal rate synchronized
        // with the live HCLK nevertheless prevents pre-PLL HAL timeout loops
        // from running at the final 160-MHz rate. This is clock-domain wiring,
        // not a one-instruction-per-cycle or pipeline-timing claim.
        private void SynchronizeCpuPerformanceLocked()
        {
            if(cpu == null)
            {
                return;
            }
            var hclk = HClockFrequencyLocked();
            // Renode's CPU and SysTick clocks reject zero. Reaching zero here
            // also means the RCC state machine accepted an impossible active
            // clock path; retain the last consumer rate and expose the event
            // instead of terminating the whole simulation process.
            if(hclk == 0)
            {
                invalidClockConfigurationCount++;
                this.Log(LogLevel.Error,
                    "Refusing to synchronize a zero-Hz HCLK while SWS selects {0}",
                    SystemClockSourceLocked());
                return;
            }
            var roundedMips = (hclk + 999999UL) / 1000000UL;
            if(roundedMips == 0)
            {
                roundedMips = 1;
            }
            if(roundedMips > UInt32.MaxValue)
            {
                roundedMips = UInt32.MaxValue;
            }
            cpu.PerformanceInMips = (uint)roundedMips;
            // Cortex-M updates can re-apply its configured SysTick clock, so
            // write the live HCLK to NVIC last.
            if(nvic != null)
            {
                nvic.Frequency = hclk;
            }
        }

        private bool IsSystemSourceAvailableLocked(ClockSource source)
        {
            if(!IsReadyLocked(source))
            {
                return false;
            }
            if(source == ClockSource.Pll1)
            {
                return (registers[(int)Registers.PLL1CFGR / 4] & PllREnable) != 0;
            }
            return true;
        }

        private bool IsOnLocked(ClockSource source)
        {
            if(source == ClockSource.Lsi)
            {
                return IsBackupSourceOnForRegisterLocked(source,
                    registers[(int)Registers.BDCR / 4]);
            }
            return (registers[(int)RegisterForSource(source) / 4] & EnableMask(source)) != 0;
        }

        private bool IsBackupSourceOnForRegisterLocked(ClockSource source,
            uint registerValue)
        {
            if(source == ClockSource.Lsi)
            {
                return (registerValue & BackupDomainResetMask) == 0
                    && ((registerValue & LsiEnable) != 0
                        || iwdgLsiForcedOn
                        || ((registerValue & (RtcEnable
                                | RtcSelectionMask))
                            == (RtcEnable | RtcLsiSelection)));
            }
            return (registerValue & EnableMask(source)) != 0;
        }

        private bool IsReadyLocked(ClockSource source)
        {
            return (registers[(int)RegisterForSource(source) / 4] & ReadyMask(source)) != 0;
        }

        private ClockSource PllInputSourceLocked(ClockSource pll)
        {
            var configuration = PllConfigurationRegister(pll);
            var selection = registers[(int)configuration / 4] & 0x3U;
            switch(selection)
            {
            case 1: return ClockSource.Msis;
            case 2: return ClockSource.Hsi;
            case 3: return ClockSource.Hse;
            default: return ClockSource.Count;
            }
        }

        private ClockSource SystemClockSourceLocked()
        {
            return SourceForSystemSelection(
                (int)((registers[(int)Registers.CFGR1 / 4] >> 2) & 0x3U));
        }

        private ulong SystemClockFrequencyLocked()
        {
            var source = SystemClockSourceLocked();
            return SourceFrequencyLocked(source, PllOutput.R);
        }

        private ulong HClockFrequencyLocked()
        {
            return DivideByAhbPrescaler(SystemClockFrequencyLocked(),
                (int)(registers[(int)Registers.CFGR2 / 4] & 0xFU));
        }

        private ulong TimerClockFrequencyLocked(int timerNumber)
        {
            bool apb2;
            switch(timerNumber)
            {
            case 1:
            case 8:
            case 15:
            case 16:
            case 17:
                apb2 = true;
                break;
            case 2:
            case 3:
            case 4:
            case 5:
            case 6:
            case 7:
                apb2 = false;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(timerNumber),
                    "STM32U575 has no modeled timer with this number");
            }

            var hclk = HClockFrequencyLocked();
            var encoding = (int)((registers[(int)Registers.CFGR2 / 4]
                >> (apb2 ? 8 : 4)) & 0x7U);
            var pclk = DivideByApbPrescaler(hclk, encoding);
            return encoding < 4 ? pclk : pclk * 2UL;
        }

        private ulong PClock1FrequencyLocked()
        {
            return DivideByApbPrescaler(HClockFrequencyLocked(),
                (int)((registers[(int)Registers.CFGR2 / 4] >> 4) & 0x7U));
        }

        private ulong PClock3FrequencyLocked()
        {
            return DivideByApbPrescaler(HClockFrequencyLocked(),
                (int)((registers[(int)Registers.CFGR3 / 4] >> 4) & 0x7U));
        }

        private STM32U5RtcClockSource RtcClockSourceLocked()
        {
            return (STM32U5RtcClockSource)((registers[(int)Registers.BDCR / 4]
                & RtcSelectionMask) >> RtcSelectionShift);
        }

        private ulong EffectiveRtcClockFrequencyLocked()
        {
            var bdcr = registers[(int)Registers.BDCR / 4];
            if((bdcr & RtcEnable) == 0
                || (bdcr & BackupDomainResetMask) != 0)
            {
                return 0;
            }
            switch(RtcClockSourceLocked())
            {
            case STM32U5RtcClockSource.Lse:
                return SourceFrequencyLocked(ClockSource.Lse, PllOutput.R);
            case STM32U5RtcClockSource.Lsi:
                return SourceFrequencyLocked(ClockSource.Lsi, PllOutput.R);
            case STM32U5RtcClockSource.HseDiv32:
                return SourceFrequencyLocked(ClockSource.Hse, PllOutput.R)
                    / 32UL;
            default:
                return 0;
            }
        }

        private bool RtcApbClockEnabledLocked()
        {
            return (registers[(int)Registers.APB3ENR / 4]
                    & RtcApbEnable) != 0
                && (registers[(int)Registers.CFGR3 / 4]
                    & Apb3Disable) == 0;
        }

        private ulong LPTIMApbClockFrequencyLocked(int lptimNumber)
        {
            switch(lptimNumber)
            {
            case 1:
            case 3:
            case 4:
                return PClock3FrequencyLocked();
            case 2:
                return PClock1FrequencyLocked();
            default:
                throw new ArgumentOutOfRangeException(nameof(lptimNumber),
                    "STM32U575 implements LPTIM1-4 only");
            }
        }

        private ulong LPTIMKernelClockFrequencyLocked(int lptimNumber)
        {
            uint selection;
            switch(lptimNumber)
            {
            case 1:
                selection = (registers[(int)Registers.CCIPR3 / 4]
                    >> Lptim1SelectionShift) & LptimSelectionMask;
                break;
            case 2:
                selection = (registers[(int)Registers.CCIPR1 / 4]
                    >> Lptim2SelectionShift) & LptimSelectionMask;
                if(selection == 0)
                {
                    return PClock1FrequencyLocked();
                }
                break;
            case 3:
            case 4:
                selection = (registers[(int)Registers.CCIPR3 / 4]
                    >> Lptim34SelectionShift) & LptimSelectionMask;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(lptimNumber),
                    "STM32U575 implements LPTIM1-4 only");
            }

            switch(selection)
            {
            case 0:
                // Only LPTIM1/3/4 reach this branch; LPTIM2 selection zero
                // is PCLK1 and returned above.
                return SourceFrequencyLocked(ClockSource.Msik,
                    PllOutput.R);
            case 1:
                if(!IsReadyLocked(ClockSource.Lsi))
                {
                    return 0;
                }
                return (registers[(int)Registers.BDCR / 4]
                    & LsiPredivider) != 0
                    ? lsiFrequency / 128UL : lsiFrequency;
            case 2:
                return SourceFrequencyLocked(ClockSource.Hsi,
                    PllOutput.R);
            case 3:
                return SourceFrequencyLocked(ClockSource.Lse,
                    PllOutput.R);
            default:
                return 0;
            }
        }

        private ulong RNGKernelClockFrequencyLocked()
        {
            // RM0456 RCC_CCIPR2.RNGSEL[1:0]: HSI48, HSI48/2,
            // HSI16, reserved. Oscillator readiness is observable and a
            // stopped selected source produces a real zero-Hz kernel clock.
            var selection = (registers[(int)Registers.CCIPR2 / 4] >> 12)
                & 0x3U;
            switch(selection)
            {
            case 0:
                return IsReadyLocked(ClockSource.Hsi48)
                    ? hsi48Frequency : 0;
            case 1:
                return IsReadyLocked(ClockSource.Hsi48)
                    ? hsi48Frequency / 2UL : 0;
            case 2:
                return IsReadyLocked(ClockSource.Hsi)
                    ? hsiFrequency : 0;
            default:
                return 0;
            }
        }

        private void SynchronizeAHBClockConsumersLocked()
        {
            var hclk = HClockFrequencyLocked();
            if(hclk == 0)
            {
                invalidClockConfigurationCount++;
                this.Log(LogLevel.Error,
                    "Refusing to synchronize AHB engines to a zero-Hz HCLK");
                return;
            }
            foreach(var consumer in hclkConsumers)
            {
                consumer.UpdateHClockFrequency(hclk);
            }
            if(rngClockConsumer != null)
            {
                rngClockConsumer.UpdateRNGClockFrequencies(hclk,
                    RNGKernelClockFrequencyLocked());
            }
        }

        private void SynchronizeTimerClockConsumersLocked()
        {
            foreach(var entry in timerClockConsumers)
            {
                var frequency = TimerClockFrequencyLocked(entry.Key);
                if(frequency == 0)
                {
                    invalidClockConfigurationCount++;
                    this.Log(LogLevel.Error,
                        "Refusing to synchronize TIM{0} to a zero-Hz kernel clock",
                        entry.Key);
                    continue;
                }
                entry.Value.UpdateTimerClockFrequency(frequency);
            }
            if(wwdgClockConsumer != null)
            {
                var frequency = PClock1FrequencyLocked();
                if(frequency == 0)
                {
                    invalidClockConfigurationCount++;
                    this.Log(LogLevel.Error,
                        "Refusing to synchronize WWDG to a zero-Hz PCLK1");
                }
                else
                {
                    wwdgClockConsumer.UpdateWindowWatchdogPclkFrequency(
                        frequency);
                }
            }
        }

        private void SynchronizeLPTIMClockConsumersLocked()
        {
            foreach(var entry in lptimClockConsumers)
            {
                entry.Value.UpdateLPTIMClockFrequencies(
                    LPTIMKernelClockFrequencyLocked(entry.Key),
                    LPTIMApbClockFrequencyLocked(entry.Key));
            }
        }

        private void SynchronizeBackupDomainClockConsumerLocked()
        {
            if(backupDomainClockConsumer == null)
            {
                return;
            }
            var bdcr = registers[(int)Registers.BDCR / 4];
            backupDomainClockConsumer.UpdateBackupDomainClockState(
                RtcClockSourceLocked(), EffectiveRtcClockFrequencyLocked(),
                PClock3FrequencyLocked(), (bdcr & RtcEnable) != 0,
                RtcApbClockEnabledLocked(),
                (bdcr & BackupDomainResetMask) != 0);
        }

        private ulong SourceFrequencyLocked(ClockSource source, PllOutput output)
        {
            if(!IsReadyLocked(source))
            {
                return 0;
            }
            switch(source)
            {
            case ClockSource.Msis: return MsiFrequencyLocked(true);
            case ClockSource.Msik: return MsiFrequencyLocked(false);
            case ClockSource.Hsi: return hsiFrequency;
            case ClockSource.Hsi48: return hsi48Frequency;
            case ClockSource.Hse: return hseFrequency;
            case ClockSource.Pll1:
            case ClockSource.Pll2:
            case ClockSource.Pll3:
                return PllOutputFrequencyLocked(source, output);
            case ClockSource.Lse: return lseFrequency;
            case ClockSource.Lsi: return lsiFrequency;
            default: return 0;
            }
        }

        private ulong MsiFrequencyLocked(bool systemMsi)
        {
            var icscr1 = registers[(int)Registers.ICSCR1 / 4];
            var useIcscrRange = (icscr1 & (1U << 23)) != 0;
            int range;
            if(useIcscrRange)
            {
                range = (int)((icscr1 >> (systemMsi ? 28 : 24)) & 0xFU);
            }
            else
            {
                var csr = registers[(int)Registers.CSR / 4];
                range = (int)((csr >> (systemMsi ? 12 : 8)) & 0xFU);
            }
            return MsiRangeFrequencies[range];
        }

        private ulong PllOutputFrequencyLocked(ClockSource pll, PllOutput output)
        {
            if(!IsReadyLocked(pll))
            {
                return 0;
            }
            var configurationRegister = PllConfigurationRegister(pll);
            var configuration = registers[(int)configurationRegister / 4];
            var enableMask = output == PllOutput.P ? PllPEnable
                : output == PllOutput.Q ? PllQEnable : PllREnable;
            if((configuration & enableMask) == 0)
            {
                return 0;
            }

            var inputSource = PllInputSourceLocked(pll);
            var input = SourceFrequencyLocked(inputSource, PllOutput.R);
            if(input == 0)
            {
                return 0;
            }
            var m = ((configuration >> 8) & 0xFU) + 1U;
            var dividerRegister = registers[(int)PllDividerRegister(pll) / 4];
            var n = (dividerRegister & 0x1FFU) + 1U;
            var divisorShift = output == PllOutput.P ? 9 : output == PllOutput.Q ? 16 : 24;
            var divisor = ((dividerRegister >> divisorShift) & 0x7FU) + 1U;
            var fractional = 0U;
            if((configuration & (1U << 4)) != 0)
            {
                fractional = (registers[(int)PllFractionalRegister(pll) / 4] >> 3) & 0x1FFFU;
            }

            // Keep the 1/8192 fractional contribution in integer arithmetic.
            var scaledMultiplier = (ulong)n * 8192UL + fractional;
            return ((input / m) * scaledMultiplier) / (8192UL * divisor);
        }

        private void UpdateInterruptLocked()
        {
            var enabled = registers[(int)Registers.CIER / 4];
            var flags = registers[(int)Registers.CIFR / 4];
            IRQ.Set((enabled & flags & ClockInterruptMask) != 0);
        }

        private void UpdateResetOutputsLocked()
        {
            var ahb1 = registers[(int)Registers.AHB1RSTR / 4];
            var ahb2_1 = registers[(int)Registers.AHB2RSTR1 / 4];
            var ahb2_2 = registers[(int)Registers.AHB2RSTR2 / 4];
            var apb1_1 = registers[(int)Registers.APB1RSTR1 / 4];
            GPDMA1Reset.Set((ahb1 & (1U << 0)) != 0);
            CRCReset.Set((ahb1 & (1U << 12)) != 0);
            GPIOAReset.Set((ahb2_1 & (1U << 0)) != 0);
            GPIOBReset.Set((ahb2_1 & (1U << 1)) != 0);
            GPIOCReset.Set((ahb2_1 & (1U << 2)) != 0);
            GPIODReset.Set((ahb2_1 & (1U << 3)) != 0);
            GPIOEReset.Set((ahb2_1 & (1U << 4)) != 0);
            GPIOFReset.Set((ahb2_1 & (1U << 5)) != 0);
            GPIOGReset.Set((ahb2_1 & (1U << 6)) != 0);
            GPIOHReset.Set((ahb2_1 & (1U << 7)) != 0);
            GPIOIReset.Set((ahb2_1 & (1U << 8)) != 0);
            ADC12Reset.Set((ahb2_1 & (1U << 10)) != 0);
            OCTOSPIMReset.Set((ahb2_1 & (1U << 21)) != 0);
            OCTOSPI1Reset.Set((ahb2_2 & (1U << 4)) != 0);
            USART3Reset.Set((apb1_1 & (1U << 18)) != 0);
            SPI2Reset.Set((apb1_1 & (1U << 14)) != 0);
            TIM2Reset.Set((apb1_1 & (1U << 0)) != 0);
            TIM3Reset.Set((apb1_1 & (1U << 1)) != 0);
            TIM4Reset.Set((apb1_1 & (1U << 2)) != 0);
            TIM5Reset.Set((apb1_1 & (1U << 3)) != 0);
            TIM6Reset.Set((apb1_1 & (1U << 4)) != 0);
            TIM7Reset.Set((apb1_1 & (1U << 5)) != 0);

            var apb2 = registers[(int)Registers.APB2RSTR / 4];
            SPI1Reset.Set((apb2 & (1U << 12)) != 0);
            TIM1Reset.Set((apb2 & (1U << 11)) != 0);
            TIM8Reset.Set((apb2 & (1U << 13)) != 0);
            TIM15Reset.Set((apb2 & (1U << 16)) != 0);
            TIM16Reset.Set((apb2 & (1U << 17)) != 0);
            TIM17Reset.Set((apb2 & (1U << 18)) != 0);

            var apb3 = registers[(int)Registers.APB3RSTR / 4];
            SPI3Reset.Set((apb3 & (1U << 5)) != 0);
        }

        private void UpdateClockGateOutputsLocked()
        {
            var ahb1 = registers[(int)Registers.AHB1ENR / 4];
            CORDICClockEnable.Set((ahb1 & (1U << 1)) != 0);
            CRCClockEnable.Set((ahb1 & (1U << 12)) != 0);
            RAMCFGClockEnable.Set((ahb1 & (1U << 17)) != 0);
            DCACHEClockEnable.Set((ahb1 & (1U << 30)) != 0);

            var ahb3 = registers[(int)Registers.AHB3ENR / 4];
            LPDMA1ClockEnable.Set((ahb3 & (1U << 9)) != 0);

            var ahb2_1 = registers[(int)Registers.AHB2ENR1 / 4];
            HASHClockEnable.Set((ahb2_1 & (1U << 17)) != 0);
            RNGClockEnable.Set((ahb2_1 & (1U << 18)) != 0);

            var apb1 = registers[(int)Registers.APB1ENR1 / 4];
            WWDGClockEnable.Set((apb1 & WwdgEnable) != 0);
            SPI2ClockEnable.Set((apb1 & (1U << 14)) != 0);
            I2C1ClockEnable.Set((apb1 & (1U << 21)) != 0);
            I2C2ClockEnable.Set((apb1 & (1U << 22)) != 0);
            TIM2ClockEnable.Set((apb1 & (1U << 0)) != 0);
            TIM3ClockEnable.Set((apb1 & (1U << 1)) != 0);
            TIM4ClockEnable.Set((apb1 & (1U << 2)) != 0);
            TIM5ClockEnable.Set((apb1 & (1U << 3)) != 0);
            TIM6ClockEnable.Set((apb1 & (1U << 4)) != 0);
            TIM7ClockEnable.Set((apb1 & (1U << 5)) != 0);

            var apb1_2 = registers[(int)Registers.APB1ENR2 / 4];
            I2C4ClockEnable.Set((apb1_2 & (1U << 1)) != 0);
            LPTIM2ClockEnable.Set((apb1_2 & (1U << 5)) != 0);

            var apb2 = registers[(int)Registers.APB2ENR / 4];
            SPI1ClockEnable.Set((apb2 & (1U << 12)) != 0);
            TIM1ClockEnable.Set((apb2 & (1U << 11)) != 0);
            TIM8ClockEnable.Set((apb2 & (1U << 13)) != 0);
            TIM15ClockEnable.Set((apb2 & (1U << 16)) != 0);
            TIM16ClockEnable.Set((apb2 & (1U << 17)) != 0);
            TIM17ClockEnable.Set((apb2 & (1U << 18)) != 0);

            var apb3 = registers[(int)Registers.APB3ENR / 4];
            SYSCFGClockEnable.Set((apb3 & (1U << 1)) != 0);
            SPI3ClockEnable.Set((apb3 & (1U << 5)) != 0);
            I2C3ClockEnable.Set((apb3 & (1U << 7)) != 0);
            LPTIM1ClockEnable.Set((apb3 & (1U << 11)) != 0);
            LPTIM3ClockEnable.Set((apb3 & (1U << 12)) != 0);
            LPTIM4ClockEnable.Set((apb3 & (1U << 13)) != 0);
        }

        private LimitTimer CreateTimer(IMachine machine, string name, Action callback)
        {
            var timer = new LimitTimer(
                machine.ClockSource,
                frequency: 1000000,
                owner: this,
                localName: name,
                limit: UInt64.MaxValue,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: false);
            timer.LimitReached += callback;
            return timer;
        }

        private void SetResetValue(Registers register, uint value)
        {
            registers[(int)register / 4] = value;
        }

        private static bool TryDecodePartialAccess(long offset, int width, out long aligned, out int shift)
        {
            aligned = offset & ~3L;
            shift = (int)((offset & 3L) * 8L);
            return offset >= 0 && (offset & 3L) + width <= 4 && IsDefinedOffset(aligned);
        }

        private static bool IsDefinedOffset(long offset)
        {
            switch((Registers)offset)
            {
            case Registers.CR:
            case Registers.ICSCR1:
            case Registers.ICSCR2:
            case Registers.ICSCR3:
            case Registers.CRRCR:
            case Registers.CFGR1:
            case Registers.CFGR2:
            case Registers.CFGR3:
            case Registers.PLL1CFGR:
            case Registers.PLL2CFGR:
            case Registers.PLL3CFGR:
            case Registers.PLL1DIVR:
            case Registers.PLL1FRACR:
            case Registers.PLL2DIVR:
            case Registers.PLL2FRACR:
            case Registers.PLL3DIVR:
            case Registers.PLL3FRACR:
            case Registers.CIER:
            case Registers.CIFR:
            case Registers.CICR:
            case Registers.AHB1RSTR:
            case Registers.AHB2RSTR1:
            case Registers.AHB2RSTR2:
            case Registers.AHB3RSTR:
            case Registers.APB1RSTR1:
            case Registers.APB1RSTR2:
            case Registers.APB2RSTR:
            case Registers.APB3RSTR:
            case Registers.AHB1ENR:
            case Registers.AHB2ENR1:
            case Registers.AHB2ENR2:
            case Registers.AHB3ENR:
            case Registers.APB1ENR1:
            case Registers.APB1ENR2:
            case Registers.APB2ENR:
            case Registers.APB3ENR:
            case Registers.AHB1SMENR:
            case Registers.AHB2SMENR1:
            case Registers.AHB2SMENR2:
            case Registers.AHB3SMENR:
            case Registers.APB1SMENR1:
            case Registers.APB1SMENR2:
            case Registers.APB2SMENR:
            case Registers.APB3SMENR:
            case Registers.SRDAMR:
            case Registers.CCIPR1:
            case Registers.CCIPR2:
            case Registers.CCIPR3:
            case Registers.BDCR:
            case Registers.CSR:
            case Registers.SECCFGR:
            case Registers.PRIVCFGR:
                return true;
            default:
                return false;
            }
        }

        private static bool IsEnableOrSleepEnableRegister(Registers register)
        {
            return register >= Registers.AHB1ENR && register <= Registers.APB3ENR
                || register >= Registers.AHB1SMENR && register <= Registers.APB3SMENR;
        }

        private static bool IsPll(ClockSource source)
        {
            return source == ClockSource.Pll1 || source == ClockSource.Pll2
                || source == ClockSource.Pll3;
        }

        private static Registers RegisterForSource(ClockSource source)
        {
            return source == ClockSource.Lse || source == ClockSource.Lsi
                ? Registers.BDCR : Registers.CR;
        }

        private static uint EnableMask(ClockSource source)
        {
            switch(source)
            {
            case ClockSource.Msis: return 1U << 0;
            case ClockSource.Msik: return 1U << 4;
            case ClockSource.Hsi: return 1U << 8;
            case ClockSource.Hsi48: return 1U << 12;
            case ClockSource.Hse: return 1U << 16;
            case ClockSource.Pll1: return 1U << 24;
            case ClockSource.Pll2: return 1U << 26;
            case ClockSource.Pll3: return 1U << 28;
            case ClockSource.Lse: return LseEnable;
            case ClockSource.Lsi: return LsiEnable;
            default: return 0;
            }
        }

        private static uint ReadyMask(ClockSource source)
        {
            switch(source)
            {
            case ClockSource.Msis: return 1U << 2;
            case ClockSource.Msik: return 1U << 5;
            case ClockSource.Hsi: return 1U << 10;
            case ClockSource.Hsi48: return 1U << 13;
            case ClockSource.Hse: return 1U << 17;
            case ClockSource.Pll1: return 1U << 25;
            case ClockSource.Pll2: return 1U << 27;
            case ClockSource.Pll3: return 1U << 29;
            case ClockSource.Lse: return LseReady;
            case ClockSource.Lsi: return LsiReady;
            default: return 0;
            }
        }

        private static uint InterruptFlagMask(ClockSource source)
        {
            switch(source)
            {
            case ClockSource.Lsi: return 1U << 0;
            case ClockSource.Lse: return 1U << 1;
            case ClockSource.Msis: return 1U << 2;
            case ClockSource.Hsi: return 1U << 3;
            case ClockSource.Hse: return 1U << 4;
            case ClockSource.Hsi48: return 1U << 5;
            case ClockSource.Pll1: return 1U << 6;
            case ClockSource.Pll2: return 1U << 7;
            case ClockSource.Pll3: return 1U << 8;
            case ClockSource.Msik: return 1U << 11;
            default: return 0;
            }
        }

        private static Registers PllConfigurationRegister(ClockSource pll)
        {
            return pll == ClockSource.Pll1 ? Registers.PLL1CFGR
                : pll == ClockSource.Pll2 ? Registers.PLL2CFGR : Registers.PLL3CFGR;
        }

        private static Registers PllDividerRegister(ClockSource pll)
        {
            return pll == ClockSource.Pll1 ? Registers.PLL1DIVR
                : pll == ClockSource.Pll2 ? Registers.PLL2DIVR : Registers.PLL3DIVR;
        }

        private static Registers PllFractionalRegister(ClockSource pll)
        {
            return pll == ClockSource.Pll1 ? Registers.PLL1FRACR
                : pll == ClockSource.Pll2 ? Registers.PLL2FRACR : Registers.PLL3FRACR;
        }

        private static ClockSource SourceForSystemSelection(int selection)
        {
            switch(selection & 0x3)
            {
            case 0: return ClockSource.Msis;
            case 1: return ClockSource.Hsi;
            case 2: return ClockSource.Hse;
            default: return ClockSource.Pll1;
            }
        }

        private static uint ModeledResetMask(Registers register)
        {
            switch(register)
            {
            case Registers.AHB1RSTR: return (1U << 0) | (1U << 12);
            case Registers.AHB2RSTR1: return 0x000005FFU | (1U << 21);
            case Registers.AHB2RSTR2: return 1U << 4;
            case Registers.APB1RSTR1:
                return 0x3FU | (1U << 14) | (1U << 18);
            case Registers.APB2RSTR:
                return (1U << 11) | (1U << 12) | (1U << 13)
                    | (7U << 16);
            case Registers.APB3RSTR: return 1U << 5;
            default: return 0;
            }
        }

        private static uint VendorHalReservedResetWriteMask(Registers register)
        {
            switch(register)
            {
            // __HAL_RCC_AHB2_FORCE_RESET() writes 0x19BF55FF, while the
            // individually defined U575 physical reset lines total 0x182655FF.
            case Registers.AHB2RSTR1: return 0x01990000U;
            // __HAL_RCC_APB1_FORCE_RESET() writes bit 25 although U575 has no
            // individually defined reset line there.
            case Registers.APB1RSTR1: return 1U << 25;
            default: return 0;
            }
        }

        private static ulong CountBits(uint value)
        {
            ulong count = 0;
            while(value != 0)
            {
                value &= value - 1;
                count++;
            }
            return count;
        }

        private static ulong DivideByAhbPrescaler(ulong frequency, int encoding)
        {
            if(encoding < 8) return frequency;
            var shift = encoding == 8 ? 1 : encoding == 9 ? 2 : encoding == 10 ? 3
                : encoding == 11 ? 4 : encoding == 12 ? 6 : encoding == 13 ? 7
                : encoding == 14 ? 8 : 9;
            return frequency >> shift;
        }

        private static ulong DivideByApbPrescaler(ulong frequency, int encoding)
        {
            if(encoding < 4) return frequency;
            return frequency >> (encoding - 3);
        }

        private readonly STM32U5_PWRStateMachine pwr;
        private readonly CortexM cpu;
        private readonly NVIC nvic;
        private readonly STM32U5_ResetFabric resetFabric;
        private readonly ulong hseFrequency;
        private readonly ulong hsiFrequency;
        private readonly ulong hsi48Frequency;
        private readonly ulong lseFrequency;
        private readonly ulong lsiFrequency;
        private readonly ulong[] startupMicroseconds;
        private readonly ulong clockSwitchMicroseconds;
        private readonly LimitTimer[] sourceTimers;
        private readonly bool[] sourceTransitionScheduled;
        private readonly LimitTimer clockSwitchTimer;
        private readonly uint[] registers = new uint[RegisterWindowSize / 4];
        private readonly Dictionary<int, ISTM32U5TimerClockConsumer>
            timerClockConsumers =
                new Dictionary<int, ISTM32U5TimerClockConsumer>();
        private readonly Dictionary<int, ISTM32U5LPTIMClockConsumer>
            lptimClockConsumers =
                new Dictionary<int, ISTM32U5LPTIMClockConsumer>();
        private readonly List<ISTM32U5HClockConsumer> hclkConsumers =
            new List<ISTM32U5HClockConsumer>();
        private readonly object locker = new object();

        private ISTM32U5WwdgClockConsumer wwdgClockConsumer;
        private ISTM32U5RNGClockConsumer rngClockConsumer;
        private ISTM32U5BackupDomainClockConsumer backupDomainClockConsumer;
        private bool clockSwitchScheduled;
        private bool iwdgLsiForcedOn;
        private bool hasCompletedInitialReset;
        private uint pendingWatchdogResetFlags;
        private uint lastWatchdogResetCause;
        private ulong unsupportedAccessCount;
        private ulong unsupportedBehaviorCount;
        private ulong unsupportedResetBitWriteCount;
        private ulong vendorHalReservedResetWriteCount;
        private ulong invalidClockConfigurationCount;
        private ulong powerLimitViolationCount;
        private ulong watchdogResetCauseLatchCount;
        private ulong backupDomainWriteProtectionViolationCount;

        private const long RegisterWindowSize = 0x400;
        private const uint ClockControlReadyMask = 0x2A022424U;
        private const uint SystemClockStatusMask = 0xCU;
        private const uint ClockInterruptMask = 0x000009FFU;
        private const uint PllPEnable = 1U << 16;
        private const uint PllQEnable = 1U << 17;
        private const uint PllREnable = 1U << 18;
        private const uint LseEnable = 1U << 0;
        private const uint LseReady = 1U << 1;
        private const uint LsiEnable = 1U << 26;
        private const uint LsiReady = 1U << 27;
        private const uint LsiPredivider = 1U << 28;
        private const uint BackupDomainResetMask = 1U << 16;
        private const int RtcSelectionShift = 8;
        private const uint RtcSelectionMask = 3U << RtcSelectionShift;
        private const uint RtcLsiSelection = 2U << RtcSelectionShift;
        private const uint RtcEnable = 1U << 15;
        private const uint RtcApbEnable = 1U << 21;
        private const uint Apb3Disable = 1U << 17;
        private const uint LseClockSecurityFailure = 1U << 6;
        private const uint WwdgEnable = 1U << 11;
        private const uint RccIwdgResetFlag = 1U << 29;
        private const uint RccWwdgResetFlag = 1U << 30;
        private const uint RccResetFlagMask = 0xFE000000U;
        private const uint ADC12Enable = 1U << 10;
        private const uint OCTOSPI1Enable = 1U << 4;
        private const int Lptim34SelectionShift = 8;
        private const int Lptim1SelectionShift = 10;
        private const int Lptim2SelectionShift = 18;
        private const uint LptimSelectionMask = 0x3U;

        private static readonly ulong[] MsiRangeFrequencies = new ulong[16]
        {
            48000000, 24000000, 16000000, 12000000,
            4000000, 2000000, 1330000, 1000000,
            3072000, 1536000, 1024000, 768000,
            400000, 200000, 133000, 100000,
        };

        private enum ClockSource
        {
            Msis,
            Msik,
            Hsi,
            Hsi48,
            Hse,
            Pll1,
            Pll2,
            Pll3,
            Lse,
            Lsi,
            Count,
        }

        private enum PllOutput
        {
            P,
            Q,
            R,
        }

        private enum Registers : long
        {
            CR = 0x00,
            ICSCR1 = 0x08,
            ICSCR2 = 0x0C,
            ICSCR3 = 0x10,
            CRRCR = 0x14,
            CFGR1 = 0x1C,
            CFGR2 = 0x20,
            CFGR3 = 0x24,
            PLL1CFGR = 0x28,
            PLL2CFGR = 0x2C,
            PLL3CFGR = 0x30,
            PLL1DIVR = 0x34,
            PLL1FRACR = 0x38,
            PLL2DIVR = 0x3C,
            PLL2FRACR = 0x40,
            PLL3DIVR = 0x44,
            PLL3FRACR = 0x48,
            CIER = 0x50,
            CIFR = 0x54,
            CICR = 0x58,
            AHB1RSTR = 0x60,
            AHB2RSTR1 = 0x64,
            AHB2RSTR2 = 0x68,
            AHB3RSTR = 0x6C,
            APB1RSTR1 = 0x74,
            APB1RSTR2 = 0x78,
            APB2RSTR = 0x7C,
            APB3RSTR = 0x80,
            AHB1ENR = 0x88,
            AHB2ENR1 = 0x8C,
            AHB2ENR2 = 0x90,
            AHB3ENR = 0x94,
            APB1ENR1 = 0x9C,
            APB1ENR2 = 0xA0,
            APB2ENR = 0xA4,
            APB3ENR = 0xA8,
            AHB1SMENR = 0xB0,
            AHB2SMENR1 = 0xB4,
            AHB2SMENR2 = 0xB8,
            AHB3SMENR = 0xBC,
            APB1SMENR1 = 0xC4,
            APB1SMENR2 = 0xC8,
            APB2SMENR = 0xCC,
            APB3SMENR = 0xD0,
            SRDAMR = 0xD8,
            CCIPR1 = 0xE0,
            CCIPR2 = 0xE4,
            CCIPR3 = 0xE8,
            BDCR = 0xF0,
            CSR = 0xF4,
            SECCFGR = 0x110,
            PRIVCFGR = 0x114,
        }
    }

    public class STM32U5_PWRStateMachine : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_PWRStateMachine(
            IMachine machine,
            ulong boostStartupMicroseconds = 10,
            ulong vosRequestReadyMicroseconds = 20,
            ulong activeVosReadyMicroseconds = 25,
            ulong regulatorSwitchMicroseconds = 25)
        {
            if(activeVosReadyMicroseconds < vosRequestReadyMicroseconds)
            {
                throw new ConstructionException(
                    "PWR active-VOS delay must not precede VOS request-ready delay");
            }
            this.boostStartupMicroseconds = boostStartupMicroseconds;
            this.vosRequestReadyMicroseconds = vosRequestReadyMicroseconds;
            this.activeVosReadyMicroseconds = activeVosReadyMicroseconds;
            this.regulatorSwitchMicroseconds = regulatorSwitchMicroseconds;
            boostTimer = CreateTimer(machine, "epodBoost", CompleteBoost);
            vosRequestTimer = CreateTimer(machine, "vosRequest", CompleteVosRequest);
            activeVosTimer = CreateTimer(machine, "activeVos", CompleteActiveVos);
            regulatorTimer = CreateTimer(machine, "regulatorSwitch", CompleteRegulatorSwitch);
            BackupDomainWriteEnable = new GPIO();
            Reset();
        }

        public long Size => RegisterWindowSize;

        public GPIO BackupDomainWriteEnable { get; private set; }

        public bool BackupDomainWriteEnabled
        {
            get { lock(locker) { return (registers[(int)Registers.DBPR / 4]
                & BackupDomainWriteEnableMask) != 0; } }
        }

        public bool AnalogSupplyValid
        {
            get { lock(locker) { return (registers[(int)Registers.SVMCR / 4] & AnalogSupplyValidMask) != 0; } }
        }

        public ulong UnsupportedAccessCount
        {
            get { lock(locker) { return unsupportedAccessCount; } }
        }

        public ulong UnsupportedBehaviorCount
        {
            get { lock(locker) { return unsupportedBehaviorCount; } }
        }

        public ulong GetUnsupportedAccessCount()
        {
            return UnsupportedAccessCount;
        }

        public ulong GetUnsupportedBehaviorCount()
        {
            return UnsupportedBehaviorCount;
        }

        public ulong GetMaximumSupportedSystemClockFrequency()
        {
            lock(locker)
            {
                return MaximumSupportedSystemClockLocked();
            }
        }

        public bool CanSupportSystemClock(ulong frequency)
        {
            lock(locker)
            {
                if((registers[(int)Registers.SVMSR / 4] & ActiveVosReady) == 0)
                {
                    return false;
                }
                if(frequency > 50000000
                    && (registers[(int)Registers.VOSR / 4] & (BoostEnable | BoostReady))
                        != (BoostEnable | BoostReady))
                {
                    return false;
                }
                return frequency <= MaximumSupportedSystemClockLocked();
            }
        }

        public void Reset()
        {
            lock(locker)
            {
                boostTimer.Reset();
                vosRequestTimer.Reset();
                activeVosTimer.Reset();
                regulatorTimer.Reset();
                Array.Clear(registers, 0, registers.Length);
                registers[(int)Registers.VOSR / 4] = VosReady;
                registers[(int)Registers.SVMSR / 4] = ActiveVosReady;
                pendingVos = 0;
                pendingRegulatorSelection = false;
                unsupportedAccessCount = 0;
                unsupportedBehaviorCount = 0;
                BackupDomainWriteEnable.Unset();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!IsDefinedOffset(offset))
                {
                    unsupportedAccessCount++;
                    this.NoisyLog("Read from reserved PWR offset 0x{0:X}", offset);
                    return 0;
                }
                return registers[offset / 4];
            }
        }

        public ushort ReadWord(long offset)
        {
            lock(locker)
            {
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 2, out aligned, out shift))
                {
                    unsupportedAccessCount++;
                    return 0;
                }
                return (ushort)(registers[aligned / 4] >> shift);
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 1, out aligned, out shift))
                {
                    unsupportedAccessCount++;
                    return 0;
                }
                return (byte)(registers[aligned / 4] >> shift);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!IsDefinedOffset(offset))
                {
                    unsupportedAccessCount++;
                    this.NoisyLog("Write to reserved PWR offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }
                switch((Registers)offset)
                {
                case Registers.CR3:
                    WriteControl3Locked(value);
                    break;
                case Registers.VOSR:
                    WriteVoltageScalingLocked(value);
                    break;
                case Registers.SVMCR:
                    registers[offset / 4] = value;
                    break;
                case Registers.DBPR:
                    registers[offset / 4] = value
                        & BackupDomainWriteEnableMask;
                    BackupDomainWriteEnable.Set(
                        (registers[offset / 4]
                            & BackupDomainWriteEnableMask) != 0);
                    break;
                case Registers.SR:
                case Registers.SVMSR:
                case Registers.BDSR:
                case Registers.WUSR:
                    unsupportedBehaviorCount++;
                    this.NoisyLog("Ignoring write to read-only PWR status offset 0x{0:X}", offset);
                    break;
                case Registers.WUSCR:
                    registers[(int)Registers.WUSR / 4] &= ~value;
                    break;
                case Registers.SECCFGR:
                case Registers.PRIVCFGR:
                    if(registers[offset / 4] != value)
                    {
                        unsupportedBehaviorCount++;
                        this.Log(LogLevel.Warning,
                            "PWR security/privilege configuration is stored but access attribution is not enforced");
                    }
                    registers[offset / 4] = value;
                    break;
                default:
                    if(registers[offset / 4] != value && HasUnmodeledSideEffects((Registers)offset))
                    {
                        unsupportedBehaviorCount++;
                    }
                    registers[offset / 4] = value;
                    break;
                }
            }
        }

        public void WriteWord(long offset, ushort value)
        {
            WritePartial(offset, value, 2);
        }

        public void WriteByte(long offset, byte value)
        {
            WritePartial(offset, value, 1);
        }

        private void WritePartial(long offset, uint value, int width)
        {
            lock(locker)
            {
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, width, out aligned, out shift))
                {
                    unsupportedAccessCount++;
                    return;
                }
                var mask = (width == 1 ? 0xFFU : 0xFFFFU) << shift;
                var combined = (registers[aligned / 4] & ~mask) | ((value << shift) & mask);
                WriteDoubleWord(aligned, combined);
            }
        }

        private void WriteControl3Locked(uint value)
        {
            var old = registers[(int)Registers.CR3 / 4];
            registers[(int)Registers.CR3 / 4] = value;
            var oldSelection = (old & RegulatorSelect) != 0;
            var newSelection = (value & RegulatorSelect) != 0;
            if(oldSelection == newSelection)
            {
                return;
            }
            pendingRegulatorSelection = newSelection;
            ScheduleTimerLocked(regulatorTimer, regulatorSwitchMicroseconds,
                CompleteRegulatorSwitchLocked);
        }

        private void WriteVoltageScalingLocked(uint value)
        {
            var old = registers[(int)Registers.VOSR / 4];
            var statuses = old & (VosReady | BoostReady);
            var next = (value & ~(VosReady | BoostReady)) | statuses;
            registers[(int)Registers.VOSR / 4] = next;

            var oldVos = old & VosSelection;
            var newVos = next & VosSelection;
            if(oldVos != newVos)
            {
                pendingVos = newVos;
                registers[(int)Registers.VOSR / 4] &= ~VosReady;
                registers[(int)Registers.SVMSR / 4] &= ~ActiveVosReady;
                ScheduleTimerLocked(vosRequestTimer, vosRequestReadyMicroseconds,
                    CompleteVosRequestLocked);
                ScheduleTimerLocked(activeVosTimer, activeVosReadyMicroseconds,
                    CompleteActiveVosLocked);
            }

            var oldBoost = (old & BoostEnable) != 0;
            var newBoost = (next & BoostEnable) != 0;
            if(oldBoost != newBoost)
            {
                boostTimer.Enabled = false;
                boostTimer.ClearInterrupt();
                registers[(int)Registers.VOSR / 4] &= ~BoostReady;
                if(newBoost)
                {
                    ScheduleTimerLocked(boostTimer, boostStartupMicroseconds,
                        CompleteBoostLocked);
                }
            }
        }

        private void CompleteBoost()
        {
            lock(locker) { CompleteBoostLocked(); }
        }

        private void CompleteBoostLocked()
        {
            if((registers[(int)Registers.VOSR / 4] & BoostEnable) != 0)
            {
                registers[(int)Registers.VOSR / 4] |= BoostReady;
            }
        }

        private void CompleteVosRequest()
        {
            lock(locker) { CompleteVosRequestLocked(); }
        }

        private void CompleteVosRequestLocked()
        {
            if((registers[(int)Registers.VOSR / 4] & VosSelection) == pendingVos)
            {
                registers[(int)Registers.VOSR / 4] |= VosReady;
            }
        }

        private void CompleteActiveVos()
        {
            lock(locker) { CompleteActiveVosLocked(); }
        }

        private void CompleteActiveVosLocked()
        {
            if((registers[(int)Registers.VOSR / 4] & VosSelection) != pendingVos)
            {
                return;
            }
            var svmsr = registers[(int)Registers.SVMSR / 4] & ~(ActiveVosSelection | ActiveVosReady);
            registers[(int)Registers.SVMSR / 4] = svmsr | pendingVos | ActiveVosReady;
        }

        private void CompleteRegulatorSwitch()
        {
            lock(locker) { CompleteRegulatorSwitchLocked(); }
        }

        private void CompleteRegulatorSwitchLocked()
        {
            var currentSelection = (registers[(int)Registers.CR3 / 4] & RegulatorSelect) != 0;
            if(currentSelection != pendingRegulatorSelection)
            {
                return;
            }
            if(currentSelection)
            {
                registers[(int)Registers.SVMSR / 4] |= RegulatorStatus;
            }
            else
            {
                registers[(int)Registers.SVMSR / 4] &= ~RegulatorStatus;
            }
        }

        private void ScheduleTimerLocked(LimitTimer timer, ulong delay, Action immediateCallback)
        {
            timer.Enabled = false;
            timer.ClearInterrupt();
            if(delay == 0)
            {
                immediateCallback();
                return;
            }
            timer.Limit = delay;
            timer.ResetValue();
            timer.Enabled = true;
        }

        private LimitTimer CreateTimer(IMachine machine, string name, Action callback)
        {
            var timer = new LimitTimer(
                machine.ClockSource,
                frequency: 1000000,
                owner: this,
                localName: name,
                limit: UInt64.MaxValue,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: false);
            timer.LimitReached += callback;
            return timer;
        }

        private ulong MaximumSupportedSystemClockLocked()
        {
            var activeVos = (registers[(int)Registers.SVMSR / 4] & ActiveVosSelection) >> 16;
            switch(activeVos)
            {
            case 3: return 160000000;
            case 2: return 100000000;
            case 1: return 50000000;
            default: return 24000000;
            }
        }

        private static bool HasUnmodeledSideEffects(Registers register)
        {
            return register == Registers.CR1 || register == Registers.CR2
                || register == Registers.WUCR1 || register == Registers.WUCR2
                || register == Registers.WUCR3 || register == Registers.BDCR1
                || register == Registers.BDCR2 || register == Registers.UCPDR
                || register == Registers.APCR || register >= Registers.PUCRA;
        }

        private static bool TryDecodePartialAccess(long offset, int width, out long aligned, out int shift)
        {
            aligned = offset & ~3L;
            shift = (int)((offset & 3L) * 8L);
            return offset >= 0 && (offset & 3L) + width <= 4 && IsDefinedOffset(aligned);
        }

        private static bool IsDefinedOffset(long offset)
        {
            return offset >= 0 && offset <= (long)Registers.PDCRI && (offset & 3L) == 0;
        }

        private readonly ulong boostStartupMicroseconds;
        private readonly ulong vosRequestReadyMicroseconds;
        private readonly ulong activeVosReadyMicroseconds;
        private readonly ulong regulatorSwitchMicroseconds;
        private readonly LimitTimer boostTimer;
        private readonly LimitTimer vosRequestTimer;
        private readonly LimitTimer activeVosTimer;
        private readonly LimitTimer regulatorTimer;
        private readonly uint[] registers = new uint[RegisterWindowSize / 4];
        private readonly object locker = new object();

        private uint pendingVos;
        private bool pendingRegulatorSelection;
        private ulong unsupportedAccessCount;
        private ulong unsupportedBehaviorCount;

        private const long RegisterWindowSize = 0x400;
        private const uint BoostReady = 1U << 14;
        private const uint VosReady = 1U << 15;
        private const uint VosSelection = 3U << 16;
        private const uint BoostEnable = 1U << 18;
        private const uint AnalogSupplyValidMask = 1U << 30;
        private const uint BackupDomainWriteEnableMask = 1U << 0;
        private const uint RegulatorSelect = 1U << 1;
        private const uint RegulatorStatus = 1U << 1;
        private const uint ActiveVosReady = 1U << 15;
        private const uint ActiveVosSelection = 3U << 16;

        private enum Registers : long
        {
            CR1 = 0x00,
            CR2 = 0x04,
            CR3 = 0x08,
            VOSR = 0x0C,
            SVMCR = 0x10,
            WUCR1 = 0x14,
            WUCR2 = 0x18,
            WUCR3 = 0x1C,
            BDCR1 = 0x20,
            BDCR2 = 0x24,
            DBPR = 0x28,
            UCPDR = 0x2C,
            SECCFGR = 0x30,
            PRIVCFGR = 0x34,
            SR = 0x38,
            SVMSR = 0x3C,
            BDSR = 0x40,
            WUSR = 0x44,
            WUSCR = 0x48,
            APCR = 0x4C,
            PUCRA = 0x50,
            PDCRA = 0x54,
            PUCRB = 0x58,
            PDCRB = 0x5C,
            PUCRC = 0x60,
            PDCRC = 0x64,
            PUCRD = 0x68,
            PDCRD = 0x6C,
            PUCRE = 0x70,
            PDCRE = 0x74,
            PUCRF = 0x78,
            PDCRF = 0x7C,
            PUCRG = 0x80,
            PDCRG = 0x84,
            PUCRH = 0x88,
            PDCRH = 0x8C,
            PUCRI = 0x90,
            PDCRI = 0x94,
        }
    }

    // Adapter for reset propagation into peripherals that expose only
    // IPeripheral.Reset(). It resets the target once on the assertion edge.
    public class STM32U5_PeripheralResetReceiver : IPeripheral, IGPIOReceiver,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_PeripheralResetReceiver(IPeripheral target)
        {
            if(target == null)
            {
                throw new ConstructionException("Reset receiver target cannot be null");
            }
            this.target = target;
        }

        public void Reset()
        {
            lock(locker)
            {
                asserted = false;
                propagationCount = 0;
            }
        }

        public ulong PropagationCount
        {
            get { lock(locker) { return propagationCount; } }
        }

        public ulong GetPropagationCount()
        {
            return PropagationCount;
        }

        // Optional diagnostic window for standalone regression and board
        // bring-up: low/high halves of the propagation counter at 0x0/0x4.
        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(offset == 0) return (uint)propagationCount;
                if(offset == 4) return (uint)(propagationCount >> 32);
                return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            // Counter is read-only.
        }

        public long Size => 8;

        public void OnGPIO(int number, bool value)
        {
            if(number != 0)
            {
                throw new RecoverableException("STM32U5 reset receiver accepts only GPIO line 0");
            }
            lock(locker)
            {
                if(value && !asserted)
                {
                    target.Reset();
                    propagationCount++;
                }
                asserted = value;
            }
        }

        private readonly IPeripheral target;
        private readonly object locker = new object();
        private bool asserted;
        private ulong propagationCount;
    }
}
