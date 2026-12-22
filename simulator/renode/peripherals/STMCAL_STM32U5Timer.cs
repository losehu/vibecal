// STM32U575 TIM1/2/3/4/5/6/7/8/15/16/17 first-stage timer model.
//
// One state object represents one physical timer. Secure and non-secure bus
// aliases are separate frontends sharing that state. Counting is driven only
// by Renode virtual time through LimitTimer; register reads merely synchronize
// already elapsed virtual clock cycles and never advance time themselves.
// Security attribution is deliberately enforced by the platform's GTZC/TZSC
// bus gate; secureAlias identifies a frontend but is not an authorization
// shortcut inside this peripheral.
//
// Implemented: exact-edge RCC GPIO gate/reset inputs, RCC-pushed effective
// timer kernel frequency, PSC buffering, ARR preload, CNT, CCR output-compare
// flags, update events, UG/URS/UDIS, OPM, SR rc_w0 and level IRQs. Advanced timer
// output waveforms, dead time/complementary PWM, break inputs, capture/filter,
// encoder/slave/external-clock modes, DMA/TRGO and fractional dithering are
// intentionally not synthesized; writes selecting them are counted.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_Timer : IDoubleWordPeripheral,
        IWordPeripheral, IKnownSize, IGPIOReceiver,
        ISTM32U5TimerClockConsumer
    {
        public STM32U5_Timer(IMachine machine, int timerNumber,
            ulong timerClockFrequency = 1000000,
            bool secureAlias = true,
            STM32U5_Timer sharedTimer = null,
            ISTM32U5TimerClockProvider clockProvider = null,
            bool clockEnabled = false)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            var selectedVariant = Variant.For(timerNumber);
            variant = selectedVariant;
            this.secureAlias = secureAlias;
            if(sharedTimer != null)
            {
                if(sharedTimer.TimerNumber != timerNumber)
                {
                    throw new ConstructionException(
                        "STM32U5 TIM aliases must use the same timer number");
                }
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 TIM frontend may register an RCC clock provider");
                }
                state = sharedTimer.state;
            }
            else
            {
                if(clockProvider != null)
                {
                    timerClockFrequency = clockProvider.GetTimerClockFrequency(
                        timerNumber);
                }
                if(timerClockFrequency == 0)
                {
                    throw new ConstructionException(
                        "STM32U5 TIM clock frequency must be greater than zero");
                }
                state = new TimerState(machine, this, selectedVariant,
                    timerClockFrequency, clockEnabled);
                if(clockProvider != null)
                {
                    clockProvider.RegisterTimerClockConsumer(this);
                }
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
                this.NoisyLog("Invalid TIM{0} word read at 0x{1:X}",
                    TimerNumber, offset);
                return 0;
            }
            return state.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 0x3) != 0)
            {
                this.NoisyLog("Invalid TIM{0} word write at 0x{1:X}",
                    TimerNumber, offset);
                return;
            }
            state.Write(offset, value, UInt32.MaxValue);
        }

        public ushort ReadWord(long offset)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 0x1) != 0)
            {
                this.NoisyLog("Invalid TIM{0} halfword read at 0x{1:X}",
                    TimerNumber, offset);
                return 0;
            }
            var alignedOffset = offset & ~0x3L;
            var shift = (int)((offset & 0x2) * 8);
            return (ushort)(state.Read(alignedOffset) >> shift);
        }

        public void WriteWord(long offset, ushort value)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 0x1) != 0)
            {
                this.NoisyLog("Invalid TIM{0} halfword write at 0x{1:X}",
                    TimerNumber, offset);
                return;
            }
            var alignedOffset = offset & ~0x3L;
            var shift = (int)((offset & 0x2) * 8);
            state.Write(alignedOffset, (uint)value << shift,
                0xFFFFU << shift);
        }

        public void SetClockEnabled(bool enabled)
        {
            state.SetManualClockEnabled(enabled);
        }

        public void SetReset(bool asserted)
        {
            state.SetManualReset(asserted);
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ClockEnableInput:
                SetClockEnabled(value);
                break;
            case ResetInput:
                SetReset(value);
                break;
            default:
                this.NoisyLog("Ignoring unknown TIM{0} input {1}",
                    TimerNumber, number);
                break;
            }
        }

        public GPIO IRQ => state.IRQ;
        public GPIO BreakIRQ => state.BreakIRQ;
        public GPIO UpdateIRQ => state.UpdateIRQ;
        public GPIO TriggerCommutationIRQ => state.TriggerCommutationIRQ;
        public GPIO CaptureCompareIRQ => state.CaptureCompareIRQ;

        public int TimerNumber => variant.Number;
        public int CounterWidth => variant.CounterWidth;
        public int ChannelCount => variant.Channels;
        public bool IsBasicTimer => variant.Basic;
        public bool IsAdvancedTimer => variant.Advanced;
        public bool SecureAlias => secureAlias;
        public ulong ExpectedNonSecureBase => variant.NonSecureBase;
        public ulong ExpectedSecureBase => variant.NonSecureBase + SecureAliasOffset;
        public long RccEnableOffset => variant.RccEnableOffset;
        public uint RccEnableMask => variant.RccEnableMask;
        public long RccResetOffset => variant.RccResetOffset;
        public uint RccResetMask => variant.RccEnableMask;
        public string ClockDomain => variant.Apb2 ? "PCLK2" : "PCLK1";
        public int GlobalIrqNumber => variant.GlobalIrq;
        public int BreakIrqNumber => variant.BreakIrq;
        public int UpdateIrqNumber => variant.UpdateIrq;
        public int TriggerCommutationIrqNumber => variant.TriggerIrq;
        public int CaptureCompareIrqNumber => variant.CaptureCompareIrq;
        public uint Cr1Mask => variant.Cr1Mask;
        public uint DierMask => variant.DierMask;
        public uint StatusMask => variant.StatusMask;
        public uint EventGenerationMask => variant.EgrMask;
        public uint ActivePrescaler => state.ActivePrescaler;
        public uint ActiveAutoReload => state.ActiveAutoReload;
        public ulong TimerClockFrequency => state.TimerClockFrequency;
        public ulong UnsupportedFeatureWriteCount =>
            state.UnsupportedFeatureWriteCount;
        public ulong UnsupportedDitheringCount =>
            state.UnsupportedDitheringCount;
        public ulong UnsupportedRegisterAccessCount =>
            state.UnsupportedRegisterAccessCount;
        public long Size => RegisterWindowSize;

        void ISTM32U5TimerClockConsumer.UpdateTimerClockFrequency(
            ulong frequency)
        {
            state.UpdateTimerClockFrequency(frequency);
        }

        private sealed class TimerState
        {
            public TimerState(IMachine machine, IPeripheral owner,
                Variant variant, ulong timerClockFrequency,
                bool clockEnabled)
            {
                this.variant = variant;
                this.timerClockFrequency = timerClockFrequency;
                manualClockEnabled = clockEnabled;
                comparePreload = new uint[variant.Channels];
                compareActive = new uint[variant.Channels];
                passthrough = new uint[RegisterWindowSize / 4];
                IRQ = new GPIO();
                BreakIRQ = new GPIO();
                UpdateIRQ = new GPIO();
                TriggerCommutationIRQ = new GPIO();
                CaptureCompareIRQ = new GPIO();
                eventTimer = new LimitTimer(machine.ClockSource,
                    frequency: timerClockFrequency,
                    owner: owner,
                    localName: $"tim{variant.Number}KernelClock",
                    limit: UInt64.MaxValue,
                    direction: Direction.Ascending,
                    enabled: false,
                    workMode: WorkMode.OneShot,
                    eventEnabled: true,
                    autoUpdate: false);
                eventTimer.LimitReached += OnScheduledEvent;
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    ResetRegistersLocked();
                    lastObservedResetAsserted = ResetAssertedFromSourcesLocked();
                    lastObservedClockEnabled = !lastObservedResetAsserted
                        && ClockEnabledFromSourcesLocked();
                }
            }

            private void ResetRegistersLocked()
            {
                StopSchedulerLocked();
                cr1 = 0;
                dier = 0;
                status = 0;
                counter = 0;
                prescalerPreload = 0;
                prescalerActive = 0;
                prescalerPhase = 0;
                autoReloadPreload = variant.AutoReloadReset;
                autoReloadActive = variant.AutoReloadReset;
                repetitionPreload = 0;
                repetitionCounter = 0;
                Array.Clear(comparePreload, 0, comparePreload.Length);
                Array.Clear(compareActive, 0, compareActive.Length);
                Array.Clear(passthrough, 0, passthrough.Length);
                SetPassthroughResetValuesLocked();
                unsupportedFeatureWriteCount = 0;
                unsupportedDitheringCount = 0;
                unsupportedRegisterAccessCount = 0;
                UpdateInterruptsLocked();
            }

            public uint Read(long offset)
            {
                lock(locker)
                {
                    SynchronizeLocked();
                    switch(offset)
                    {
                    case Control1Offset:
                        return cr1;
                    case InterruptEnableOffset:
                        return dier;
                    case StatusOffset:
                        return status;
                    case EventGenerationOffset:
                        return 0;
                    case CounterOffset:
                        return CounterReadValueLocked();
                    case PrescalerOffset:
                        return prescalerPreload;
                    case AutoReloadOffset:
                        return AutoReloadReadValueLocked();
                    case RepetitionOffset:
                        return variant.HasRepetition
                            ? repetitionPreload
                            : ReadUnsupportedRegisterLocked(offset);
                    default:
                        var channel = CompareChannel(offset);
                        if(channel >= 0 && channel < variant.Channels)
                        {
                            return CompareReadValueLocked(channel);
                        }
                        return ReadUnsupportedRegisterLocked(offset);
                    }
                }
            }

            public void Write(long offset, uint value, uint writeMask)
            {
                lock(locker)
                {
                    if(!SynchronizeLocked())
                    {
                        return;
                    }
                    switch(offset)
                    {
                    case Control1Offset:
                        WriteControl1Locked(value, writeMask);
                        break;
                    case InterruptEnableOffset:
                        dier = Merge(dier, value, writeMask)
                            & variant.DierMask;
                        CountUnsupportedInterruptConfigurationLocked();
                        UpdateInterruptsLocked();
                        break;
                    case StatusOffset:
                        // RM0456: rc_w0. A written zero clears; a written one
                        // preserves. Unwritten halfword lanes are unaffected.
                        status &= ~((~value) & writeMask
                            & variant.StatusMask);
                        UpdateInterruptsLocked();
                        break;
                    case EventGenerationOffset:
                        HandleEventGenerationLocked(value & writeMask
                            & variant.EgrMask);
                        break;
                    case CounterOffset:
                        WriteCounterLocked(value, writeMask);
                        break;
                    case PrescalerOffset:
                        prescalerPreload = Merge(prescalerPreload,
                            value, writeMask) & PrescalerMask;
                        break;
                    case AutoReloadOffset:
                        WriteAutoReloadLocked(value, writeMask);
                        break;
                    case RepetitionOffset:
                        if(variant.HasRepetition)
                        {
                            repetitionPreload = Merge(repetitionPreload,
                                value, writeMask) & variant.RepetitionMask;
                        }
                        else
                        {
                            WriteUnsupportedRegisterLocked(offset, value,
                                writeMask);
                        }
                        break;
                    default:
                        var channel = CompareChannel(offset);
                        if(channel >= 0 && channel < variant.Channels)
                        {
                            WriteCompareLocked(channel, value, writeMask);
                        }
                        else
                        {
                            WriteUnsupportedRegisterLocked(offset, value,
                                writeMask);
                        }
                        break;
                    }
                    ScheduleNextEventLocked();
                }
            }

            public void SetManualClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    SynchronizeLocked();
                    manualClockEnabled = enabled;
                    if(ObserveResetLocked())
                    {
                        return;
                    }
                    ObserveClockGateLocked();
                    ScheduleNextEventLocked();
                }
            }

            public void SetManualReset(bool asserted)
            {
                lock(locker)
                {
                    SynchronizeLocked();
                    manualResetAsserted = asserted;
                    ObserveResetLocked();
                    if(!lastObservedResetAsserted)
                    {
                        ObserveClockGateLocked();
                        ScheduleNextEventLocked();
                    }
                }
            }

            public void UpdateTimerClockFrequency(ulong frequency)
            {
                if(frequency == 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(frequency));
                }
                lock(locker)
                {
                    SynchronizeLocked();
                    timerClockFrequency = frequency;
                    eventTimer.Frequency = frequency;
                    ScheduleNextEventLocked();
                }
            }

            public ulong TimerClockFrequency
            {
                get
                {
                    lock(locker)
                    {
                        return timerClockFrequency;
                    }
                }
            }

            public uint ActivePrescaler
            {
                get
                {
                    lock(locker)
                    {
                        SynchronizeLocked();
                        return prescalerActive;
                    }
                }
            }

            public uint ActiveAutoReload
            {
                get
                {
                    lock(locker)
                    {
                        SynchronizeLocked();
                        return autoReloadActive;
                    }
                }
            }

            public ulong UnsupportedFeatureWriteCount
            {
                get
                {
                    lock(locker)
                    {
                        return unsupportedFeatureWriteCount;
                    }
                }
            }

            public ulong UnsupportedDitheringCount
            {
                get
                {
                    lock(locker)
                    {
                        return unsupportedDitheringCount;
                    }
                }
            }

            public ulong UnsupportedRegisterAccessCount
            {
                get
                {
                    lock(locker)
                    {
                        return unsupportedRegisterAccessCount;
                    }
                }
            }

            public GPIO IRQ { get; }
            public GPIO BreakIRQ { get; }
            public GPIO UpdateIRQ { get; }
            public GPIO TriggerCommutationIRQ { get; }
            public GPIO CaptureCompareIRQ { get; }

            private void WriteControl1Locked(uint value, uint writeMask)
            {
                var oldControl = cr1;
                var effectiveMask = writeMask;
                if((oldControl & CounterEnable) != 0)
                {
                    // RM0456 requires CEN=0 while changing DITHEN or CMS.
                    var blocked = effectiveMask
                        & (DitheringEnable | UnsupportedCountModeMask);
                    if(((Merge(oldControl, value, effectiveMask)
                        ^ oldControl) & blocked) != 0)
                    {
                        unsupportedFeatureWriteCount++;
                    }
                    effectiveMask &= ~(DitheringEnable
                        | UnsupportedCountModeMask);
                }
                if((oldControl & UnsupportedCountModeMask) != 0)
                {
                    // DIR is read-only while center-aligned mode is selected.
                    effectiveMask &= ~DirectionDown;
                }
                cr1 = Merge(cr1, value, effectiveMask) & variant.Cr1Mask;
                if((cr1 & UnsupportedCountModeMask) != 0
                    && (oldControl & UnsupportedCountModeMask)
                        != (cr1 & UnsupportedCountModeMask))
                {
                    unsupportedFeatureWriteCount++;
                }
                if((cr1 & DitheringEnable) != 0
                    && (oldControl & DitheringEnable) == 0)
                {
                    unsupportedDitheringCount++;
                }
                if((oldControl & AutoReloadPreloadEnable) != 0
                    && (cr1 & AutoReloadPreloadEnable) == 0)
                {
                    autoReloadActive = EffectiveAutoReloadValueLocked(
                        autoReloadPreload);
                }
            }

            private void WriteCounterLocked(uint value, uint writeMask)
            {
                var writableMask = variant.CounterMask;
                if((cr1 & UpdateFlagRemap) != 0)
                {
                    writableMask &= ~(1U << 31);
                }
                counter = Merge(counter, value, writeMask)
                    & writableMask;
            }

            private void WriteAutoReloadLocked(uint value, uint writeMask)
            {
                var storageMask = variant.ThirtyTwoBit
                    ? UInt32.MaxValue
                    : (cr1 & DitheringEnable) != 0
                        ? DitherStorageMask
                        : SixteenBitMask;
                autoReloadPreload = Merge(autoReloadPreload, value,
                    writeMask) & storageMask;
                if((cr1 & AutoReloadPreloadEnable) == 0)
                {
                    autoReloadActive = EffectiveAutoReloadValueLocked(
                        autoReloadPreload);
                }
            }

            private void WriteCompareLocked(int channel, uint value,
                uint writeMask)
            {
                if(IsInputCaptureChannelLocked(channel))
                {
                    unsupportedFeatureWriteCount++;
                    return;
                }
                var storageMask = variant.ThirtyTwoBit
                    ? UInt32.MaxValue
                    : (cr1 & DitheringEnable) != 0
                        ? DitherStorageMask
                        : SixteenBitMask;
                comparePreload[channel] = Merge(comparePreload[channel],
                    value, writeMask) & storageMask;
                if(!IsComparePreloadEnabledLocked(channel))
                {
                    compareActive[channel] = EffectiveCompareValueLocked(
                        comparePreload[channel]);
                }
            }

            private void HandleEventGenerationLocked(uint events)
            {
                if((events & UpdateGeneration) != 0)
                {
                    // UG reinitializes CNT and the prescaler phase even when
                    // UDIS suppresses the actual UEV and shadow transfer.
                    prescalerPhase = 0;
                    if((cr1 & UpdateDisable) == 0)
                    {
                        TransferPreloadsLocked();
                        repetitionCounter = repetitionPreload;
                        if((cr1 & UpdateRequestSource) == 0)
                        {
                            status |= UpdateFlag;
                        }
                        if((cr1 & OnePulseMode) != 0)
                        {
                            cr1 &= ~CounterEnable;
                        }
                    }
                    // In down-counting mode a UEV transfers ARR first, then
                    // reloads CNT from the now-active ARR value.
                    counter = (cr1 & DirectionDown) != 0
                        ? autoReloadActive
                        : 0;
                }

                var generatedCompare = events & 0x1EU;
                for(var channel = 0; channel < Math.Min(4,
                    variant.Channels); channel++)
                {
                    if((generatedCompare & (1U << (channel + 1))) != 0)
                    {
                        status |= StatusFlagForChannel(channel);
                    }
                }

                // COMG/TG/BG/B2G map directly to their status flags. Their
                // external signal side effects are outside this first stage.
                var auxiliary = events & 0x1E0U;
                if(auxiliary != 0)
                {
                    status |= auxiliary & variant.StatusMask;
                    unsupportedFeatureWriteCount++;
                }
                UpdateInterruptsLocked();
            }

            private bool SynchronizeLocked()
            {
                if(ObserveResetLocked())
                {
                    return false;
                }
                ObserveClockGateLocked();
                if(!lastObservedClockEnabled)
                {
                    return true;
                }
                if(!eventTimer.Enabled)
                {
                    // A rising RCC GPIO edge restarts virtual-time scheduling
                    // without consuming a kernel cycle.
                    ScheduleNextEventLocked();
                    return true;
                }

                var elapsedCycles = eventTimer.Value;
                if(elapsedCycles == 0)
                {
                    return true;
                }
                eventTimer.Enabled = false;
                eventTimer.ClearInterrupt();

                if(elapsedCycles >= scheduledKernelCycles
                    && scheduledKernelCycles != 0)
                {
                    prescalerPhase = 0;
                    AdvanceToScheduledEventLocked(scheduledCounterTicks);
                }
                else
                {
                    var divisor = (ulong)prescalerActive + 1;
                    var accumulated = prescalerPhase + elapsedCycles;
                    var ticks = accumulated / divisor;
                    prescalerPhase = accumulated % divisor;
                    if(ticks != 0)
                    {
                        AdvanceCounterWithoutEventLocked(ticks);
                    }
                }
                ScheduleNextEventLocked();
                return true;
            }

            private bool ObserveResetLocked()
            {
                var observed = ResetAssertedFromSourcesLocked();
                if(observed && !lastObservedResetAsserted)
                {
                    ResetRegistersLocked();
                }
                if(observed)
                {
                    lastObservedClockEnabled = false;
                }
                else if(lastObservedResetAsserted)
                {
                    lastObservedClockEnabled = ClockEnabledFromSourcesLocked();
                }
                lastObservedResetAsserted = observed;
                return observed;
            }

            private void ObserveClockGateLocked()
            {
                var observed = ClockEnabledFromSourcesLocked();
                if(observed == lastObservedClockEnabled)
                {
                    return;
                }
                if(!observed)
                {
                    if(eventTimer.Enabled)
                    {
                        var elapsedCycles = eventTimer.Value;
                        eventTimer.Enabled = false;
                        eventTimer.ClearInterrupt();
                        var divisor = (ulong)prescalerActive + 1;
                        var accumulated = prescalerPhase + elapsedCycles;
                        var ticks = accumulated / divisor;
                        prescalerPhase = accumulated % divisor;
                        if(ticks != 0 && ticks < scheduledCounterTicks)
                        {
                            AdvanceCounterWithoutEventLocked(ticks);
                        }
                    }
                }
                lastObservedClockEnabled = observed;
            }

            private void ScheduleNextEventLocked()
            {
                StopSchedulerLocked();
                if(!lastObservedClockEnabled
                    || lastObservedResetAsserted
                    || (cr1 & CounterEnable) == 0
                    || autoReloadActive == 0
                    || (cr1 & UnsupportedCountModeMask) != 0
                    || (cr1 & DitheringEnable) != 0)
                {
                    return;
                }

                var updateDistance = DistanceToUpdateLocked();
                var distance = updateDistance;
                for(var channel = 0; channel < variant.Channels; channel++)
                {
                    if(IsInputCaptureChannelLocked(channel))
                    {
                        continue;
                    }
                    var compare = compareActive[channel];
                    if(compare > autoReloadActive)
                    {
                        continue;
                    }
                    ulong compareDistance;
                    if((cr1 & DirectionDown) == 0)
                    {
                        if(compare > counter)
                        {
                            compareDistance = compare - counter;
                        }
                        else
                        {
                            compareDistance = updateDistance + compare;
                        }
                    }
                    else
                    {
                        if(compare < counter)
                        {
                            compareDistance = counter - compare;
                        }
                        else
                        {
                            compareDistance = updateDistance
                                + autoReloadActive - compare;
                        }
                    }
                    if(compareDistance != 0 && compareDistance < distance)
                    {
                        distance = compareDistance;
                    }
                }

                var divisor = (ulong)prescalerActive + 1;
                var cycles = distance * divisor;
                if(cycles <= prescalerPhase)
                {
                    cycles = 1;
                }
                else
                {
                    cycles -= prescalerPhase;
                }
                scheduledCounterTicks = distance;
                scheduledKernelCycles = cycles;
                eventTimer.Frequency = timerClockFrequency;
                eventTimer.Limit = cycles;
                eventTimer.ResetValue();
                eventTimer.Enabled = true;
            }

            private void OnScheduledEvent()
            {
                lock(locker)
                {
                    eventTimer.Enabled = false;
                    eventTimer.ClearInterrupt();
                    if(ObserveResetLocked())
                    {
                        return;
                    }
                    if(!ClockEnabledFromSourcesLocked())
                    {
                        lastObservedClockEnabled = false;
                        return;
                    }
                    prescalerPhase = 0;
                    AdvanceToScheduledEventLocked(scheduledCounterTicks);
                    ScheduleNextEventLocked();
                }
            }

            private void AdvanceToScheduledEventLocked(ulong ticks)
            {
                var updateDistance = DistanceToUpdateLocked();
                if(ticks >= updateDistance)
                {
                    // Compare flags at a wrap belong to the period that just
                    // completed. Snapshot them before UEV transfers ARR/CCR
                    // preloads, then reload a down-counter from the new ARR.
                    var overflowCompareFlags =
                        CompareFlagsAtOverflowLocked(autoReloadActive);
                    HandleNaturalOverflowLocked();
                    counter = (cr1 & DirectionDown) != 0
                        ? autoReloadActive
                        : 0;
                    status |= overflowCompareFlags;
                }
                else
                {
                    AdvanceCounterWithoutEventLocked(ticks);
                    SetCompareFlagsAtCurrentCountLocked();
                }
                UpdateInterruptsLocked();
            }

            private void HandleNaturalOverflowLocked()
            {
                var actualUpdate = true;
                if(variant.HasRepetition)
                {
                    if(repetitionCounter != 0)
                    {
                        repetitionCounter--;
                        actualUpdate = false;
                    }
                    else
                    {
                        repetitionCounter = repetitionPreload;
                    }
                }
                if(!actualUpdate || (cr1 & UpdateDisable) != 0)
                {
                    return;
                }
                TransferPreloadsLocked();
                status |= UpdateFlag;
                if((cr1 & OnePulseMode) != 0)
                {
                    cr1 &= ~CounterEnable;
                }
            }

            private void TransferPreloadsLocked()
            {
                prescalerActive = prescalerPreload;
                if((cr1 & AutoReloadPreloadEnable) != 0)
                {
                    autoReloadActive = EffectiveAutoReloadValueLocked(
                        autoReloadPreload);
                }
                for(var channel = 0; channel < variant.Channels; channel++)
                {
                    if(IsComparePreloadEnabledLocked(channel))
                    {
                        compareActive[channel] = EffectiveCompareValueLocked(
                            comparePreload[channel]);
                    }
                }
            }

            private uint CompareFlagsAtOverflowLocked(uint completedAutoReload)
            {
                var flags = 0U;
                var boundary = (cr1 & DirectionDown) != 0
                    ? completedAutoReload
                    : 0;
                for(var channel = 0; channel < variant.Channels; channel++)
                {
                    if(IsInputCaptureChannelLocked(channel))
                    {
                        continue;
                    }
                    var compare = compareActive[channel];
                    if(compare == boundary || compare > completedAutoReload)
                    {
                        flags |= StatusFlagForChannel(channel);
                    }
                }
                return flags;
            }

            private void SetCompareFlagsAtCurrentCountLocked()
            {
                for(var channel = 0; channel < variant.Channels; channel++)
                {
                    if(IsInputCaptureChannelLocked(channel))
                    {
                        continue;
                    }
                    var compare = compareActive[channel];
                    if(compare == counter)
                    {
                        status |= StatusFlagForChannel(channel);
                    }
                }
            }

            private void UpdateInterruptsLocked()
            {
                var updatePending = (status & UpdateFlag) != 0
                    && (dier & UpdateInterruptEnable) != 0;
                var captureComparePending = false;
                for(var channel = 0; channel < Math.Min(4,
                    variant.Channels); channel++)
                {
                    var interruptEnable =
                        CaptureCompareInterruptEnableForChannel(channel);
                    var interruptFlag = StatusFlagForChannel(channel);
                    // CCxOF lives eight bits above CCxIF in SR. It reports
                    // an overcapture, but it is not a level interrupt source
                    // of CCxIE by itself; only the corresponding CCxIF keeps
                    // the capture/compare IRQ asserted.
                    captureComparePending |=
                        (dier & interruptEnable) != 0
                        && (status & interruptFlag) != 0;
                }
                var commutationPending = (dier & CommutationInterruptEnable) != 0
                    && (status & CommutationFlag) != 0;
                var triggerPending = (dier & TriggerInterruptEnable) != 0
                    && (status & TriggerFlag) != 0;
                // BIF, B2IF and SBIF all share DIER.BIE. In particular,
                // DIER.UDE at bit 8 must never make SR.B2IF an interrupt.
                var breakPending = (dier & BreakInterruptEnable) != 0
                    && (status & AllBreakFlags) != 0;
                // Encoder/index events are an external-input gap, but retain
                // their documented TIM1/8 split-line routing if a future
                // frontend supplies the corresponding status flags.
                var indexTriggerPending = (status & dier
                    & IndexAndDirectionFlags) != 0;
                var indexBreakPending = (status & dier
                    & IndexErrorFlags) != 0;
                var pending = updatePending || captureComparePending
                    || commutationPending || triggerPending || breakPending
                    || indexTriggerPending || indexBreakPending;
                IRQ.Set(!variant.Advanced && pending);

                if(variant.Advanced)
                {
                    UpdateIRQ.Set(updatePending);
                    CaptureCompareIRQ.Set(captureComparePending);
                    TriggerCommutationIRQ.Set(commutationPending
                        || triggerPending || indexTriggerPending);
                    BreakIRQ.Set(breakPending || indexBreakPending);
                }
                else
                {
                    UpdateIRQ.Unset();
                    CaptureCompareIRQ.Unset();
                    TriggerCommutationIRQ.Unset();
                    BreakIRQ.Unset();
                }
            }

            private void CountUnsupportedInterruptConfigurationLocked()
            {
                var supported = UpdateInterruptEnable;
                for(var channel = 0; channel < Math.Min(4,
                    variant.Channels); channel++)
                {
                    supported |= 1U << (channel + 1);
                }
                if((dier & ~supported) != 0)
                {
                    unsupportedFeatureWriteCount++;
                }
            }

            private uint CounterReadValueLocked()
            {
                var result = counter & variant.CounterMask;
                if((cr1 & UpdateFlagRemap) != 0)
                {
                    result &= ~(1U << 31);
                    if((status & UpdateFlag) != 0)
                    {
                        result |= 1U << 31;
                    }
                }
                return result;
            }

            private uint AutoReloadReadValueLocked()
            {
                if(variant.ThirtyTwoBit)
                {
                    return autoReloadPreload;
                }
                return autoReloadPreload & ((cr1 & DitheringEnable) != 0
                    ? DitherStorageMask
                    : SixteenBitMask);
            }

            private uint CompareReadValueLocked(int channel)
            {
                if(variant.ThirtyTwoBit)
                {
                    return comparePreload[channel];
                }
                return comparePreload[channel]
                    & ((cr1 & DitheringEnable) != 0
                        ? DitherStorageMask
                        : SixteenBitMask);
            }

            private uint EffectiveAutoReloadValueLocked(uint value)
            {
                return variant.ThirtyTwoBit
                    ? value
                    : value & SixteenBitMask;
            }

            private uint EffectiveCompareValueLocked(uint value)
            {
                return variant.ThirtyTwoBit
                    ? value
                    : value & SixteenBitMask;
            }

            private ulong DistanceToUpdateLocked()
            {
                if((cr1 & DirectionDown) != 0)
                {
                    return (ulong)counter + 1;
                }
                if(counter <= autoReloadActive)
                {
                    return (ulong)autoReloadActive - counter + 1;
                }
                return 1;
            }

            private void AdvanceCounterWithoutEventLocked(ulong ticks)
            {
                if((cr1 & DirectionDown) != 0)
                {
                    counter = (uint)((ulong)counter - ticks)
                        & variant.CounterMask;
                }
                else
                {
                    counter = (uint)((ulong)counter + ticks)
                        & variant.CounterMask;
                }
            }

            private bool IsComparePreloadEnabledLocked(int channel)
            {
                long offset;
                int bit;
                if(channel < 2)
                {
                    offset = CaptureCompareMode1Offset;
                    bit = channel == 0 ? 3 : 11;
                }
                else if(channel < 4)
                {
                    offset = CaptureCompareMode2Offset;
                    bit = channel == 2 ? 3 : 11;
                }
                else
                {
                    offset = CaptureCompareMode3Offset;
                    bit = channel == 4 ? 3 : 11;
                }
                return (passthrough[offset / 4] & (1U << bit)) != 0;
            }

            private bool IsInputCaptureChannelLocked(int channel)
            {
                if(channel >= 4)
                {
                    return false;
                }
                var offset = channel < 2
                    ? CaptureCompareMode1Offset
                    : CaptureCompareMode2Offset;
                var shift = (channel & 1) == 0 ? 0 : 8;
                return ((passthrough[offset / 4] >> shift) & 0x3) != 0;
            }

            private uint ReadUnsupportedRegisterLocked(long offset)
            {
                if(IsImplementedPassthroughOffset(offset))
                {
                    return passthrough[offset / 4];
                }
                unsupportedRegisterAccessCount++;
                return 0;
            }

            private void WriteUnsupportedRegisterLocked(long offset,
                uint value, uint writeMask)
            {
                if(IsImplementedPassthroughOffset(offset))
                {
                    passthrough[offset / 4] = Merge(
                        passthrough[offset / 4], value, writeMask);
                    unsupportedFeatureWriteCount++;
                    return;
                }
                unsupportedRegisterAccessCount++;
            }

            private bool IsImplementedPassthroughOffset(long offset)
            {
                switch(offset)
                {
                case Control2Offset:
                    return true;
                case DeadTime2Offset:
                    return variant.Advanced || variant.HasRepetition;
                case EncoderControlOffset:
                    return variant.Advanced
                        || (variant.Number >= 2 && variant.Number <= 5);
                case TimerInputSelectionOffset:
                case AlternateFunction1Offset:
                case AlternateFunction2Offset:
                    return !variant.Basic;
                case Option1Offset:
                    return variant.Number == 16 || variant.Number == 17;
                case DmaControlOffset:
                case DmaAddressOffset:
                    return !variant.Basic;
                case SlaveModeControlOffset:
                    return !variant.Basic && variant.Number != 16
                        && variant.Number != 17;
                case CaptureCompareMode1Offset:
                case CaptureCompareEnableOffset:
                    return variant.Channels != 0;
                case CaptureCompareMode2Offset:
                    return variant.Channels >= 3;
                case BreakDeadTimeOffset:
                    return variant.Advanced || variant.HasRepetition;
                case Compare5Offset:
                case Compare6Offset:
                case CaptureCompareMode3Offset:
                    return variant.Advanced;
                default:
                    return false;
                }
            }

            private void SetPassthroughResetValuesLocked()
            {
                if(variant.Number == 1 || variant.Number == 8)
                {
                    passthrough[AlternateFunction1Offset / 4] = 1;
                    passthrough[AlternateFunction2Offset / 4] = 1;
                }
                else if(variant.Number == 15)
                {
                    passthrough[AlternateFunction1Offset / 4] = 1;
                }
                else if(variant.Number == 16 || variant.Number == 17)
                {
                    passthrough[AlternateFunction1Offset / 4] = 1;
                }
                // RM0456 overrides erroneous family SVD values: TIM16/17
                // DCR and DMAR both reset to zero.
                passthrough[DmaControlOffset / 4] = 0;
                passthrough[DmaAddressOffset / 4] = 0;
            }

            private bool ClockEnabledFromSourcesLocked()
            {
                return manualClockEnabled;
            }

            private bool ResetAssertedFromSourcesLocked()
            {
                return manualResetAsserted;
            }

            private void StopSchedulerLocked()
            {
                eventTimer.Enabled = false;
                eventTimer.ClearInterrupt();
                eventTimer.ResetValue();
                scheduledCounterTicks = 0;
                scheduledKernelCycles = 0;
            }

            private static int CompareChannel(long offset)
            {
                if(offset >= Compare1Offset && offset <= Compare4Offset
                    && ((offset - Compare1Offset) & 0x3) == 0)
                {
                    return (int)((offset - Compare1Offset) / 4);
                }
                if(offset == Compare5Offset)
                {
                    return 4;
                }
                if(offset == Compare6Offset)
                {
                    return 5;
                }
                return -1;
            }

            private static uint StatusFlagForChannel(int channel)
            {
                return channel < 4
                    ? 1U << (channel + 1)
                    : 1U << (channel + 12);
            }

            private static uint CaptureCompareInterruptEnableForChannel(
                int channel)
            {
                return 1U << (channel + 1);
            }

            private static uint Merge(uint oldValue, uint newValue,
                uint writeMask)
            {
                return (oldValue & ~writeMask) | (newValue & writeMask);
            }

            private readonly object locker = new object();
            private readonly Variant variant;
            private readonly LimitTimer eventTimer;
            private readonly uint[] comparePreload;
            private readonly uint[] compareActive;
            private readonly uint[] passthrough;
            private ulong timerClockFrequency;
            private bool manualClockEnabled;
            private bool manualResetAsserted;
            private bool lastObservedClockEnabled;
            private bool lastObservedResetAsserted;
            private uint cr1;
            private uint dier;
            private uint status;
            private uint counter;
            private uint prescalerPreload;
            private uint prescalerActive;
            private ulong prescalerPhase;
            private uint autoReloadPreload;
            private uint autoReloadActive;
            private uint repetitionPreload;
            private uint repetitionCounter;
            private ulong scheduledCounterTicks;
            private ulong scheduledKernelCycles;
            private ulong unsupportedFeatureWriteCount;
            private ulong unsupportedDitheringCount;
            private ulong unsupportedRegisterAccessCount;
        }

        private sealed class Variant
        {
            private Variant(int number, ulong nonSecureBase,
                bool apb2, int rccBit, bool thirtyTwoBit, int channels,
                bool basic, bool advanced, bool hasRepetition,
                uint repetitionMask, uint cr1Mask, uint dierMask,
                uint statusMask, uint egrMask, int globalIrq,
                int breakIrq = -1, int updateIrq = -1,
                int triggerIrq = -1, int captureCompareIrq = -1)
            {
                Number = number;
                NonSecureBase = nonSecureBase;
                Apb2 = apb2;
                ThirtyTwoBit = thirtyTwoBit;
                CounterWidth = thirtyTwoBit ? 32 : 16;
                CounterMask = thirtyTwoBit ? UInt32.MaxValue : SixteenBitMask;
                AutoReloadReset = CounterMask;
                Channels = channels;
                Basic = basic;
                Advanced = advanced;
                HasRepetition = hasRepetition;
                RepetitionMask = repetitionMask;
                Cr1Mask = cr1Mask;
                DierMask = dierMask;
                StatusMask = statusMask;
                EgrMask = egrMask;
                RccEnableOffset = apb2 ? RccApb2EnableOffset
                    : RccApb1EnableOffset;
                RccResetOffset = apb2 ? RccApb2ResetOffset
                    : RccApb1ResetOffset;
                RccEnableMask = 1U << rccBit;
                GlobalIrq = globalIrq;
                BreakIrq = breakIrq;
                UpdateIrq = updateIrq;
                TriggerIrq = triggerIrq;
                CaptureCompareIrq = captureCompareIrq;
            }

            public static Variant For(int number)
            {
                switch(number)
                {
                case 1:
                    return new Variant(1, 0x40012C00, true, 11,
                        false, 6, false, true, true, 0xFFFF,
                        0x1BFF, 0x00F07FFF, 0x00F33FFF, 0x1FF,
                        -1, 41, 42, 43, 44);
                case 2:
                    return General(2, 0x40000000, 0, 45);
                case 3:
                    return General(3, 0x40000400, 1, 46);
                case 4:
                    return General(4, 0x40000800, 2, 47);
                case 5:
                    return General(5, 0x40000C00, 3, 48);
                case 6:
                    return BasicTimer(6, 0x40001000, 4, 49);
                case 7:
                    return BasicTimer(7, 0x40001400, 5, 50);
                case 8:
                    return new Variant(8, 0x40013400, true, 13,
                        false, 6, false, true, true, 0xFFFF,
                        0x1BFF, 0x00F07FFF, 0x00F33FFF, 0x1FF,
                        -1, 51, 52, 53, 54);
                case 15:
                    return SmallAdvanced(15, 0x40014000, 16, 2,
                        0x63E7, 0x06E7, 0xE7, 69);
                case 16:
                    return SmallAdvanced(16, 0x40014400, 17, 1,
                        0x03A3, 0x02A3, 0xA3, 70);
                case 17:
                    return SmallAdvanced(17, 0x40014800, 18, 1,
                        0x03A3, 0x02A3, 0xA3, 71);
                default:
                    throw new ConstructionException(
                        "STM32U575 implements TIM1-8 and TIM15-17 only");
                }
            }

            private static Variant General(int number, ulong address,
                int rccBit, int irq)
            {
                return new Variant(number, address, false, rccBit,
                    true, 4, false, false, false, 0,
                    0x1BFF, 0x00F05F5F, 0x00F01E5F, 0x5F, irq);
            }

            private static Variant BasicTimer(int number, ulong address,
                int rccBit, int irq)
            {
                return new Variant(number, address, false, rccBit,
                    false, 0, true, false, false, 0,
                    0x188F, 0x0101, 0x0001, 0x1, irq);
            }

            private static Variant SmallAdvanced(int number, ulong address,
                int rccBit, int channels, uint dierMask, uint statusMask,
                uint egrMask, int irq)
            {
                return new Variant(number, address, true, rccBit,
                    false, channels, false, false, true, 0xFF,
                    0x1B8F, dierMask, statusMask, egrMask, irq);
            }

            public int Number { get; }
            public ulong NonSecureBase { get; }
            public bool Apb2 { get; }
            public bool ThirtyTwoBit { get; }
            public int CounterWidth { get; }
            public uint CounterMask { get; }
            public uint AutoReloadReset { get; }
            public int Channels { get; }
            public bool Basic { get; }
            public bool Advanced { get; }
            public bool HasRepetition { get; }
            public uint RepetitionMask { get; }
            public uint Cr1Mask { get; }
            public uint DierMask { get; }
            public uint StatusMask { get; }
            public uint EgrMask { get; }
            public long RccEnableOffset { get; }
            public long RccResetOffset { get; }
            public uint RccEnableMask { get; }
            public int GlobalIrq { get; }
            public int BreakIrq { get; }
            public int UpdateIrq { get; }
            public int TriggerIrq { get; }
            public int CaptureCompareIrq { get; }
        }

        private readonly Variant variant;
        private readonly TimerState state;
        private readonly bool secureAlias;

        // Optional exact-timestamp signal inputs. RCC register polling remains
        // available for standalone compatibility, while a full-chip platform
        // should wire these lines from its RCC model.
        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;

        private const long RegisterWindowSize = 0x400;
        private const ulong SecureAliasOffset = 0x10000000;
        private const long RccApb1ResetOffset = 0x74;
        private const long RccApb2ResetOffset = 0x7C;
        private const long RccApb1EnableOffset = 0x9C;
        private const long RccApb2EnableOffset = 0xA4;

        private const long Control1Offset = 0x00;
        private const long Control2Offset = 0x04;
        private const long SlaveModeControlOffset = 0x08;
        private const long InterruptEnableOffset = 0x0C;
        private const long StatusOffset = 0x10;
        private const long EventGenerationOffset = 0x14;
        private const long CaptureCompareMode1Offset = 0x18;
        private const long CaptureCompareMode2Offset = 0x1C;
        private const long CaptureCompareEnableOffset = 0x20;
        private const long CounterOffset = 0x24;
        private const long PrescalerOffset = 0x28;
        private const long AutoReloadOffset = 0x2C;
        private const long RepetitionOffset = 0x30;
        private const long Compare1Offset = 0x34;
        private const long Compare4Offset = 0x40;
        private const long BreakDeadTimeOffset = 0x44;
        private const long Compare5Offset = 0x48;
        private const long Compare6Offset = 0x4C;
        private const long CaptureCompareMode3Offset = 0x50;
        private const long DeadTime2Offset = 0x54;
        private const long EncoderControlOffset = 0x58;
        private const long TimerInputSelectionOffset = 0x5C;
        private const long AlternateFunction1Offset = 0x60;
        private const long AlternateFunction2Offset = 0x64;
        private const long Option1Offset = 0x68;
        private const long DmaControlOffset = 0x3DC;
        private const long DmaAddressOffset = 0x3E0;

        private const uint CounterEnable = 1U << 0;
        private const uint UpdateDisable = 1U << 1;
        private const uint UpdateRequestSource = 1U << 2;
        private const uint OnePulseMode = 1U << 3;
        private const uint DirectionDown = 1U << 4;
        private const uint AutoReloadPreloadEnable = 1U << 7;
        private const uint UpdateFlagRemap = 1U << 11;
        private const uint DitheringEnable = 1U << 12;
        // Edge-aligned up/down counting is modeled. Center-aligned modes are
        // retained for register fidelity but remain an explicit gap.
        private const uint UnsupportedCountModeMask = 0x60;
        private const uint UpdateInterruptEnable = 1U << 0;
        private const uint CommutationInterruptEnable = 1U << 5;
        private const uint TriggerInterruptEnable = 1U << 6;
        private const uint BreakInterruptEnable = 1U << 7;
        private const uint UpdateFlag = 1U << 0;
        private const uint CommutationFlag = 1U << 5;
        private const uint TriggerFlag = 1U << 6;
        private const uint AllBreakFlags = (1U << 7) | (1U << 8)
            | (1U << 13);
        private const uint IndexAndDirectionFlags = (1U << 20) | (1U << 21);
        private const uint IndexErrorFlags = (1U << 22) | (1U << 23);
        private const uint UpdateGeneration = 1U << 0;
        private const uint PrescalerMask = 0xFFFF;
        private const uint SixteenBitMask = 0xFFFF;
        private const uint DitherStorageMask = 0xFFFFF;
    }
}
