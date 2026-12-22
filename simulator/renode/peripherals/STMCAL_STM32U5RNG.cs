// STM32U575 true random-number generator model.
//
// The entropy source itself cannot be reproduced without ST's analog model;
// output words therefore come from Renode's deterministic emulation PRNG.
// Firmware-visible timing is nevertheless driven by virtual HCLK/RNG clocks
// using the initialization and four-word refill equations in RM0456 Rev 7
// section 48.5.  Reads never manufacture readiness or advance virtual time.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_RNG : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ISTM32U5RNGClockConsumer
    {
        public STM32U5_RNG(IMachine machine,
            ulong hclkFrequency = 160000000,
            ulong rngClockFrequency = 48000000,
            bool secureAlias = true,
            STM32U5_RNG sharedRng = null,
            bool clockEnabled = false,
            ISTM32U5RNGClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(sharedRng != null)
            {
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 RNG may register an RCC clock provider");
                }
                state = sharedRng.state;
                this.secureAlias = secureAlias;
                return;
            }
            if(clockProvider != null)
            {
                hclkFrequency = clockProvider.GetHClockFrequency();
                rngClockFrequency = clockProvider.GetRNGKernelClockFrequency();
            }
            if(hclkFrequency == 0)
            {
                throw new ConstructionException(
                    "STM32U5 RNG HCLK must be greater than zero");
            }
            this.secureAlias = secureAlias;
            state = new RNGState(machine, this, hclkFrequency,
                rngClockFrequency, clockEnabled);
            if(clockProvider != null)
            {
                clockProvider.RegisterRNGClockConsumer(this);
            }
        }

        public void Reset()
        {
            state.Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 0x3) != 0)
            {
                state.CountUnsupportedAccess();
                this.NoisyLog("Invalid RNG read at 0x{0:X}", offset);
                return 0;
            }
            return state.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 0x3) != 0)
            {
                state.CountUnsupportedAccess();
                this.NoisyLog("Invalid RNG write at 0x{0:X}: 0x{1:X8}",
                    offset, value);
                return;
            }
            state.Write(offset, value);
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ClockEnableInput:
                state.SetClockEnabled(value);
                break;
            case ResetInput:
                state.SetReset(value);
                break;
            default:
                state.CountUnsupportedAccess();
                this.NoisyLog("Ignoring unknown RNG input {0}", number);
                break;
            }
        }

        public void SetClockEnabled(bool enabled)
        {
            state.SetClockEnabled(enabled);
        }

        public void SetReset(bool asserted)
        {
            state.SetReset(asserted);
        }

        public void SetClockFrequencies(ulong hclkFrequency,
            ulong rngClockFrequency)
        {
            state.SetClockFrequencies(hclkFrequency, rngClockFrequency);
        }

        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public ulong GetHClockFrequency() => state.HClockFrequency;
        public ulong GetRNGClockFrequency() => state.RNGClockFrequency;
        public ulong GetGeneratedBatchCount() => state.GeneratedBatchCount;
        public ulong GetGeneratedWordCount() => state.GeneratedWordCount;
        public ulong GetEmptyDataReadCount() => state.EmptyDataReadCount;
        public ulong GetClockGatedAccessCount() => state.ClockGatedAccessCount;
        public ulong GetUnsupportedAccessCount() => state.UnsupportedAccessCount;
        public ulong GetAnalogEntropySubstitutionCount() =>
            state.AnalogEntropySubstitutionCount;
        public uint GetPendingWordCount() => state.PendingWordCount;
        public ulong GetScheduledHClockCycles() =>
            state.ScheduledHClockCycles;

        public GPIO IRQ => state.IRQ;
        public bool SecureAlias => secureAlias;
        public long Size => RegisterWindowSize;

        void ISTM32U5RNGClockConsumer.UpdateRNGClockFrequencies(
            ulong hclkFrequency, ulong rngKernelClockFrequency)
        {
            state.SetClockFrequencies(hclkFrequency,
                rngKernelClockFrequency);
        }

        private sealed class RNGState
        {
            public RNGState(IMachine machine, IPeripheral owner,
                ulong hclkFrequency, ulong rngClockFrequency,
                bool clockEnabled)
            {
                this.hclkFrequency = hclkFrequency;
                this.rngClockFrequency = rngClockFrequency;
                this.clockEnabled = clockEnabled;
                IRQ = new GPIO();
                generationTimer = new LimitTimer(machine.ClockSource,
                    frequency: hclkFrequency,
                    owner: owner,
                    localName: "stm32u5RngGeneration",
                    limit: UInt64.MaxValue,
                    direction: Direction.Ascending,
                    enabled: false,
                    workMode: WorkMode.OneShot,
                    eventEnabled: true,
                    autoUpdate: false);
                generationTimer.LimitReached += OnGenerationComplete;
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    StopTimerLocked();
                    cr = ControlResetValue;
                    nscr = NoiseSourceControlResetValue;
                    htcr = HealthTestControlResetValue;
                    seis = false;
                    ceis = false;
                    secs = false;
                    cecs = false;
                    fifo.Clear();
                    resetAsserted = false;
                    initializing = false;
                    pausedGeneration = false;
                    pausedInitializing = false;
                    pausedHClockCycles = 0;
                    waitingForKernelClock = false;
                    waitingInitializing = false;
                    generatedBatchCount = 0;
                    generatedWordCount = 0;
                    emptyDataReadCount = 0;
                    clockGatedAccessCount = 0;
                    unsupportedAccessCount = 0;
                    analogEntropySubstitutionCount = 0;
                    scheduledHClockCycles = 0;
                    UpdateIRQAndClockErrorLocked();
                }
            }

            public uint Read(long offset)
            {
                lock(locker)
                {
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return 0;
                    }
                    switch(offset)
                    {
                    case ControlOffset:
                        return cr;
                    case StatusOffset:
                        UpdateIRQAndClockErrorLocked();
                        return StatusValueLocked();
                    case DataOffset:
                        return ReadDataLocked();
                    case NoiseSourceControlOffset:
                        return nscr;
                    case HealthTestControlOffset:
                        return htcr;
                    default:
                        unsupportedAccessCount++;
                        return 0;
                    }
                }
            }

            public void Write(long offset, uint value)
            {
                lock(locker)
                {
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return;
                    }
                    switch(offset)
                    {
                    case ControlOffset:
                        WriteControlLocked(value);
                        break;
                    case StatusOffset:
                        // SEIS and CEIS are rc_w0; all other status bits are
                        // hardware-owned.
                        if((value & SeedErrorInterrupt) == 0)
                        {
                            seis = false;
                            if((cr & AutoResetDisable) == 0)
                            {
                                secs = false;
                            }
                        }
                        if((value & ClockErrorInterrupt) == 0)
                        {
                            ceis = false;
                        }
                        UpdateIRQAndClockErrorLocked();
                        break;
                    case DataOffset:
                        break;
                    case NoiseSourceControlOffset:
                        if(ConfigurationWritableLocked())
                        {
                            nscr = value & NoiseSourceControlMask;
                        }
                        break;
                    case HealthTestControlOffset:
                        if(ConfigurationWritableLocked())
                        {
                            htcr = value;
                            if(value != RecommendedHealthTestControl)
                            {
                                unsupportedAccessCount++;
                            }
                        }
                        break;
                    default:
                        unsupportedAccessCount++;
                        break;
                    }
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    if(clockEnabled == enabled)
                    {
                        return;
                    }
                    clockEnabled = enabled;
                    if(!enabled)
                    {
                        PauseTimerLocked();
                    }
                    else if(pausedGeneration)
                    {
                        ResumeTimerLocked();
                    }
                    else if(!resetAsserted && (cr & RNGEnable) != 0
                        && fifo.Count == 0)
                    {
                        ScheduleInitialLocked();
                    }
                    UpdateIRQAndClockErrorLocked();
                }
            }

            public void SetReset(bool asserted)
            {
                lock(locker)
                {
                    if(resetAsserted == asserted)
                    {
                        return;
                    }
                    resetAsserted = asserted;
                    if(asserted)
                    {
                        ResetRegistersLocked();
                    }
                    UpdateIRQAndClockErrorLocked();
                }
            }

            public void SetClockFrequencies(ulong newHclkFrequency,
                ulong newRngClockFrequency)
            {
                if(newHclkFrequency == 0)
                {
                    throw new ArgumentOutOfRangeException(
                        "STM32U5 RNG HCLK frequency cannot be zero");
                }
                lock(locker)
                {
                    var hadScheduledGeneration = generationTimer.Enabled
                        || pausedGeneration || waitingForKernelClock;
                    var wasInitializing = generationTimer.Enabled
                        ? initializing : pausedGeneration
                            ? pausedInitializing : waitingInitializing;
                    hclkFrequency = newHclkFrequency;
                    rngClockFrequency = newRngClockFrequency;
                    if(hadScheduledGeneration)
                    {
                        // Public documentation does not define phase transfer
                        // when either RNG clock changes mid-conditioning.
                        // Restart the current hardware stage and expose that
                        // conservative choice instead of inventing a phase.
                        unsupportedAccessCount++;
                        ScheduleRefillLocked(wasInitializing);
                    }
                    else if(newRngClockFrequency != 0
                        && clockEnabled && !resetAsserted
                        && (cr & RNGEnable) != 0 && fifo.Count == 0)
                    {
                        ScheduleInitialLocked();
                    }
                    UpdateIRQAndClockErrorLocked();
                }
            }

            public void CountUnsupportedAccess()
            {
                lock(locker)
                {
                    unsupportedAccessCount++;
                }
            }

            public bool ClockEnabled
            {
                get { lock(locker) { return clockEnabled; } }
            }
            public bool ResetAsserted
            {
                get { lock(locker) { return resetAsserted; } }
            }
            public ulong HClockFrequency
            {
                get { lock(locker) { return hclkFrequency; } }
            }
            public ulong RNGClockFrequency
            {
                get { lock(locker) { return rngClockFrequency; } }
            }
            public ulong GeneratedBatchCount
            {
                get { lock(locker) { return generatedBatchCount; } }
            }
            public ulong GeneratedWordCount
            {
                get { lock(locker) { return generatedWordCount; } }
            }
            public ulong EmptyDataReadCount
            {
                get { lock(locker) { return emptyDataReadCount; } }
            }
            public ulong ClockGatedAccessCount
            {
                get { lock(locker) { return clockGatedAccessCount; } }
            }
            public ulong UnsupportedAccessCount
            {
                get { lock(locker) { return unsupportedAccessCount; } }
            }
            public ulong AnalogEntropySubstitutionCount
            {
                get { lock(locker) { return analogEntropySubstitutionCount; } }
            }
            public uint PendingWordCount
            {
                get { lock(locker) { return (uint)fifo.Count; } }
            }
            public ulong ScheduledHClockCycles
            {
                get { lock(locker) { return scheduledHClockCycles; } }
            }

            public GPIO IRQ { get; }

            private void ResetRegistersLocked()
            {
                StopTimerLocked();
                cr = ControlResetValue;
                nscr = NoiseSourceControlResetValue;
                htcr = HealthTestControlResetValue;
                seis = false;
                ceis = false;
                secs = false;
                cecs = false;
                fifo.Clear();
                initializing = false;
                pausedGeneration = false;
                pausedInitializing = false;
                pausedHClockCycles = 0;
                waitingForKernelClock = false;
                waitingInitializing = false;
            }

            private void WriteControlLocked(uint value)
            {
                var old = cr;
                var wasConditionReset = (old & ConditioningReset) != 0;
                var conditionReset = (value & ConditioningReset) != 0;
                var wasEnabled = (old & RNGEnable) != 0;

                // IE and RNGEN remain writable independently of the protected
                // entropy-source configuration.
                var next = old & ~(InterruptEnable | RNGEnable
                    | ConditioningReset);
                next |= value & (InterruptEnable | RNGEnable
                    | ConditioningReset);

                if((old & ConfigurationLock) == 0 && conditionReset)
                {
                    next &= ~ProtectedConfigurationMask;
                    next |= value & ProtectedConfigurationMask;
                }
                if((value & ConfigurationLock) != 0)
                {
                    next |= ConfigurationLock;
                }
                cr = next & ControlImplementedMask;

                if(conditionReset)
                {
                    StopTimerLocked();
                    fifo.Clear();
                    seis = false;
                    ceis = false;
                    secs = false;
                    cecs = false;
                }
                else if(wasConditionReset)
                {
                    if((cr & RNGEnable) != 0)
                    {
                        ScheduleInitialLocked();
                    }
                }
                else if(!wasEnabled && (cr & RNGEnable) != 0
                    && fifo.Count == 0)
                {
                    ScheduleInitialLocked();
                }

                // Disabling the analog source does not discard already
                // buffered words. A scheduled conditioning operation is
                // allowed to finish once, but it will not auto-refill.
                UpdateIRQAndClockErrorLocked();
            }

            private uint ReadDataLocked()
            {
                if(fifo.Count == 0)
                {
                    emptyDataReadCount++;
                    return 0;
                }
                var value = fifo.Dequeue();
                if(fifo.Count == 0 && (cr & RNGEnable) != 0)
                {
                    ScheduleRefillLocked(false);
                }
                UpdateIRQAndClockErrorLocked();
                return value;
            }

            private void ScheduleInitialLocked()
            {
                ScheduleRefillLocked(true);
            }

            private void ScheduleRefillLocked(bool initial)
            {
                StopTimerLocked();
                pausedGeneration = false;
                pausedHClockCycles = 0;
                waitingForKernelClock = false;
                if(!clockEnabled || resetAsserted
                    || (cr & ConditioningReset) != 0)
                {
                    return;
                }
                initializing = initial;
                if(rngClockFrequency == 0)
                {
                    waitingForKernelClock = true;
                    waitingInitializing = initial;
                    scheduledHClockCycles = 0;
                    return;
                }
                var cycles = initial
                    ? InitialHClockCyclesLocked()
                    : RefillHClockCyclesLocked();
                scheduledHClockCycles = Math.Max(1UL, cycles);
                generationTimer.Frequency = hclkFrequency;
                generationTimer.Limit = scheduledHClockCycles;
                generationTimer.ResetValue();
                generationTimer.Enabled = true;
            }

            private void OnGenerationComplete()
            {
                lock(locker)
                {
                    StopTimerLocked();
                    if(!clockEnabled || resetAsserted
                        || (cr & ConditioningReset) != 0)
                    {
                        return;
                    }
                    for(var i = 0; i < WordsPerBatch; i++)
                    {
                        uint word;
                        do
                        {
                            word = unchecked((uint)EmulationManager.Instance
                                .CurrentEmulation.RandomGenerator.Next());
                        }
                        while(word == 0);
                        fifo.Enqueue(word);
                    }
                    generatedBatchCount++;
                    generatedWordCount += WordsPerBatch;
                    analogEntropySubstitutionCount += WordsPerBatch;
                    initializing = false;
                    pausedGeneration = false;
                    pausedHClockCycles = 0;
                    waitingForKernelClock = false;
                    UpdateIRQAndClockErrorLocked();
                }
            }

            private ulong InitialHClockCyclesLocked()
            {
                var divider = InternalDividerLocked();
                var loops = ConditioningLoopsLocked();
                var waitNoise = (cr & NISTCustom) == 0 ? 192UL : 16UL;
                // Table 463: startup tests followed by conditioning-key init.
                var startupRngCycles = waitNoise + 11UL + 1024UL * divider;
                var startup = Math.Max(
                    ConvertRngCyclesToHclkLocked(startupRngCycles),
                    13UL * ConditioningAHBCycles);
                var keysA = ConvertRngCyclesToHclkLocked(
                    (1UL + 2UL * loops) * 128UL * divider)
                    + ConditioningAHBCycles;
                var keysB = ConvertRngCyclesToHclkLocked(128UL * divider)
                    + (2UL * loops + 2UL) * ConditioningAHBCycles;
                return SaturatingAdd(startup, Math.Max(keysA, keysB));
            }

            private ulong RefillHClockCyclesLocked()
            {
                var loops = ConditioningLoopsLocked();
                var ahbCycles = ConditioningAHBCycles * loops;
                var rngCycles = 128UL * loops * InternalDividerLocked();
                return Math.Max(ahbCycles,
                    ConvertRngCyclesToHclkLocked(rngCycles));
            }

            private ulong ConditioningLoopsLocked()
            {
                if((cr & NISTCustom) == 0)
                {
                    return 2;
                }
                return ((cr >> 8) & 0x3U) + 1UL;
            }

            private ulong InternalDividerLocked()
            {
                var code = (int)((cr >> 16) & 0xFU);
                return 1UL << code;
            }

            private ulong ConvertRngCyclesToHclkLocked(ulong rngCycles)
            {
                if(rngCycles == 0)
                {
                    return 0;
                }
                if(rngClockFrequency == 0)
                {
                    return UInt64.MaxValue;
                }
                var product = SaturatingMultiply(rngCycles, hclkFrequency);
                return SaturatingAdd(product, rngClockFrequency - 1)
                    / rngClockFrequency;
            }

            private void UpdateIRQAndClockErrorLocked()
            {
                var coreEnabled = clockEnabled && !resetAsserted
                    && (cr & RNGEnable) != 0
                    && (cr & ConditioningReset) == 0;
                var checkerEnabled = (cr & ClockErrorDetectionDisable) == 0;
                cecs = coreEnabled && checkerEnabled
                    && rngClockFrequency * 32UL < hclkFrequency;
                if(cecs)
                {
                    ceis = true;
                }
                var enabled = coreEnabled;
                var pending = fifo.Count != 0 || seis || ceis;
                IRQ.Set(enabled && (cr & InterruptEnable) != 0 && pending);
            }

            private uint StatusValueLocked()
            {
                var value = fifo.Count != 0 ? DataReady : 0U;
                if(cecs) value |= ClockErrorCurrent;
                if(secs) value |= SeedErrorCurrent;
                if(ceis) value |= ClockErrorInterrupt;
                if(seis) value |= SeedErrorInterrupt;
                return value;
            }

            private bool ConfigurationWritableLocked()
            {
                return (cr & ConfigurationLock) == 0
                    && (cr & ConditioningReset) != 0;
            }

            private bool BusAccessibleLocked()
            {
                return clockEnabled && !resetAsserted;
            }

            private void StopTimerLocked()
            {
                generationTimer.Enabled = false;
                generationTimer.ClearInterrupt();
            }

            private void PauseTimerLocked()
            {
                if(!generationTimer.Enabled)
                {
                    return;
                }
                var elapsed = generationTimer.Value;
                pausedHClockCycles = generationTimer.Limit > elapsed
                    ? generationTimer.Limit - elapsed : 1UL;
                pausedInitializing = initializing;
                pausedGeneration = true;
                StopTimerLocked();
            }

            private void ResumeTimerLocked()
            {
                if(!pausedGeneration || resetAsserted)
                {
                    return;
                }
                initializing = pausedInitializing;
                scheduledHClockCycles = Math.Max(1UL,
                    pausedHClockCycles);
                pausedGeneration = false;
                pausedHClockCycles = 0;
                generationTimer.Frequency = hclkFrequency;
                generationTimer.Limit = scheduledHClockCycles;
                generationTimer.ResetValue();
                generationTimer.Enabled = true;
            }

            private static ulong SaturatingMultiply(ulong left, ulong right)
            {
                if(left == 0 || right == 0) return 0;
                if(left > UInt64.MaxValue / right) return UInt64.MaxValue;
                return left * right;
            }

            private static ulong SaturatingAdd(ulong left, ulong right)
            {
                if(left > UInt64.MaxValue - right) return UInt64.MaxValue;
                return left + right;
            }

            private readonly object locker = new object();
            private readonly Queue<uint> fifo = new Queue<uint>();
            private readonly LimitTimer generationTimer;

            private ulong hclkFrequency;
            private ulong rngClockFrequency;
            private uint cr;
            private uint nscr;
            private uint htcr;
            private bool seis;
            private bool ceis;
            private bool secs;
            private bool cecs;
            private bool clockEnabled;
            private bool resetAsserted;
            private bool initializing;
            private bool pausedGeneration;
            private bool pausedInitializing;
            private bool waitingForKernelClock;
            private bool waitingInitializing;
            private ulong pausedHClockCycles;
            private ulong scheduledHClockCycles;
            private ulong generatedBatchCount;
            private ulong generatedWordCount;
            private ulong emptyDataReadCount;
            private ulong clockGatedAccessCount;
            private ulong unsupportedAccessCount;
            private ulong analogEntropySubstitutionCount;
        }

        private readonly RNGState state;
        private readonly bool secureAlias;

        private const long RegisterWindowSize = 0x400;
        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;
        private const int WordsPerBatch = 4;
        private const ulong ConditioningAHBCycles = 203;

        private const long ControlOffset = 0x00;
        private const long StatusOffset = 0x04;
        private const long DataOffset = 0x08;
        private const long NoiseSourceControlOffset = 0x0C;
        private const long HealthTestControlOffset = 0x10;

        private const uint ControlResetValue = 0x00800D00U;
        private const uint NoiseSourceControlResetValue = 0x0003FFFFU;
        private const uint HealthTestControlResetValue = 0x000072ACU;
        private const uint RecommendedHealthTestControl = 0x0000AAC7U;
        private const uint NoiseSourceControlMask = 0x0003FFFFU;
        private const uint ControlImplementedMask = 0xC3FFFFACU;
        private const uint ProtectedConfigurationMask =
            ControlImplementedMask & 0x3FFFFFF0U;

        private const uint ConfigurationLock = 1U << 31;
        private const uint ConditioningReset = 1U << 30;
        private const uint NISTCustom = 1U << 12;
        private const uint AutoResetDisable = 1U << 7;
        private const uint ClockErrorDetectionDisable = 1U << 5;
        private const uint InterruptEnable = 1U << 3;
        private const uint RNGEnable = 1U << 2;

        private const uint SeedErrorInterrupt = 1U << 6;
        private const uint ClockErrorInterrupt = 1U << 5;
        private const uint SeedErrorCurrent = 1U << 2;
        private const uint ClockErrorCurrent = 1U << 1;
        private const uint DataReady = 1U << 0;
    }
}
