// STM32U575 ADC4 behavioral-partial model.
//
// Implemented from RM0456 Rev 7 section 34, DS13737 Rev 10 and the exact
// STM32U575 CMSIS/SVD view.  This is deliberately a standalone ADC4 model:
// ADC4 is a 12-bit converter with no injected group, a 24-number regular
// channel mux (channel 21 selects either DAC1 output), two regular sequencer
// formats, 2x..256x oversampling, three watchdogs and ADC4-specific low-power
// behavior.  Secure and Non-secure frontends share one physical state.
//
// Public digital cycle counts run on Renode virtual time in quarter-ADC-clock
// units, which represents 0.5-cycle sampling/SAR periods and the documented
// 3.75-cycle HCLK/4 trigger latency exactly.  Silicon-only analog error,
// asynchronous clock phase, regulator/calibration typical latency, PVT,
// DNL/INL/noise and bus-domain synchronization are never fabricated: each is
// exposed through a diagnostic counter and IsCycleAccurate() remains false.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_ADC4 : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize, IGPIOReceiver,
        ISTM32U5ADC4ClockConsumer
    {
        public STM32U5_ADC4(IMachine machine,
            ulong hclkFrequency = 160000000,
            ulong kernelClockFrequency = 160000000,
            bool kernelClockSynchronousToHclk = true,
            bool interfaceClockEnabled = true,
            bool resetAsserted = false,
            bool autonomousModeEnabled = false,
            uint referenceVoltageMicrovolts = 3300000,
            bool secureAlias = true,
            bool privilegedAccess = true,
            STM32U5_ADC4 sharedADC4 = null,
            ISTM32U5ADC4ClockProvider clockProvider = null,
            STM32U5_GTZC_TZSC accessController = null,
            STM32U5_GTZC_TZIC violationController = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(referenceVoltageMicrovolts == 0)
            {
                throw new ConstructionException(
                    "STM32U575 ADC4 VREF+ must be greater than zero");
            }

            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
            sysbus = machine.GetSystemBus(this);

            if(sharedADC4 != null)
            {
                if(clockProvider != null || accessController != null
                    || violationController != null)
                {
                    throw new ConstructionException(
                        "Only the physical ADC4 frontend may own RCC/GTZC links");
                }
                state = sharedADC4.state;
                return;
            }

            if(accessController != null && accessController.Instance != 2)
            {
                throw new ConstructionException(
                    "STM32U575 ADC4 protection belongs to GTZC2");
            }
            if(violationController != null
                && violationController.Instance != 2)
            {
                throw new ConstructionException(
                    "STM32U575 ADC4 illegal-access event belongs to GTZC2");
            }
            if(clockProvider != null)
            {
                hclkFrequency = clockProvider.GetADC4HclkFrequency();
                kernelClockFrequency =
                    clockProvider.GetADC4KernelClockFrequency();
                kernelClockSynchronousToHclk =
                    clockProvider.GetADC4KernelClockSynchronousToHclk();
                interfaceClockEnabled =
                    clockProvider.GetADC4InterfaceClockEnabled();
                resetAsserted = clockProvider.GetADC4ResetAsserted();
                autonomousModeEnabled =
                    clockProvider.GetADC4AutonomousModeEnabled();
            }

            state = new ADC4State(machine, this, hclkFrequency,
                kernelClockFrequency, kernelClockSynchronousToHclk,
                interfaceClockEnabled, resetAsserted,
                autonomousModeEnabled, referenceVoltageMicrovolts,
                accessController, violationController);
            if(clockProvider != null)
            {
                clockProvider.RegisterADC4ClockConsumer(this);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            return state.ReadRegister(offset, sizeof(uint), secure, privileged);
        }

        public ushort ReadWord(long offset)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            return (ushort)state.ReadRegister(offset, sizeof(ushort), secure,
                privileged);
        }

        public byte ReadByte(long offset)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            return (byte)state.ReadRegister(offset, sizeof(byte), secure,
                privileged);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            state.WriteRegister(offset, value, sizeof(uint), secure,
                privileged);
        }

        public void WriteWord(long offset, ushort value)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            state.WriteRegister(offset, value, sizeof(ushort), secure,
                privileged);
        }

        public void WriteByte(long offset, byte value)
        {
            GetTransactionAttributes(out var secure, out var privileged);
            state.WriteRegister(offset, value, sizeof(byte), secure,
                privileged);
        }

        public void Reset() => state.Reset();

        // GPIO 0..7 are the exact ADC4 trigger mux inputs from RM0456 table
        // 329. GPIO 8 is the DMA one-shot transfer-complete handshake and GPIO
        // 9 is the ADC1/2 concurrent-sampling VREF+ protection event.
        public void OnGPIO(int number, bool value)
        {
            if(number >= 0 && number < TriggerInputCount)
            {
                state.SetTriggerInput(number, value);
                return;
            }
            switch(number)
            {
            case DmaTransferCompleteInput:
                state.SetDmaTransferComplete(value);
                break;
            case ConcurrentAdcSamplingInput:
                state.SetConcurrentAdcSampling(value);
                break;
            default:
                state.CountUnsupportedInput();
                this.NoisyLog("Ignoring unknown ADC4 input {0}", number);
                break;
            }
        }

        public void PulseExternalTrigger(int source) =>
            state.PulseExternalTrigger(source);
        public void AcknowledgeDMAOneShotTransferComplete() =>
            state.PulseDmaTransferComplete();
        public void NotifyConcurrentAdcSampling() =>
            state.PulseConcurrentAdcSampling();

        public void SetExternalChannelMicrovolts(int channel,
            uint microvolts) =>
            state.SetExternalChannelMicrovolts(channel, microvolts);
        public void QueueExternalChannelMicrovolts(int channel,
            uint microvolts) =>
            state.QueueExternalChannelMicrovolts(channel, microvolts);
        public void ClearExternalChannelQueue(int channel) =>
            state.ClearExternalChannelQueue(channel);
        public void SetVrefIntMicrovolts(uint microvolts) =>
            state.SetInternalSource(InternalSource.VrefInt, microvolts);
        public void SetTemperatureSensorMicrovolts(uint microvolts) =>
            state.SetInternalSource(InternalSource.Temperature, microvolts);
        public void SetVcoreMicrovolts(uint microvolts) =>
            state.SetInternalSource(InternalSource.Vcore, microvolts);
        public void SetVbatMicrovolts(uint microvolts) =>
            state.SetInternalSource(InternalSource.Vbat, microvolts);
        public void SetDac1Output1Microvolts(uint microvolts) =>
            state.SetInternalSource(InternalSource.Dac1Output1, microvolts);
        public void SetDac1Output2Microvolts(uint microvolts) =>
            state.SetInternalSource(InternalSource.Dac1Output2, microvolts);
        public void SetReferenceVoltageMicrovolts(uint microvolts) =>
            state.SetReferenceVoltageMicrovolts(microvolts);
        public void SetCalibrationFactorFixture(uint factor) =>
            state.SetCalibrationFactorFixture(factor);
        public void ClearCalibrationFactorFixture() =>
            state.ClearCalibrationFactorFixture();
        public void SetAnalogSupplyAvailable(bool available) =>
            state.SetAnalogSupplyAvailable(available);

        public void SetManualClockState(ulong hclk, ulong kernel,
            bool synchronous, bool interfaceEnabled, bool reset,
            bool autonomousEnabled) =>
            state.SetClockState(hclk, kernel, synchronous, interfaceEnabled,
                reset, autonomousEnabled);

        public ulong GetADCClockFrequency() => state.AdcClockFrequency;
        public ulong GetKernelClockFrequency() => state.KernelClockFrequency;
        public ulong GetHclkFrequency() => state.HclkFrequency;
        public bool GetInterfaceClockEnabled() => state.InterfaceClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public bool GetAutonomousModeEnabled() => state.AutonomousModeEnabled;
        public bool GetCalibrationEnableGuardActive() =>
            state.CalibrationEnableGuardActive;
        public bool GetLastInputValid() => state.LastInputValid;
        public uint GetLastConvertedChannel() => state.LastConvertedChannel;
        public uint GetLastRawCode() => state.LastRawCode;
        public uint GetSequenceIndex() => state.SequenceIndex;
        public uint GetOversamplingProgress() => state.OversamplingProgress;
        public ulong GetScheduledQuarterCycles() =>
            state.ScheduledQuarterCycles;
        public ulong GetTotalScheduledQuarterCycles() =>
            state.TotalScheduledQuarterCycles;
        public string GetState() => state.StateName;

        public ulong GetIllegalRegisterAccessCount() =>
            state.IllegalRegisterAccessCount;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetUnsupportedRegisterAccessCount() =>
            state.UnsupportedRegisterAccessCount;
        public ulong GetForbiddenWriteCount() => state.ForbiddenWriteCount;
        public ulong GetInjectedConversionRejectCount() =>
            state.InjectedConversionRejectCount;
        public ulong GetEmptySequenceRejectCount() =>
            state.EmptySequenceRejectCount;
        public ulong GetIgnoredTriggerCount() => state.IgnoredTriggerCount;
        public ulong GetInvalidInputCount() => state.InvalidInputCount;
        public ulong GetOverrunCount() => state.OverrunCount;
        public ulong GetDmaOneShotCompleteCount() =>
            state.DmaOneShotCompleteCount;
        public ulong GetRegulatorUpperBoundTimingCount() =>
            state.RegulatorUpperBoundTimingCount;
        public ulong GetCalibrationUpperBoundTimingCount() =>
            state.CalibrationUpperBoundTimingCount;
        public ulong GetCalibrationFactorApproximationCount() =>
            state.CalibrationFactorApproximationCount;
        public ulong GetAsynchronousTriggerPhaseApproximationCount() =>
            state.AsynchronousTriggerPhaseApproximationCount;
        public ulong GetSynchronousTriggerRatioApproximationCount() =>
            state.SynchronousTriggerRatioApproximationCount;
        public ulong GetCommandLatencyApproximationCount() =>
            state.CommandLatencyApproximationCount;
        public ulong GetIdealAnalogApproximationCount() =>
            state.IdealAnalogApproximationCount;
        public ulong GetInternalSourceSettlingApproximationCount() =>
            state.InternalSourceSettlingApproximationCount;
        public ulong GetInterruptSynchronizationApproximationCount() =>
            state.InterruptSynchronizationApproximationCount;
        public ulong GetOutOfSpecificationClockCount() =>
            state.OutOfSpecificationClockCount;
        public ulong GetUnsupportedLowPowerIntegrationCount() =>
            state.UnsupportedLowPowerIntegrationCount;
        public ulong GetCalibrationAnalogEffectApproximationCount() =>
            state.CalibrationAnalogEffectApproximationCount;
        public ulong GetWatchdogStopOutputApproximationCount() =>
            state.WatchdogStopOutputApproximationCount;
        public ulong GetTriggeredOversamplingSoftwareRejectCount() =>
            state.TriggeredOversamplingSoftwareRejectCount;
        public ulong GetUncalibratedConversionCount() =>
            state.UncalibratedConversionCount;
        public ulong GetUnsupportedInputCount() =>
            state.UnsupportedInputCount;
        public ulong GetApproximationCount() => state.ApproximationCount;

        public bool SupportsInjectedConversions() => false;
        public bool SupportsRegularSequence() => true;
        public bool SupportsTriggeredOversampling() => true;
        public bool SupportsWatchdogOutputs() => true;
        public bool SupportsDMARequestHandshake() => true;
        public bool UsesVirtualTime() => true;
        public bool IsCycleAccurate() => false;
        public bool IsAccessControlConnected() => state.AccessControlConnected;
        public bool ModelsNoiseDnlInlPvt() => false;
        public string GetFidelityStatus() =>
            "behavioral-partial: exact U575 ADC4 registers, regular sequencing, "
            + "sampling/SAR/oversampling, trigger, watchdog, IRQ/DMA and S/NS "
            + "policies; no injected group; analog noise/DNL/INL/PVT and "
            + "unpublished synchronization phases are explicit approximations";
        public string GetTimingStatus() =>
            "virtual quarter-adc-clock timing: public sampling, SAR, 3.75/4-cycle "
            + "trigger and 2-cycle watchdog-output delays are exact; 25us LDO "
            + "and 123-cycle calibration maxima are deterministic upper bounds";

        public GPIO IRQ => state.IRQ;
        public GPIO DMARequest => state.DMARequest;
        public GPIO AnalogWatchdog1 => state.AnalogWatchdog1;
        public GPIO AnalogWatchdog2 => state.AnalogWatchdog2;
        public GPIO AnalogWatchdog3 => state.AnalogWatchdog3;
        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public long Size => RegisterWindowSize;

        void ISTM32U5ADC4ClockConsumer.UpdateADC4ClockState(
            ulong hclkFrequency, ulong kernelClockFrequency,
            bool kernelClockSynchronousToHclk, bool interfaceClockEnabled,
            bool resetAsserted, bool autonomousModeEnabled)
        {
            state.SetClockState(hclkFrequency, kernelClockFrequency,
                kernelClockSynchronousToHclk, interfaceClockEnabled,
                resetAsserted, autonomousModeEnabled);
        }

        private void GetTransactionAttributes(out bool secure,
            out bool privileged)
        {
            if(sysbus.TryGetCurrentContextState<CortexM.ContextState>(
                out _, out var context))
            {
                secure = (bool)context.AttributionSecure;
                privileged = (bool)context.Privileged;
                return;
            }
            secure = secureAlias;
            privileged = privilegedAccess;
        }

        private sealed class ADC4State
        {
            public ADC4State(IMachine machine, STM32U5_ADC4 owner,
                ulong hclkFrequency, ulong kernelClockFrequency,
                bool kernelClockSynchronousToHclk,
                bool interfaceClockEnabled, bool resetAsserted,
                bool autonomousModeEnabled,
                uint referenceVoltageMicrovolts,
                STM32U5_GTZC_TZSC accessController,
                STM32U5_GTZC_TZIC violationController)
            {
                this.owner = owner;
                this.hclkFrequency = hclkFrequency;
                this.kernelClockFrequency = kernelClockFrequency;
                this.kernelClockSynchronousToHclk =
                    kernelClockSynchronousToHclk;
                this.interfaceClockEnabled = interfaceClockEnabled;
                this.resetAsserted = resetAsserted;
                this.autonomousModeEnabled = autonomousModeEnabled;
                this.referenceVoltageMicrovolts =
                    referenceVoltageMicrovolts;
                this.accessController = accessController;
                this.violationController = violationController;

                IRQ = new GPIO();
                DMARequest = new GPIO();
                AnalogWatchdog1 = new GPIO();
                AnalogWatchdog2 = new GPIO();
                AnalogWatchdog3 = new GPIO();
                watchdogOutputs = new[]
                {
                    AnalogWatchdog1, AnalogWatchdog2, AnalogWatchdog3,
                };
                externalQueues = new Queue<uint>[ChannelCount];
                for(var i = 0; i < externalQueues.Length; i++)
                {
                    externalQueues[i] = new Queue<uint>();
                }

                eventTimer = new LimitTimer(machine.ClockSource,
                    frequency: 1000000, owner: owner,
                    localName: "stm32u575Adc4Event", limit: UInt64.MaxValue,
                    direction: Direction.Ascending, enabled: false,
                    workMode: WorkMode.OneShot, eventEnabled: true,
                    autoUpdate: false);
                eventTimer.LimitReached += CompleteTimedEvent;
                watchdogTimers = new LimitTimer[WatchdogCount];
                for(var i = 0; i < watchdogTimers.Length; i++)
                {
                    var watchdog = i;
                    watchdogTimers[i] = new LimitTimer(machine.ClockSource,
                        frequency: 1000000, owner: owner,
                        localName: "stm32u575Adc4Awd" + (i + 1),
                        limit: UInt64.MaxValue,
                        direction: Direction.Ascending, enabled: false,
                        workMode: WorkMode.OneShot, eventEnabled: true,
                        autoUpdate: false);
                    watchdogTimers[i].LimitReached += () =>
                        CompleteWatchdogOutput(watchdog);
                }
                ResetRegistersLocked(true);
            }

            public uint ReadRegister(long offset, int width, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!ValidateAccessLocked(offset, width))
                    {
                        return 0;
                    }
                    if(!AuthorizeAccessLocked(secure, privileged))
                    {
                        return 0;
                    }
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return 0;
                    }
                    var alignedOffset = offset & ~3L;
                    var shift = (int)((offset & 3L) * 8);
                    var value = ReadRegisterValueLocked(alignedOffset,
                        sideEffects: true);
                    return width == sizeof(uint) ? value
                        : width == sizeof(ushort)
                            ? (value >> shift) & 0xFFFFU
                            : (value >> shift) & 0xFFU;
                }
            }

            public void WriteRegister(long offset, uint value, int width,
                bool secure, bool privileged)
            {
                lock(locker)
                {
                    if(!ValidateAccessLocked(offset, width))
                    {
                        return;
                    }
                    if(!AuthorizeAccessLocked(secure, privileged))
                    {
                        return;
                    }
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return;
                    }
                    var alignedOffset = offset & ~3L;
                    var shift = (int)((offset & 3L) * 8);
                    var accessMask = width == sizeof(uint) ? UInt32.MaxValue
                        : width == sizeof(ushort) ? 0xFFFFU << shift
                        : 0xFFU << shift;
                    var shiftedValue = width == sizeof(uint) ? value
                        : value << shift;
                    WriteRegisterValueLocked(alignedOffset, shiftedValue,
                        accessMask);
                }
            }

            public void Reset()
            {
                lock(locker)
                {
                    resetAsserted = false;
                    ResetRegistersLocked(true);
                }
            }

            public void SetClockState(ulong hclk, ulong kernel,
                bool synchronous, bool interfaceEnabled, bool reset,
                bool autonomousEnabled)
            {
                lock(locker)
                {
                    hclkFrequency = hclk;
                    kernelClockFrequency = kernel;
                    kernelClockSynchronousToHclk = synchronous;
                    interfaceClockEnabled = interfaceEnabled;
                    autonomousModeEnabled = autonomousEnabled;
                    if(reset && !resetAsserted)
                    {
                        resetAsserted = true;
                        ResetRegistersLocked(false);
                    }
                    else
                    {
                        resetAsserted = reset;
                    }
                    RefreshAdcDomainTimersLocked();
                }
            }

            public void SetTriggerInput(int source, bool value)
            {
                if(source < 0 || source >= TriggerInputCount)
                {
                    throw new RecoverableException(
                        "ADC4 trigger source must be in [0, 7]");
                }
                lock(locker)
                {
                    var previous = triggerLevels[source];
                    triggerLevels[source] = value;
                    if(previous == value)
                    {
                        return;
                    }
                    HandleExternalTriggerEdgeLocked(source,
                        rising: value);
                }
            }

            public void PulseExternalTrigger(int source)
            {
                if(source < 0 || source >= TriggerInputCount)
                {
                    throw new RecoverableException(
                        "ADC4 trigger source must be in [0, 7]");
                }
                SetTriggerInput(source, true);
                SetTriggerInput(source, false);
            }

            public void SetDmaTransferComplete(bool value)
            {
                lock(locker)
                {
                    var rising = value && !dmaTransferCompleteLevel;
                    dmaTransferCompleteLevel = value;
                    if(rising)
                    {
                        CompleteDmaOneShotLocked();
                    }
                }
            }

            public void PulseDmaTransferComplete()
            {
                SetDmaTransferComplete(true);
                SetDmaTransferComplete(false);
            }

            public void SetConcurrentAdcSampling(bool value)
            {
                lock(locker)
                {
                    var rising = value && !concurrentAdcSamplingLevel;
                    concurrentAdcSamplingLevel = value;
                    if(rising)
                    {
                        HandleConcurrentAdcSamplingLocked();
                    }
                }
            }

            public void PulseConcurrentAdcSampling()
            {
                SetConcurrentAdcSampling(true);
                SetConcurrentAdcSampling(false);
            }

            public void CountUnsupportedInput()
            {
                lock(locker)
                {
                    unsupportedInputCount++;
                }
            }

            public void SetExternalChannelMicrovolts(int channel,
                uint microvolts)
            {
                AssertExternalChannel(channel);
                lock(locker)
                {
                    externalMicrovolts[channel] = microvolts;
                    externalValid[channel] = true;
                }
            }

            public void QueueExternalChannelMicrovolts(int channel,
                uint microvolts)
            {
                AssertExternalChannel(channel);
                lock(locker)
                {
                    externalQueues[channel].Enqueue(microvolts);
                }
            }

            public void ClearExternalChannelQueue(int channel)
            {
                AssertExternalChannel(channel);
                lock(locker)
                {
                    externalQueues[channel].Clear();
                }
            }

            public void SetInternalSource(InternalSource source,
                uint microvolts)
            {
                lock(locker)
                {
                    internalMicrovolts[(int)source] = microvolts;
                    internalValid[(int)source] = true;
                }
            }

            public void SetReferenceVoltageMicrovolts(uint microvolts)
            {
                if(microvolts == 0)
                {
                    throw new RecoverableException(
                        "ADC4 VREF+ must be greater than zero");
                }
                lock(locker)
                {
                    referenceVoltageMicrovolts = microvolts;
                }
            }

            public void SetCalibrationFactorFixture(uint factor)
            {
                if(factor > CalibrationFactorMask)
                {
                    throw new RecoverableException(
                        "ADC4 calibration factor must fit CALFACT[6:0]");
                }
                lock(locker)
                {
                    calibrationFactorFixture = factor;
                    calibrationFactorFixtureValid = true;
                }
            }

            public void ClearCalibrationFactorFixture()
            {
                lock(locker)
                {
                    calibrationFactorFixtureValid = false;
                }
            }

            public void SetAnalogSupplyAvailable(bool available)
            {
                lock(locker)
                {
                    analogSupplyAvailable = available;
                    if(available && (control & ControlRegulatorEnable) != 0
                        && (isr & FlagLdoReady) == 0
                        && pendingEvent == PendingEvent.None)
                    {
                        StartRegulatorLocked();
                    }
                }
            }

            public GPIO IRQ { get; }
            public GPIO DMARequest { get; }
            public GPIO AnalogWatchdog1 { get; }
            public GPIO AnalogWatchdog2 { get; }
            public GPIO AnalogWatchdog3 { get; }

            public ulong AdcClockFrequency
            {
                get { lock(locker) { return AdcClockFrequencyLocked(); } }
            }
            public ulong KernelClockFrequency
            {
                get { lock(locker) { return kernelClockFrequency; } }
            }
            public ulong HclkFrequency
            {
                get { lock(locker) { return hclkFrequency; } }
            }
            public bool InterfaceClockEnabled
            {
                get { lock(locker) { return interfaceClockEnabled; } }
            }
            public bool ResetAsserted
            {
                get { lock(locker) { return resetAsserted; } }
            }
            public bool AutonomousModeEnabled
            {
                get { lock(locker) { return autonomousModeEnabled; } }
            }
            public bool CalibrationEnableGuardActive
            {
                get { lock(locker) { return calibrationEnableGuardActive; } }
            }
            public bool LastInputValid
            {
                get { lock(locker) { return lastInputValid; } }
            }
            public uint LastConvertedChannel
            {
                get { lock(locker) { return lastConvertedChannel; } }
            }
            public uint LastRawCode
            {
                get { lock(locker) { return lastRawCode; } }
            }
            public uint SequenceIndex
            {
                get { lock(locker) { return (uint)sequenceIndex; } }
            }
            public uint OversamplingProgress
            {
                get { lock(locker) { return (uint)oversamplingProgress; } }
            }
            public ulong ScheduledQuarterCycles
            {
                get { lock(locker) { return scheduledQuarterCycles; } }
            }
            public ulong TotalScheduledQuarterCycles
            {
                get { lock(locker) { return totalScheduledQuarterCycles; } }
            }
            public string StateName
            {
                get { lock(locker) { return adcState.ToString(); } }
            }

            public ulong IllegalRegisterAccessCount =>
                ReadCounter(ref illegalRegisterAccessCount);
            public ulong ClockGatedAccessCount =>
                ReadCounter(ref clockGatedAccessCount);
            public ulong UnsupportedRegisterAccessCount =>
                ReadCounter(ref unsupportedRegisterAccessCount);
            public ulong ForbiddenWriteCount =>
                ReadCounter(ref forbiddenWriteCount);
            public ulong InjectedConversionRejectCount =>
                ReadCounter(ref injectedConversionRejectCount);
            public ulong EmptySequenceRejectCount =>
                ReadCounter(ref emptySequenceRejectCount);
            public ulong IgnoredTriggerCount =>
                ReadCounter(ref ignoredTriggerCount);
            public ulong InvalidInputCount =>
                ReadCounter(ref invalidInputCount);
            public ulong OverrunCount => ReadCounter(ref overrunCount);
            public ulong DmaOneShotCompleteCount =>
                ReadCounter(ref dmaOneShotCompleteCount);
            public ulong RegulatorUpperBoundTimingCount =>
                ReadCounter(ref regulatorUpperBoundTimingCount);
            public ulong CalibrationUpperBoundTimingCount =>
                ReadCounter(ref calibrationUpperBoundTimingCount);
            public ulong CalibrationFactorApproximationCount =>
                ReadCounter(ref calibrationFactorApproximationCount);
            public ulong AsynchronousTriggerPhaseApproximationCount =>
                ReadCounter(ref asynchronousTriggerPhaseApproximationCount);
            public ulong SynchronousTriggerRatioApproximationCount =>
                ReadCounter(ref synchronousTriggerRatioApproximationCount);
            public ulong CommandLatencyApproximationCount =>
                ReadCounter(ref commandLatencyApproximationCount);
            public ulong IdealAnalogApproximationCount =>
                ReadCounter(ref idealAnalogApproximationCount);
            public ulong InternalSourceSettlingApproximationCount =>
                ReadCounter(ref internalSourceSettlingApproximationCount);
            public ulong InterruptSynchronizationApproximationCount =>
                ReadCounter(ref interruptSynchronizationApproximationCount);
            public ulong OutOfSpecificationClockCount =>
                ReadCounter(ref outOfSpecificationClockCount);
            public ulong UnsupportedLowPowerIntegrationCount =>
                ReadCounter(ref unsupportedLowPowerIntegrationCount);
            public ulong CalibrationAnalogEffectApproximationCount =>
                ReadCounter(ref calibrationAnalogEffectApproximationCount);
            public ulong WatchdogStopOutputApproximationCount =>
                ReadCounter(ref watchdogStopOutputApproximationCount);
            public ulong TriggeredOversamplingSoftwareRejectCount =>
                ReadCounter(ref triggeredOversamplingSoftwareRejectCount);
            public ulong UncalibratedConversionCount =>
                ReadCounter(ref uncalibratedConversionCount);
            public ulong UnsupportedInputCount =>
                ReadCounter(ref unsupportedInputCount);
            public bool AccessControlConnected => accessController != null;

            public ulong ApproximationCount
            {
                get
                {
                    lock(locker)
                    {
                        return regulatorUpperBoundTimingCount
                            + calibrationUpperBoundTimingCount
                            + calibrationFactorApproximationCount
                            + asynchronousTriggerPhaseApproximationCount
                            + synchronousTriggerRatioApproximationCount
                            + commandLatencyApproximationCount
                            + idealAnalogApproximationCount
                            + internalSourceSettlingApproximationCount
                            + interruptSynchronizationApproximationCount
                            + unsupportedLowPowerIntegrationCount
                            + calibrationAnalogEffectApproximationCount
                            + watchdogStopOutputApproximationCount;
                    }
                }
            }

            private ulong ReadCounter(ref ulong counter)
            {
                lock(locker)
                {
                    return counter;
                }
            }

            private uint ReadRegisterValueLocked(long offset,
                bool sideEffects)
            {
                switch(offset)
                {
                case InterruptAndStatusOffset: return isr;
                case InterruptEnableOffset: return ier;
                case ControlOffset: return control & ControlMask;
                case Configuration1Offset: return configuration1;
                case Configuration2Offset: return configuration2;
                case SamplingTimeOffset: return samplingTime;
                case Watchdog1ThresholdOffset: return watchdogThresholds[0];
                case Watchdog2ThresholdOffset: return watchdogThresholds[1];
                case ChannelSelectionOffset: return channelSelection;
                case Watchdog3ThresholdOffset: return watchdogThresholds[2];
                case DataOffset:
                    if(sideEffects)
                    {
                        ClearEndOfConversionLocked();
                    }
                    return data;
                case PowerOffset: return power;
                case Watchdog2ChannelsOffset: return watchdogChannels[1];
                case Watchdog3ChannelsOffset: return watchdogChannels[2];
                case CalibrationFactorOffset: return calibrationFactor;
                case OptionOffset: return option;
                case CommonConfigurationOffset: return commonConfiguration;
                default:
                    unsupportedRegisterAccessCount++;
                    return 0;
                }
            }

            private void WriteRegisterValueLocked(long offset, uint value,
                uint accessMask)
            {
                switch(offset)
                {
                case InterruptAndStatusOffset:
                    ClearInterruptFlagsLocked(value & accessMask);
                    break;
                case InterruptEnableOffset:
                    if(!ConfigurationWriteAllowedLocked())
                    {
                        RejectForbiddenWriteLocked("IER");
                        break;
                    }
                    MergeRegisterLocked(ref ier, value, accessMask,
                        InterruptMask);
                    UpdateInterruptLocked();
                    break;
                case ControlOffset:
                    WriteControlLocked(value, accessMask);
                    break;
                case Configuration1Offset:
                    WriteConfiguration1Locked(value, accessMask);
                    break;
                case Configuration2Offset:
                    WriteConfiguration2Locked(value, accessMask);
                    break;
                case SamplingTimeOffset:
                    if(!ConfigurationWriteAllowedLocked())
                    {
                        RejectForbiddenWriteLocked("SMPR");
                        break;
                    }
                    MergeRegisterLocked(ref samplingTime, value, accessMask,
                        SamplingTimeMask);
                    break;
                case Watchdog1ThresholdOffset:
                    WriteWatchdogThresholdLocked(0, value, accessMask);
                    break;
                case Watchdog2ThresholdOffset:
                    WriteWatchdogThresholdLocked(1, value, accessMask);
                    break;
                case ChannelSelectionOffset:
                    if(!ConfigurationWriteAllowedLocked())
                    {
                        RejectForbiddenWriteLocked("CHSELR");
                        break;
                    }
                    var sequenceMask = (configuration1
                        & ConfigurationSequencerMode) != 0
                        ? UInt32.MaxValue : ChannelSelectionFixedMask;
                    MergeRegisterLocked(ref channelSelection, value,
                        accessMask, sequenceMask);
                    break;
                case Watchdog3ThresholdOffset:
                    WriteWatchdogThresholdLocked(2, value, accessMask);
                    break;
                case DataOffset:
                    break; // read-only
                case PowerOffset:
                    WritePowerLocked(value, accessMask);
                    break;
                case Watchdog2ChannelsOffset:
                    WriteWatchdogChannelsLocked(1, value, accessMask);
                    break;
                case Watchdog3ChannelsOffset:
                    WriteWatchdogChannelsLocked(2, value, accessMask);
                    break;
                case CalibrationFactorOffset:
                    WriteCalibrationFactorLocked(value, accessMask);
                    break;
                case OptionOffset:
                    if(!ConfigurationWriteAllowedLocked())
                    {
                        RejectForbiddenWriteLocked("OR");
                        break;
                    }
                    MergeRegisterLocked(ref option, value, accessMask,
                        OptionMask);
                    break;
                case CommonConfigurationOffset:
                    WriteCommonConfigurationLocked(value, accessMask);
                    break;
                default:
                    unsupportedRegisterAccessCount++;
                    break;
                }
            }

            private void WriteControlLocked(uint value, uint accessMask)
            {
                var injectedCommands = value & accessMask
                    & (ControlInjectedStart | ControlInjectedStop);
                if(injectedCommands != 0)
                {
                    injectedConversionRejectCount++;
                    owner.Log(LogLevel.Warning,
                        "ADC4 has no injected conversion group; command 0x{0:X} rejected",
                        injectedCommands);
                }

                if((accessMask & ControlRegulatorEnable) != 0)
                {
                    var requested = (value & ControlRegulatorEnable) != 0;
                    var enabled = (control & ControlRegulatorEnable) != 0;
                    if(requested && !enabled)
                    {
                        if((control & ControlBusyMask) != 0)
                        {
                            RejectForbiddenWriteLocked("CR.ADVREGEN");
                        }
                        else
                        {
                            control |= ControlRegulatorEnable;
                            StartRegulatorLocked();
                        }
                    }
                    else if(!requested && enabled)
                    {
                        if((control & (ControlAdEnable | ControlAdStart
                            | ControlAdStop | ControlAdDisable
                            | ControlCalibration)) != 0)
                        {
                            RejectForbiddenWriteLocked("CR.ADVREGEN");
                        }
                        else
                        {
                            DisableRegulatorLocked();
                        }
                    }
                }

                // ADSTP is processed before ADDIS so a single read-modify-write
                // carrying both commands observes the documented stop-then-off
                // prerequisites. Their final hardware latency is unpublished.
                if((value & accessMask & ControlAdStop) != 0)
                {
                    StopConversionsLocked();
                }
                if((value & accessMask & ControlAdDisable) != 0)
                {
                    DisableAdcLocked();
                }
                if((value & accessMask & ControlCalibration) != 0
                    && (control & ControlCalibration) == 0)
                {
                    StartCalibrationLocked();
                }
                if((value & accessMask & ControlAdEnable) != 0
                    && (control & ControlAdEnable) == 0)
                {
                    StartEnableLocked();
                }
                if((value & accessMask & ControlAdStart) != 0
                    && (control & ControlAdStart) == 0)
                {
                    ArmOrStartConversionLocked();
                }
                UpdateInterruptLocked();
            }

            private void WriteConfiguration1Locked(uint value,
                uint accessMask)
            {
                if(!ConfigurationWriteAllowedLocked())
                {
                    RejectForbiddenWriteLocked("CFGR1");
                    return;
                }
                var candidate = MergeValue(configuration1, value, accessMask,
                    Configuration1Mask);
                if((control & ControlAdEnable) != 0
                    && ((candidate ^ configuration1)
                        & ConfigurationResolutionMask) != 0)
                {
                    RejectForbiddenWriteLocked("CFGR1.RES");
                    candidate = (candidate & ~ConfigurationResolutionMask)
                        | (configuration1 & ConfigurationResolutionMask);
                }
                if((candidate & ConfigurationContinuous) != 0
                    && (candidate & ConfigurationDiscontinuous) != 0)
                {
                    RejectForbiddenWriteLocked("CFGR1.CONT+DISCEN");
                    return;
                }
                var watchdogChannel = (candidate
                    & ConfigurationWatchdog1ChannelMask)
                    >> ConfigurationWatchdog1ChannelShift;
                if(watchdogChannel >= ChannelCount)
                {
                    RejectForbiddenWriteLocked("CFGR1.AWD1CH");
                    return;
                }

                var previousDmaEnable = (configuration1
                    & ConfigurationDmaEnable) != 0;
                configuration1 = candidate;
                var dmaEnable = (configuration1
                    & ConfigurationDmaEnable) != 0;
                if(!dmaEnable)
                {
                    dmaOneShotCompleted = false;
                    DMARequest.Unset();
                }
                else if(!previousDmaEnable)
                {
                    dmaOneShotCompleted = false;
                }
                ResetDisabledWatchdogOutputsLocked();
            }

            private void WriteConfiguration2Locked(uint value,
                uint accessMask)
            {
                if(!ConfigurationWriteAllowedLocked())
                {
                    RejectForbiddenWriteLocked("CFGR2");
                    return;
                }
                var candidate = MergeValue(configuration2, value, accessMask,
                    Configuration2Mask);
                var shift = (candidate & ConfigurationOversamplingShiftMask)
                    >> ConfigurationOversamplingShiftShift;
                if(shift > 8)
                {
                    RejectForbiddenWriteLocked("CFGR2.OVSS");
                    return;
                }
                configuration2 = candidate;
            }

            private void WritePowerLocked(uint value, uint accessMask)
            {
                if((control & ControlAdEnable) != 0)
                {
                    RejectForbiddenWriteLocked("PWRR");
                    return;
                }
                var candidate = MergeValue(power, value, accessMask,
                    PowerMask);
                if((candidate & PowerVrefSecondSample) != 0
                    && (candidate & PowerVrefProtection) == 0)
                {
                    RejectForbiddenWriteLocked("PWRR.VREFSECSMP");
                    return;
                }
                power = candidate;
                if((power & (PowerAutoOff | PowerDeepPowerDown))
                    == (PowerAutoOff | PowerDeepPowerDown))
                {
                    isr &= ~FlagLdoReady;
                    if(pendingEvent == PendingEvent.RegulatorReady)
                    {
                        CancelMainEventLocked();
                    }
                    adcState = AdcState.DeepPowerDown;
                }
                UpdateInterruptLocked();
            }

            private void WriteWatchdogChannelsLocked(int watchdog,
                uint value, uint accessMask)
            {
                if(!ConfigurationWriteAllowedLocked())
                {
                    RejectForbiddenWriteLocked("AWD" + (watchdog + 1)
                        + "CR");
                    return;
                }
                MergeRegisterLocked(ref watchdogChannels[watchdog], value,
                    accessMask, WatchdogChannelMask);
                ResetDisabledWatchdogOutputsLocked();
            }

            private void WriteWatchdogThresholdLocked(int watchdog,
                uint value, uint accessMask)
            {
                MergeRegisterLocked(ref watchdogThresholds[watchdog], value,
                    accessMask, WatchdogThresholdMask);
                if(logicalConversionInProgress)
                {
                    watchdogMaskedForCurrentConversion[watchdog] = true;
                }
            }

            private void WriteCalibrationFactorLocked(uint value,
                uint accessMask)
            {
                if((control & ControlAdEnable) == 0
                    || (control & (ControlAdStart | ControlCalibration)) != 0
                    || rawConversionInProgress)
                {
                    RejectForbiddenWriteLocked("CALFACT");
                    return;
                }
                MergeRegisterLocked(ref calibrationFactor, value, accessMask,
                    CalibrationFactorMask);
                calibrationAnalogEffectApproximationCount++;
            }

            private void WriteCommonConfigurationLocked(uint value,
                uint accessMask)
            {
                if((control & ControlBusyMask) != 0)
                {
                    RejectForbiddenWriteLocked("CCR");
                    return;
                }
                var candidate = MergeValue(commonConfiguration, value,
                    accessMask, CommonConfigurationMask);
                var code = (candidate & CommonPrescalerMask)
                    >> CommonPrescalerShift;
                if(code >= PrescalerDivisors.Length
                    || PrescalerDivisors[code] == 0)
                {
                    RejectForbiddenWriteLocked("CCR.PRESC");
                    return;
                }
                commonConfiguration = candidate;
                RefreshAdcDomainTimersLocked();
            }

            private void ClearInterruptFlagsLocked(uint value)
            {
                var clear = value & InterruptMask;
                var clearedEoc = (clear & FlagEndOfConversion) != 0
                    && (isr & FlagEndOfConversion) != 0;
                isr &= ~clear;
                if((clear & FlagOverrun) != 0)
                {
                    dmaBlockedByOverrun = false;
                }
                if(clearedEoc)
                {
                    DMARequest.Unset();
                    ResumeAfterWaitLocked();
                }
                UpdateInterruptLocked();
            }

            private void ClearEndOfConversionLocked()
            {
                var wasSet = (isr & FlagEndOfConversion) != 0;
                isr &= ~FlagEndOfConversion;
                DMARequest.Unset();
                if(wasSet)
                {
                    ResumeAfterWaitLocked();
                }
                UpdateInterruptLocked();
            }

            private static uint MergeValue(uint previous, uint value,
                uint accessMask, uint registerMask)
            {
                var writable = accessMask & registerMask;
                return (previous & ~writable) | (value & writable);
            }

            private static void MergeRegisterLocked(ref uint register,
                uint value, uint accessMask, uint registerMask)
            {
                register = MergeValue(register, value, accessMask,
                    registerMask);
            }

            private bool ConfigurationWriteAllowedLocked()
            {
                return (control & ControlAdStart) == 0
                    && !rawConversionInProgress && !requiresStopCleanup;
            }

            private void RejectForbiddenWriteLocked(string register)
            {
                forbiddenWriteCount++;
                owner.Log(LogLevel.Warning,
                    "Ignoring ADC4 {0} write outside its documented write window",
                    register);
            }

            private void StartRegulatorLocked()
            {
                isr &= ~FlagLdoReady;
                calibrated = false;
                calibrationFactor = 0;
                if(!analogSupplyAvailable)
                {
                    adcState = AdcState.RegulatorStarting;
                    owner.Log(LogLevel.Warning,
                        "ADC4 regulator requested while the analog supply fixture is unavailable");
                    return;
                }
                adcState = AdcState.RegulatorStarting;
                regulatorUpperBoundTimingCount++;
                ScheduleMicrosecondEventLocked(PendingEvent.RegulatorReady,
                    RegulatorStartupUpperBoundMicroseconds);
            }

            private void DisableRegulatorLocked()
            {
                if(pendingEvent == PendingEvent.RegulatorReady)
                {
                    CancelMainEventLocked();
                }
                control &= ~ControlRegulatorEnable;
                isr &= ~FlagLdoReady;
                calibrationFactor = 0;
                calibrated = false;
                calibrationEnableGuardActive = false;
                adcState = AdcState.PoweredDown;
                UpdateInterruptLocked();
            }

            private void StartCalibrationLocked()
            {
                if((control & ControlRegulatorEnable) == 0
                    || (isr & FlagLdoReady) == 0
                    || (control & (ControlAdEnable | ControlAdStart
                        | ControlAdStop | ControlAdDisable)) != 0
                    || (power & (PowerAutoOff | PowerDeepPowerDown)) != 0
                    || (configuration1 & ConfigurationDmaEnable) != 0)
                {
                    RejectForbiddenWriteLocked("CR.ADCAL");
                    return;
                }
                control |= ControlCalibration;
                isr &= ~FlagEndOfCalibration;
                data = 0;
                adcState = AdcState.Calibrating;
                calibrationUpperBoundTimingCount++;
                CountClockSpecificationLocked();
                ScheduleAdcEventLocked(PendingEvent.CalibrationComplete,
                    CalibrationUpperBoundCycles * QuarterCyclesPerCycle);
                UpdateInterruptLocked();
            }

            private void StartEnableLocked()
            {
                if((control & (ControlCalibration | ControlAdStart
                    | ControlAdStop | ControlAdDisable | ControlAdEnable)) != 0
                    || calibrationEnableGuardActive)
                {
                    RejectForbiddenWriteLocked("CR.ADEN");
                    return;
                }

                var autoOff = (power & PowerAutoOff) != 0;
                var deepAutonomous = autoOff
                    && (power & PowerDeepPowerDown) != 0;
                if(!deepAutonomous
                    && ((control & ControlRegulatorEnable) == 0
                        || (isr & FlagLdoReady) == 0))
                {
                    RejectForbiddenWriteLocked("CR.ADEN");
                    return;
                }

                control |= ControlAdEnable;
                isr &= ~FlagAdcReady;
                if(autoOff)
                {
                    adcState = deepAutonomous
                        ? AdcState.DeepPowerDown : AdcState.AutoOffArmed;
                    UpdateInterruptLocked();
                    return;
                }

                adcState = AdcState.Enabling;
                CountClockSpecificationLocked();
                ScheduleAdcEventLocked(PendingEvent.EnableComplete,
                    EnableStabilizationQuarterCyclesLocked());
            }

            private void DisableAdcLocked()
            {
                if((control & ControlAdEnable) == 0
                    || (control & ControlAdStart) != 0
                    || rawConversionInProgress)
                {
                    RejectForbiddenWriteLocked("CR.ADDIS");
                    return;
                }
                control |= ControlAdDisable;
                if(pendingEvent == PendingEvent.EnableComplete)
                {
                    CancelMainEventLocked();
                }
                // RM0456 exposes no ADDIS completion cycle. Complete at this
                // register boundary and keep the approximation machine-readable.
                commandLatencyApproximationCount++;
                control &= ~(ControlAdEnable | ControlAdDisable);
                isr &= ~FlagAdcReady;
                adcState = (isr & FlagLdoReady) != 0
                    ? AdcState.DisabledReady : AdcState.PoweredDown;
                requiresStopCleanup = false;
                ResetSequenceLocked();
                ResetWatchdogOutputsLocked();
                DMARequest.Unset();
                UpdateInterruptLocked();
            }

            private void StopConversionsLocked()
            {
                if((control & ControlAdEnable) == 0
                    || (control & ControlAdDisable) != 0)
                {
                    RejectForbiddenWriteLocked("CR.ADSTP");
                    return;
                }
                control |= ControlAdStop;
                if((control & ControlAdStart) != 0
                    || rawConversionInProgress || continuationPending
                    || waitingForDataRead || requiresStopCleanup)
                {
                    CancelMainEventLocked();
                    commandLatencyApproximationCount++;
                }
                control &= ~(ControlAdStart | ControlAdStop);
                rawConversionInProgress = false;
                logicalConversionInProgress = false;
                continuationPending = false;
                waitingForDataRead = false;
                requiresStopCleanup = false;
                ResetSequenceLocked();
                DMARequest.Unset();
                // RM says ADSTP might clear AWD outputs but does not define
                // whether it does. This deterministic model clears and counts.
                if(AnyWatchdogOutputSetLocked())
                {
                    watchdogStopOutputApproximationCount++;
                }
                ResetWatchdogOutputsLocked();
                adcState = (power & PowerAutoOff) != 0
                    ? AdcState.AutoOffArmed : AdcState.Ready;
                UpdateInterruptLocked();
            }

            private void ArmOrStartConversionLocked()
            {
                if((control & ControlAdEnable) == 0
                    || (control & ControlAdDisable) != 0
                    || rawConversionInProgress || waitingForDataRead)
                {
                    RejectForbiddenWriteLocked("CR.ADSTART");
                    return;
                }
                var autoOff = (power & PowerAutoOff) != 0;
                if(!autoOff && adcState != AdcState.Ready)
                {
                    RejectForbiddenWriteLocked("CR.ADSTART");
                    return;
                }
                if((configuration2 & ConfigurationTriggeredOversampling) != 0
                    && (configuration2 & ConfigurationOversamplingEnable) != 0
                    && (configuration1 & ConfigurationExternalTriggerEnableMask)
                        == 0)
                {
                    // With TOVS every raw sample requires a new trigger while
                    // ADSTART remains armed. RM0456 does not define a second
                    // software command edge on an already-set rs bit.
                    triggeredOversamplingSoftwareRejectCount++;
                    RejectForbiddenWriteLocked("CR.ADSTART(TOVS software)");
                    return;
                }

                control |= ControlAdStart;
                if((configuration1
                    & ConfigurationExternalTriggerEnableMask) != 0)
                {
                    adcState = autoOff && (power & PowerDeepPowerDown) != 0
                        ? AdcState.DeepPowerDown : AdcState.Armed;
                    return;
                }
                AcceptTriggerLocked(hardware: false);
            }

            private void HandleExternalTriggerEdgeLocked(int source,
                bool rising)
            {
                var selected = (int)((configuration1
                    & ConfigurationExternalTriggerSelectionMask)
                    >> ConfigurationExternalTriggerSelectionShift);
                var polarity = (configuration1
                    & ConfigurationExternalTriggerEnableMask)
                    >> ConfigurationExternalTriggerEnableShift;
                var activeEdge = polarity == 3
                    || (polarity == 1 && rising)
                    || (polarity == 2 && !rising);
                if(source != selected || polarity == 0 || !activeEdge)
                {
                    return;
                }
                if((control & (ControlAdEnable | ControlAdStart))
                    != (ControlAdEnable | ControlAdStart)
                    || rawConversionInProgress || waitingForDataRead
                    || pendingEvent != PendingEvent.None)
                {
                    ignoredTriggerCount++;
                    return;
                }
                if((power & (PowerAutoOff | PowerDeepPowerDown))
                    == (PowerAutoOff | PowerDeepPowerDown)
                    && !autonomousModeEnabled)
                {
                    unsupportedLowPowerIntegrationCount++;
                    ignoredTriggerCount++;
                    return;
                }
                AcceptTriggerLocked(hardware: true);
            }

            private void AcceptTriggerLocked(bool hardware)
            {
                if(sequence.Count == 0 && !BuildSequenceLocked())
                {
                    emptySequenceRejectCount++;
                    if(!hardware)
                    {
                        control &= ~ControlAdStart;
                    }
                    adcState = (power & PowerAutoOff) != 0
                        ? AdcState.AutoOffArmed : AdcState.Ready;
                    return;
                }
                if(sequenceIndex >= sequence.Count)
                {
                    sequenceIndex = 0;
                }
                lastTriggerWasHardware = hardware;
                adcState = AdcState.TriggerLatency;
                CountClockSpecificationLocked();
                ScheduleAdcEventLocked(PendingEvent.TriggerAccepted,
                    TriggerLatencyQuarterCyclesLocked());
            }

            private ulong TriggerLatencyQuarterCyclesLocked()
            {
                var adcClock = AdcClockFrequencyLocked();
                ulong latency;
                if(kernelClockSynchronousToHclk && adcClock != 0
                    && hclkFrequency == adcClock)
                {
                    latency = 4 * QuarterCyclesPerCycle;
                }
                else if(kernelClockSynchronousToHclk && adcClock != 0
                    && hclkFrequency == 2 * adcClock)
                {
                    latency = 4 * QuarterCyclesPerCycle;
                }
                else if(kernelClockSynchronousToHclk && adcClock != 0
                    && hclkFrequency == 4 * adcClock)
                {
                    latency = 15; // exactly 3.75 ADC cycles
                }
                else
                {
                    latency = 4 * QuarterCyclesPerCycle;
                    if(kernelClockSynchronousToHclk)
                    {
                        synchronousTriggerRatioApproximationCount++;
                    }
                    else
                    {
                        asynchronousTriggerPhaseApproximationCount++;
                    }
                }

                if((configuration2 & ConfigurationLowFrequencyTrigger) != 0
                    && ((configuration1 & ConfigurationWait) == 0
                        || !lowFrequencyWaitRearmConsumed))
                {
                    latency += 2 * QuarterCyclesPerCycle;
                    if((configuration1 & ConfigurationWait) != 0)
                    {
                        lowFrequencyWaitRearmConsumed = true;
                    }
                }
                return latency;
            }

            private void HandleAcceptedTriggerLocked()
            {
                if((power & PowerAutoOff) == 0)
                {
                    BeginRawConversionLocked();
                    return;
                }
                if((power & PowerDeepPowerDown) != 0)
                {
                    isr &= ~FlagLdoReady;
                    regulatorUpperBoundTimingCount++;
                    adcState = AdcState.AutonomousRegulatorStarting;
                    ScheduleMicrosecondEventLocked(
                        PendingEvent.AutonomousRegulatorReady,
                        RegulatorStartupUpperBoundMicroseconds);
                    return;
                }
                BeginAutoOffStartupLocked();
            }

            private void BeginAutoOffStartupLocked()
            {
                adcState = AdcState.AutoOffStarting;
                ScheduleAdcEventLocked(PendingEvent.AutoOffStartupComplete,
                    EnableStabilizationQuarterCyclesLocked());
            }

            private bool BuildSequenceLocked()
            {
                sequence.Clear();
                sequenceIndex = 0;
                oversamplingProgress = 0;
                oversamplingAccumulator = 0;
                if((configuration1 & ConfigurationSequencerMode) == 0)
                {
                    var selected = channelSelection
                        & ChannelSelectionFixedMask;
                    if((configuration1 & ConfigurationScanDirection) == 0)
                    {
                        for(var channel = 0; channel < ChannelCount;
                            channel++)
                        {
                            if((selected & (1U << channel)) != 0)
                            {
                                sequence.Add(channel);
                            }
                        }
                    }
                    else
                    {
                        for(var channel = ChannelCount - 1; channel >= 0;
                            channel--)
                        {
                            if((selected & (1U << channel)) != 0)
                            {
                                sequence.Add(channel);
                            }
                        }
                    }
                    return sequence.Count != 0;
                }

                for(var rank = 0; rank < ConfigurableRankCount; rank++)
                {
                    var channel = (int)((channelSelection >> (rank * 4))
                        & 0xFU);
                    if(channel == ConfigurableSequenceTerminator)
                    {
                        break;
                    }
                    // Four-bit fields can encode only channels 0..14; 15 is
                    // the terminator, exactly as RM0456 34.4.9/34.7.10.
                    sequence.Add(channel);
                }
                return sequence.Count != 0;
            }

            private void BeginRawConversionLocked()
            {
                if(sequence.Count == 0 || sequenceIndex >= sequence.Count)
                {
                    emptySequenceRejectCount++;
                    StopConversionsLocked();
                    return;
                }
                if(oversamplingProgress == 0)
                {
                    oversamplingAccumulator = 0;
                    logicalConversionInProgress = true;
                    for(var i = 0; i < WatchdogCount; i++)
                    {
                        watchdogMaskedForCurrentConversion[i] = false;
                    }
                }
                activeChannel = sequence[sequenceIndex];
                lastConvertedChannel = (uint)activeChannel;
                currentRawVrefHoldCount = 0;
                rawConversionInProgress = true;
                adcState = AdcState.Sampling;
                ScheduleAdcEventLocked(PendingEvent.SamplingComplete,
                    SamplingQuarterCyclesLocked(activeChannel));
            }

            private void CompleteSamplingLocked()
            {
                if(!rawConversionInProgress)
                {
                    return;
                }
                isr |= FlagEndOfSampling;
                interruptSynchronizationApproximationCount++;
                sampledRawCode = CaptureRawCodeLocked(activeChannel,
                    out var valid);
                lastInputValid = valid;
                lastRawCode = sampledRawCode;
                adcState = AdcState.Converting;
                ScheduleAdcEventLocked(PendingEvent.ConversionComplete,
                    SarQuarterCyclesLocked());
                UpdateInterruptLocked();
            }

            private void CompleteRawConversionLocked()
            {
                if(!rawConversionInProgress)
                {
                    return;
                }
                rawConversionInProgress = false;
                oversamplingAccumulator += sampledRawCode;
                oversamplingProgress++;
                var target = OversamplingRatioLocked();
                if(oversamplingProgress < target)
                {
                    if((configuration2
                        & ConfigurationTriggeredOversampling) != 0)
                    {
                        PowerDownAfterAutoOffConversionLocked();
                        adcState = (power & PowerDeepPowerDown) != 0
                            && (power & PowerAutoOff) != 0
                            ? AdcState.DeepPowerDown : AdcState.Armed;
                        return;
                    }
                    BeginRawConversionLocked();
                    return;
                }

                CompleteLogicalConversionLocked(target);
            }

            private void CompleteLogicalConversionLocked(int oversamplingRatio)
            {
                var oversampling = (configuration2
                    & ConfigurationOversamplingEnable) != 0;
                uint result;
                uint watchdogData;
                if(oversampling)
                {
                    var shift = (int)((configuration2
                        & ConfigurationOversamplingShiftMask)
                        >> ConfigurationOversamplingShiftShift);
                    var rounded = oversamplingAccumulator;
                    if(shift != 0)
                    {
                        rounded += 1UL << (shift - 1);
                        rounded >>= shift;
                    }
                    result = (uint)(rounded & 0xFFFFU);
                    watchdogData = (result >> 4) & 0xFFFU;
                }
                else
                {
                    var resolution = ResolutionBitsLocked();
                    result = sampledRawCode;
                    watchdogData = sampledRawCode << (12 - resolution);
                    if((configuration1 & ConfigurationAlignment) != 0)
                    {
                        result <<= 16 - resolution;
                    }
                }

                var overrun = (isr & FlagEndOfConversion) != 0;
                if(overrun)
                {
                    isr |= FlagOverrun;
                    overrunCount++;
                    dmaBlockedByOverrun = true;
                    DMARequest.Unset();
                }
                if(!overrun
                    || (configuration1 & ConfigurationOverwriteOnOverrun)
                        != 0)
                {
                    data = result & DataMask;
                }
                isr |= FlagEndOfConversion;
                interruptSynchronizationApproximationCount++;
                EvaluateWatchdogsLocked(activeChannel, watchdogData);

                if((configuration1 & ConfigurationDmaEnable) != 0
                    && !dmaBlockedByOverrun && !dmaOneShotCompleted)
                {
                    DMARequest.Set();
                }

                oversamplingProgress = 0;
                oversamplingAccumulator = 0;
                logicalConversionInProgress = false;
                sequenceIndex++;
                var endOfSequence = sequenceIndex >= sequence.Count;
                if(endOfSequence)
                {
                    sequenceIndex = 0;
                    isr |= FlagEndOfSequence;
                }

                var discontinuous = (configuration1
                    & ConfigurationDiscontinuous) != 0
                    || (oversampling && (configuration2
                        & ConfigurationTriggeredOversampling) != 0);
                var continuous = (configuration1
                    & ConfigurationContinuous) != 0;
                var softwareTrigger = (configuration1
                    & ConfigurationExternalTriggerEnableMask) == 0;

                if(softwareTrigger
                    && ((!continuous && endOfSequence) || discontinuous))
                {
                    control &= ~ControlAdStart;
                    requiresStopCleanup = true;
                }

                continuationPending = !discontinuous
                    && (!endOfSequence || continuous);
                var autoPowerDown = (power & PowerAutoOff) != 0
                    && (endOfSequence || discontinuous
                        || (configuration1 & ConfigurationWait) != 0);
                if(autoPowerDown)
                {
                    PowerDownAfterAutoOffConversionLocked();
                }

                if(continuationPending)
                {
                    if((configuration1 & ConfigurationWait) != 0)
                    {
                        waitingForDataRead = true;
                        adcState = AdcState.WaitingForData;
                    }
                    else
                    {
                        StartPendingContinuationLocked();
                    }
                }
                else if((control & ControlAdStart) != 0)
                {
                    adcState = (power & PowerAutoOff) != 0
                        && (power & PowerDeepPowerDown) != 0
                        ? AdcState.DeepPowerDown : AdcState.Armed;
                }
                else
                {
                    adcState = (power & PowerAutoOff) != 0
                        ? AdcState.AutoOffArmed : AdcState.Ready;
                }
                UpdateInterruptLocked();
            }

            private void StartPendingContinuationLocked()
            {
                if(!continuationPending)
                {
                    return;
                }
                continuationPending = false;
                if((power & PowerAutoOff) != 0
                    && ((power & PowerDeepPowerDown) != 0
                        || adcState == AdcState.AutoOffArmed
                        || adcState == AdcState.DeepPowerDown))
                {
                    if((power & PowerDeepPowerDown) != 0)
                    {
                        regulatorUpperBoundTimingCount++;
                        adcState = AdcState.AutonomousRegulatorStarting;
                        ScheduleMicrosecondEventLocked(
                            PendingEvent.AutonomousRegulatorReady,
                            RegulatorStartupUpperBoundMicroseconds);
                    }
                    else
                    {
                        BeginAutoOffStartupLocked();
                    }
                    return;
                }
                BeginRawConversionLocked();
            }

            private void ResumeAfterWaitLocked()
            {
                if(!waitingForDataRead)
                {
                    return;
                }
                waitingForDataRead = false;
                StartPendingContinuationLocked();
            }

            private void PowerDownAfterAutoOffConversionLocked()
            {
                if((power & PowerAutoOff) == 0)
                {
                    return;
                }
                isr &= ~FlagAdcReady;
                if((power & PowerDeepPowerDown) != 0)
                {
                    isr &= ~FlagLdoReady;
                    adcState = AdcState.DeepPowerDown;
                }
                else
                {
                    adcState = AdcState.AutoOffArmed;
                }
            }

            private uint CaptureRawCodeLocked(int channel, out bool valid)
            {
                uint microvolts;
                valid = TryGetChannelMicrovoltsLocked(channel,
                    out microvolts);
                if(!valid)
                {
                    invalidInputCount++;
                    return 0;
                }
                idealAnalogApproximationCount++;
                if(!calibrated)
                {
                    uncalibratedConversionCount++;
                }
                var resolution = ResolutionBitsLocked();
                var codeCount = 1UL << resolution;
                var scaled = ((ulong)microvolts * codeCount)
                    / referenceVoltageMicrovolts;
                return (uint)Math.Min(codeCount - 1, scaled);
            }

            private bool TryGetChannelMicrovoltsLocked(int channel,
                out uint microvolts)
            {
                microvolts = 0;
                if(IsExternalChannel(channel))
                {
                    if(externalQueues[channel].Count != 0)
                    {
                        microvolts = externalQueues[channel].Dequeue();
                        return true;
                    }
                    if(externalValid[channel])
                    {
                        microvolts = externalMicrovolts[channel];
                        return true;
                    }
                    return false;
                }

                InternalSource source;
                switch(channel)
                {
                case 0:
                    if((commonConfiguration & CommonVrefEnable) == 0)
                    {
                        return false;
                    }
                    source = InternalSource.VrefInt;
                    break;
                case 12:
                    source = InternalSource.Vcore;
                    break;
                case 13:
                    if((commonConfiguration & CommonTemperatureEnable) == 0)
                    {
                        return false;
                    }
                    source = InternalSource.Temperature;
                    break;
                case 14:
                    if((commonConfiguration & CommonVbatEnable) == 0)
                    {
                        return false;
                    }
                    source = InternalSource.Vbat;
                    break;
                case 21:
                    source = (option & OptionDac1OutputSelect) == 0
                        ? InternalSource.Dac1Output1
                        : InternalSource.Dac1Output2;
                    break;
                default:
                    return false;
                }

                if(!internalValid[(int)source])
                {
                    return false;
                }
                internalSourceSettlingApproximationCount++;
                microvolts = internalMicrovolts[(int)source];
                if(source == InternalSource.Vbat)
                {
                    microvolts /= 4;
                }
                return true;
            }

            private void EvaluateWatchdogsLocked(int channel,
                uint comparisonData)
            {
                for(var watchdog = 0; watchdog < WatchdogCount; watchdog++)
                {
                    if(watchdogMaskedForCurrentConversion[watchdog]
                        || !IsWatchdogGuardingLocked(watchdog, channel))
                    {
                        continue;
                    }
                    var threshold = watchdogThresholds[watchdog];
                    var low = threshold & 0xFFFU;
                    var high = (threshold >> 16) & 0xFFFU;
                    var outside = comparisonData < low
                        || comparisonData > high;
                    if(outside)
                    {
                        isr |= FlagWatchdog1 << watchdog;
                        interruptSynchronizationApproximationCount++;
                    }
                    ScheduleWatchdogOutputLocked(watchdog, outside);
                }
            }

            private bool IsWatchdogGuardingLocked(int watchdog, int channel)
            {
                if(watchdog == 0)
                {
                    if((configuration1 & ConfigurationWatchdog1Enable) == 0)
                    {
                        return false;
                    }
                    if((configuration1 & ConfigurationWatchdog1Single) == 0)
                    {
                        return true;
                    }
                    return ((configuration1
                        & ConfigurationWatchdog1ChannelMask)
                        >> ConfigurationWatchdog1ChannelShift) == channel;
                }
                return (watchdogChannels[watchdog]
                    & (1U << channel)) != 0;
            }

            private void ScheduleWatchdogOutputLocked(int watchdog,
                bool level)
            {
                watchdogPendingLevels[watchdog] = level;
                watchdogTimerPending[watchdog] = true;
                var timer = watchdogTimers[watchdog];
                timer.Enabled = false;
                timer.ClearInterrupt();
                timer.Limit = WatchdogOutputDelayCycles
                    * QuarterCyclesPerCycle;
                timer.ResetValue();
                var adcClock = AdcClockFrequencyLocked();
                if(adcClock != 0)
                {
                    timer.Frequency = QuadFrequency(adcClock);
                    timer.Enabled = true;
                }
            }

            private void CompleteWatchdogOutput(int watchdog)
            {
                lock(locker)
                {
                    var timer = watchdogTimers[watchdog];
                    timer.Enabled = false;
                    timer.ClearInterrupt();
                    if(!watchdogTimerPending[watchdog])
                    {
                        return;
                    }
                    watchdogTimerPending[watchdog] = false;
                    watchdogOutputLevels[watchdog] =
                        watchdogPendingLevels[watchdog];
                    watchdogOutputs[watchdog].Set(
                        watchdogPendingLevels[watchdog]);
                }
            }

            private void HandleConcurrentAdcSamplingLocked()
            {
                if((power & PowerVrefProtection) == 0
                    || !rawConversionInProgress
                    || (pendingEvent != PendingEvent.SamplingComplete
                        && pendingEvent != PendingEvent.ConversionComplete))
                {
                    return;
                }
                var maximumHolds = (power & PowerVrefSecondSample) != 0
                    ? 2 : 1;
                if(currentRawVrefHoldCount >= maximumHolds)
                {
                    return;
                }
                currentRawVrefHoldCount++;
                eventTimer.Limit += QuarterCyclesPerCycle;
                scheduledQuarterCycles += QuarterCyclesPerCycle;
                totalScheduledQuarterCycles += QuarterCyclesPerCycle;
            }

            private void CompleteDmaOneShotLocked()
            {
                if((configuration1 & ConfigurationDmaEnable) == 0
                    || (configuration1 & ConfigurationDmaCircular) != 0)
                {
                    ignoredDmaTransferCompleteCount++;
                    return;
                }
                dmaOneShotCompleted = true;
                dmaOneShotCompleteCount++;
                DMARequest.Unset();
                if((control & ControlAdStart) != 0
                    || rawConversionInProgress || continuationPending)
                {
                    CancelMainEventLocked();
                    rawConversionInProgress = false;
                    logicalConversionInProgress = false;
                    waitingForDataRead = false;
                    continuationPending = false;
                    control &= ~ControlAdStart;
                    requiresStopCleanup = true;
                    ResetSequenceLocked();
                    adcState = (power & PowerAutoOff) != 0
                        ? AdcState.AutoOffArmed : AdcState.Ready;
                }
            }

            private void CompleteTimedEvent()
            {
                lock(locker)
                {
                    eventTimer.Enabled = false;
                    eventTimer.ClearInterrupt();
                    var completed = pendingEvent;
                    pendingEvent = PendingEvent.None;
                    eventUsesAdcClock = false;
                    scheduledQuarterCycles = 0;
                    switch(completed)
                    {
                    case PendingEvent.RegulatorReady:
                        if((control & ControlRegulatorEnable) != 0
                            && analogSupplyAvailable)
                        {
                            isr |= FlagLdoReady;
                            interruptSynchronizationApproximationCount++;
                            adcState = AdcState.DisabledReady;
                        }
                        break;
                    case PendingEvent.CalibrationComplete:
                        if((control & ControlCalibration) != 0)
                        {
                            control &= ~ControlCalibration;
                            calibrationFactor = calibrationFactorFixtureValid
                                ? calibrationFactorFixture : 0;
                            if(!calibrationFactorFixtureValid)
                            {
                                calibrationFactorApproximationCount++;
                            }
                            data = calibrationFactor;
                            calibrated = true;
                            isr |= FlagEndOfCalibration;
                            interruptSynchronizationApproximationCount++;
                            calibrationEnableGuardActive = true;
                            adcState = AdcState.DisabledReady;
                            ScheduleAdcEventLocked(
                                PendingEvent.CalibrationGuardComplete,
                                CalibrationEnableGuardCycles
                                    * QuarterCyclesPerCycle);
                        }
                        break;
                    case PendingEvent.CalibrationGuardComplete:
                        calibrationEnableGuardActive = false;
                        break;
                    case PendingEvent.EnableComplete:
                        if((control & ControlAdEnable) != 0)
                        {
                            isr |= FlagAdcReady;
                            interruptSynchronizationApproximationCount++;
                            adcState = AdcState.Ready;
                        }
                        break;
                    case PendingEvent.TriggerAccepted:
                        HandleAcceptedTriggerLocked();
                        break;
                    case PendingEvent.AutonomousRegulatorReady:
                        if((control & (ControlAdEnable | ControlAdStart))
                            == (ControlAdEnable | ControlAdStart))
                        {
                            isr |= FlagLdoReady;
                            interruptSynchronizationApproximationCount++;
                            BeginAutoOffStartupLocked();
                        }
                        break;
                    case PendingEvent.AutoOffStartupComplete:
                        BeginRawConversionLocked();
                        break;
                    case PendingEvent.SamplingComplete:
                        CompleteSamplingLocked();
                        break;
                    case PendingEvent.ConversionComplete:
                        CompleteRawConversionLocked();
                        break;
                    }
                    UpdateInterruptLocked();
                }
            }

            private void ScheduleAdcEventLocked(PendingEvent next,
                ulong quarterCycles)
            {
                CancelMainEventLocked();
                pendingEvent = next;
                eventUsesAdcClock = true;
                scheduledQuarterCycles = quarterCycles;
                totalScheduledQuarterCycles += quarterCycles;
                eventTimer.Limit = quarterCycles;
                eventTimer.ResetValue();
                var adcClock = AdcClockFrequencyLocked();
                if(adcClock != 0)
                {
                    eventTimer.Frequency = QuadFrequency(adcClock);
                    eventTimer.Enabled = true;
                }
            }

            private void ScheduleMicrosecondEventLocked(PendingEvent next,
                ulong microseconds)
            {
                CancelMainEventLocked();
                pendingEvent = next;
                eventUsesAdcClock = false;
                scheduledQuarterCycles = 0;
                eventTimer.Frequency = MicrosecondsPerSecond;
                eventTimer.Limit = microseconds;
                eventTimer.ResetValue();
                eventTimer.Enabled = true;
            }

            private void CancelMainEventLocked()
            {
                eventTimer.Enabled = false;
                eventTimer.ClearInterrupt();
                pendingEvent = PendingEvent.None;
                eventUsesAdcClock = false;
                scheduledQuarterCycles = 0;
            }

            private void RefreshAdcDomainTimersLocked()
            {
                var adcClock = AdcClockFrequencyLocked();
                if(pendingEvent != PendingEvent.None && eventUsesAdcClock)
                {
                    eventTimer.Enabled = false;
                    if(adcClock != 0 && !resetAsserted)
                    {
                        eventTimer.Frequency = QuadFrequency(adcClock);
                        eventTimer.Enabled = true;
                    }
                }
                for(var i = 0; i < watchdogTimers.Length; i++)
                {
                    if(!watchdogTimerPending[i])
                    {
                        continue;
                    }
                    watchdogTimers[i].Enabled = false;
                    if(adcClock != 0 && !resetAsserted)
                    {
                        watchdogTimers[i].Frequency = QuadFrequency(adcClock);
                        watchdogTimers[i].Enabled = true;
                    }
                }
            }

            private ulong AdcClockFrequencyLocked()
            {
                var code = (commonConfiguration & CommonPrescalerMask)
                    >> CommonPrescalerShift;
                if(code >= PrescalerDivisors.Length)
                {
                    return 0;
                }
                var divisor = PrescalerDivisors[code];
                return divisor == 0 ? 0 : kernelClockFrequency / divisor;
            }

            private void CountClockSpecificationLocked()
            {
                var frequency = AdcClockFrequencyLocked();
                if(frequency < MinimumAdcClockFrequency
                    || frequency > MaximumAdcClockFrequency)
                {
                    outOfSpecificationClockCount++;
                }
            }

            private static ulong QuadFrequency(ulong adcClock)
            {
                if(adcClock > UInt64.MaxValue / QuarterCyclesPerCycle)
                {
                    throw new RecoverableException(
                        "ADC4 clock cannot be represented in quarter-cycle time");
                }
                return adcClock * QuarterCyclesPerCycle;
            }

            private ulong SamplingQuarterCyclesLocked(int channel)
            {
                var selectedSecond = (samplingTime
                    & (1U << (SamplingChannelSelectShift + channel))) != 0;
                var code = selectedSecond
                    ? (samplingTime & Sampling2Mask) >> Sampling2Shift
                    : samplingTime & Sampling1Mask;
                return SamplingQuarterCycles[code];
            }

            private ulong SarQuarterCyclesLocked()
            {
                return (ulong)(ResolutionBitsLocked() * QuarterCyclesPerCycle
                    + 2); // N + 0.5 cycles
            }

            private ulong EnableStabilizationQuarterCyclesLocked()
            {
                var channel = FirstSequenceChannelLocked();
                return 3 * QuarterCyclesPerCycle
                    + SamplingQuarterCyclesLocked(channel)
                    + SarQuarterCyclesLocked();
            }

            private int FirstSequenceChannelLocked()
            {
                if((configuration1 & ConfigurationSequencerMode) != 0)
                {
                    var first = (int)(channelSelection & 0xFU);
                    return first == ConfigurableSequenceTerminator ? 0 : first;
                }
                var selected = channelSelection & ChannelSelectionFixedMask;
                if(selected == 0)
                {
                    return 0;
                }
                if((configuration1 & ConfigurationScanDirection) == 0)
                {
                    for(var channel = 0; channel < ChannelCount; channel++)
                    {
                        if((selected & (1U << channel)) != 0)
                        {
                            return channel;
                        }
                    }
                }
                else
                {
                    for(var channel = ChannelCount - 1; channel >= 0;
                        channel--)
                    {
                        if((selected & (1U << channel)) != 0)
                        {
                            return channel;
                        }
                    }
                }
                return 0;
            }

            private int ResolutionBitsLocked()
            {
                switch((configuration1 & ConfigurationResolutionMask)
                    >> ConfigurationResolutionShift)
                {
                case 0: return 12;
                case 1: return 10;
                case 2: return 8;
                default: return 6;
                }
            }

            private int OversamplingRatioLocked()
            {
                if((configuration2 & ConfigurationOversamplingEnable) == 0)
                {
                    return 1;
                }
                var code = (int)((configuration2
                    & ConfigurationOversamplingRatioMask)
                    >> ConfigurationOversamplingRatioShift);
                return 2 << code;
            }

            private void ResetSequenceLocked()
            {
                sequence.Clear();
                sequenceIndex = 0;
                oversamplingProgress = 0;
                oversamplingAccumulator = 0;
                lowFrequencyWaitRearmConsumed = false;
            }

            private void ResetDisabledWatchdogOutputsLocked()
            {
                if((configuration1 & ConfigurationWatchdog1Enable) == 0)
                {
                    CancelWatchdogOutputLocked(0);
                }
                if(watchdogChannels[1] == 0)
                {
                    CancelWatchdogOutputLocked(1);
                }
                if(watchdogChannels[2] == 0)
                {
                    CancelWatchdogOutputLocked(2);
                }
            }

            private void ResetWatchdogOutputsLocked()
            {
                for(var i = 0; i < WatchdogCount; i++)
                {
                    CancelWatchdogOutputLocked(i);
                }
            }

            private void CancelWatchdogOutputLocked(int watchdog)
            {
                watchdogTimers[watchdog].Enabled = false;
                watchdogTimers[watchdog].ClearInterrupt();
                watchdogTimerPending[watchdog] = false;
                watchdogPendingLevels[watchdog] = false;
                watchdogOutputLevels[watchdog] = false;
                watchdogOutputs[watchdog].Unset();
            }

            private bool AnyWatchdogOutputSetLocked()
            {
                // GPIO has no stable public Value accessor across Renode
                // versions; pending/current state is mirrored explicitly.
                for(var i = 0; i < WatchdogCount; i++)
                {
                    if(watchdogOutputLevels[i]
                        || (watchdogTimerPending[i]
                            && watchdogPendingLevels[i]))
                    {
                        return true;
                    }
                }
                return false;
            }

            private void UpdateInterruptLocked()
            {
                IRQ.Set((isr & ier & InterruptMask) != 0);
            }

            private bool ValidateAccessLocked(long offset, int width)
            {
                if((width != 1 && width != 2 && width != 4)
                    || offset < 0 || offset + width > RegisterWindowSize
                    || (offset & 3L) + width > sizeof(uint)
                    || (width == 4 && (offset & 3L) != 0)
                    || (width == 2 && (offset & 1L) != 0))
                {
                    unsupportedRegisterAccessCount++;
                    return false;
                }
                return true;
            }

            private bool AuthorizeAccessLocked(bool secure, bool privileged)
            {
                if(accessController == null
                    || accessController.CanAccessPeripheral(
                        Adc4AttributeInput, secure, privileged))
                {
                    return true;
                }
                illegalRegisterAccessCount++;
                violationController?.ReportIllegalAccess(
                    Adc4IllegalAccessEventInput);
                return false;
            }

            private bool BusAccessibleLocked()
            {
                return interfaceClockEnabled && !resetAsserted;
            }

            private void ResetRegistersLocked(bool clearDiagnostics)
            {
                CancelMainEventLocked();
                for(var i = 0; i < WatchdogCount; i++)
                {
                    watchdogTimers[i].Enabled = false;
                    watchdogTimers[i].ClearInterrupt();
                    watchdogTimerPending[i] = false;
                    watchdogPendingLevels[i] = false;
                    watchdogOutputLevels[i] = false;
                    watchdogMaskedForCurrentConversion[i] = false;
                }
                isr = 0;
                ier = 0;
                control = 0;
                configuration1 = 0;
                configuration2 = 0;
                samplingTime = 0;
                watchdogThresholds[0] = WatchdogThresholdReset;
                watchdogThresholds[1] = WatchdogThresholdReset;
                watchdogThresholds[2] = WatchdogThresholdReset;
                channelSelection = 0;
                data = 0;
                power = 0;
                watchdogChannels[1] = 0;
                watchdogChannels[2] = 0;
                calibrationFactor = 0;
                option = 0;
                commonConfiguration = 0;
                calibrated = false;
                calibrationEnableGuardActive = false;
                rawConversionInProgress = false;
                logicalConversionInProgress = false;
                waitingForDataRead = false;
                continuationPending = false;
                requiresStopCleanup = false;
                dmaBlockedByOverrun = false;
                dmaOneShotCompleted = false;
                dmaTransferCompleteLevel = false;
                concurrentAdcSamplingLevel = false;
                Array.Clear(triggerLevels, 0, triggerLevels.Length);
                ResetSequenceLocked();
                lastInputValid = false;
                lastConvertedChannel = 0;
                lastRawCode = 0;
                sampledRawCode = 0;
                currentRawVrefHoldCount = 0;
                adcState = resetAsserted
                    ? AdcState.ResetHeld : AdcState.PoweredDown;
                IRQ.Unset();
                DMARequest.Unset();
                AnalogWatchdog1.Unset();
                AnalogWatchdog2.Unset();
                AnalogWatchdog3.Unset();

                if(clearDiagnostics)
                {
                    illegalRegisterAccessCount = 0;
                    clockGatedAccessCount = 0;
                    unsupportedRegisterAccessCount = 0;
                    forbiddenWriteCount = 0;
                    injectedConversionRejectCount = 0;
                    emptySequenceRejectCount = 0;
                    ignoredTriggerCount = 0;
                    invalidInputCount = 0;
                    overrunCount = 0;
                    dmaOneShotCompleteCount = 0;
                    ignoredDmaTransferCompleteCount = 0;
                    regulatorUpperBoundTimingCount = 0;
                    calibrationUpperBoundTimingCount = 0;
                    calibrationFactorApproximationCount = 0;
                    asynchronousTriggerPhaseApproximationCount = 0;
                    synchronousTriggerRatioApproximationCount = 0;
                    commandLatencyApproximationCount = 0;
                    idealAnalogApproximationCount = 0;
                    internalSourceSettlingApproximationCount = 0;
                    interruptSynchronizationApproximationCount = 0;
                    outOfSpecificationClockCount = 0;
                    unsupportedLowPowerIntegrationCount = 0;
                    calibrationAnalogEffectApproximationCount = 0;
                    watchdogStopOutputApproximationCount = 0;
                    triggeredOversamplingSoftwareRejectCount = 0;
                    uncalibratedConversionCount = 0;
                    unsupportedInputCount = 0;
                    totalScheduledQuarterCycles = 0;
                }
            }

            private static bool IsExternalChannel(int channel)
            {
                return (channel >= 1 && channel <= 11)
                    || (channel >= 15 && channel <= 20)
                    || channel == 22 || channel == 23;
            }

            private static void AssertExternalChannel(int channel)
            {
                if(!IsExternalChannel(channel))
                {
                    throw new RecoverableException(
                        "ADC4 external pins are channels 1..11, 15..20, 22 and 23");
                }
            }

            private readonly STM32U5_ADC4 owner;
            private readonly STM32U5_GTZC_TZSC accessController;
            private readonly STM32U5_GTZC_TZIC violationController;
            private readonly LimitTimer eventTimer;
            private readonly LimitTimer[] watchdogTimers;
            private readonly GPIO[] watchdogOutputs;
            private readonly object locker = new object();
            private readonly List<int> sequence = new List<int>();
            private readonly bool[] triggerLevels =
                new bool[TriggerInputCount];
            private readonly uint[] externalMicrovolts =
                new uint[ChannelCount];
            private readonly bool[] externalValid =
                new bool[ChannelCount];
            private readonly Queue<uint>[] externalQueues;
            private readonly uint[] internalMicrovolts =
                new uint[InternalSourceCount];
            private readonly bool[] internalValid =
                new bool[InternalSourceCount];
            private readonly uint[] watchdogThresholds =
                new uint[WatchdogCount];
            private readonly uint[] watchdogChannels =
                new uint[WatchdogCount];
            private readonly bool[] watchdogMaskedForCurrentConversion =
                new bool[WatchdogCount];
            private readonly bool[] watchdogTimerPending =
                new bool[WatchdogCount];
            private readonly bool[] watchdogPendingLevels =
                new bool[WatchdogCount];
            private readonly bool[] watchdogOutputLevels =
                new bool[WatchdogCount];

            private ulong hclkFrequency;
            private ulong kernelClockFrequency;
            private uint referenceVoltageMicrovolts;
            private bool kernelClockSynchronousToHclk;
            private bool interfaceClockEnabled;
            private bool resetAsserted;
            private bool autonomousModeEnabled;
            private bool analogSupplyAvailable = true;

            private uint isr;
            private uint ier;
            private uint control;
            private uint configuration1;
            private uint configuration2;
            private uint samplingTime;
            private uint channelSelection;
            private uint data;
            private uint power;
            private uint calibrationFactor;
            private uint option;
            private uint commonConfiguration;

            private PendingEvent pendingEvent;
            private AdcState adcState;
            private int sequenceIndex;
            private int activeChannel;
            private int oversamplingProgress;
            private int currentRawVrefHoldCount;
            private ulong oversamplingAccumulator;
            private ulong scheduledQuarterCycles;
            private ulong totalScheduledQuarterCycles;
            private uint sampledRawCode;
            private uint lastRawCode;
            private uint lastConvertedChannel;
            private uint calibrationFactorFixture;
            private bool eventUsesAdcClock;
            private bool calibrated;
            private bool calibrationEnableGuardActive;
            private bool calibrationFactorFixtureValid;
            private bool rawConversionInProgress;
            private bool logicalConversionInProgress;
            private bool waitingForDataRead;
            private bool continuationPending;
            private bool requiresStopCleanup;
            private bool dmaBlockedByOverrun;
            private bool dmaOneShotCompleted;
            private bool dmaTransferCompleteLevel;
            private bool concurrentAdcSamplingLevel;
            private bool lastInputValid;
            private bool lastTriggerWasHardware;
            private bool lowFrequencyWaitRearmConsumed;

            private ulong illegalRegisterAccessCount;
            private ulong clockGatedAccessCount;
            private ulong unsupportedRegisterAccessCount;
            private ulong forbiddenWriteCount;
            private ulong injectedConversionRejectCount;
            private ulong emptySequenceRejectCount;
            private ulong ignoredTriggerCount;
            private ulong invalidInputCount;
            private ulong overrunCount;
            private ulong dmaOneShotCompleteCount;
            private ulong ignoredDmaTransferCompleteCount;
            private ulong regulatorUpperBoundTimingCount;
            private ulong calibrationUpperBoundTimingCount;
            private ulong calibrationFactorApproximationCount;
            private ulong asynchronousTriggerPhaseApproximationCount;
            private ulong synchronousTriggerRatioApproximationCount;
            private ulong commandLatencyApproximationCount;
            private ulong idealAnalogApproximationCount;
            private ulong internalSourceSettlingApproximationCount;
            private ulong interruptSynchronizationApproximationCount;
            private ulong outOfSpecificationClockCount;
            private ulong unsupportedLowPowerIntegrationCount;
            private ulong calibrationAnalogEffectApproximationCount;
            private ulong watchdogStopOutputApproximationCount;
            private ulong triggeredOversamplingSoftwareRejectCount;
            private ulong uncalibratedConversionCount;
            private ulong unsupportedInputCount;

            private const long InterruptAndStatusOffset = 0x000;
            private const long InterruptEnableOffset = 0x004;
            private const long ControlOffset = 0x008;
            private const long Configuration1Offset = 0x00C;
            private const long Configuration2Offset = 0x010;
            private const long SamplingTimeOffset = 0x014;
            private const long Watchdog1ThresholdOffset = 0x020;
            private const long Watchdog2ThresholdOffset = 0x024;
            private const long ChannelSelectionOffset = 0x028;
            private const long Watchdog3ThresholdOffset = 0x02C;
            private const long DataOffset = 0x040;
            private const long PowerOffset = 0x044;
            private const long Watchdog2ChannelsOffset = 0x0A0;
            private const long Watchdog3ChannelsOffset = 0x0A4;
            private const long CalibrationFactorOffset = 0x0C4;
            private const long OptionOffset = 0x0D0;
            private const long CommonConfigurationOffset = 0x308;

            private const uint FlagAdcReady = 1U << 0;
            private const uint FlagEndOfSampling = 1U << 1;
            private const uint FlagEndOfConversion = 1U << 2;
            private const uint FlagEndOfSequence = 1U << 3;
            private const uint FlagOverrun = 1U << 4;
            private const uint FlagWatchdog1 = 1U << 7;
            private const uint FlagEndOfCalibration = 1U << 11;
            private const uint FlagLdoReady = 1U << 12;
            private const uint InterruptMask = 0x00001B9FU;

            private const uint ControlAdEnable = 1U << 0;
            private const uint ControlAdDisable = 1U << 1;
            private const uint ControlAdStart = 1U << 2;
            private const uint ControlInjectedStart = 1U << 3;
            private const uint ControlAdStop = 1U << 4;
            private const uint ControlInjectedStop = 1U << 5;
            private const uint ControlRegulatorEnable = 1U << 28;
            private const uint ControlCalibration = 1U << 31;
            private const uint ControlMask = 0x90000017U;
            private const uint ControlBusyMask = ControlAdEnable
                | ControlAdDisable | ControlAdStart | ControlAdStop
                | ControlCalibration;

            private const uint ConfigurationDmaEnable = 1U << 0;
            private const uint ConfigurationDmaCircular = 1U << 1;
            private const uint ConfigurationResolutionShift = 2;
            private const uint ConfigurationResolutionMask = 3U << 2;
            private const uint ConfigurationScanDirection = 1U << 4;
            private const uint ConfigurationAlignment = 1U << 5;
            private const uint ConfigurationExternalTriggerSelectionShift = 6;
            private const uint ConfigurationExternalTriggerSelectionMask =
                7U << 6;
            private const uint ConfigurationExternalTriggerEnableShift = 10;
            private const uint ConfigurationExternalTriggerEnableMask =
                3U << 10;
            private const uint ConfigurationOverwriteOnOverrun = 1U << 12;
            private const uint ConfigurationContinuous = 1U << 13;
            private const uint ConfigurationWait = 1U << 14;
            private const uint ConfigurationDiscontinuous = 1U << 16;
            private const uint ConfigurationSequencerMode = 1U << 21;
            private const uint ConfigurationWatchdog1Single = 1U << 22;
            private const uint ConfigurationWatchdog1Enable = 1U << 23;
            private const int ConfigurationWatchdog1ChannelShift = 26;
            private const uint ConfigurationWatchdog1ChannelMask = 0x1FU << 26;
            private const uint Configuration1Mask = 0x7CE17DFFU;

            private const uint ConfigurationOversamplingEnable = 1U << 0;
            private const int ConfigurationOversamplingRatioShift = 2;
            private const uint ConfigurationOversamplingRatioMask = 7U << 2;
            private const int ConfigurationOversamplingShiftShift = 5;
            private const uint ConfigurationOversamplingShiftMask = 0xFU << 5;
            private const uint ConfigurationTriggeredOversampling = 1U << 9;
            private const uint ConfigurationLowFrequencyTrigger = 1U << 29;
            private const uint Configuration2Mask = 0x200003FDU;

            private const uint Sampling1Mask = 0x7U;
            private const int Sampling2Shift = 4;
            private const uint Sampling2Mask = 0x7U << Sampling2Shift;
            private const int SamplingChannelSelectShift = 8;
            private const uint SamplingTimeMask = 0xFFFFFF77U;
            private const uint WatchdogThresholdMask = 0x0FFF0FFFU;
            private const uint WatchdogThresholdReset = 0x0FFF0000U;
            private const uint ChannelSelectionFixedMask = 0x00FFFFFFU;
            private const uint DataMask = 0x0000FFFFU;
            private const uint PowerAutoOff = 1U << 0;
            private const uint PowerDeepPowerDown = 1U << 1;
            private const uint PowerVrefProtection = 1U << 2;
            private const uint PowerVrefSecondSample = 1U << 3;
            private const uint PowerMask = 0xFU;
            private const uint WatchdogChannelMask = 0x00FFFFFFU;
            private const uint CalibrationFactorMask = 0x7FU;
            private const uint OptionDac1OutputSelect = 1U << 0;
            private const uint OptionMask = 1U;
            private const int CommonPrescalerShift = 18;
            private const uint CommonPrescalerMask = 0xFU << 18;
            private const uint CommonVrefEnable = 1U << 22;
            private const uint CommonTemperatureEnable = 1U << 23;
            private const uint CommonVbatEnable = 1U << 24;
            private const uint CommonConfigurationMask = 0x01FC0000U;

            private const int Adc4AttributeInput = 8;
            private const int Adc4IllegalAccessEventInput = 8;
            private const int ChannelCount = 24;
            private const int ConfigurableRankCount = 8;
            private const int ConfigurableSequenceTerminator = 15;
            private const int WatchdogCount = 3;
            private const int InternalSourceCount = 6;
            private const ulong QuarterCyclesPerCycle = 4;
            private const ulong RegulatorStartupUpperBoundMicroseconds = 25;
            private const ulong CalibrationUpperBoundCycles = 123;
            private const ulong CalibrationEnableGuardCycles = 4;
            private const ulong WatchdogOutputDelayCycles = 2;
            private const ulong MicrosecondsPerSecond = 1000000;
            private const ulong MinimumAdcClockFrequency = 140000;
            private const ulong MaximumAdcClockFrequency = 55000000;

            private static readonly uint[] PrescalerDivisors =
            {
                1, 2, 4, 6, 8, 10, 12, 16, 32, 64, 128, 256, 0, 0, 0, 0,
            };
            private static readonly ulong[] SamplingQuarterCycles =
            {
                6, 14, 30, 50, 78, 158, 318, 3258,
            };
        }

        private enum InternalSource
        {
            VrefInt,
            Vcore,
            Temperature,
            Vbat,
            Dac1Output1,
            Dac1Output2,
        }

        private enum PendingEvent
        {
            None,
            RegulatorReady,
            CalibrationComplete,
            CalibrationGuardComplete,
            EnableComplete,
            TriggerAccepted,
            AutonomousRegulatorReady,
            AutoOffStartupComplete,
            SamplingComplete,
            ConversionComplete,
        }

        private enum AdcState
        {
            ResetHeld,
            PoweredDown,
            RegulatorStarting,
            DisabledReady,
            Calibrating,
            Enabling,
            Ready,
            Armed,
            TriggerLatency,
            AutonomousRegulatorStarting,
            AutoOffStarting,
            AutoOffArmed,
            DeepPowerDown,
            Sampling,
            Converting,
            WaitingForData,
        }

        private readonly ADC4State state;
        private readonly IBusController sysbus;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;

        private const int TriggerInputCount = 8;
        private const int DmaTransferCompleteInput = 8;
        private const int ConcurrentAdcSamplingInput = 9;
        private const long RegisterWindowSize = 0x400;
    }
}
