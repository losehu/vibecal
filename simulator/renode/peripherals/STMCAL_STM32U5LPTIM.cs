// STM32U575 LPTIM1/2/3/4 virtual-time behavioral model.
//
// Sources:
//   * RM0456 Rev 7, chapter 58
//   * STM32U575 CMSIS-SVD 2.2 and stm32u575xx.h
//   * AN4865 Rev 8, sections 4-6 (APB/kernel CDC timing)
//   * ES0499 Rev 12, section 2.17
//
// One state object represents one physical LPTIM. Secure and non-secure bus
// frontends share that state. No register read advances time: elapsed kernel
// cycles are taken exclusively from Renode's virtual clock. In particular,
// this is not the upstream STM32L0_LpTimer with U5 register names pasted on;
// U5's two channels, DIER/UE flags, repetition counter, CDC completion flags,
// delayed software start and documented silicon errata are handled here.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_LPTIM : IDoubleWordPeripheral,
        IKnownSize, IGPIOReceiver, ISTM32U5LPTIMClockConsumer
    {
        public STM32U5_LPTIM(IMachine machine, int timerNumber,
            ulong kernelClockFrequency = 1000000,
            ulong apbClockFrequency = 1000000,
            bool clockEnabled = false,
            bool secureAlias = true,
            STM32U5_LPTIM sharedTimer = null,
            ISTM32U5LPTIMClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            variant = Variant.For(timerNumber);
            this.secureAlias = secureAlias;
            if(sharedTimer != null)
            {
                if(sharedTimer.TimerNumber != timerNumber)
                {
                    throw new ConstructionException(
                        "STM32U5 LPTIM aliases must use the same timer number");
                }
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 LPTIM frontend may register an RCC clock provider");
                }
                state = sharedTimer.state;
            }
            else
            {
                if(clockProvider != null)
                {
                    kernelClockFrequency =
                        clockProvider.GetLPTIMKernelClockFrequency(timerNumber);
                    apbClockFrequency =
                        clockProvider.GetLPTIMApbClockFrequency(timerNumber);
                }
                state = new TimerState(machine, this, variant,
                    kernelClockFrequency, apbClockFrequency, clockEnabled);
                if(clockProvider != null)
                {
                    clockProvider.RegisterLPTIMClockConsumer(this);
                }
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            return state.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            state.Write(offset, value);
        }

        public void Reset()
        {
            state.Reset();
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
                state.RecordUnsupportedExternalSignal();
                break;
            }
        }

        public void UpdateKernelClockFrequency(ulong frequency)
        {
            state.UpdateKernelClockFrequency(frequency);
        }

        public void UpdateApbClockFrequency(ulong frequency)
        {
            state.UpdateApbClockFrequency(frequency);
        }

        public void SetClockEnabled(bool enabled)
        {
            state.SetClockEnabled(enabled);
        }

        public void SetReset(bool asserted)
        {
            state.SetReset(asserted);
        }

        public GPIO IRQ => state.IRQ;
        public GPIO Wakeup => state.Wakeup;
        public GPIO UpdateDMA => state.UpdateDMA;
        public GPIO Capture1DMA => state.Capture1DMA;
        public GPIO Capture2DMA => state.Capture2DMA;

        public int TimerNumber => variant.Number;
        public int LPTIMNumber => variant.Number;
        public int ChannelCount => variant.ChannelCount;
        public bool SupportsEncoder => variant.SupportsEncoder;
        public bool SupportsAutonomousMode => variant.SupportsAutonomousMode;
        public bool SecureAlias => secureAlias;
        public ulong ExpectedNonSecureBase => variant.NonSecureBase;
        public ulong ExpectedSecureBase => variant.NonSecureBase
            + SecureAliasOffset;
        public long RccEnableOffset => variant.RccEnableOffset;
        public uint RccEnableMask => variant.RccMask;
        public long RccResetOffset => variant.RccResetOffset;
        public uint RccResetMask => variant.RccMask;
        public string ApbClockDomain => variant.Number == 2
            ? "PCLK1" : "PCLK3";
        public long RccKernelClockSelectionOffset => variant.Number == 2
            ? RccClockSelection1Offset : RccClockSelection3Offset;
        public int RccKernelClockSelectionShift => variant.Number == 2
            ? 18 : (variant.Number == 1 ? 10 : 8);
        public uint RccKernelClockSelectionMask =>
            0x3U << RccKernelClockSelectionShift;
        public bool SharesKernelClockSelector => variant.Number >= 3;
        public int GlobalIrqNumber => variant.GlobalIrq;
        public int GpdmaCapture1Request => variant.GpdmaCapture1Request;
        public int GpdmaCapture2Request => variant.GpdmaCapture2Request;
        public int GpdmaUpdateRequest => variant.GpdmaUpdateRequest;
        public int LpdmaUpdateRequest => variant.LpdmaUpdateRequest;
        public uint StatusMask => variant.OutputStatusMask;
        public uint InterruptEnableMask => state.InterruptEnableMask;
        public uint ConfigurationMask => variant.ConfigurationMask;
        public uint Configuration2Mask => variant.Configuration2Mask;
        public uint CaptureCompareModeMask => variant.CaptureCompareModeMask;
        public ulong KernelClockFrequency => state.KernelClockFrequency;
        public ulong ApbClockFrequency => state.ApbClockFrequency;
        public uint ActivePrescalerDivider => state.ActivePrescalerDivider;
        public uint ActiveAutoReload => state.ActiveAutoReload;
        public uint ActiveCompare1 => state.ActiveCompare1;
        public uint ActiveCompare2 => state.ActiveCompare2;
        public uint ActiveRepetition => state.ActiveRepetition;
        public uint CurrentCounter => state.CurrentCounter;
        public bool Running => state.Running;
        public bool KernelEnabled => state.KernelEnabled;
        public ulong CompletedPeriodCount => state.CompletedPeriodCount;
        public ulong SynchronizationOverlapCount =>
            state.SynchronizationOverlapCount;
        public ulong InvalidProgrammingSequenceCount =>
            state.InvalidProgrammingSequenceCount;
        public ulong CounterReadCdcApproximationCount =>
            state.CounterReadCdcApproximationCount;
        public ulong UnsupportedExternalClockCount =>
            state.UnsupportedExternalClockCount;
        public ulong UnsupportedExternalTriggerCount =>
            state.UnsupportedExternalTriggerCount;
        public ulong UnsupportedEncoderCount => state.UnsupportedEncoderCount;
        public ulong UnsupportedCaptureCount => state.UnsupportedCaptureCount;
        public ulong UnsupportedWaveformCount => state.UnsupportedWaveformCount;
        public ulong UnsupportedRegisterAccessCount =>
            state.UnsupportedRegisterAccessCount;
        public ulong Es0499DierFlagClearCount =>
            state.Es0499DierFlagClearCount;
        public ulong Es0499DisableIrqRaceCount =>
            state.Es0499DisableIrqRaceCount;
        public ulong Es0499OneShotFlagRiskCount =>
            state.Es0499OneShotFlagRiskCount;
        public ulong RcrLateWriteRiskCount => state.RcrLateWriteRiskCount;
        public ulong BehavioralGapEventCount => state.BehavioralGapEventCount;
        public string TimingBoundary =>
            "AN4865 CDC is modeled as 2 APB + 3 kernel + 2 APB cycles; "
            + "RM0456 software start, enable and event-to-flag delays use "
            + "virtual clock edges; asynchronous inputs, capture/filtering, "
            + "encoder direction, output pad waveforms and Stop/debug clock "
            + "requests require external signal/power-domain models; ES0499 "
            + "2.17.1 and 2.17.2 occurrence windows are not publicly "
            + "characterized and are reported by risk counters";
        public long Size => RegisterWindowSize;

        void ISTM32U5LPTIMClockConsumer.UpdateLPTIMClockFrequencies(
            ulong kernelClockFrequency, ulong apbClockFrequency)
        {
            state.UpdateClockFrequencies(kernelClockFrequency,
                apbClockFrequency);
        }

        private sealed class TimerState
        {
            public TimerState(IMachine machine, IPeripheral owner,
                Variant variant, ulong kernelClockFrequency,
                ulong apbClockFrequency, bool clockEnabled)
            {
                this.variant = variant;
                this.kernelClockFrequency = kernelClockFrequency;
                this.apbClockFrequency = apbClockFrequency;
                manualClockEnabled = clockEnabled;

                IRQ = new GPIO();
                Wakeup = new GPIO();
                UpdateDMA = new GPIO();
                Capture1DMA = new GPIO();
                Capture2DMA = new GPIO();

                counterTimer = CreateTimer(machine, owner,
                    $"lptim{variant.Number}Counter", kernelClockFrequency,
                    OnCounterEvent);
                enableOperation = new KernelOperation(this, machine, owner,
                    $"lptim{variant.Number}Enable", OnEnableCompleted);
                startOperation = new KernelOperation(this, machine, owner,
                    $"lptim{variant.Number}Start", OnStartCompleted);
                counterResetOperation = new KernelOperation(this, machine,
                    owner, $"lptim{variant.Number}CounterReset",
                    OnCounterResetCompleted);

                arrTransfer = new CdcTransfer(this, machine, owner,
                    $"lptim{variant.Number}Arr", OnArrTransferCompleted);
                compare1Transfer = new CdcTransfer(this, machine, owner,
                    $"lptim{variant.Number}Compare1",
                    OnCompare1TransferCompleted);
                compare2Transfer = new CdcTransfer(this, machine, owner,
                    $"lptim{variant.Number}Compare2",
                    OnCompare2TransferCompleted);
                repetitionTransfer = new CdcTransfer(this, machine, owner,
                    $"lptim{variant.Number}Repetition",
                    OnRepetitionTransferCompleted);
                dierTransfer = new CdcTransfer(this, machine, owner,
                    $"lptim{variant.Number}Dier", OnDierTransferCompleted);
                transfers = new[]
                {
                    arrTransfer, compare1Transfer, compare2Transfer,
                    repetitionTransfer, dierTransfer,
                };
                operations = new[]
                {
                    enableOperation, startOperation, counterResetOperation,
                };
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    resetAsserted = false;
                    ResetRegistersLocked();
                }
            }

            public uint Read(long offset)
            {
                lock(locker)
                {
                    if(!ValidOffset(offset))
                    {
                        unsupportedRegisterAccessCount++;
                        return 0;
                    }
                    SynchronizeCounterLocked();
                    switch(offset)
                    {
                    case InterruptStatusOffset:
                        return status & EffectiveStatusMaskLocked();
                    case InterruptClearOffset:
                        return 0;
                    case InterruptEnableOffset:
                        return dierBus & DierMaskLocked();
                    case ConfigurationOffset:
                        return configuration;
                    case ControlOffset:
                        return control;
                    case Compare1Offset:
                        return compare1Bus;
                    case AutoReloadOffset:
                        return autoReloadBus;
                    case CounterOffset:
                        var result = counter;
                        if(CounterCanRunLocked())
                        {
                            counterReadCdcApproximationCount++;
                        }
                        if((control & ResetAfterRead) != 0)
                        {
                            counter = 0;
                            prescalerPhase = 0;
                            ScheduleCounterLocked();
                        }
                        return result;
                    case Configuration2Offset:
                        return configuration2;
                    case RepetitionOffset:
                        return repetitionBus;
                    case CaptureCompareModeOffset:
                        return captureCompareMode;
                    case Compare2Offset:
                        return variant.ChannelCount >= 2
                            ? compare2Bus
                            : ReadReservedLocked();
                    default:
                        return ReadReservedLocked();
                    }
                }
            }

            public void Write(long offset, uint value)
            {
                lock(locker)
                {
                    if(!ValidOffset(offset))
                    {
                        unsupportedRegisterAccessCount++;
                        return;
                    }
                    SynchronizeCounterLocked();
                    if(resetAsserted || !manualClockEnabled)
                    {
                        invalidProgrammingSequenceCount++;
                        return;
                    }
                    switch(offset)
                    {
                    case InterruptStatusOffset:
                        unsupportedRegisterAccessCount++;
                        break;
                    case InterruptClearOffset:
                        status &= ~(value & EffectiveStatusMaskLocked());
                        UpdateOutputsLocked();
                        break;
                    case InterruptEnableOffset:
                        WriteInterruptEnableLocked(value);
                        break;
                    case ConfigurationOffset:
                        WriteConfigurationLocked(value);
                        break;
                    case ControlOffset:
                        WriteControlLocked(value);
                        break;
                    case Compare1Offset:
                        WriteCompareLocked(channel: 0, value);
                        break;
                    case AutoReloadOffset:
                        WriteAutoReloadLocked(value);
                        break;
                    case CounterOffset:
                        unsupportedRegisterAccessCount++;
                        break;
                    case Configuration2Offset:
                        configuration2 = value
                            & variant.Configuration2Mask;
                        CountUnsupportedInputMuxLocked(value);
                        break;
                    case RepetitionOffset:
                        WriteRepetitionLocked(value);
                        break;
                    case CaptureCompareModeOffset:
                        WriteCaptureCompareModeLocked(value);
                        break;
                    case Compare2Offset:
                        if(variant.ChannelCount >= 2)
                        {
                            WriteCompareLocked(channel: 1, value);
                        }
                        else
                        {
                            unsupportedRegisterAccessCount++;
                        }
                        break;
                    default:
                        unsupportedRegisterAccessCount++;
                        break;
                    }
                    ScheduleCounterLocked();
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    if(manualClockEnabled == enabled)
                    {
                        return;
                    }
                    SynchronizeCounterLocked();
                    manualClockEnabled = enabled;
                    ApplyClockGateLocked();
                }
            }

            public void SetReset(bool asserted)
            {
                lock(locker)
                {
                    if(asserted == resetAsserted)
                    {
                        return;
                    }
                    SynchronizeCounterLocked();
                    resetAsserted = asserted;
                    if(asserted)
                    {
                        ResetRegistersLocked();
                        resetAsserted = true;
                    }
                    else
                    {
                        ApplyClockGateLocked();
                    }
                }
            }

            public void UpdateKernelClockFrequency(ulong frequency)
            {
                lock(locker)
                {
                    SynchronizeCounterLocked();
                    kernelClockFrequency = frequency;
                    if(frequency != 0)
                    {
                        counterTimer.Frequency = frequency;
                        foreach(var transfer in transfers)
                        {
                            transfer.UpdateKernelFrequency(frequency);
                        }
                        foreach(var operation in operations)
                        {
                            operation.UpdateFrequency(frequency);
                        }
                    }
                    ApplyClockGateLocked();
                }
            }

            public void UpdateClockFrequencies(ulong kernelFrequency,
                ulong apbFrequency)
            {
                lock(locker)
                {
                    SynchronizeCounterLocked();
                    kernelClockFrequency = kernelFrequency;
                    apbClockFrequency = apbFrequency;
                    if(kernelFrequency != 0)
                    {
                        counterTimer.Frequency = kernelFrequency;
                        foreach(var transfer in transfers)
                        {
                            transfer.UpdateKernelFrequency(kernelFrequency);
                        }
                        foreach(var operation in operations)
                        {
                            operation.UpdateFrequency(kernelFrequency);
                        }
                    }
                    if(apbFrequency != 0)
                    {
                        foreach(var transfer in transfers)
                        {
                            transfer.UpdateApbFrequency(apbFrequency);
                        }
                    }
                    ApplyClockGateLocked();
                }
            }

            public void UpdateApbClockFrequency(ulong frequency)
            {
                lock(locker)
                {
                    apbClockFrequency = frequency;
                    if(frequency != 0)
                    {
                        foreach(var transfer in transfers)
                        {
                            transfer.UpdateApbFrequency(frequency);
                        }
                    }
                    ApplyClockGateLocked();
                }
            }

            public void RecordUnsupportedExternalSignal()
            {
                lock(locker)
                {
                    unsupportedExternalSignalCount++;
                }
            }

            public ulong KernelClockFrequency
            {
                get { lock(locker) { return kernelClockFrequency; } }
            }

            public ulong ApbClockFrequency
            {
                get { lock(locker) { return apbClockFrequency; } }
            }

            public uint ActivePrescalerDivider
            {
                get
                {
                    lock(locker)
                    {
                        return 1U << (int)((configuration
                            & PrescalerMask) >> PrescalerShift);
                    }
                }
            }

            public uint ActiveAutoReload
            {
                get { lock(locker) { return autoReloadActive; } }
            }

            public uint ActiveCompare1
            {
                get { lock(locker) { return compare1Active; } }
            }

            public uint ActiveCompare2
            {
                get { lock(locker) { return compare2Active; } }
            }

            public uint ActiveRepetition
            {
                get { lock(locker) { return repetitionActive; } }
            }

            public uint CurrentCounter
            {
                get
                {
                    lock(locker)
                    {
                        SynchronizeCounterLocked();
                        return counter;
                    }
                }
            }

            public bool Running
            {
                get { lock(locker) { return running; } }
            }

            public bool KernelEnabled
            {
                get { lock(locker) { return kernelEnabled; } }
            }

            public uint InterruptEnableMask
            {
                get { lock(locker) { return DierMaskLocked(); } }
            }

            public ulong CompletedPeriodCount
            {
                get { lock(locker) { return completedPeriodCount; } }
            }

            public ulong SynchronizationOverlapCount
            {
                get { lock(locker) { return synchronizationOverlapCount; } }
            }

            public ulong InvalidProgrammingSequenceCount
            {
                get { lock(locker) { return invalidProgrammingSequenceCount; } }
            }

            public ulong CounterReadCdcApproximationCount
            {
                get { lock(locker) { return counterReadCdcApproximationCount; } }
            }

            public ulong UnsupportedExternalClockCount
            {
                get { lock(locker) { return unsupportedExternalClockCount; } }
            }

            public ulong UnsupportedExternalTriggerCount
            {
                get { lock(locker) { return unsupportedExternalTriggerCount; } }
            }

            public ulong UnsupportedEncoderCount
            {
                get { lock(locker) { return unsupportedEncoderCount; } }
            }

            public ulong UnsupportedCaptureCount
            {
                get { lock(locker) { return unsupportedCaptureCount; } }
            }

            public ulong UnsupportedWaveformCount
            {
                get { lock(locker) { return unsupportedWaveformCount; } }
            }

            public ulong UnsupportedRegisterAccessCount
            {
                get { lock(locker) { return unsupportedRegisterAccessCount; } }
            }

            public ulong Es0499DierFlagClearCount
            {
                get { lock(locker) { return es0499DierFlagClearCount; } }
            }

            public ulong Es0499DisableIrqRaceCount
            {
                get { lock(locker) { return es0499DisableIrqRaceCount; } }
            }

            public ulong Es0499OneShotFlagRiskCount
            {
                get { lock(locker) { return es0499OneShotFlagRiskCount; } }
            }

            public ulong RcrLateWriteRiskCount
            {
                get { lock(locker) { return rcrLateWriteRiskCount; } }
            }

            public ulong BehavioralGapEventCount
            {
                get
                {
                    lock(locker)
                    {
                        return synchronizationOverlapCount
                            + invalidProgrammingSequenceCount
                            + counterReadCdcApproximationCount
                            + unsupportedExternalClockCount
                            + unsupportedExternalTriggerCount
                            + unsupportedEncoderCount
                            + unsupportedCaptureCount
                            + unsupportedWaveformCount
                            + unsupportedExternalSignalCount
                            + unsupportedRegisterAccessCount
                            + es0499DisableIrqRaceCount
                            + es0499OneShotFlagRiskCount
                            + rcrLateWriteRiskCount;
                    }
                }
            }

            public GPIO IRQ { get; }
            public GPIO Wakeup { get; }
            public GPIO UpdateDMA { get; }
            public GPIO Capture1DMA { get; }
            public GPIO Capture2DMA { get; }

            private void ResetRegistersLocked()
            {
                StopCounterTimerLocked();
                foreach(var transfer in transfers)
                {
                    transfer.Cancel();
                }
                foreach(var operation in operations)
                {
                    operation.Cancel();
                }
                status = 0;
                dierBus = 0;
                dierActive = 0;
                pendingDierValue = 0;
                configuration = 0;
                configuration2 = 0;
                captureCompareMode = 0;
                control = 0;
                autoReloadBus = 1;
                autoReloadShadow = 1;
                autoReloadActive = 1;
                compare1Bus = 0;
                compare1Shadow = 0;
                compare1Active = 0;
                compare2Bus = 0;
                compare2Shadow = 0;
                compare2Active = 0;
                repetitionBus = 0;
                repetitionShadow = 0;
                repetitionActive = 0;
                repetitionCounter = 0;
                counter = 0;
                prescalerPhase = 0;
                scheduledCounterTicks = 0;
                running = false;
                singleMode = false;
                kernelEnabled = false;
                pendingStartSingle = false;
                completedPeriodCount = 0;
                synchronizationOverlapCount = 0;
                invalidProgrammingSequenceCount = 0;
                counterReadCdcApproximationCount = 0;
                unsupportedExternalClockCount = 0;
                unsupportedExternalTriggerCount = 0;
                unsupportedEncoderCount = 0;
                unsupportedCaptureCount = 0;
                unsupportedWaveformCount = 0;
                unsupportedExternalSignalCount = 0;
                unsupportedRegisterAccessCount = 0;
                es0499DierFlagClearCount = 0;
                es0499DisableIrqRaceCount = 0;
                es0499OneShotFlagRiskCount = 0;
                rcrLateWriteRiskCount = 0;
                UpdateOutputsLocked();
            }

            private void WriteInterruptEnableLocked(uint value)
            {
                if((control & Enable) == 0)
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }
                if(dierTransfer.Busy)
                {
                    synchronizationOverlapCount++;
                    return;
                }
                pendingDierValue = value & DierMaskLocked();
                dierBus = pendingDierValue;
                dierTransfer.Start();
            }

            private void WriteConfigurationLocked(uint value)
            {
                if((control & Enable) != 0)
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }
                var old = configuration;
                configuration = value & variant.ConfigurationMask;
                if((configuration & (ClockSelect | CountExternalMode)) != 0
                    && (old & (ClockSelect | CountExternalMode)) == 0)
                {
                    unsupportedExternalClockCount++;
                }
                if((configuration & TriggerEnableMask) != 0
                    && (old & TriggerEnableMask) == 0)
                {
                    unsupportedExternalTriggerCount++;
                }
                if((configuration & EncoderEnable) != 0
                    && (old & EncoderEnable) == 0)
                {
                    unsupportedEncoderCount++;
                }
                if((configuration & (WaveformShape | WaveformPolarity)) != 0
                    && (old & (WaveformShape | WaveformPolarity)) == 0)
                {
                    unsupportedWaveformCount++;
                }
            }

            private void WriteControlLocked(uint value)
            {
                value &= ControlMask;
                var oldEnable = (control & Enable) != 0;
                var requestedEnable = (value & Enable) != 0;

                if(oldEnable && !requestedEnable)
                {
                    if((status & dierActive & InterruptBitsMask) != 0)
                    {
                        // ES0499 2.17.1 gives no digital occurrence window.
                        es0499DisableIrqRaceCount++;
                    }
                    control = 0;
                    running = false;
                    kernelEnabled = false;
                    enableOperation.Cancel();
                    startOperation.Cancel();
                    counterResetOperation.Cancel();
                    StopCounterTimerLocked();
                    UpdateOutputsLocked();
                    return;
                }

                if(!oldEnable && requestedEnable)
                {
                    control |= Enable;
                    control &= ~ResetAfterRead;
                    enableOperation.Start(EnableDelayKernelCycles);
                }
                else if(oldEnable)
                {
                    if((value & ResetAfterRead) != 0)
                    {
                        control |= ResetAfterRead;
                    }
                    else
                    {
                        control &= ~ResetAfterRead;
                    }
                }

                var commandsAllowed = oldEnable;
                if(!commandsAllowed
                    && (value & (SingleStart | ContinuousStart
                        | CounterReset)) != 0)
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }

                if((value & CounterReset) != 0)
                {
                    if(counterResetOperation.Busy)
                    {
                        invalidProgrammingSequenceCount++;
                    }
                    else
                    {
                        control |= CounterReset;
                        counterResetOperation.Start(
                            CounterResetDelayKernelCycles);
                    }
                }

                var requestedStarts = value
                    & (SingleStart | ContinuousStart);
                if(requestedStarts == (SingleStart | ContinuousStart))
                {
                    invalidProgrammingSequenceCount++;
                    requestedStarts = ContinuousStart;
                }
                if(requestedStarts != 0)
                {
                    if(startOperation.Busy)
                    {
                        invalidProgrammingSequenceCount++;
                        return;
                    }
                    pendingStartSingle = requestedStarts == SingleStart;
                    control |= requestedStarts;
                    startOperation.Start(StartDelayKernelCycles);
                }
            }

            private void WriteAutoReloadLocked(uint value)
            {
                if((control & Enable) == 0)
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }
                if(arrTransfer.Busy)
                {
                    synchronizationOverlapCount++;
                    return;
                }
                autoReloadBus = value & SixteenBitMask;
                // RM0456: any ARR bus write acknowledges UE, including DMA.
                status &= ~UpdateEvent;
                arrTransfer.Start();
                UpdateOutputsLocked();
            }

            private void WriteCompareLocked(int channel, uint value)
            {
                if((control & Enable) == 0)
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }
                if(channel == 0)
                {
                    if(IsCaptureChannelLocked(0))
                    {
                        invalidProgrammingSequenceCount++;
                        return;
                    }
                    if(compare1Transfer.Busy)
                    {
                        synchronizationOverlapCount++;
                        return;
                    }
                    compare1Bus = value & SixteenBitMask;
                    compare1Transfer.Start();
                    return;
                }
                if(IsCaptureChannelLocked(1))
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }
                if(compare2Transfer.Busy)
                {
                    synchronizationOverlapCount++;
                    return;
                }
                compare2Bus = value & SixteenBitMask;
                compare2Transfer.Start();
            }

            private void WriteRepetitionLocked(uint value)
            {
                if((control & Enable) == 0)
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }
                if(repetitionTransfer.Busy)
                {
                    synchronizationOverlapCount++;
                    return;
                }
                if(running && (configuration & PreloadEnable) == 0
                    && DistanceToWrapLocked() < MinimumSafeRcrWriteTicks)
                {
                    rcrLateWriteRiskCount++;
                }
                repetitionBus = value & RepetitionMask;
                repetitionTransfer.Start();
            }

            private void WriteCaptureCompareModeLocked(uint value)
            {
                if(variant.ChannelCount == 0)
                {
                    unsupportedRegisterAccessCount++;
                    return;
                }
                var masked = value & variant.CaptureCompareModeMask;
                for(var channel = 0; channel < variant.ChannelCount;
                    channel++)
                {
                    var shift = channel * 16;
                    var oldField = (captureCompareMode >> shift) & 0xFFFF;
                    var newField = (masked >> shift) & 0xFFFF;
                    if((oldField & ChannelEnable) != 0
                        && ((oldField ^ newField)
                            & ChannelConfigurationWhileEnabledMask) != 0)
                    {
                        invalidProgrammingSequenceCount++;
                        newField = (newField
                            & ~ChannelConfigurationWhileEnabledMask)
                            | (oldField
                                & ChannelConfigurationWhileEnabledMask);
                    }
                    masked = (masked & ~(0xFFFFU << shift))
                        | (newField << shift);
                    if((newField & ChannelSelectCapture) != 0
                        && (oldField & ChannelSelectCapture) == 0)
                    {
                        unsupportedCaptureCount++;
                    }
                    if((newField & ChannelEnable) != 0
                        && (oldField & ChannelEnable) == 0
                        && (newField & ChannelSelectCapture) == 0)
                    {
                        unsupportedWaveformCount++;
                    }
                }
                captureCompareMode = masked;
                dierBus &= DierMaskLocked();
                dierActive &= DierMaskLocked();
                status &= EffectiveStatusMaskLocked();
                UpdateOutputsLocked();
            }

            private void CountUnsupportedInputMuxLocked(uint value)
            {
                if((value & ~variant.Configuration2Mask) != 0)
                {
                    unsupportedExternalSignalCount++;
                }
                if((configuration2 & variant.Configuration2Mask) != 0)
                {
                    unsupportedExternalSignalCount++;
                }
            }

            private void OnEnableCompleted()
            {
                if((control & Enable) == 0)
                {
                    return;
                }
                kernelEnabled = true;
                ScheduleCounterLocked();
            }

            private void OnStartCompleted()
            {
                SynchronizeCounterLocked();
                control &= ~(SingleStart | ContinuousStart);
                if((control & Enable) == 0 || !kernelEnabled)
                {
                    invalidProgrammingSequenceCount++;
                    return;
                }
                if((configuration & TriggerEnableMask) != 0)
                {
                    // The command arms hardware trigger mode. No trigger
                    // frontend is wired in this standalone first stage.
                    unsupportedExternalTriggerCount++;
                    return;
                }
                if((configuration & (ClockSelect | CountExternalMode
                    | EncoderEnable)) != 0)
                {
                    unsupportedExternalClockCount++;
                    return;
                }
                singleMode = pendingStartSingle;
                if(!running)
                {
                    repetitionCounter = repetitionActive;
                    prescalerPhase = 0;
                }
                running = true;
                ValidatePeriodLocked();
                ScheduleCounterLocked();
            }

            private void OnCounterResetCompleted()
            {
                SynchronizeCounterLocked();
                control &= ~CounterReset;
                counter = 0;
                prescalerPhase = 0;
                ScheduleCounterLocked();
            }

            private void OnArrTransferCompleted()
            {
                // This callback is asynchronous to the counter event timer.
                // Account for all kernel edges elapsed up to this exact
                // virtual timestamp before changing the active comparator.
                SynchronizeCounterLocked();
                autoReloadShadow = autoReloadBus;
                if(!running || (configuration & PreloadEnable) == 0)
                {
                    autoReloadActive = autoReloadShadow;
                }
                status |= AutoReloadWriteOk;
                ValidatePeriodLocked();
                UpdateOutputsLocked();
                ScheduleCounterLocked();
            }

            private void OnCompare1TransferCompleted()
            {
                SynchronizeCounterLocked();
                compare1Shadow = compare1Bus;
                if(!running || (configuration & PreloadEnable) == 0)
                {
                    compare1Active = compare1Shadow;
                }
                status |= Compare1WriteOk;
                ValidatePeriodLocked();
                UpdateOutputsLocked();
                ScheduleCounterLocked();
            }

            private void OnCompare2TransferCompleted()
            {
                SynchronizeCounterLocked();
                compare2Shadow = compare2Bus;
                if(!running || (configuration & PreloadEnable) == 0)
                {
                    compare2Active = compare2Shadow;
                }
                status |= Compare2WriteOk;
                ValidatePeriodLocked();
                UpdateOutputsLocked();
                ScheduleCounterLocked();
            }

            private void OnRepetitionTransferCompleted()
            {
                repetitionShadow = repetitionBus;
                if(!running || (configuration & PreloadEnable) == 0)
                {
                    repetitionActive = repetitionShadow;
                    if(!running)
                    {
                        repetitionCounter = repetitionActive;
                    }
                }
                status |= RepetitionWriteOk;
                UpdateOutputsLocked();
            }

            private void OnDierTransferCompleted()
            {
                var newValue = pendingDierValue & DierMaskLocked();
                var changedInterrupts = (dierActive ^ newValue)
                    & InterruptBitsMask;
                var cleared = status & changedInterrupts;
                if(cleared != 0)
                {
                    // ES0499 2.17.3: changing an IE bit clears its flag.
                    status &= ~changedInterrupts;
                    es0499DierFlagClearCount += PopCount(cleared);
                }
                dierActive = newValue;
                dierBus = newValue;
                status |= InterruptEnableWriteOk;
                UpdateOutputsLocked();
            }

            private void OnCounterEvent()
            {
                lock(locker)
                {
                    counterTimer.Enabled = false;
                    counterTimer.ClearInterrupt();
                    if(!CounterCanRunLocked())
                    {
                        return;
                    }
                    prescalerPhase = 0;
                    AdvanceCounterToEventLocked(scheduledCounterTicks);
                    ScheduleCounterLocked();
                }
            }

            private void SynchronizeCounterLocked()
            {
                if(!counterTimer.Enabled)
                {
                    return;
                }
                var elapsedCycles = counterTimer.Value;
                if(elapsedCycles == 0)
                {
                    return;
                }
                counterTimer.Enabled = false;
                counterTimer.ClearInterrupt();
                var divider = (ulong)PrescalerDividerLocked();
                var accumulated = prescalerPhase + elapsedCycles;
                var ticks = accumulated / divider;
                prescalerPhase = accumulated % divider;
                if(ticks >= scheduledCounterTicks
                    && scheduledCounterTicks != 0)
                {
                    prescalerPhase = 0;
                    AdvanceCounterToEventLocked(scheduledCounterTicks);
                }
                else if(ticks != 0)
                {
                    counter = (uint)((counter + ticks)
                        & SixteenBitMask);
                }
                ScheduleCounterLocked();
            }

            private void ScheduleCounterLocked()
            {
                StopCounterTimerLocked();
                if(!CounterCanRunLocked())
                {
                    return;
                }
                var distance = DistanceToWrapLocked();
                distance = Math.Min(distance,
                    DistanceToCompareFlagLocked(compare1Active));
                if(variant.ChannelCount >= 2)
                {
                    distance = Math.Min(distance,
                        DistanceToCompareFlagLocked(compare2Active));
                }
                if(distance == 0 || distance == UInt64.MaxValue)
                {
                    return;
                }
                var divider = (ulong)PrescalerDividerLocked();
                var cycles = distance * divider;
                cycles = cycles > prescalerPhase
                    ? cycles - prescalerPhase
                    : 1;
                scheduledCounterTicks = distance;
                counterTimer.Frequency = kernelClockFrequency;
                counterTimer.Limit = cycles;
                counterTimer.ResetValue();
                counterTimer.Enabled = true;
            }

            private void AdvanceCounterToEventLocked(ulong ticks)
            {
                var completedAutoReload = autoReloadActive;
                var wrapDistance = DistanceToWrapLocked();
                if(ticks >= wrapDistance)
                {
                    counter = 0;
                    completedPeriodCount++;
                    status |= AutoReloadMatch;
                    if(compare1Active == completedAutoReload)
                    {
                        status |= Compare1Match;
                    }
                    if(variant.ChannelCount >= 2
                        && compare2Active == completedAutoReload)
                    {
                        status |= Compare2Match;
                    }
                    HandlePeriodBoundaryLocked();
                }
                else
                {
                    counter = (uint)(counter + ticks) & SixteenBitMask;
                    if(compare1Active < autoReloadActive
                        && counter == compare1Active + 1)
                    {
                        status |= Compare1Match;
                    }
                    if(variant.ChannelCount >= 2
                        && compare2Active < autoReloadActive
                        && counter == compare2Active + 1)
                    {
                        status |= Compare2Match;
                    }
                }
                UpdateOutputsLocked();
            }

            private void HandlePeriodBoundaryLocked()
            {
                if(repetitionCounter != 0)
                {
                    repetitionCounter--;
                    return;
                }

                if((configuration & PreloadEnable) != 0)
                {
                    autoReloadActive = autoReloadShadow;
                    compare1Active = compare1Shadow;
                    compare2Active = compare2Shadow;
                    repetitionActive = repetitionShadow;
                }
                repetitionCounter = repetitionActive;
                status |= UpdateEvent;

                if(singleMode)
                {
                    RecordEs0499OneShotRiskLocked();
                    running = false;
                }
            }

            private void RecordEs0499OneShotRiskLocked()
            {
                if((repetitionActive & 1) == 0
                    || apbClockFrequency >= kernelClockFrequency)
                {
                    return;
                }
                if(apbClockFrequency == 0)
                {
                    // This is the limiting APB < kernel/2 case: every finite
                    // ARR/CMP value lies in the documented risk region.
                    es0499OneShotFlagRiskCount++;
                    return;
                }
                var threshold = (kernelClockFrequency
                    + (2 * apbClockFrequency) - 1)
                    / (2 * apbClockFrequency);
                if(autoReloadActive < threshold
                    || compare1Active < threshold
                    || (variant.ChannelCount >= 2
                        && compare2Active < threshold))
                {
                    // ES0499 describes a chance of missing ARRM/CMPM but
                    // publishes no probability or vulnerable phase window.
                    // Preserve logical flags and report the silicon risk.
                    es0499OneShotFlagRiskCount++;
                }
            }

            private void ValidatePeriodLocked()
            {
                if(compare1Active >= autoReloadActive
                    || (variant.ChannelCount >= 2
                        && compare2Active >= autoReloadActive))
                {
                    invalidProgrammingSequenceCount++;
                }
            }

            private ulong DistanceToWrapLocked()
            {
                return counter <= autoReloadActive
                    ? (ulong)autoReloadActive - counter + 1
                    : 1;
            }

            private ulong DistanceToCompareFlagLocked(uint compare)
            {
                if(compare > autoReloadActive)
                {
                    return UInt64.MaxValue;
                }
                var target = compare == autoReloadActive
                    ? 0U
                    : compare + 1;
                if(target > counter)
                {
                    return target - counter;
                }
                return DistanceToWrapLocked() + target;
            }

            private bool CounterCanRunLocked()
            {
                return manualClockEnabled && !resetAsserted
                    && kernelClockFrequency != 0
                    && kernelEnabled && running
                    && (control & Enable) != 0
                    && (configuration & (ClockSelect | CountExternalMode
                        | EncoderEnable | TriggerEnableMask)) == 0;
            }

            private uint PrescalerDividerLocked()
            {
                return 1U << (int)((configuration & PrescalerMask)
                    >> PrescalerShift);
            }

            private void TransferClockGateLocked(bool enabled)
            {
                foreach(var transfer in transfers)
                {
                    transfer.SetClockEnabled(enabled);
                }
                foreach(var operation in operations)
                {
                    operation.SetClockEnabled(enabled);
                }
            }

            private void ApplyClockGateLocked()
            {
                var enabled = manualClockEnabled && !resetAsserted;
                TransferClockGateLocked(enabled);
                if(enabled)
                {
                    ScheduleCounterLocked();
                }
                else
                {
                    counterTimer.Enabled = false;
                }
            }

            private void StopCounterTimerLocked()
            {
                counterTimer.Enabled = false;
                counterTimer.ClearInterrupt();
                counterTimer.ResetValue();
                scheduledCounterTicks = 0;
            }

            private void UpdateOutputsLocked()
            {
                var pending = (status & dierActive
                    & InterruptBitsMask) != 0;
                IRQ.Set(pending);
                Wakeup.Set(pending);

                var channelEnabled = variant.ChannelCount != 0
                    && ((captureCompareMode & ChannelEnable) != 0
                        || (captureCompareMode
                            & (ChannelEnable << 16)) != 0);
                var updateDma = (control & Enable) != 0
                    && channelEnabled
                    && (dierActive & UpdateDmaEnable) != 0
                    && (status & UpdateEvent) != 0;
                UpdateDMA.Set(updateDma);

                // Input capture edges are an explicit frontend gap. Never
                // synthesize DMA requests from output compare events.
                Capture1DMA.Unset();
                Capture2DMA.Unset();
            }

            private uint EffectiveStatusMaskLocked()
            {
                var mask = variant.OutputStatusMask;
                if(IsCaptureChannelLocked(0))
                {
                    mask &= ~Compare1WriteOk;
                    mask |= Capture1Overrun;
                }
                if(variant.ChannelCount >= 2
                    && IsCaptureChannelLocked(1))
                {
                    mask &= ~Compare2WriteOk;
                    mask |= Capture2Overrun;
                }
                return mask;
            }

            private uint DierMaskLocked()
            {
                var mask = variant.OutputDierMask;
                if(IsCaptureChannelLocked(0))
                {
                    mask &= ~Compare1WriteOk;
                    mask |= Capture1Overrun | Capture1DmaEnable;
                }
                if(variant.ChannelCount >= 2
                    && IsCaptureChannelLocked(1))
                {
                    mask &= ~Compare2WriteOk;
                    mask |= Capture2Overrun | Capture2DmaEnable;
                }
                return mask;
            }

            private bool IsCaptureChannelLocked(int channel)
            {
                if(channel >= variant.ChannelCount)
                {
                    return false;
                }
                return (captureCompareMode
                    & (ChannelSelectCapture << (channel * 16))) != 0;
            }

            private uint ReadReservedLocked()
            {
                unsupportedRegisterAccessCount++;
                return 0;
            }

            private static bool ValidOffset(long offset)
            {
                return offset >= 0 && offset < RegisterWindowSize
                    && (offset & 3) == 0;
            }

            private static ulong PopCount(uint value)
            {
                ulong count = 0;
                while(value != 0)
                {
                    value &= value - 1;
                    count++;
                }
                return count;
            }

            private static LimitTimer CreateTimer(IMachine machine,
                IPeripheral owner, string name, ulong frequency,
                Action callback)
            {
                var timer = new LimitTimer(machine.ClockSource,
                    // Renode's LimitTimer requires a nonzero backing rate.
                    // A semantic 0-Hz source is represented by disabling the
                    // timer and retaining its current cycle value.
                    frequency: frequency == 0 ? 1UL : frequency,
                    owner: owner,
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

            private sealed class KernelOperation
            {
                public KernelOperation(TimerState parent, IMachine machine,
                    IPeripheral owner, string name, Action completion)
                {
                    this.parent = parent;
                    this.completion = completion;
                    timer = CreateTimer(machine, owner, name,
                        parent.kernelClockFrequency, OnCompleted);
                }

                public bool Busy => busy;

                public void Start(ulong cycles)
                {
                    busy = true;
                    timer.Limit = cycles;
                    timer.ResetValue();
                    timer.Enabled = parent.manualClockEnabled
                        && !parent.resetAsserted
                        && parent.kernelClockFrequency != 0;
                }

                public void Cancel()
                {
                    busy = false;
                    timer.Enabled = false;
                    timer.ClearInterrupt();
                    timer.ResetValue();
                }

                public void SetClockEnabled(bool enabled)
                {
                    if(busy)
                    {
                        timer.Enabled = enabled
                            && parent.kernelClockFrequency != 0;
                    }
                }

                public void UpdateFrequency(ulong frequency)
                {
                    if(frequency != 0)
                    {
                        timer.Frequency = frequency;
                    }
                }

                private void OnCompleted()
                {
                    lock(parent.locker)
                    {
                        timer.Enabled = false;
                        timer.ClearInterrupt();
                        if(!busy)
                        {
                            return;
                        }
                        busy = false;
                        completion();
                    }
                }

                private readonly TimerState parent;
                private readonly LimitTimer timer;
                private readonly Action completion;
                private bool busy;
            }

            private sealed class CdcTransfer
            {
                public CdcTransfer(TimerState parent, IMachine machine,
                    IPeripheral owner, string name, Action completion)
                {
                    this.parent = parent;
                    this.completion = completion;
                    ingress = CreateTimer(machine, owner, name + "ApbIn",
                        parent.apbClockFrequency, OnIngressCompleted);
                    kernel = CreateTimer(machine, owner, name + "Kernel",
                        parent.kernelClockFrequency, OnKernelCompleted);
                    egress = CreateTimer(machine, owner, name + "ApbOut",
                        parent.apbClockFrequency, OnEgressCompleted);
                }

                public bool Busy => phase != Phase.Idle;

                public void Start()
                {
                    phase = Phase.ApbIngress;
                    StartTimer(ingress, ApbIngressCycles);
                }

                public void Cancel()
                {
                    phase = Phase.Idle;
                    CancelTimer(ingress);
                    CancelTimer(kernel);
                    CancelTimer(egress);
                }

                public void SetClockEnabled(bool enabled)
                {
                    if(phase == Phase.Idle)
                    {
                        return;
                    }
                    CurrentTimer.Enabled = enabled
                        && CurrentPhaseClockAvailable;
                }

                public void UpdateKernelFrequency(ulong frequency)
                {
                    if(frequency != 0)
                    {
                        kernel.Frequency = frequency;
                    }
                }

                public void UpdateApbFrequency(ulong frequency)
                {
                    if(frequency != 0)
                    {
                        ingress.Frequency = frequency;
                        egress.Frequency = frequency;
                    }
                }

                private void OnIngressCompleted()
                {
                    lock(parent.locker)
                    {
                        if(phase != Phase.ApbIngress)
                        {
                            return;
                        }
                        CompleteTimer(ingress);
                        phase = Phase.Kernel;
                        StartTimer(kernel, KernelSynchronizationCycles);
                    }
                }

                private void OnKernelCompleted()
                {
                    lock(parent.locker)
                    {
                        if(phase != Phase.Kernel)
                        {
                            return;
                        }
                        CompleteTimer(kernel);
                        phase = Phase.ApbEgress;
                        StartTimer(egress, ApbEgressCycles);
                    }
                }

                private void OnEgressCompleted()
                {
                    lock(parent.locker)
                    {
                        if(phase != Phase.ApbEgress)
                        {
                            return;
                        }
                        CompleteTimer(egress);
                        phase = Phase.Idle;
                        completion();
                    }
                }

                private void StartTimer(LimitTimer timer, ulong cycles)
                {
                    timer.Limit = cycles;
                    timer.ResetValue();
                    timer.Enabled = parent.manualClockEnabled
                        && !parent.resetAsserted
                        && CurrentPhaseClockAvailable;
                }

                private static void CompleteTimer(LimitTimer timer)
                {
                    timer.Enabled = false;
                    timer.ClearInterrupt();
                }

                private static void CancelTimer(LimitTimer timer)
                {
                    timer.Enabled = false;
                    timer.ClearInterrupt();
                    timer.ResetValue();
                }

                private LimitTimer CurrentTimer
                {
                    get
                    {
                        switch(phase)
                        {
                        case Phase.ApbIngress: return ingress;
                        case Phase.Kernel: return kernel;
                        case Phase.ApbEgress: return egress;
                        default: return ingress;
                        }
                    }
                }

                private bool CurrentPhaseClockAvailable
                {
                    get
                    {
                        return phase == Phase.Kernel
                            ? parent.kernelClockFrequency != 0
                            : parent.apbClockFrequency != 0;
                    }
                }

                private enum Phase
                {
                    Idle,
                    ApbIngress,
                    Kernel,
                    ApbEgress,
                }

                private readonly TimerState parent;
                private readonly Action completion;
                private readonly LimitTimer ingress;
                private readonly LimitTimer kernel;
                private readonly LimitTimer egress;
                private Phase phase;
            }

            private readonly object locker = new object();
            private readonly Variant variant;
            private readonly LimitTimer counterTimer;
            private readonly KernelOperation enableOperation;
            private readonly KernelOperation startOperation;
            private readonly KernelOperation counterResetOperation;
            private readonly CdcTransfer arrTransfer;
            private readonly CdcTransfer compare1Transfer;
            private readonly CdcTransfer compare2Transfer;
            private readonly CdcTransfer repetitionTransfer;
            private readonly CdcTransfer dierTransfer;
            private readonly CdcTransfer[] transfers;
            private readonly KernelOperation[] operations;

            private ulong kernelClockFrequency;
            private ulong apbClockFrequency;
            private bool manualClockEnabled;
            private bool resetAsserted;
            private uint status;
            private uint dierBus;
            private uint dierActive;
            private uint pendingDierValue;
            private uint configuration;
            private uint configuration2;
            private uint captureCompareMode;
            private uint control;
            private uint autoReloadBus;
            private uint autoReloadShadow;
            private uint autoReloadActive;
            private uint compare1Bus;
            private uint compare1Shadow;
            private uint compare1Active;
            private uint compare2Bus;
            private uint compare2Shadow;
            private uint compare2Active;
            private uint repetitionBus;
            private uint repetitionShadow;
            private uint repetitionActive;
            private uint repetitionCounter;
            private uint counter;
            private ulong prescalerPhase;
            private ulong scheduledCounterTicks;
            private bool running;
            private bool singleMode;
            private bool kernelEnabled;
            private bool pendingStartSingle;
            private ulong completedPeriodCount;
            private ulong synchronizationOverlapCount;
            private ulong invalidProgrammingSequenceCount;
            private ulong counterReadCdcApproximationCount;
            private ulong unsupportedExternalClockCount;
            private ulong unsupportedExternalTriggerCount;
            private ulong unsupportedEncoderCount;
            private ulong unsupportedCaptureCount;
            private ulong unsupportedWaveformCount;
            private ulong unsupportedExternalSignalCount;
            private ulong unsupportedRegisterAccessCount;
            private ulong es0499DierFlagClearCount;
            private ulong es0499DisableIrqRaceCount;
            private ulong es0499OneShotFlagRiskCount;
            private ulong rcrLateWriteRiskCount;
        }

        private sealed class Variant
        {
            private Variant(int number, ulong nonSecureBase,
                long rccEnableOffset, long rccResetOffset, int rccBit,
                int globalIrq, int channelCount, bool supportsEncoder,
                bool supportsAutonomousMode, uint outputStatusMask,
                uint outputDierMask, uint configurationMask,
                uint configuration2Mask, uint captureCompareModeMask,
                int gpdmaCapture1Request, int gpdmaCapture2Request,
                int gpdmaUpdateRequest, int lpdmaUpdateRequest)
            {
                Number = number;
                NonSecureBase = nonSecureBase;
                RccEnableOffset = rccEnableOffset;
                RccResetOffset = rccResetOffset;
                RccMask = 1U << rccBit;
                GlobalIrq = globalIrq;
                ChannelCount = channelCount;
                SupportsEncoder = supportsEncoder;
                SupportsAutonomousMode = supportsAutonomousMode;
                OutputStatusMask = outputStatusMask;
                OutputDierMask = outputDierMask;
                ConfigurationMask = configurationMask;
                Configuration2Mask = configuration2Mask;
                CaptureCompareModeMask = captureCompareModeMask;
                GpdmaCapture1Request = gpdmaCapture1Request;
                GpdmaCapture2Request = gpdmaCapture2Request;
                GpdmaUpdateRequest = gpdmaUpdateRequest;
                LpdmaUpdateRequest = lpdmaUpdateRequest;
            }

            public static Variant For(int number)
            {
                switch(number)
                {
                case 1:
                    return Full(1, 0x46004400, RccApb3EnableOffset,
                        RccApb3ResetOffset, 11, 67, true,
                        105, 106, 107, 13);
                case 2:
                    return Full(2, 0x40009400, RccApb1Enable2Offset,
                        RccApb1Reset2Offset, 5, 68, true,
                        108, 109, 110, -1);
                case 3:
                    return Full(3, 0x46004800, RccApb3EnableOffset,
                        RccApb3ResetOffset, 12, 98, false,
                        111, 112, 113, 16);
                case 4:
                    return new Variant(4, 0x46004C00,
                        RccApb3EnableOffset, RccApb3ResetOffset, 13,
                        110, 0, false, false,
                        Lptim4StatusMask, Lptim4DierMask,
                        Lptim4ConfigurationMask, Lptim4Configuration2Mask,
                        0, -1, -1, -1, -1);
                default:
                    throw new ConstructionException(
                        "STM32U575 implements LPTIM1-4 only");
                }
            }

            private static Variant Full(int number, ulong baseAddress,
                long enableOffset, long resetOffset, int bit, int irq,
                bool encoder, int capture1Request, int capture2Request,
                int updateRequest, int lpUpdateRequest)
            {
                var statusMask = encoder
                    ? FullStatusMask
                    : NoEncoderStatusMask;
                var dierMask = encoder
                    ? FullDierMask
                    : NoEncoderDierMask;
                var configurationMask = encoder
                    ? FullConfigurationMask
                    : NoEncoderConfigurationMask;
                var configuration2Mask = number == 3
                    ? Lptim3Configuration2Mask
                    : FullConfiguration2Mask;
                return new Variant(number, baseAddress, enableOffset,
                    resetOffset, bit, irq, 2, encoder, true,
                    statusMask, dierMask, configurationMask,
                    configuration2Mask, FullCaptureCompareModeMask,
                    capture1Request, capture2Request, updateRequest,
                    lpUpdateRequest);
            }

            public int Number { get; }
            public ulong NonSecureBase { get; }
            public long RccEnableOffset { get; }
            public long RccResetOffset { get; }
            public uint RccMask { get; }
            public int GlobalIrq { get; }
            public int ChannelCount { get; }
            public bool SupportsEncoder { get; }
            public bool SupportsAutonomousMode { get; }
            public uint OutputStatusMask { get; }
            public uint OutputDierMask { get; }
            public uint ConfigurationMask { get; }
            public uint Configuration2Mask { get; }
            public uint CaptureCompareModeMask { get; }
            public int GpdmaCapture1Request { get; }
            public int GpdmaCapture2Request { get; }
            public int GpdmaUpdateRequest { get; }
            public int LpdmaUpdateRequest { get; }
        }

        private readonly Variant variant;
        private readonly TimerState state;
        private readonly bool secureAlias;

        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;
        private const long RegisterWindowSize = 0x400;
        private const ulong SecureAliasOffset = 0x10000000;

        private const long InterruptStatusOffset = 0x00;
        private const long InterruptClearOffset = 0x04;
        private const long InterruptEnableOffset = 0x08;
        private const long ConfigurationOffset = 0x0C;
        private const long ControlOffset = 0x10;
        private const long Compare1Offset = 0x14;
        private const long AutoReloadOffset = 0x18;
        private const long CounterOffset = 0x1C;
        private const long Configuration2Offset = 0x24;
        private const long RepetitionOffset = 0x28;
        private const long CaptureCompareModeOffset = 0x2C;
        private const long Compare2Offset = 0x34;

        private const long RccApb1Reset2Offset = 0x78;
        private const long RccApb3ResetOffset = 0x80;
        private const long RccApb1Enable2Offset = 0xA0;
        private const long RccApb3EnableOffset = 0xA8;
        private const long RccClockSelection1Offset = 0xE0;
        private const long RccClockSelection3Offset = 0xE8;

        private const uint Compare1Match = 1U << 0;
        private const uint AutoReloadMatch = 1U << 1;
        private const uint Compare1WriteOk = 1U << 3;
        private const uint AutoReloadWriteOk = 1U << 4;
        private const uint UpdateEvent = 1U << 7;
        private const uint RepetitionWriteOk = 1U << 8;
        private const uint Compare2Match = 1U << 9;
        private const uint Capture1Overrun = 1U << 12;
        private const uint Capture2Overrun = 1U << 13;
        private const uint Compare2WriteOk = 1U << 19;
        private const uint InterruptEnableWriteOk = 1U << 24;
        private const uint Capture1DmaEnable = 1U << 16;
        private const uint UpdateDmaEnable = 1U << 23;
        private const uint Capture2DmaEnable = 1U << 25;
        // IE/status bits share positions. DMA enables (16/23/25) and DIEROK
        // (24, which has no enable bit) are deliberately excluded.
        private const uint InterruptBitsMask = 0x000833FFU;

        private const uint ClockSelect = 1U << 0;
        private const uint PrescalerMask = 0x7U << 9;
        private const int PrescalerShift = 9;
        private const uint TriggerEnableMask = 0x3U << 17;
        private const uint WaveformShape = 1U << 20;
        private const uint WaveformPolarity = 1U << 21;
        private const uint PreloadEnable = 1U << 22;
        private const uint CountExternalMode = 1U << 23;
        private const uint EncoderEnable = 1U << 24;

        private const uint Enable = 1U << 0;
        private const uint SingleStart = 1U << 1;
        private const uint ContinuousStart = 1U << 2;
        private const uint CounterReset = 1U << 3;
        private const uint ResetAfterRead = 1U << 4;
        private const uint ControlMask = 0x1F;

        private const uint ChannelSelectCapture = 1U << 0;
        private const uint ChannelEnable = 1U << 1;
        private const uint ChannelConfigurationWhileEnabledMask = 0x330DU;
        private const uint RepetitionMask = 0xFF;
        private const uint SixteenBitMask = 0xFFFF;

        private const ulong EnableDelayKernelCycles = 2;
        private const ulong StartDelayKernelCycles = 3;
        private const ulong CounterResetDelayKernelCycles = 3;
        private const ulong ApbIngressCycles = 2;
        private const ulong KernelSynchronizationCycles = 3;
        private const ulong ApbEgressCycles = 2;
        private const ulong MinimumSafeRcrWriteTicks = 5;

        private const uint FullStatusMask = 0x010803FFU;
        private const uint NoEncoderStatusMask = 0x0108039FU;
        private const uint Lptim4StatusMask = 0x0100019FU;
        private const uint FullDierMask = 0x008803FFU;
        private const uint NoEncoderDierMask = 0x0088039FU;
        private const uint Lptim4DierMask = 0x0000019FU;
        private const uint FullConfigurationMask = 0x01DEEEDFU;
        private const uint NoEncoderConfigurationMask = 0x00DEEEDFU;
        private const uint Lptim4ConfigurationMask = 0x00FEEEDFU;
        private const uint FullConfiguration2Mask = 0x00330033U;
        private const uint Lptim3Configuration2Mask = 0x00330003U;
        private const uint Lptim4Configuration2Mask = 0x00000003U;
        private const uint FullCaptureCompareModeMask = 0x330F330FU;
    }
}
