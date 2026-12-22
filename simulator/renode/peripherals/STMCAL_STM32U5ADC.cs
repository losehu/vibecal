// STM32U575 ADC1/ADC12 programmer-visible behavioral model.
//
// Fidelity scope:
// * STM32U575 ADC1 register layout needed by the STM32U5 HAL;
// * W1C ISR flags and read-set/self-clearing CR commands;
// * regulator, calibration, enable and single regular-conversion events driven
//   by Renode virtual time (never by register-read counts);
// * sampling and SAR durations expressed in the active ADC clock domain;
// * ADC12 common prescaler, twenty externally driven voltage channels and IRQ.
//
// This remains behavioral-partial. It does not claim die RTL, AHB arbitration,
// oscillator phase, analog PVT/noise/DNL/INL, injected conversions, watchdogs,
// DMA, oversampling or multi-rank sequencing. Timing choices are limited to
// public RM0456/DS13737 boundaries and are called out where the public document
// does not define a finer internal latency.

using System;
using System.Threading;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Sensor;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    // ADC12 common registers are mapped at ADC1 + 0x300. The STM32U575 SVD
    // exposes only CCR at common offset 0x8.
    public class STM32U5_ADC12Common : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_ADC12Common()
        {
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                ccr = 0;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(offset == CommonConfigurationOffset)
                {
                    return ccr;
                }
                this.NoisyLog("Read from reserved ADC12 common offset 0x{0:X}", offset);
                return 0;
            }
        }

        public ushort ReadWord(long offset)
        {
            lock(locker)
            {
                if(!TryDecodePartialAccess(offset, 2, out var shift))
                {
                    return 0;
                }
                return (ushort)(ccr >> shift);
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                if(!TryDecodePartialAccess(offset, 1, out var shift))
                {
                    return 0;
                }
                return (byte)(ccr >> shift);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(offset != CommonConfigurationOffset)
                {
                    this.NoisyLog("Write to reserved ADC12 common offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }
                WriteCcrLocked(value, UInt32.MaxValue);
            }
        }

        public void WriteWord(long offset, ushort value)
        {
            lock(locker)
            {
                if(!TryDecodePartialAccess(offset, 2, out var shift))
                {
                    return;
                }
                WriteCcrLocked((uint)value << shift, 0xFFFFU << shift);
            }
        }

        public void WriteByte(long offset, byte value)
        {
            lock(locker)
            {
                if(!TryDecodePartialAccess(offset, 1, out var shift))
                {
                    return;
                }
                WriteCcrLocked((uint)value << shift, 0xFFU << shift);
            }
        }

        public uint GetPrescalerCode()
        {
            lock(locker)
            {
                return (ccr & PrescalerMask) >> PrescalerShift;
            }
        }

        public uint GetPrescalerDivisor()
        {
            lock(locker)
            {
                return PrescalerDivisors[(ccr & PrescalerMask) >> PrescalerShift];
            }
        }

        public long Size => RegisterWindowSize;

        internal void Attach(STM32U5_ADC1 adc)
        {
            lock(locker)
            {
                attachedAdc = adc;
            }
        }

        internal uint PrescalerCode
        {
            get
            {
                lock(locker)
                {
                    return (ccr & PrescalerMask) >> PrescalerShift;
                }
            }
        }

        internal uint PrescalerDivisor
        {
            get
            {
                lock(locker)
                {
                    return PrescalerDivisors[(ccr & PrescalerMask) >> PrescalerShift];
                }
            }
        }

        private void WriteCcrLocked(uint value, uint accessMask)
        {
            if(attachedAdc != null && !attachedAdc.CommonConfigurationWritable)
            {
                this.Log(LogLevel.Warning, "Ignoring ADC12.CCR write while ADC1 is enabled or busy");
                return;
            }

            var writableMask = CommonConfigurationMask & accessMask;
            ccr = (ccr & ~writableMask) | (value & writableMask);
            var code = (ccr & PrescalerMask) >> PrescalerShift;
            if(PrescalerDivisors[code] == 0)
            {
                this.Log(LogLevel.Warning, "ADC12.CCR.PRESC code {0} is reserved; ADC clock is stopped in this model", code);
            }
        }

        private bool TryDecodePartialAccess(long offset, int width, out int shift)
        {
            shift = 0;
            if(offset < CommonConfigurationOffset
                || offset + width > CommonConfigurationOffset + sizeof(uint))
            {
                this.NoisyLog("Partial access to reserved ADC12 common offset 0x{0:X}", offset);
                return false;
            }
            shift = (int)((offset - CommonConfigurationOffset) * 8);
            return true;
        }

        private STM32U5_ADC1 attachedAdc;
        private uint ccr;
        private readonly object locker = new object();

        private const long RegisterWindowSize = 0xC;
        private const long CommonConfigurationOffset = 0x8;
        private const int PrescalerShift = 18;
        private const uint PrescalerMask = 0xFU << PrescalerShift;
        private const uint CommonConfigurationMask = 0x01FC0000U;
        private static readonly uint[] PrescalerDivisors =
        {
            1, 2, 4, 6, 8, 10, 12, 16, 32, 64, 128, 256, 0, 0, 0, 0,
        };
    }

    public class STM32U5_ADC1 : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize, IADC
    {
        public STM32U5_ADC1(
            IMachine machine,
            STM32U5_ADC12Common common = null,
            IDoubleWordPeripheral rcc = null,
            IDoubleWordPeripheral pwr = null,
            IDoubleWordPeripheral gpioA = null,
            uint referenceVoltageMicrovolts = 3300000,
            ulong manualKernelClockFrequency = 0,
            ulong hclkFrequency = 160000000,
            ulong sysclkFrequency = 160000000,
            ulong pll2rFrequency = 0,
            ulong hseFrequency = 25000000,
            ulong hsi16Frequency = 16000000,
            ulong msikFrequency = 4000000)
        {
            if(referenceVoltageMicrovolts == 0)
            {
                throw new ConstructionException("ADC reference voltage must be greater than zero");
            }

            this.machine = machine;
            this.common = common ?? new STM32U5_ADC12Common();
            this.rcc = rcc;
            this.pwr = pwr;
            this.gpioA = gpioA;
            this.referenceVoltageMicrovolts = referenceVoltageMicrovolts;
            this.manualKernelClockFrequency = manualKernelClockFrequency;
            this.hclkFrequency = hclkFrequency;
            this.sysclkFrequency = sysclkFrequency;
            this.pll2rFrequency = pll2rFrequency;
            this.hseFrequency = hseFrequency;
            this.hsi16Frequency = hsi16Frequency;
            this.msikFrequency = msikFrequency;

            IRQ = new GPIO();
            eventTimer = new LimitTimer(
                machine.ClockSource,
                frequency: 1000000,
                owner: this,
                localName: "adc1EventClock",
                limit: UInt64.MaxValue,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: false);
            eventTimer.LimitReached += OnTimedEvent;
            this.common.Attach(this);
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                eventTimer.Reset();
                pendingEvent = PendingEvent.None;
                state = AdcState.DeepPowerDown;
                control = ControlDeepPowerDown;
                isr = 0;
                ier = 0;
                cfgr1 = Configuration1Reset;
                cfgr2 = 0;
                smpr1 = 0;
                smpr2 = 0;
                pcsel = 0;
                sqr1 = 0;
                sqr2 = 0;
                sqr3 = 0;
                sqr4 = 0;
                difsel = 0;
                data = 0;
                calibrationFactor = 0;
                calibrationFactor2 = 0;
                calibrated = false;
                lastConversionInputValid = false;
                lastConvertedChannel = 0;
                invalidInputCount = 0;
                clockGatedAccessCount = 0;
                unsupportedOperationCount = 0;
                Volatile.Write(ref commonConfigurationBlocked, 0);
                IRQ.Unset();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                return ReadRegisterLocked(offset, sideEffects: true);
            }
        }

        public ushort ReadWord(long offset)
        {
            lock(locker)
            {
                if(!TryDecodePartialAccess(offset, 2, out var alignedOffset, out var shift))
                {
                    return 0;
                }
                return (ushort)(ReadRegisterLocked(alignedOffset, sideEffects: true) >> shift);
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                if(!TryDecodePartialAccess(offset, 1, out var alignedOffset, out var shift))
                {
                    return 0;
                }
                return (byte)(ReadRegisterLocked(alignedOffset, sideEffects: true) >> shift);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!InterfaceClockEnabledLocked())
                {
                    clockGatedAccessCount++;
                    this.NoisyLog("Ignoring ADC1 write while RCC ADC12 interface clock is disabled: offset=0x{0:X}", offset);
                    return;
                }
                WriteRegisterLocked(offset, value);
            }
        }

        public void WriteWord(long offset, ushort value)
        {
            lock(locker)
            {
                WritePartialLocked(offset, value, 2);
            }
        }

        public void WriteByte(long offset, byte value)
        {
            lock(locker)
            {
                WritePartialLocked(offset, value, 1);
            }
        }

        public void SetADCValue(int channel, uint valueMicrovolts)
        {
            AssertChannel(channel);
            lock(locker)
            {
                directChannelMicrovolts[channel] = valueMicrovolts;
            }
        }

        public uint GetADCValue(int channel)
        {
            AssertChannel(channel);
            lock(locker)
            {
                return GetChannelMicrovoltsLocked(channel);
            }
        }

        public void SetChannelVoltage(int channel, decimal voltage)
        {
            AssertChannel(channel);
            if(voltage < 0 || voltage * 1000000m > UInt32.MaxValue)
            {
                throw new RecoverableException("ADC channel voltage is outside the representable non-negative range");
            }
            SetADCValue(channel, (uint)(voltage * 1000000m));
        }

        public decimal GetChannelVoltage(int channel)
        {
            return GetADCValue(channel) / 1000000m;
        }

        public void SetReferenceVoltage(decimal voltage)
        {
            if(voltage <= 0 || voltage * 1000000m > UInt32.MaxValue)
            {
                throw new RecoverableException("ADC reference voltage is outside the representable positive range");
            }
            lock(locker)
            {
                referenceVoltageMicrovolts = (uint)(voltage * 1000000m);
            }
        }

        public void SetManualKernelClockFrequency(ulong frequency)
        {
            lock(locker)
            {
                manualKernelClockFrequency = frequency;
            }
        }

        public void SetManualInterfaceClockEnabled(bool enabled)
        {
            lock(locker)
            {
                manualInterfaceClockEnabled = enabled;
            }
        }

        public ulong GetAdcClockFrequency()
        {
            lock(locker)
            {
                return AdcClockFrequencyLocked();
            }
        }

        public string GetState()
        {
            lock(locker)
            {
                return state.ToString();
            }
        }

        public bool GetLastConversionInputValid()
        {
            lock(locker)
            {
                return lastConversionInputValid;
            }
        }

        public uint GetLastConvertedChannel()
        {
            lock(locker)
            {
                return lastConvertedChannel;
            }
        }

        public ulong GetInvalidInputCount()
        {
            lock(locker)
            {
                return invalidInputCount;
            }
        }

        public ulong GetClockGatedAccessCount()
        {
            lock(locker)
            {
                return clockGatedAccessCount;
            }
        }

        public ulong GetUnsupportedOperationCount()
        {
            lock(locker)
            {
                return unsupportedOperationCount;
            }
        }

        public long Size => RegisterWindowSize;

        public GPIO IRQ { get; }

        public int ADCChannelCount => ChannelCount;

        internal bool CommonConfigurationWritable => Volatile.Read(ref commonConfigurationBlocked) == 0;

        private uint ReadRegisterLocked(long offset, bool sideEffects)
        {
            switch((Registers)offset)
            {
            case Registers.InterruptAndStatus:
                return isr;
            case Registers.InterruptEnable:
                return ier;
            case Registers.Control:
                return control;
            case Registers.Configuration1:
                return cfgr1;
            case Registers.Configuration2:
                return cfgr2;
            case Registers.SamplingTime1:
                return smpr1;
            case Registers.SamplingTime2:
                return smpr2;
            case Registers.ChannelPreselection:
                return pcsel;
            case Registers.RegularSequence1:
                return sqr1;
            case Registers.RegularSequence2:
                return sqr2;
            case Registers.RegularSequence3:
                return sqr3;
            case Registers.RegularSequence4:
                return sqr4;
            case Registers.Data:
                if(sideEffects)
                {
                    isr &= ~FlagEndOfConversion;
                    UpdateInterruptLocked();
                }
                return data;
            case Registers.DifferentialSelection:
                return difsel;
            case Registers.CalibrationFactor:
                return calibrationFactor;
            case Registers.CalibrationFactor2:
                return calibrationFactor2;
            default:
                this.NoisyLog("Read from unsupported ADC1 offset 0x{0:X}", offset);
                return 0;
            }
        }

        private void WriteRegisterLocked(long offset, uint value)
        {
            switch((Registers)offset)
            {
            case Registers.InterruptAndStatus:
                isr &= ~(value & ClearableInterruptFlags);
                UpdateInterruptLocked();
                break;
            case Registers.InterruptEnable:
                ier = value & InterruptEnableMask;
                UpdateInterruptLocked();
                break;
            case Registers.Control:
                WriteControlLocked(value);
                break;
            case Registers.Configuration1:
                cfgr1 = Configuration1Reset | (value & Configuration1WritableMask);
                break;
            case Registers.Configuration2:
                cfgr2 = value;
                break;
            case Registers.SamplingTime1:
                smpr1 = value & SamplingTimeMask;
                break;
            case Registers.SamplingTime2:
                smpr2 = value & SamplingTimeMask;
                break;
            case Registers.ChannelPreselection:
                pcsel = value & ChannelMask;
                break;
            case Registers.RegularSequence1:
                sqr1 = value;
                break;
            case Registers.RegularSequence2:
                sqr2 = value;
                break;
            case Registers.RegularSequence3:
                sqr3 = value;
                break;
            case Registers.RegularSequence4:
                sqr4 = value;
                break;
            case Registers.Data:
                this.NoisyLog("Ignoring write to read-only ADC1.DR: 0x{0:X8}", value);
                break;
            case Registers.DifferentialSelection:
                if((control & ControlAdEnable) != 0)
                {
                    this.Log(LogLevel.Warning, "Ignoring ADC1.DIFSEL write while ADC is enabled");
                }
                else
                {
                    difsel = value & ChannelMask;
                }
                break;
            case Registers.CalibrationFactor:
                // LATCH_COEF/CAPTURE_COEF are write-one commands and do not
                // persist. The deterministic model retains only the visible
                // factor/address/validity payload.
                calibrationFactor = value & CalibrationFactorStoredMask;
                break;
            case Registers.CalibrationFactor2:
                calibrationFactor2 = value;
                break;
            default:
                this.NoisyLog("Write to unsupported ADC1 offset 0x{0:X}: 0x{1:X8}", offset, value);
                break;
            }
        }

        private void WritePartialLocked(long offset, uint value, int width)
        {
            if(!InterfaceClockEnabledLocked())
            {
                clockGatedAccessCount++;
                this.NoisyLog("Ignoring partial ADC1 write while RCC ADC12 interface clock is disabled: offset=0x{0:X}", offset);
                return;
            }
            if(!TryDecodePartialAccess(offset, width, out var alignedOffset, out var shift))
            {
                return;
            }

            var accessMask = (width == 1 ? 0xFFU : 0xFFFFU) << shift;
            var shiftedValue = value << shift;
            if(alignedOffset == (long)Registers.InterruptAndStatus)
            {
                WriteRegisterLocked(alignedOffset, shiftedValue & accessMask);
                return;
            }
            var previous = ReadRegisterLocked(alignedOffset, sideEffects: false);
            WriteRegisterLocked(alignedOffset, (previous & ~accessMask) | (shiftedValue & accessMask));
        }

        private bool TryDecodePartialAccess(long offset, int width, out long alignedOffset, out int shift)
        {
            alignedOffset = offset & ~3L;
            shift = (int)((offset & 3L) * 8L);
            if(offset < 0 || offset + width > RegisterWindowSize
                || (offset & 3L) + width > sizeof(uint))
            {
                this.NoisyLog("Unsupported ADC1 partial access at 0x{0:X}, width {1}", offset, width);
                return false;
            }
            return true;
        }

        private void WriteControlLocked(uint value)
        {
            var requestedDeepPowerDown = (value & ControlDeepPowerDown) != 0;
            if(requestedDeepPowerDown)
            {
                if((control & (ControlAdEnable | ControlAdStart | ControlCalibration)) != 0)
                {
                    this.Log(LogLevel.Warning, "Ignoring ADC1.DEEPPWD while ADC is enabled or busy");
                    return;
                }
                EnterDeepPowerDownLocked();
                return;
            }

            control &= ~ControlDeepPowerDown;
            control = (control & ~ControlConfigurationMask) | (value & ControlConfigurationMask);

            var regulatorRequested = (value & ControlRegulatorEnable) != 0;
            if(regulatorRequested)
            {
                if((control & ControlRegulatorEnable) == 0)
                {
                    control |= ControlRegulatorEnable;
                    StartRegulatorLocked();
                }
            }
            else if((control & ControlRegulatorEnable) != 0)
            {
                DisableRegulatorLocked();
            }

            // Command bits are processed before ADEN. HAL uses read-modify-write
            // for ADDIS, so the value contains the already-set ADEN bit too.
            if((value & ControlAdDisable) != 0)
            {
                DisableAdcLocked();
                return;
            }
            if((value & ControlAdStop) != 0)
            {
                StopRegularConversionLocked();
            }
            if((value & ControlCalibration) != 0 && (control & ControlCalibration) == 0)
            {
                StartCalibrationLocked();
                return;
            }
            if((value & ControlAdEnable) != 0 && (control & ControlAdEnable) == 0)
            {
                StartEnableLocked();
            }
            if((value & ControlAdStart) != 0 && (control & ControlAdStart) == 0)
            {
                StartRegularConversionLocked();
            }
            if((value & (ControlInjectedStart | ControlInjectedStop)) != 0)
            {
                unsupportedOperationCount++;
                this.Log(LogLevel.Warning, "ADC1 injected conversions are outside this behavioral model's fidelity scope");
            }
        }

        private void EnterDeepPowerDownLocked()
        {
            CancelTimedEventLocked();
            control = ControlDeepPowerDown;
            isr = 0;
            calibrated = false;
            state = AdcState.DeepPowerDown;
            Volatile.Write(ref commonConfigurationBlocked, 0);
            UpdateInterruptLocked();
        }

        private void StartRegulatorLocked()
        {
            isr &= ~FlagLdoReady;
            if(!AnalogSupplyValidLocked())
            {
                state = AdcState.RegulatorStarting;
                this.Log(LogLevel.Warning, "ADC1 regulator requested while PWR.SVMCR.ASV is clear");
                return;
            }
            state = AdcState.RegulatorStarting;
            ScheduleTimedEventLocked(PendingEvent.RegulatorReady, 1000000, RegulatorStartupMicroseconds);
        }

        private void DisableRegulatorLocked()
        {
            CancelTimedEventLocked();
            control &= ~(ControlRegulatorEnable | ControlAdEnable | ControlAdStart
                | ControlAdStop | ControlAdDisable | ControlCalibration);
            isr &= ~FlagLdoReady;
            state = AdcState.PoweredDown;
            Volatile.Write(ref commonConfigurationBlocked, 0);
            UpdateInterruptLocked();
        }

        private void StartCalibrationLocked()
        {
            if((control & ControlDeepPowerDown) != 0
                || (control & ControlRegulatorEnable) == 0
                || (isr & FlagLdoReady) == 0
                || (control & (ControlAdEnable | ControlAdStart)) != 0)
            {
                this.Log(LogLevel.Warning, "Ignoring ADC1 calibration command because its power/disabled prerequisites are not met");
                return;
            }

            control |= ControlCalibration;
            state = AdcState.Calibrating;
            Volatile.Write(ref commonConfigurationBlocked, 1);
            var frequency = AdcClockFrequencyLocked();
            if(frequency == 0)
            {
                this.Log(LogLevel.Warning, "ADC1 calibration is waiting indefinitely because adc_ker_ck is not running");
                return;
            }
            var cycles = (control & ControlCalibrationLinearity) != 0
                ? OffsetAndLinearityCalibrationCycles
                : OffsetCalibrationCycles;
            ScheduleTimedEventLocked(PendingEvent.CalibrationComplete, frequency, cycles);
        }

        private void StartEnableLocked()
        {
            if((control & ControlDeepPowerDown) != 0
                || (control & ControlRegulatorEnable) == 0
                || (isr & FlagLdoReady) == 0
                || (control & (ControlCalibration | ControlAdDisable | ControlAdStop | ControlAdStart)) != 0)
            {
                this.Log(LogLevel.Warning, "Ignoring ADC1 ADEN because its power/idle prerequisites are not met");
                return;
            }

            control |= ControlAdEnable;
            state = AdcState.Enabling;
            Volatile.Write(ref commonConfigurationBlocked, 1);
            var frequency = AdcClockFrequencyLocked();
            if(frequency == 0)
            {
                this.Log(LogLevel.Warning, "ADC1 ADEN is set but ADRDY cannot rise because adc_ker_ck is not running");
                return;
            }
            ScheduleTimedEventLocked(PendingEvent.EnableComplete, frequency, EnableStabilizationCyclesLocked());
        }

        private void DisableAdcLocked()
        {
            if((control & ControlAdEnable) == 0)
            {
                return;
            }
            if((control & ControlAdStart) != 0)
            {
                this.Log(LogLevel.Warning, "Ignoring ADC1 ADDIS while a regular conversion is active");
                return;
            }

            control |= ControlAdDisable;
            if(pendingEvent == PendingEvent.EnableComplete)
            {
                CancelTimedEventLocked();
            }
            // RM0456 specifies hardware clearing of ADEN and ADDIS, but no
            // public cycle count for the disabled-state transition. Complete it
            // at this register-visible boundary instead of inventing a latency.
            control &= ~(ControlAdEnable | ControlAdDisable);
            state = (isr & FlagLdoReady) != 0 ? AdcState.DisabledReady : AdcState.PoweredDown;
            Volatile.Write(ref commonConfigurationBlocked, 0);
        }

        private void StopRegularConversionLocked()
        {
            if((control & ControlAdStart) == 0)
            {
                return;
            }
            control |= ControlAdStop;
            CancelTimedEventLocked();
            // As with ADDIS, public documentation does not expose a cycle count
            // for the final command-bit clear. Avoid a fabricated delay.
            control &= ~(ControlAdStart | ControlAdStop);
            state = (control & ControlAdEnable) != 0 ? AdcState.Ready : AdcState.DisabledReady;
        }

        private void StartRegularConversionLocked()
        {
            if((control & ControlAdEnable) == 0 || state != AdcState.Ready
                || (cfgr1 & ConfigurationExternalTriggerEnableMask) != 0)
            {
                this.Log(LogLevel.Warning, "Ignoring ADC1 ADSTART because ADC is not ready for a software trigger");
                return;
            }
            if((sqr1 & RegularSequenceLengthMask) != 0)
            {
                unsupportedOperationCount++;
                this.Log(LogLevel.Warning, "ADC1 multi-rank regular sequencing is not implemented; ADSTART ignored");
                return;
            }

            control |= ControlAdStart;
            state = AdcState.TriggerPending;
            var frequency = AdcClockFrequencyLocked();
            if(frequency == 0)
            {
                this.Log(LogLevel.Warning, "ADC1 ADSTART cannot progress because adc_ker_ck is not running");
                return;
            }
            ScheduleTimedEventLocked(PendingEvent.TriggerAccepted, frequency, TriggerLatencyCyclesLocked());
        }

        private void OnTimedEvent()
        {
            lock(locker)
            {
                eventTimer.Enabled = false;
                eventTimer.ClearInterrupt();
                var completedEvent = pendingEvent;
                pendingEvent = PendingEvent.None;

                switch(completedEvent)
                {
                case PendingEvent.RegulatorReady:
                    if((control & ControlRegulatorEnable) != 0 && AnalogSupplyValidLocked())
                    {
                        isr |= FlagLdoReady;
                        state = AdcState.DisabledReady;
                    }
                    break;
                case PendingEvent.CalibrationComplete:
                    if((control & ControlCalibration) != 0 && AdcClockFrequencyLocked() != 0)
                    {
                        control &= ~ControlCalibration;
                        calibrationFactor |= CalibrationFactorValidity;
                        calibrated = true;
                        state = AdcState.DisabledReady;
                        Volatile.Write(ref commonConfigurationBlocked, 0);
                    }
                    break;
                case PendingEvent.EnableComplete:
                    if((control & ControlAdEnable) != 0 && AdcClockFrequencyLocked() != 0)
                    {
                        isr |= FlagAdcReady;
                        state = AdcState.Ready;
                    }
                    break;
                case PendingEvent.TriggerAccepted:
                    if(CanContinueConversionLocked())
                    {
                        state = AdcState.Sampling;
                        ScheduleTimedEventLocked(PendingEvent.SamplingComplete,
                            AdcClockFrequencyLocked(), SamplingCyclesLocked(CurrentRegularChannelLocked()));
                    }
                    break;
                case PendingEvent.SamplingComplete:
                    if(CanContinueConversionLocked())
                    {
                        isr |= FlagEndOfSampling;
                        state = AdcState.Converting;
                        UpdateInterruptLocked();
                        ScheduleTimedEventLocked(PendingEvent.ConversionComplete,
                            AdcClockFrequencyLocked(), ConversionCyclesLocked());
                    }
                    break;
                case PendingEvent.ConversionComplete:
                    if(CanContinueConversionLocked())
                    {
                        CompleteRegularConversionLocked();
                    }
                    break;
                }
                UpdateInterruptLocked();
            }
        }

        private bool CanContinueConversionLocked()
        {
            return (control & (ControlAdEnable | ControlAdStart))
                    == (ControlAdEnable | ControlAdStart)
                && AdcClockFrequencyLocked() != 0;
        }

        private void CompleteRegularConversionLocked()
        {
            var channel = CurrentRegularChannelLocked();
            var valid = ValidateInputPathLocked(channel);
            var sample = valid ? ConvertMicrovoltsToCodeLocked(GetChannelMicrovoltsLocked((int)channel)) : 0U;

            if((isr & FlagEndOfConversion) != 0)
            {
                isr |= FlagOverrun;
                if((cfgr1 & ConfigurationOverrunOverwrite) != 0)
                {
                    data = sample;
                }
            }
            else
            {
                data = sample;
            }

            lastConversionInputValid = valid;
            lastConvertedChannel = channel;
            isr |= FlagEndOfConversion | FlagEndOfSequence;
            control &= ~ControlAdStart;
            state = AdcState.Ready;

            if((cfgr1 & ConfigurationContinuous) != 0)
            {
                unsupportedOperationCount++;
                this.Log(LogLevel.Warning, "ADC1 CONT is configured, but only one software-triggered conversion is modeled");
            }
        }

        private bool ValidateInputPathLocked(uint channel)
        {
            var valid = true;
            if(channel >= ChannelCount || (pcsel & (1U << (int)channel)) == 0)
            {
                valid = false;
                this.Log(LogLevel.Warning, "ADC1 channel {0} is not selected in PCSEL", channel);
            }
            if(channel < ChannelCount && (difsel & (1U << (int)channel)) != 0)
            {
                valid = false;
                unsupportedOperationCount++;
                this.Log(LogLevel.Warning, "ADC1 differential channel {0} is outside this single-ended model", channel);
            }

            // The STMCAL board's battery input is PA1/ADC1_IN6. Enforce the
            // actual GPIO path when GPIOA/RCC were supplied by the platform.
            if(channel == 6 && gpioA != null)
            {
                var moder = gpioA.ReadDoubleWord(GpioModeOffset);
                var pa1Mode = (moder >> (2 * BatteryAdcPin)) & 0x3U;
                if(pa1Mode != GpioModeAnalog)
                {
                    valid = false;
                    this.Log(LogLevel.Warning, "ADC1_IN6 is invalid because GPIOA.PA1 is not in analog mode");
                }
                if(rcc != null && (rcc.ReadDoubleWord(RccAhb2Enable1Offset) & RccGpioAEnable) == 0)
                {
                    valid = false;
                    this.Log(LogLevel.Warning, "ADC1_IN6 is invalid because the GPIOA interface clock is disabled");
                }
            }

            if(!valid)
            {
                invalidInputCount++;
            }
            return valid;
        }

        private uint ConvertMicrovoltsToCodeLocked(uint inputMicrovolts)
        {
            var bits = ResolutionBitsLocked();
            var codeCount = 1UL << bits;
            var scaled = ((ulong)inputMicrovolts * codeCount) / referenceVoltageMicrovolts;
            return (uint)Math.Min(codeCount - 1, scaled);
        }

        private uint GetChannelMicrovoltsLocked(int channel)
        {
            return directChannelMicrovolts[channel];
        }

        private void AssertChannel(int channel)
        {
            if(channel < 0 || channel >= ChannelCount)
            {
                throw new RecoverableException($"ADC channel {channel} is outside [0, {ChannelCount - 1}]");
            }
        }

        private uint CurrentRegularChannelLocked()
        {
            return (sqr1 >> RegularSequenceFirstChannelShift) & 0x1FU;
        }

        private ulong SamplingCyclesLocked(uint channel)
        {
            if(channel >= ChannelCount)
            {
                return SamplingCycles[0];
            }
            var register = channel < 10 ? smpr1 : smpr2;
            var position = (int)((channel % 10) * 3);
            return SamplingCycles[(register >> position) & 0x7U];
        }

        private ulong ConversionCyclesLocked()
        {
            return (ulong)ResolutionBitsLocked() + 3UL;
        }

        private int ResolutionBitsLocked()
        {
            switch((cfgr1 & ConfigurationResolutionMask) >> ConfigurationResolutionShift)
            {
            case 0:
                return 14;
            case 1:
                return 12;
            case 2:
                return 10;
            default:
                return 8;
            }
        }

        private ulong EnableStabilizationCyclesLocked()
        {
            // DS13737 specifies tSTAB as 3/fADC plus one conversion. Use the
            // programmed first-rank sampling time and resolution for that
            // publicly visible conversion term.
            return 3UL + SamplingCyclesLocked(CurrentRegularChannelLocked())
                + ConversionCyclesLocked();
        }

        private ulong TriggerLatencyCyclesLocked()
        {
            switch(common.PrescalerCode)
            {
            case 0:
                return 3;
            case 1:
                return 7;
            case 2:
                return 13;
            default:
                // DS13737 only publishes explicit latency for PRESC codes 0-2.
                // Use a deterministic conservative extension for unsupported
                // codes, and count it so audits cannot mistake it for a public
                // cycle guarantee.
                unsupportedOperationCount++;
                var divisor = common.PrescalerDivisor;
                this.Log(LogLevel.Warning,
                    "ADC1 trigger latency for PRESC={0} is not public; using deterministic approximation",
                    common.PrescalerCode);
                return divisor == 0 ? 1UL : 3UL * divisor + 1UL;
            }
        }

        private ulong AdcClockFrequencyLocked()
        {
            if(!InterfaceClockEnabledLocked())
            {
                return 0;
            }
            var source = KernelClockFrequencyLocked();
            var divisor = common.PrescalerDivisor;
            return divisor == 0 ? 0 : source / divisor;
        }

        private ulong KernelClockFrequencyLocked()
        {
            if(rcc == null)
            {
                return manualKernelClockFrequency;
            }

            var sourceSelection = (rcc.ReadDoubleWord(RccClockSelection3Offset)
                >> RccAdcDacSelectionShift) & 0x7U;
            var cr = rcc.ReadDoubleWord(RccControlOffset);
            switch(sourceSelection)
            {
            case 0: // HCLK
                return hclkFrequency;
            case 1: // SYSCLK
                return sysclkFrequency;
            case 2: // PLL2R
                return (cr & RccPll2Ready) != 0 ? pll2rFrequency : 0;
            case 3: // HSE
                return (cr & RccHseReady) != 0 ? hseFrequency : 0;
            case 4: // HSI16
                return (cr & (RccHsiOn | RccHsiReady)) == (RccHsiOn | RccHsiReady)
                    ? hsi16Frequency : 0;
            case 5: // MSIK
                return (cr & RccMsikReady) != 0 ? msikFrequency : 0;
            default:
                return 0;
            }
        }

        private bool InterfaceClockEnabledLocked()
        {
            return rcc == null
                ? manualInterfaceClockEnabled
                : (rcc.ReadDoubleWord(RccAhb2Enable1Offset) & RccAdc12Enable) != 0;
        }

        private bool AnalogSupplyValidLocked()
        {
            return pwr == null || (pwr.ReadDoubleWord(PwrSupplyMonitorControlOffset) & PwrAnalogSupplyValid) != 0;
        }

        private void ScheduleTimedEventLocked(PendingEvent nextEvent, ulong frequency, ulong cycles)
        {
            if(frequency == 0 || cycles == 0)
            {
                return;
            }
            eventTimer.Enabled = false;
            eventTimer.ClearInterrupt();
            eventTimer.Frequency = frequency;
            eventTimer.Limit = cycles;
            eventTimer.ResetValue();
            pendingEvent = nextEvent;
            eventTimer.Enabled = true;
        }

        private void CancelTimedEventLocked()
        {
            eventTimer.Enabled = false;
            eventTimer.ClearInterrupt();
            pendingEvent = PendingEvent.None;
        }

        private void UpdateInterruptLocked()
        {
            IRQ.Set((isr & ier & InterruptEnableMask) != 0);
        }

        private readonly IMachine machine;
        private readonly STM32U5_ADC12Common common;
        private readonly IDoubleWordPeripheral rcc;
        private readonly IDoubleWordPeripheral pwr;
        private readonly IDoubleWordPeripheral gpioA;
        private readonly LimitTimer eventTimer;
        private readonly object locker = new object();
        private readonly uint[] directChannelMicrovolts = new uint[ChannelCount];

        private uint isr;
        private uint ier;
        private uint control;
        private uint cfgr1;
        private uint cfgr2;
        private uint smpr1;
        private uint smpr2;
        private uint pcsel;
        private uint sqr1;
        private uint sqr2;
        private uint sqr3;
        private uint sqr4;
        private uint data;
        private uint difsel;
        private uint calibrationFactor;
        private uint calibrationFactor2;
        private uint referenceVoltageMicrovolts;
        private uint lastConvertedChannel;
        private int commonConfigurationBlocked;
        private ulong manualKernelClockFrequency;
        private ulong invalidInputCount;
        private ulong clockGatedAccessCount;
        private ulong unsupportedOperationCount;
        private bool manualInterfaceClockEnabled = true;
        private bool calibrated;
        private bool lastConversionInputValid;
        private AdcState state;
        private PendingEvent pendingEvent;

        private readonly ulong hclkFrequency;
        private readonly ulong sysclkFrequency;
        private readonly ulong pll2rFrequency;
        private readonly ulong hseFrequency;
        private readonly ulong hsi16Frequency;
        private readonly ulong msikFrequency;

        private const int ChannelCount = 20;
        private const long RegisterWindowSize = 0xCC;
        private const uint ChannelMask = (1U << ChannelCount) - 1U;
        private const uint Configuration1Reset = 0x80000000U;
        private const uint Configuration1WritableMask = 0x7FFFFFFFU;
        private const uint SamplingTimeMask = 0x3FFFFFFFU;

        private const uint FlagAdcReady = 1U << 0;
        private const uint FlagEndOfSampling = 1U << 1;
        private const uint FlagEndOfConversion = 1U << 2;
        private const uint FlagEndOfSequence = 1U << 3;
        private const uint FlagOverrun = 1U << 4;
        private const uint FlagLdoReady = 1U << 12;
        private const uint ClearableInterruptFlags = 0x3FFU;
        private const uint InterruptEnableMask = 0x3FFU;

        private const uint ControlAdEnable = 1U << 0;
        private const uint ControlAdDisable = 1U << 1;
        private const uint ControlAdStart = 1U << 2;
        private const uint ControlInjectedStart = 1U << 3;
        private const uint ControlAdStop = 1U << 4;
        private const uint ControlInjectedStop = 1U << 5;
        private const uint ControlCalibrationLinearity = 1U << 16;
        private const uint ControlCalibrationIndexMask = 0xFU << 24;
        private const uint ControlRegulatorEnable = 1U << 28;
        private const uint ControlDeepPowerDown = 1U << 29;
        private const uint ControlCalibration = 1U << 31;
        private const uint ControlConfigurationMask = ControlCalibrationLinearity | ControlCalibrationIndexMask;

        private const int ConfigurationResolutionShift = 2;
        private const uint ConfigurationResolutionMask = 0x3U << ConfigurationResolutionShift;
        private const uint ConfigurationExternalTriggerEnableMask = 0x3U << 10;
        private const uint ConfigurationOverrunOverwrite = 1U << 12;
        private const uint ConfigurationContinuous = 1U << 13;
        private const uint RegularSequenceLengthMask = 0xFU;
        private const int RegularSequenceFirstChannelShift = 6;

        private const uint CalibrationFactorStoredMask = 0x0001FFFFU;
        private const uint CalibrationFactorValidity = 1U << 16;
        private const ulong RegulatorStartupMicroseconds = 17;
        private const ulong OffsetCalibrationCycles = 885;
        private const ulong OffsetAndLinearityCalibrationCycles = 31849;
        private static readonly ulong[] SamplingCycles = { 5, 6, 12, 20, 36, 68, 391, 814 };

        private const long RccControlOffset = 0x00;
        private const long RccAhb2Enable1Offset = 0x8C;
        private const long RccClockSelection3Offset = 0xE8;
        private const int RccAdcDacSelectionShift = 12;
        private const uint RccGpioAEnable = 1U << 0;
        private const uint RccAdc12Enable = 1U << 10;
        private const uint RccMsikReady = 1U << 5;
        private const uint RccHsiOn = 1U << 8;
        private const uint RccHsiReady = 1U << 10;
        private const uint RccHseReady = 1U << 17;
        private const uint RccPll2Ready = 1U << 27;
        private const long PwrSupplyMonitorControlOffset = 0x10;
        private const uint PwrAnalogSupplyValid = 1U << 30;
        private const long GpioModeOffset = 0x00;
        private const int BatteryAdcPin = 1;
        private const uint GpioModeAnalog = 0x3U;

        private enum PendingEvent
        {
            None,
            RegulatorReady,
            CalibrationComplete,
            EnableComplete,
            TriggerAccepted,
            SamplingComplete,
            ConversionComplete,
        }

        private enum AdcState
        {
            DeepPowerDown,
            PoweredDown,
            RegulatorStarting,
            DisabledReady,
            Calibrating,
            Enabling,
            Ready,
            TriggerPending,
            Sampling,
            Converting,
        }

        private enum Registers : long
        {
            InterruptAndStatus = 0x00,
            InterruptEnable = 0x04,
            Control = 0x08,
            Configuration1 = 0x0C,
            Configuration2 = 0x10,
            SamplingTime1 = 0x14,
            SamplingTime2 = 0x18,
            ChannelPreselection = 0x1C,
            RegularSequence1 = 0x30,
            RegularSequence2 = 0x34,
            RegularSequence3 = 0x38,
            RegularSequence4 = 0x3C,
            Data = 0x40,
            DifferentialSelection = 0xC0,
            CalibrationFactor = 0xC4,
            CalibrationFactor2 = 0xC8,
        }
    }
}
