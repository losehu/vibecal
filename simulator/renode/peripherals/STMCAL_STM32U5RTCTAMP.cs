// STM32U575 RTC and TAMP single-backup-domain behavioral model.
//
// Sources:
//   * RM0456 Rev 7, chapters 63 and 64
//   * STM32U575 CMSIS-SVD 2.2 and stm32u575xx.h
//   * ES0499 Rev 12, section 2.19
//
// The backup-domain object owns every retained register, one raw RTCCLK
// LimitTimer and one on-demand 184-PCLK seed-absorption timer. RTC/TAMP secure
// and non-secure frontends only describe bus
// access attributes. Register reads never advance time and no host wall clock
// is consulted. This makes clock switching, low-power operation, prescalers,
// calendar updates, wake-up/alarm events and tamper filters functions solely
// of Renode virtual clock edges.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_BackupDomain : IPeripheral, IGPIOReceiver,
        ISTM32U5BackupDomainClockConsumer
    {
        public STM32U5_BackupDomain(IMachine machine,
            ulong kernelClockFrequency = 32768,
            ulong apbClockFrequency = 1000000,
            bool clockEnabled = true,
            bool apbClockEnabled = true,
            int clockSource = ClockSourceLse,
            bool dbpWriteEnabled = false,
            bool activeTamperPrescalerExtensionSupported = false,
            ISTM32U5BackupDomainClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(kernelClockFrequency == 0 || apbClockFrequency == 0)
            {
                throw new ConstructionException(
                    "STM32U5 RTC/TAMP clocks must be non-zero");
            }
            if(clockSource < ClockSourceNone || clockSource > ClockSourceHse32)
            {
                throw new ConstructionException(
                    "STM32U5 RTC clock source must be 0..3");
            }
            this.kernelClockFrequency = kernelClockFrequency;
            this.apbClockFrequency = apbClockFrequency;
            this.clockEnabled = clockEnabled;
            rtcEnableLevel = clockEnabled;
            this.apbClockEnabled = apbClockEnabled;
            this.clockSource = clockSource;
            this.dbpWriteEnabled = dbpWriteEnabled;
            this.activeTamperPrescalerExtensionSupported =
                activeTamperPrescalerExtensionSupported;

            NonSecureRtcIRQ = new GPIO();
            SecureRtcIRQ = new GPIO();
            NonSecureTamperIRQ = new GPIO();
            SecureTamperIRQ = new GPIO();
            Wakeup = new GPIO();
            TamperEvent = new GPIO();
            EraseSecrets = new GPIO();
            AlarmAEvent = new GPIO();
            AlarmBEvent = new GPIO();
            WakeupTimerEvent = new GPIO();
            TamperOutput1 = new GPIO();
            TamperOutput2 = new GPIO();
            TamperOutput3 = new GPIO();
            TamperOutput4 = new GPIO();
            TamperOutput5 = new GPIO();
            TamperOutput6 = new GPIO();
            TamperOutput7 = new GPIO();
            TamperOutput8 = new GPIO();
            tamperOutputs = new[]
            {
                TamperOutput1, TamperOutput2, TamperOutput3, TamperOutput4,
                TamperOutput5, TamperOutput6, TamperOutput7, TamperOutput8,
            };

            rawClock = new LimitTimer(machine.ClockSource,
                frequency: kernelClockFrequency,
                owner: this,
                localName: "stm32u5RtcTampRawClock",
                limit: 1,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.Periodic,
                eventEnabled: true,
                autoUpdate: true);
            rawClock.LimitReached += OnKernelClockEdge;
            activeSeedClock = new LimitTimer(machine.ClockSource,
                frequency: apbClockFrequency,
                owner: this,
                localName: "stm32u5TampSeedClock",
                limit: ActiveSeedAbsorbApbCycles,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: true);
            activeSeedClock.LimitReached += OnActiveSeedAbsorbed;
            BackupDomainResetLocked();
            UpdateClockStateLocked();
            this.clockProvider = clockProvider;
            if(clockProvider != null)
            {
                clockProvider.RegisterBackupDomainClockConsumer(this);
            }
        }

        public void Reset()
        {
            SystemReset();
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ClockEnableInput:
                SetClockEnabled(value);
                break;
            case ApbClockEnableInput:
                SetApbClockEnabled(value);
                break;
            case BackupDomainResetInput:
                SetBackupDomainReset(value);
                break;
            case DbpWriteEnableInput:
                SetDbpWriteEnabled(value);
                break;
            case StopModeInput:
                SetStopMode(value);
                break;
            case StandbyModeInput:
                SetStandbyMode(value);
                break;
            case ShutdownModeInput:
                SetShutdownMode(value);
                break;
            case DebugHaltInput:
                SetDebugHalted(value);
                break;
            case DebugConnectedInput:
                SetDebugConnected(value);
                break;
            case VbatModeInput:
                SetVbatMode(value);
                break;
            default:
                lock(locker)
                {
                    unsupportedSignalCount++;
                }
                break;
            }
        }

        public void SystemReset()
        {
            lock(locker)
            {
                // RM0456 63.3.13: the actual counters and retained RTC/TAMP
                // configuration survive; only calendar shadows and INIT state
                // are reset. DBP and WPR again protect writes.
                dbpWriteEnabled = false;
                initWriteUnlocked = false;
                calibrationWriteUnlocked = false;
                wprKeyStage = 0;
                shadowSsr = 0;
                shadowTr = 0;
                shadowDr = ResetDate;
                shadowReadLocked = false;
                initRequested = false;
                initActive = false;
                initDelay = 0;
                restartDelay = 0;
                icsr &= ~(IcsrInit | IcsrInitf | IcsrRsf);
                activeSeedRunning = false;
                activeSeedWords = 0;
                activeSeedAccumulator = 0;
                tampAtor &= ~AtorSeedf;
                activeSeedClock.Enabled = false;
                activeSeedClock.ResetValue();
                UpdateInterruptsLocked();
            }
        }

        public void BackupDomainReset()
        {
            lock(locker)
            {
                BackupDomainResetLocked();
            }
        }

        public void SetBackupDomainReset(bool asserted)
        {
            lock(locker)
            {
                if(asserted == backupDomainResetAsserted)
                {
                    return;
                }
                backupDomainResetAsserted = asserted;
                if(asserted)
                {
                    BackupDomainResetLocked();
                    backupDomainResetAsserted = true;
                }
                UpdateClockStateLocked();
            }
        }

        public void SetClockEnabled(bool enabled)
        {
            lock(locker)
            {
                clockEnabled = enabled;
                rtcEnableLevel = enabled;
                UpdateClockStateLocked();
            }
        }

        public void SetApbClockEnabled(bool enabled)
        {
            lock(locker)
            {
                apbClockEnabled = enabled;
                UpdateActiveSeedClockStateLocked();
            }
        }

        public void SetDbpWriteEnabled(bool enabled)
        {
            lock(locker)
            {
                dbpWriteEnabled = enabled;
            }
        }

        public void SetStopMode(bool enabled)
        {
            lock(locker)
            {
                stopMode = enabled;
                if(enabled)
                {
                    icsr &= ~IcsrRsf;
                }
                UpdateClockStateLocked();
                UpdateActiveSeedClockStateLocked();
            }
        }

        public void SetStandbyMode(bool enabled)
        {
            lock(locker)
            {
                standbyMode = enabled;
                if(enabled)
                {
                    icsr &= ~IcsrRsf;
                }
                UpdateClockStateLocked();
                UpdateActiveSeedClockStateLocked();
            }
        }

        public void SetShutdownMode(bool enabled)
        {
            lock(locker)
            {
                shutdownMode = enabled;
                if(enabled)
                {
                    icsr &= ~IcsrRsf;
                }
                UpdateClockStateLocked();
                UpdateActiveSeedClockStateLocked();
            }
        }

        public void SetDebugHalted(bool halted)
        {
            lock(locker)
            {
                debugHalted = halted;
            }
        }

        public void SetDebugConnected(bool connected)
        {
            lock(locker)
            {
                debugConnected = connected;
            }
        }

        public void SetVbatMode(bool enabled)
        {
            lock(locker)
            {
                var rising = enabled && !vbatMode;
                vbatMode = enabled;
                if(rising)
                {
                    if((cr & CrInternalTimestampEnable) != 0)
                    {
                        RequestTimestampLocked(internalEvent: true,
                            fromTamper: false);
                    }
                    // ES0499 2.19.4 is deterministic only for the documented
                    // debugger/RDP0/VBAT condition. RDP0 is the model default.
                    if(debugConnected && (tampCr1 & Itamp6Flag) != 0)
                    {
                        es0499ParasiticItamp6Count++;
                        DetectTamperLocked(Itamp6Flag, external: false,
                            maskedExternal: false);
                    }
                }
            }
        }

        public void SetClockSource(int source, ulong frequency)
        {
            if(source < ClockSourceNone || source > ClockSourceHse32)
            {
                throw new RecoverableException(
                    "STM32U5 RTC clock source must be 0..3");
            }
            if(frequency == 0)
            {
                throw new RecoverableException(
                    "STM32U5 RTC clock frequency must be non-zero");
            }
            lock(locker)
            {
                if(!backupDomainResetAsserted && clockSource != ClockSourceNone
                    && source != clockSource)
                {
                    clockSourceSwitchWithoutBackupResetCount++;
                }
                clockSource = source;
                kernelClockFrequency = frequency;
                rawClock.Frequency = frequency;
                UpdateClockStateLocked();
            }
        }

        public void UpdateBackupDomainClockState(
            STM32U5RtcClockSource selectedSource,
            ulong effectiveRtcClockFrequency,
            ulong pclk3Frequency,
            bool rtcEnabled,
            bool rtcApbClockEnabled,
            bool backupDomainResetAsserted)
        {
            if((int)selectedSource < ClockSourceNone
                || (int)selectedSource > ClockSourceHse32)
            {
                throw new RecoverableException(
                    "STM32U5 RCC supplied an invalid RTC clock source");
            }
            lock(locker)
            {
                typedClockUpdateCount++;
                if((selectedSource == STM32U5RtcClockSource.None
                        && effectiveRtcClockFrequency != 0)
                    || (!rtcEnabled && effectiveRtcClockFrequency != 0)
                    || (rtcApbClockEnabled && pclk3Frequency == 0))
                {
                    typedClockContractViolationCount++;
                }
                clockSource = (int)selectedSource;
                rtcEnableLevel = rtcEnabled;
                clockEnabled = rtcEnabled
                    && effectiveRtcClockFrequency != 0;
                apbClockEnabled = rtcApbClockEnabled;
                if(effectiveRtcClockFrequency != 0)
                {
                    kernelClockFrequency = effectiveRtcClockFrequency;
                    rawClock.Frequency = effectiveRtcClockFrequency;
                }
                if(pclk3Frequency != 0)
                {
                    apbClockFrequency = pclk3Frequency;
                    activeSeedClock.Frequency = pclk3Frequency;
                }
                if(backupDomainResetAsserted
                    && !this.backupDomainResetAsserted)
                {
                    BackupDomainResetLocked();
                }
                this.backupDomainResetAsserted =
                    backupDomainResetAsserted;
                UpdateClockStateLocked();
                UpdateActiveSeedClockStateLocked();
            }
        }

        public void SetApbClockFrequency(ulong frequency)
        {
            if(frequency == 0)
            {
                throw new RecoverableException(
                    "STM32U5 RTC APB clock frequency must be non-zero");
            }
            lock(locker)
            {
                apbClockFrequency = frequency;
                activeSeedClock.Frequency = frequency;
            }
        }

        public uint ReadRtc(long offset, bool secure, bool privileged)
        {
            lock(locker)
            {
                if(!CanAccessBusLocked(offset, RtcWindowSize))
                {
                    return 0;
                }
                if(!CanReadRtcRegisterLocked(offset, secure, privileged))
                {
                    deniedRtcReadCount++;
                    return 0;
                }
                switch(offset)
                {
                case RtcTrOffset:
                    return ReadCalendarLocked(CalendarPart.Time);
                case RtcDrOffset:
                    return ReadCalendarLocked(CalendarPart.Date);
                case RtcSsrOffset:
                    return ReadCalendarLocked(CalendarPart.Subseconds);
                case RtcIcsrOffset:
                    return ReadIcsrLocked();
                case RtcPrerOffset: return prer;
                case RtcWutrOffset: return wutr;
                case RtcCrOffset: return cr;
                case RtcPrivcrOffset: return rtcPrivcr;
                case RtcSeccfgrOffset: return rtcSeccfgr;
                case RtcWprOffset: return 0;
                case RtcCalrOffset: return calr;
                case RtcShiftrOffset: return 0;
                case RtcTstrOffset: return timestampTr;
                case RtcTsdrOffset: return timestampDr;
                case RtcTsssrOffset: return timestampSsr;
                case RtcAlrmarOffset: return alarmA;
                case RtcAlrmassrOffset: return alarmASsr;
                case RtcAlrmbrOffset: return alarmB;
                case RtcAlrmbssrOffset: return alarmBSsr;
                case RtcSrOffset: return rtcStatus;
                case RtcMisrOffset: return NonSecureRtcMaskedStatusLocked();
                case RtcSmisrOffset: return SecureRtcMaskedStatusLocked();
                case RtcScrOffset: return 0;
                case RtcAlrabinrOffset: return alarmABinary;
                case RtcAlrbbinrOffset: return alarmBBinary;
                default:
                    unsupportedRtcAccessCount++;
                    return 0;
                }
            }
        }

        public void WriteRtc(long offset, uint value, bool secure,
            bool privileged)
        {
            lock(locker)
            {
                if(!CanAccessBusLocked(offset, RtcWindowSize))
                {
                    return;
                }
                if(offset == RtcWprOffset)
                {
                    WriteRtcProtectionKeyLocked(value, secure, privileged);
                    return;
                }
                if(!dbpWriteEnabled)
                {
                    dbpWriteViolationCount++;
                    return;
                }
                if(!CanWriteRtcRegisterLocked(offset, secure, privileged))
                {
                    deniedRtcWriteCount++;
                    return;
                }
                switch(offset)
                {
                case RtcTrOffset:
                    if(initActive && initWriteUnlocked)
                    {
                        initTr = value & TimeMask;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcDrOffset:
                    if(initActive && initWriteUnlocked)
                    {
                        initDr = value & DateMask;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcIcsrOffset:
                    WriteIcsrLocked(value);
                    break;
                case RtcPrerOffset:
                    if(initActive && initWriteUnlocked)
                    {
                        prer = value & PrerMask;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcWutrOffset:
                    if((ReadIcsrLocked() & IcsrWutwf) != 0)
                    {
                        wutr = value;
                        ReloadWakeupCounterLocked();
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcCrOffset:
                    WriteCrLocked(value, secure, privileged);
                    break;
                case RtcPrivcrOffset:
                    if(privileged)
                    {
                        rtcPrivcr = value & RtcProtectionMask;
                    }
                    else
                    {
                        deniedRtcWriteCount++;
                    }
                    break;
                case RtcSeccfgrOffset:
                    if(secure)
                    {
                        rtcSeccfgr = value & RtcProtectionMask;
                        UpdateInterruptsLocked();
                    }
                    else
                    {
                        deniedRtcWriteCount++;
                    }
                    break;
                case RtcCalrOffset:
                    if(calibrationWriteUnlocked
                        && (icsr & IcsrRecalpf) == 0)
                    {
                        var nextCalr = value & CalrMask;
                        if(((calr | nextCalr) & SmoothCalibrationMask) != 0)
                        {
                            smoothCalibrationApproximationCount++;
                        }
                        calr = nextCalr;
                        calibrationDelay = 3;
                        icsr |= IcsrRecalpf;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcShiftrOffset:
                    if(calibrationWriteUnlocked && (icsr & IcsrShpf) == 0)
                    {
                        pendingShift = value & ShiftMask;
                        icsr |= IcsrShpf;
                        icsr &= ~IcsrRsf;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcAlrmarOffset:
                    if((cr & CrAlarmAEnable) == 0)
                    {
                        alarmA = value;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcAlrmassrOffset:
                    if((cr & CrAlarmAEnable) == 0)
                    {
                        alarmASsr = value & AlarmSsrMask;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcAlrmbrOffset:
                    if((cr & CrAlarmBEnable) == 0)
                    {
                        alarmB = value;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcAlrmbssrOffset:
                    if((cr & CrAlarmBEnable) == 0)
                    {
                        alarmBSsr = value & AlarmSsrMask;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcScrOffset:
                    ClearRtcFlagsLocked(value, secure, privileged);
                    break;
                case RtcAlrabinrOffset:
                    if((cr & CrAlarmAEnable) == 0)
                    {
                        if(value == currentSsr && alarmAMatchedThisApre)
                        {
                            es0499BinarySsclrSuppressionCount++;
                            suppressAlarmASsclrOnce = true;
                        }
                        alarmABinary = value;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                case RtcAlrbbinrOffset:
                    if((cr & CrAlarmBEnable) == 0)
                    {
                        if(value == currentSsr && alarmBMatchedThisApre)
                        {
                            es0499BinarySsclrSuppressionCount++;
                            suppressAlarmBSsclrOnce = true;
                        }
                        alarmBBinary = value;
                    }
                    else
                    {
                        rtcWriteSequenceViolationCount++;
                    }
                    break;
                default:
                    unsupportedRtcAccessCount++;
                    break;
                }
            }
        }

        public uint ReadTamp(long offset, bool secure, bool privileged)
        {
            lock(locker)
            {
                if(!CanAccessBusLocked(offset, TampWindowSize))
                {
                    return 0;
                }
                if(offset >= TampBackupBase
                    && offset < TampBackupBase + BackupRegisterCount * 4
                    && (offset & 3) == 0)
                {
                    var index = (int)((offset - TampBackupBase) / 4);
                    return ReadBackupRegisterLocked(index, secure, privileged);
                }
                if(!CanReadTampRegisterLocked(offset, secure, privileged))
                {
                    deniedTampReadCount++;
                    return 0;
                }
                switch(offset)
                {
                case TampCr1Offset: return tampCr1;
                case TampCr2Offset: return tampCr2 & ~Cr2Erase;
                case TampCr3Offset: return tampCr3;
                case TampFltcrOffset: return tampFltcr;
                case TampAtcr1Offset: return tampAtcr1;
                case TampAtseedrOffset: return 0;
                case TampAtorOffset:
                    return (tampAtor & (AtorInits | AtorSeedf))
                        | (secure ? activePrngByte : 0U);
                case TampAtcr2Offset: return tampAtcr2;
                case TampSeccfgrOffset: return tampSeccfgr;
                case TampPrivcrOffset: return tampPrivcr;
                case TampIerOffset: return tampIer;
                case TampSrOffset: return tampStatus;
                case TampMisrOffset: return NonSecureTampMaskedStatusLocked();
                case TampSmisrOffset: return SecureTampMaskedStatusLocked();
                case TampScrOffset: return 0;
                case TampCount1rOffset: return monotonicCounter;
                case TampErcfgrOffset: return tampErcfgr;
                default:
                    unsupportedTampAccessCount++;
                    return 0;
                }
            }
        }

        public void WriteTamp(long offset, uint value, bool secure,
            bool privileged)
        {
            lock(locker)
            {
                if(!CanAccessBusLocked(offset, TampWindowSize))
                {
                    return;
                }
                if(!dbpWriteEnabled)
                {
                    dbpWriteViolationCount++;
                    return;
                }
                if(offset >= TampBackupBase
                    && offset < TampBackupBase + BackupRegisterCount * 4
                    && (offset & 3) == 0)
                {
                    var index = (int)((offset - TampBackupBase) / 4);
                    WriteBackupRegisterLocked(index, value, secure, privileged);
                    return;
                }
                if(!CanWriteTampRegisterLocked(offset, secure, privileged))
                {
                    deniedTampWriteCount++;
                    return;
                }
                switch(offset)
                {
                case TampCr1Offset:
                    WriteTampCr1Locked(value);
                    break;
                case TampCr2Offset:
                    tampCr2 = value & Cr2StoredMask;
                    if((value & Cr2Erase) != 0)
                    {
                        EraseBackupLocked(softwareCommand: true);
                    }
                    UpdateInterruptsLocked();
                    break;
                case TampCr3Offset: tampCr3 = value & InternalTamperMask; break;
                case TampFltcrOffset: tampFltcr = value & 0xFFU; break;
                case TampAtcr1Offset:
                    WriteAtcr1Locked(value);
                    break;
                case TampAtseedrOffset:
                    WriteActiveSeedLocked(value);
                    break;
                case TampAtcr2Offset:
                    WriteAtcr2Locked(value);
                    break;
                case TampSeccfgrOffset:
                    if(secure)
                    {
                        WriteTampSeccfgrLocked(value, privileged);
                    }
                    else
                    {
                        deniedTampWriteCount++;
                    }
                    break;
                case TampPrivcrOffset:
                    if(privileged)
                    {
                        var secureOnly = 0x60000000U;
                        var permitted = secure ? TampPrivMask
                            : TampPrivMask & ~secureOnly;
                        tampPrivcr = (tampPrivcr & ~permitted)
                            | (value & permitted);
                    }
                    else
                    {
                        deniedTampWriteCount++;
                    }
                    break;
                case TampIerOffset:
                    // Interrupt enable is forbidden for a masked external
                    // tamper source.
                    var masked = (tampCr2 >> 16) & 0x7U;
                    tampIer = (value & TamperStatusMask) & ~masked;
                    if((value & masked) != 0)
                    {
                        tampProgrammingViolationCount++;
                    }
                    UpdateInterruptsLocked();
                    break;
                case TampScrOffset:
                    tampStatus &= ~(value & TamperStatusMask);
                    UpdateBackupBlockStateLocked();
                    UpdateInterruptsLocked();
                    break;
                case TampCount1rOffset:
                    if(monotonicCounter != UInt32.MaxValue)
                    {
                        monotonicCounter++;
                    }
                    break;
                case TampErcfgrOffset:
                    tampErcfgr = value & 1U;
                    break;
                default:
                    unsupportedTampAccessCount++;
                    break;
                }
            }
        }

        public void OnRtcSignal(int number, bool value)
        {
            lock(locker)
            {
                switch(number)
                {
                case RtcTimestampInput:
                    var edgeSelected = (cr & CrTimestampEdge) != 0;
                    if(value == !edgeSelected && rtcTimestampInput != value
                        && (cr & CrTimestampEnable) != 0)
                    {
                        RequestTimestampLocked(internalEvent: false,
                            fromTamper: false);
                    }
                    rtcTimestampInput = value;
                    break;
                case RtcReferenceClockInput:
                    if(value && !rtcReferenceInput
                        && (cr & CrReferenceClockEnable) != 0)
                    {
                        referenceClockUnsupportedEventCount++;
                    }
                    rtcReferenceInput = value;
                    break;
                case RtcInternalTimestampInput:
                    if(value && !rtcInternalTimestampInput
                        && (cr & CrInternalTimestampEnable) != 0)
                    {
                        RequestTimestampLocked(internalEvent: true,
                            fromTamper: false);
                    }
                    rtcInternalTimestampInput = value;
                    break;
                default:
                    unsupportedSignalCount++;
                    break;
                }
            }
        }

        public void OnTampSignal(int number, bool value)
        {
            lock(locker)
            {
                if(number >= 0 && number < ExternalTamperCount)
                {
                    OnExternalTamperSignalLocked(number, value);
                    return;
                }
                if(number >= InternalTamperSignalBase
                    && number < InternalTamperSignalBase + 16)
                {
                    var internalIndex = number - InternalTamperSignalBase;
                    var bit = InternalIndexToFlag(internalIndex);
                    if(bit != 0)
                    {
                        var previous = internalTamperInputs[internalIndex];
                        internalTamperInputs[internalIndex] = value;
                        if(value && !previous && (tampCr1 & bit) != 0)
                        {
                            DetectTamperLocked(bit, external: false,
                                maskedExternal: false);
                        }
                    }
                    return;
                }
                unsupportedSignalCount++;
            }
        }

        public GPIO NonSecureRtcIRQ { get; private set; }
        public GPIO SecureRtcIRQ { get; private set; }
        public GPIO NonSecureTamperIRQ { get; private set; }
        public GPIO SecureTamperIRQ { get; private set; }
        public GPIO Wakeup { get; private set; }
        public GPIO TamperEvent { get; private set; }
        public GPIO EraseSecrets { get; private set; }
        public GPIO AlarmAEvent { get; private set; }
        public GPIO AlarmBEvent { get; private set; }
        public GPIO WakeupTimerEvent { get; private set; }
        public GPIO TamperOutput1 { get; private set; }
        public GPIO TamperOutput2 { get; private set; }
        public GPIO TamperOutput3 { get; private set; }
        public GPIO TamperOutput4 { get; private set; }
        public GPIO TamperOutput5 { get; private set; }
        public GPIO TamperOutput6 { get; private set; }
        public GPIO TamperOutput7 { get; private set; }
        public GPIO TamperOutput8 { get; private set; }

        public ulong GetKernelEdgeCount() { lock(locker) return kernelEdgeCount; }
        public ulong GetCalendarSecondCount() { lock(locker) return calendarSecondCount; }
        public uint GetCurrentSubseconds() { lock(locker) return currentSsr; }
        public uint GetCurrentTime() { lock(locker) return currentTr; }
        public uint GetCurrentDate() { lock(locker) return currentDr; }
        public uint GetWakeupCounter() { lock(locker) return wakeupCounter; }
        public bool GetClockRunning() { lock(locker) return rawClock.Enabled; }
        public bool GetCalendarRunning() { lock(locker) return calendarRunning; }
        public bool GetDbpWriteEnabled() { lock(locker) return dbpWriteEnabled; }
        public bool GetBackupDomainResetAsserted() { lock(locker) return backupDomainResetAsserted; }
        public int GetClockSource() { lock(locker) return clockSource; }
        public ulong GetKernelClockFrequency() { lock(locker) return kernelClockFrequency; }
        public ulong GetApbClockFrequency() { lock(locker) return apbClockFrequency; }
        public bool GetRtcEnableLevel() { lock(locker) return rtcEnableLevel; }
        public bool GetRtcApbClockEnableLevel() { lock(locker) return apbClockEnabled; }
        public ulong GetTypedClockUpdateCount() { lock(locker) return typedClockUpdateCount; }
        public ulong GetTypedClockContractViolationCount() { lock(locker) return typedClockContractViolationCount; }
        public bool GetStopMode() { lock(locker) return stopMode; }
        public bool GetStandbyMode() { lock(locker) return standbyMode; }
        public bool GetShutdownMode() { lock(locker) return shutdownMode; }
        public ulong GetBackupEraseCount() { lock(locker) return backupEraseCount; }
        public ulong GetConfirmedTamperCount() { lock(locker) return confirmedTamperCount; }
        public ulong GetPotentialTamperCount() { lock(locker) return potentialTamperCount; }
        public ulong GetMaskedTamperTriggerCount() { lock(locker) return maskedTamperTriggerCount; }
        public ulong GetBlockedBackupAccessCount() { lock(locker) return blockedBackupAccessCount; }
        public ulong GetCalendarOverflowCount() { lock(locker) return calendarOverflowCount; }
        public ulong GetDeniedRtcReadCount() { lock(locker) return deniedRtcReadCount; }
        public ulong GetDeniedRtcWriteCount() { lock(locker) return deniedRtcWriteCount; }
        public ulong GetDeniedTampReadCount() { lock(locker) return deniedTampReadCount; }
        public ulong GetDeniedTampWriteCount() { lock(locker) return deniedTampWriteCount; }
        public ulong GetDbpWriteViolationCount() { lock(locker) return dbpWriteViolationCount; }
        public ulong GetRtcWriteSequenceViolationCount() { lock(locker) return rtcWriteSequenceViolationCount; }
        public ulong GetTampProgrammingViolationCount() { lock(locker) return tampProgrammingViolationCount; }
        public ulong GetClockSourceSwitchWithoutBackupResetCount() { lock(locker) return clockSourceSwitchWithoutBackupResetCount; }
        public ulong GetSmoothCalibrationApproximationCount() { lock(locker) return smoothCalibrationApproximationCount; }
        public ulong GetShiftBoundaryApproximationCount() { lock(locker) return shiftBoundaryApproximationCount; }
        public ulong GetReferenceClockUnsupportedEventCount() { lock(locker) return referenceClockUnsupportedEventCount; }
        public ulong GetActiveTamperPrngApproximationCount() { lock(locker) return activeTamperPrngApproximationCount; }
        public ulong GetActiveTamperUnknownRevisionCount() { lock(locker) return activeTamperUnknownRevisionCount; }
        public ulong GetInitializationSynchronizationBoundCount() { lock(locker) return initializationSynchronizationBoundCount; }
        public bool GetActiveSeedRunning() { lock(locker) return activeSeedRunning; }
        public int GetActiveSeedWordCount() { lock(locker) return activeSeedWords; }
        public uint GetActiveTamperEnableMask() { lock(locker) return tampCr1 & tampAtcr1 & 0xFFU; }
        public ulong GetEs0499DebugAlarmRepeatCount() { lock(locker) return es0499DebugAlarmRepeatCount; }
        public ulong GetEs0499BinarySsclrSuppressionCount() { lock(locker) return es0499BinarySsclrSuppressionCount; }
        public ulong GetEs0499ShadowReadRiskCount() { lock(locker) return es0499ShadowReadRiskCount; }
        public ulong GetEs0499ParasiticItamp6Count() { lock(locker) return es0499ParasiticItamp6Count; }
        public ulong GetUnsupportedRtcAccessCount() { lock(locker) return unsupportedRtcAccessCount; }
        public ulong GetUnsupportedTampAccessCount() { lock(locker) return unsupportedTampAccessCount; }
        public ulong GetUnsupportedSignalCount() { lock(locker) return unsupportedSignalCount; }
        public ulong GetBehavioralGapEventCount()
        {
            lock(locker)
            {
                return smoothCalibrationApproximationCount
                    + shiftBoundaryApproximationCount
                    + referenceClockUnsupportedEventCount
                    + activeTamperPrngApproximationCount
                    + activeTamperUnknownRevisionCount
                    + initializationSynchronizationBoundCount
                    + es0499ShadowReadRiskCount;
            }
        }

        public string TimingBoundary =>
            "Calendar, alarms, wake-up timer, timestamp bounds and passive "
            + "tamper filters consume only raw Renode RTCCLK edges. Public "
            + "documentation does not disclose smooth-calibration pulse "
            + "placement, active-tamper PRNG polynomial/initial phase, "
            + "the phase inside LPCAL's documented initialization upper "
            + "bounds, analog input metastability or ES0499 2.19.3 PVT probability; "
            + "those paths never inject fabricated values and increment "
            + "explicit approximation/risk counters.";

        private void BackupDomainResetLocked()
        {
            initWriteUnlocked = false;
            calibrationWriteUnlocked = false;
            wprKeyStage = 0;
            currentTr = 0;
            currentDr = ResetDate;
            currentSsr = 0;
            shadowTr = 0;
            shadowDr = ResetDate;
            shadowSsr = 0;
            initTr = 0;
            initDr = ResetDate;
            timestampTr = timestampDr = timestampSsr = 0;
            prer = ResetPrer;
            wutr = ResetWutr;
            cr = 0;
            pendingCr = 0;
            crDelay = 0;
            rtcPrivcr = 0;
            rtcSeccfgr = 0;
            calr = 0;
            pendingShift = 0;
            alarmA = alarmASsr = alarmB = alarmBSsr = 0;
            alarmABinary = alarmBBinary = 0;
            rtcStatus = 0;
            icsr = ResetIcsr;
            asyncCounter = 0;
            shadowDivider = 0;
            initRequested = initActive = calendarRunning = false;
            initDelay = restartDelay = calibrationDelay = 0;
            shadowReadLocked = false;
            wakeupCounter = ResetWutr & 0xFFFFU;
            wakeupDividerCounter = 0;
            wutWriteDelay = 0;
            timestampDelay = 0;
            timestampPending = timestampPendingInternal = false;

            tampCr1 = tampCr2 = tampCr3 = tampFltcr = 0;
            tampAtcr1 = ResetAtcr1;
            tampAtcr2 = tampAtor = tampSeccfgr = tampPrivcr = 0;
            tampIer = tampStatus = monotonicCounter = tampErcfgr = 0;
            activeSeedWords = 0;
            activeSeedAccumulator = 0;
            activePrngState = 0x6D2B79F5U;
            activePrngByte = 0;
            activeSeedRunning = false;
            activeSeedClock.Enabled = false;
            activeSeedClock.ResetValue();
            activeClockDivider = 0;
            activePrngDivider = 0;
            activeOutputDivider = 0;
            activePrngBitOffset = 0;
            activeOutputComplement = false;
            activeTamperNeedsSeedAfterReenable = false;
            passiveSampleDivider = 0;
            potentialBackupBlocked = false;
            for(var index = 0; index < BackupRegisterCount; index++)
            {
                backupRegisters[index] = 0;
            }
            for(var index = 0; index < ExternalTamperCount; index++)
            {
                externalTamperInputs[index] = false;
                passiveConsecutiveSamples[index] = 0;
                activeMismatchHistory[index] = 0;
                activeBaseOutputLevels[index] = false;
                activeOutputLevels[index] = false;
                tamperOutputs[index].Set(false);
            }
            for(var index = 0; index < internalTamperInputs.Length; index++)
            {
                internalTamperInputs[index] = false;
            }
            ClearPulseOutputsLocked();
            UpdateInterruptsLocked();
        }

        private void OnKernelClockEdge()
        {
            lock(locker)
            {
                kernelEdgeCount++;
                if(tamperPulseClear)
                {
                    tamperPulseClear = false;
                    TamperEvent.Set(false);
                    EraseSecrets.Set(false);
                }
                if(eventPulseClear)
                {
                    eventPulseClear = false;
                    AlarmAEvent.Set(false);
                    AlarmBEvent.Set(false);
                    WakeupTimerEvent.Set(false);
                }
                ProcessDelayedControlLocked();
                ProcessWakeupRawClockLocked();
                ProcessTamperRawClockLocked();

                if(calendarRunning && !initRequested && restartDelay == 0)
                {
                    asyncCounter++;
                    if(asyncCounter > PredivA)
                    {
                        asyncCounter = 0;
                        OnApreClockLocked();
                    }
                }

                if(!stopMode && !standbyMode && !shutdownMode
                    && apbClockEnabled && (cr & CrBypassShadow) == 0
                    && !initRequested && (icsr & IcsrShpf) == 0)
                {
                    shadowDivider++;
                    if(shadowDivider >= ShadowSynchronizationRtcCycles)
                    {
                        shadowDivider = 0;
                        if(apbClockFrequency >= kernelClockFrequency * 2)
                        {
                            CopyCalendarToShadowLocked();
                        }
                    }
                }
                UpdateInterruptsLocked();
            }
        }

        private void ProcessDelayedControlLocked()
        {
            if(initDelay != 0 && --initDelay == 0 && initRequested)
            {
                initActive = true;
                icsr |= IcsrInitf;
            }
            if(restartDelay != 0 && --restartDelay == 0)
            {
                calendarRunning = true;
                asyncCounter = 0;
            }
            if(crDelay != 0 && --crDelay == 0)
            {
                CommitCrLocked();
            }
            if(wutWriteDelay != 0 && --wutWriteDelay == 0)
            {
                if((cr & CrWakeupEnable) == 0)
                {
                    icsr |= IcsrWutwf;
                }
                else
                {
                    icsr &= ~IcsrWutwf;
                }
            }
        }

        private void OnActiveSeedAbsorbed()
        {
            lock(locker)
            {
                if(!activeSeedRunning) return;
                activeSeedRunning = false;
                tampAtor &= ~AtorSeedf;
                tampAtor |= AtorInits;
                activePrngState ^= activeSeedAccumulator;
                if(activePrngState == 0) activePrngState = 0x6D2B79F5U;
                activePrngByte = activePrngState & 0xFFU;
                activeSeedAccumulator = 0;
                activeSeedWords = 0;
                activePrngDivider = 0;
                activeOutputDivider = 0;
                activePrngBitOffset = 0;
                activeOutputComplement = false;
                activeTamperNeedsSeedAfterReenable = false;
                activeTamperPrngApproximationCount++;
            }
        }

        private void OnApreClockLocked()
        {
            alarmAMatchedThisApre = alarmBMatchedThisApre = false;
            var mode = (icsr & IcsrBinMask) >> 8;
            if(mode == 0)
            {
                if(currentSsr == 0)
                {
                    currentSsr = PredivS;
                    IncrementCalendarLocked();
                    rtcStatus |= RtcStatusSsru;
                }
                else
                {
                    currentSsr--;
                }
            }
            else
            {
                var underflow = currentSsr == 0;
                currentSsr--;
                if(underflow)
                {
                    rtcStatus |= RtcStatusSsru;
                }
                if(mode >= 2)
                {
                    var bcdu = (int)((icsr & IcsrBcduMask) >> 10);
                    var mask = (1U << (bcdu + 8)) - 1U;
                    if((currentSsr & mask) == 0)
                    {
                        IncrementCalendarLocked();
                    }
                }
            }

            ProcessShiftLocked();
            ProcessCalibrationLocked();
            ProcessTimestampLocked();
            ProcessWakeupApreClockLocked();
            EvaluateAlarmsLocked(mode);
        }

        private void IncrementCalendarLocked()
        {
            calendarSecondCount++;
            var second = FromBcd((int)(currentTr & 0x7F));
            var minute = FromBcd((int)((currentTr >> 8) & 0x7F));
            var rawHour = FromBcd((int)((currentTr >> 16) & 0x3F));
            var fmt12 = (cr & CrFormat12Hour) != 0;
            var pm = (currentTr & (1U << 22)) != 0;
            var hour = rawHour;
            if(fmt12)
            {
                hour = rawHour % 12;
                if(pm) hour += 12;
            }
            var day = FromBcd((int)(currentDr & 0x3F));
            var month = FromBcd((int)((currentDr >> 8) & 0x1F));
            var year = FromBcd((int)((currentDr >> 16) & 0xFF));
            var weekday = (int)((currentDr >> 13) & 0x7);
            if(weekday == 0) weekday = 1;

            second++;
            if(second >= 60)
            {
                second = 0;
                minute++;
                if(minute >= 60)
                {
                    minute = 0;
                    hour++;
                    if(hour >= 24)
                    {
                        hour = 0;
                        var days = DaysInMonth(year, month);
                        day++;
                        weekday = weekday == 7 ? 1 : weekday + 1;
                        if(day > days)
                        {
                            day = 1;
                            month++;
                            if(month > 12)
                            {
                                month = 1;
                                if(year == 99)
                                {
                                    // RM0456 rtc_calovf: freeze on
                                    // 31-Dec-99 23:59:59.
                                    currentTr = 0x00235959U;
                                    currentDr = 0x00995231U;
                                    calendarRunning = false;
                                    calendarOverflowCount++;
                                    return;
                                }
                                year++;
                            }
                        }
                    }
                }
            }
            if(fmt12)
            {
                pm = hour >= 12;
                rawHour = hour % 12;
                if(rawHour == 0) rawHour = 12;
            }
            else
            {
                rawHour = hour;
                pm = false;
            }
            currentTr = (uint)(ToBcd(second) | (ToBcd(minute) << 8)
                | (ToBcd(rawHour) << 16) | (pm ? 1 << 22 : 0));
            currentDr = (uint)(ToBcd(day) | (ToBcd(month) << 8)
                | (weekday << 13) | (ToBcd(year) << 16));
            if(year != 0) icsr |= IcsrInits;
        }

        private void EvaluateAlarmsLocked(uint mode)
        {
            if((cr & CrAlarmAEnable) != 0
                && AlarmMatchesLocked(alarmA, alarmASsr, alarmABinary, mode))
            {
                alarmAMatchedThisApre = true;
                SetAlarmFlagLocked(RtcStatusAlarmA, AlarmAEvent,
                    (cr & CrAlarmAAutoClear) != 0);
                if(mode == 1 && (alarmASsr & AlarmSsrClear) != 0)
                {
                    if(suppressAlarmASsclrOnce)
                    {
                        suppressAlarmASsclrOnce = false;
                    }
                    else
                    {
                        currentSsr = UInt32.MaxValue;
                    }
                }
            }
            if((cr & CrAlarmBEnable) != 0
                && AlarmMatchesLocked(alarmB, alarmBSsr, alarmBBinary, mode))
            {
                alarmBMatchedThisApre = true;
                SetAlarmFlagLocked(RtcStatusAlarmB, AlarmBEvent,
                    (cr & CrAlarmBAutoClear) != 0);
                if(mode == 1 && (alarmBSsr & AlarmSsrClear) != 0)
                {
                    if(suppressAlarmBSsclrOnce)
                    {
                        suppressAlarmBSsclrOnce = false;
                    }
                    else
                    {
                        currentSsr = UInt32.MaxValue;
                    }
                }
            }
        }

        private bool AlarmMatchesLocked(uint alarm, uint subsecondAlarm,
            uint binaryAlarm, uint mode)
        {
            if(mode == 1)
            {
                return currentSsr == binaryAlarm;
            }
            if(!MaskedFieldMatches(alarm, currentTr, 0, 0x7FU, 7)
                || !MaskedFieldMatches(alarm, currentTr, 8, 0x7FU, 15)
                || !MaskedFieldMatches(alarm, currentTr, 16, 0x7FU, 23))
            {
                return false;
            }
            if((alarm & (1U << 31)) == 0)
            {
                if((alarm & (1U << 30)) != 0)
                {
                    var alarmWeekday = (alarm >> 24) & 0x7U;
                    var currentWeekday = (currentDr >> 13) & 0x7U;
                    if(alarmWeekday != currentWeekday) return false;
                }
                else if(((alarm >> 24) & 0x3FU) != (currentDr & 0x3FU))
                {
                    return false;
                }
            }
            var comparedBits = (int)((subsecondAlarm >> 24) & 0xFU);
            if(comparedBits == 0) return true;
            if(comparedBits > 15) comparedBits = 15;
            var mask = ((1U << comparedBits) - 1U) << (15 - comparedBits);
            return (currentSsr & mask) == (subsecondAlarm & mask);
        }

        private static bool MaskedFieldMatches(uint alarm, uint current,
            int shift, uint fieldMask, int maskBit)
        {
            return (alarm & (1U << maskBit)) != 0
                || (((alarm >> shift) & fieldMask)
                    == ((current >> shift) & fieldMask));
        }

        private void SetAlarmFlagLocked(uint flag, GPIO output,
            bool automaticClear)
        {
            rtcStatus |= flag;
            output.Set(true);
            eventPulseClear = true;
            if(automaticClear)
            {
                rtcStatus &= ~flag;
            }
        }

        private void ProcessWakeupRawClockLocked()
        {
            if((cr & CrWakeupEnable) == 0) return;
            var selector = (int)(cr & CrWakeupClockMask);
            if(selector > 3) return;
            var divider = 16U >> selector;
            if(++wakeupDividerCounter >= divider)
            {
                wakeupDividerCounter = 0;
                TickWakeupLocked();
            }
        }

        private void ProcessWakeupApreClockLocked()
        {
            if((cr & CrWakeupEnable) == 0) return;
            var selector = (int)(cr & CrWakeupClockMask);
            if(selector >= 4)
            {
                var mode = (icsr & IcsrBinMask) >> 8;
                if(mode == 0 || CalendarUpdateBoundaryLocked())
                {
                    TickWakeupLocked();
                }
            }
        }

        private bool CalendarUpdateBoundaryLocked()
        {
            var bcdu = (int)((icsr & IcsrBcduMask) >> 10);
            var mask = (1U << (bcdu + 8)) - 1U;
            return (currentSsr & mask) == 0;
        }

        private void TickWakeupLocked()
        {
            if(wakeupCounter == 0)
            {
                rtcStatus |= RtcStatusWakeup;
                WakeupTimerEvent.Set(true);
                eventPulseClear = true;
                ReloadWakeupCounterLocked();
            }
            else
            {
                wakeupCounter--;
                var clearAt = (wutr >> 16) & 0xFFFFU;
                if(clearAt != 0 && wakeupCounter == clearAt)
                {
                    rtcStatus &= ~RtcStatusWakeup;
                }
            }
        }

        private void ReloadWakeupCounterLocked()
        {
            wakeupCounter = wutr & 0xFFFFU;
            var selector = (int)(cr & CrWakeupClockMask);
            if(selector >= 6) wakeupCounter += 0x10000U;
        }

        private void ProcessShiftLocked()
        {
            if((icsr & IcsrShpf) == 0) return;
            var mode = (icsr & IcsrBinMask) >> 8;
            var subfs = pendingShift & 0x7FFFU;
            if((pendingShift & 0x80000000U) != 0 && mode != 1)
            {
                IncrementCalendarLocked();
            }
            if(mode == 0)
            {
                var range = PredivS + 1U;
                var shifted = currentSsr + subfs;
                if(shifted >= range)
                {
                    shifted %= range;
                    shiftBoundaryApproximationCount++;
                }
                currentSsr = shifted;
            }
            else
            {
                currentSsr += subfs;
            }
            pendingShift = 0;
            icsr &= ~IcsrShpf;
        }

        private void ProcessCalibrationLocked()
        {
            if(calibrationDelay != 0 && --calibrationDelay == 0)
            {
                icsr &= ~IcsrRecalpf;
            }
        }

        private void RequestTimestampLocked(bool internalEvent,
            bool fromTamper)
        {
            if((rtcStatus & RtcStatusTimestamp) != 0 || timestampPending)
            {
                rtcStatus |= RtcStatusTimestampOverflow;
                UpdateInterruptsLocked();
                return;
            }
            timestampPending = true;
            timestampPendingInternal = internalEvent;
            timestampDelay = fromTamper ? 3U : 2U;
        }

        private void ProcessTimestampLocked()
        {
            if(!timestampPending || timestampDelay == 0) return;
            timestampDelay--;
            if(timestampDelay != 0) return;
            timestampPending = false;
            timestampSsr = currentSsr;
            timestampTr = currentTr;
            timestampDr = currentDr;
            rtcStatus |= RtcStatusTimestamp;
            if(timestampPendingInternal)
            {
                rtcStatus |= RtcStatusInternalTimestamp;
            }
        }

        private void ProcessTamperRawClockLocked()
        {
            ProcessPassiveTamperLocked();
            ProcessActiveTamperLocked();
        }

        private void ProcessPassiveTamperLocked()
        {
            var filter = (int)((tampFltcr >> 3) & 0x3U);
            if(filter == 0) return;
            var frequency = (int)(tampFltcr & 0x7U);
            var divider = 32768U >> frequency;
            if(++passiveSampleDivider < divider) return;
            passiveSampleDivider = 0;
            var required = 1 << filter;
            for(var index = 0; index < ExternalTamperCount; index++)
            {
                var bit = 1U << index;
                if((tampCr1 & bit) == 0 || (tampAtcr1 & bit) != 0)
                {
                    passiveConsecutiveSamples[index] = 0;
                    continue;
                }
                var triggerHigh = (tampCr2 & (1U << (24 + index))) != 0;
                if(externalTamperInputs[index] == triggerHigh)
                {
                    passiveConsecutiveSamples[index]++;
                    if(passiveConsecutiveSamples[index] >= required)
                    {
                        passiveConsecutiveSamples[index] = 0;
                        var masked = index < 3
                            && (tampCr2 & (1U << (16 + index))) != 0;
                        DetectTamperLocked(bit, external: true,
                            maskedExternal: masked);
                    }
                }
                else
                {
                    passiveConsecutiveSamples[index] = 0;
                }
            }
        }

        private void ProcessActiveTamperLocked()
        {
            var enabled = tampCr1 & tampAtcr1 & 0xFFU;
            if(enabled == 0 || (tampAtor & AtorInits) == 0
                || activeTamperNeedsSeedAfterReenable)
            {
                ResetActiveTamperCadenceLocked();
                return;
            }
            uint divider;
            if(!TryGetActivePrescalerDividerLocked(out divider)) return;
            if(++activeClockDivider < divider) return;
            activeClockDivider = 0;

            // RM0456: comparison is performed on every CK_ATPRE edge, while
            // the undisclosed PRNG advances only on every ninth edge.
            if(++activePrngDivider >= ActivePrngCkAtpreCycles)
            {
                activePrngDivider = 0;
                AdvanceActivePrngLocked();
            }

            var outputMask = ActiveOutputMaskLocked(enabled);
            var outputPeriod = 1U << (int)((tampAtcr1 >> 24) & 0x7U);
            if(++activeOutputDivider >= outputPeriod)
            {
                activeOutputDivider = 0;
                if(!activeOutputComplement)
                {
                    LatchActiveOutputBitsLocked(outputMask);
                }
                DriveActiveOutputsLocked(outputMask,
                    activeOutputComplement);
                activeOutputComplement = !activeOutputComplement;
            }

            for(var input = 0; input < ExternalTamperCount; input++)
            {
                var bit = 1U << input;
                if((enabled & bit) == 0) continue;
                var output = SelectedActiveOutputLocked(input);
                var expected = activeOutputLevels[output];
                var mismatch = externalTamperInputs[input] != expected;
                activeMismatchHistory[input] =
                    ((activeMismatchHistory[input] << 1) | (mismatch ? 1U : 0U))
                    & 0xFU;
                var filtered = (tampAtcr1 & 0x80000000U) != 0;
                var detect = filtered
                    ? PopCount(activeMismatchHistory[input]) >= 2
                    : mismatch;
                if(detect)
                {
                    activeMismatchHistory[input] = 0;
                    DetectTamperLocked(bit, external: true,
                        maskedExternal: false);
                }
            }
        }

        private bool TryGetActivePrescalerDividerLocked(out uint divider)
        {
            var selector = (int)((tampAtcr1 >> 16) & 0xFU);
            if(selector <= 7)
            {
                divider = 1U << selector;
                return true;
            }
            // U575/U585 have no active-tamper extension. Keep the sole
            // extended encoding useful to sibling U5 parts behind an explicit
            // silicon capability instead of treating all reserved values as
            // aliases.
            if(selector == 11 && activeTamperPrescalerExtensionSupported)
            {
                divider = 1U << 11;
                return true;
            }
            divider = 0;
            return false;
        }

        private uint ActiveOutputMaskLocked(uint enabledInputs)
        {
            uint result = 0;
            for(var input = 0; input < ExternalTamperCount; input++)
            {
                if((enabledInputs & (1U << input)) == 0) continue;
                result |= 1U << SelectedActiveOutputLocked(input);
            }
            return result;
        }

        private void LatchActiveOutputBitsLocked(uint outputMask)
        {
            var outputCount = PopCount(outputMask);
            var consumedBits = outputCount <= 1 ? 1
                : outputCount <= 2 ? 2
                : outputCount <= 4 ? 4 : 8;
            var lane = 0;
            for(var output = 0; output < ExternalTamperCount; output++)
            {
                if((outputMask & (1U << output)) == 0)
                {
                    activeBaseOutputLevels[output] = false;
                    continue;
                }
                var bitIndex = (activePrngBitOffset + lane) & 7;
                activeBaseOutputLevels[output] =
                    ((activePrngByte >> bitIndex) & 1U) != 0;
                lane++;
            }
            activePrngBitOffset =
                (activePrngBitOffset + consumedBits) & 7;
        }

        private void DriveActiveOutputsLocked(uint outputMask,
            bool complement)
        {
            for(var output = 0; output < ExternalTamperCount; output++)
            {
                var enabled = (outputMask & (1U << output)) != 0;
                var level = enabled
                    && (activeBaseOutputLevels[output] ^ complement);
                activeOutputLevels[output] = level;
                tamperOutputs[output].Set(level);
            }
        }

        private void ResetActiveTamperCadenceLocked()
        {
            activeClockDivider = 0;
            activePrngDivider = 0;
            activeOutputDivider = 0;
            activePrngBitOffset = 0;
            activeOutputComplement = false;
            for(var index = 0; index < ExternalTamperCount; index++)
            {
                activeBaseOutputLevels[index] = false;
                activeOutputLevels[index] = false;
                activeMismatchHistory[index] = 0;
                tamperOutputs[index].Set(false);
            }
        }

        private int SelectedActiveOutputLocked(int input)
        {
            if((tampAtcr1 & (1U << 30)) == 0) return input;
            return (int)((tampAtcr2 >> (8 + input * 3)) & 0x7U);
        }

        private void AdvanceActivePrngLocked()
        {
            // The polynomial is not public. Xorshift32 provides deterministic
            // signal activity, while the approximation counter prevents it
            // from being represented as the silicon stream.
            var value = activePrngState;
            value ^= value << 13;
            value ^= value >> 17;
            value ^= value << 5;
            activePrngState = value == 0 ? 0x6D2B79F5U : value;
            activePrngByte = activePrngState & 0xFFU;
        }

        private void OnExternalTamperSignalLocked(int index, bool value)
        {
            var previous = externalTamperInputs[index];
            externalTamperInputs[index] = value;
            var bit = 1U << index;
            if((tampCr1 & bit) == 0 || (tampAtcr1 & bit) != 0
                || ((tampFltcr >> 3) & 0x3U) != 0)
            {
                return;
            }
            var falling = (tampCr2 & (1U << (24 + index))) != 0;
            var detected = falling ? previous && !value : !previous && value;
            if(detected)
            {
                DetectTamperLocked(bit, external: true,
                    maskedExternal: false);
            }
        }

        private void DetectTamperLocked(uint flag, bool external,
            bool maskedExternal)
        {
            if(maskedExternal)
            {
                maskedTamperTriggerCount++;
                PulseTamperEventLocked();
                return;
            }
            if((tampStatus & flag) != 0) return;
            tampStatus |= flag;
            PulseTamperEventLocked();
            var potential = external ? (tampCr2 & flag) != 0
                : (tampCr3 & (flag >> 16)) != 0;
            if(potential)
            {
                potentialTamperCount++;
                potentialBackupBlocked = true;
            }
            else
            {
                confirmedTamperCount++;
                EraseBackupLocked(softwareCommand: false);
            }
            if((cr & CrTamperTimestampEnable) != 0)
            {
                RequestTimestampLocked(internalEvent: false,
                    fromTamper: true);
            }
            UpdateInterruptsLocked();
        }

        private void PulseTamperEventLocked()
        {
            TamperEvent.Set(true);
            tamperPulseClear = true;
        }

        private void EraseBackupLocked(bool softwareCommand)
        {
            for(var index = 0; index < BackupRegisterCount; index++)
            {
                backupRegisters[index] = 0;
            }
            tampSeccfgr &= ~SeccfgrBhklock;
            potentialBackupBlocked = false;
            backupEraseCount++;
            EraseSecrets.Set(true);
            tamperPulseClear = true;
            if(softwareCommand)
            {
                softwareBackupEraseCount++;
            }
        }

        private uint ReadBackupRegisterLocked(int index, bool secure,
            bool privileged)
        {
            if(BackupAccessBlockedLocked(index)) return 0;
            var rwBoundary = (int)(tampSeccfgr & 0xFFU);
            if(index < rwBoundary && !secure)
            {
                deniedTampReadCount++;
                return 0;
            }
            if(index < rwBoundary && (tampPrivcr & (1U << 29)) != 0
                && !privileged)
            {
                deniedTampReadCount++;
                return 0;
            }
            return backupRegisters[index];
        }

        private void WriteBackupRegisterLocked(int index, uint value,
            bool secure, bool privileged)
        {
            if(BackupAccessBlockedLocked(index)) return;
            var rwBoundary = Math.Min(BackupRegisterCount,
                (int)(tampSeccfgr & 0xFFU));
            var writeBoundary = Math.Min(BackupRegisterCount,
                (int)((tampSeccfgr >> 16) & 0xFFU));
            if(index < writeBoundary && !secure)
            {
                deniedTampWriteCount++;
                return;
            }
            if(index < rwBoundary && (tampPrivcr & (1U << 29)) != 0
                && !privileged)
            {
                deniedTampWriteCount++;
                return;
            }
            if(index >= rwBoundary && index < writeBoundary
                && (tampPrivcr & (1U << 30)) != 0 && !privileged)
            {
                deniedTampWriteCount++;
                return;
            }
            backupRegisters[index] = value;
        }

        private bool BackupAccessBlockedLocked(int index)
        {
            if((tampSeccfgr & SeccfgrBhklock) != 0 && index < 8)
            {
                return true;
            }
            // RM0456 64.4.10/64.7.18: secrets are inaccessible while any
            // enabled tamper flag is pending; confirmed tampers additionally
            // force every backup word to zero until the flag is cleared.
            if((tampCr2 & Cr2Block) != 0 || potentialBackupBlocked
                || tampStatus != 0)
            {
                blockedBackupAccessCount++;
                return true;
            }
            return false;
        }

        private void UpdateBackupBlockStateLocked()
        {
            potentialBackupBlocked = false;
            var pending = tampStatus;
            if((pending & 0xFFU & tampCr2) != 0)
            {
                potentialBackupBlocked = true;
            }
            if((((pending >> 16) & InternalTamperMask) & tampCr3) != 0)
            {
                potentialBackupBlocked = true;
            }
        }

        private void WriteIcsrLocked(uint value)
        {
            if((value & IcsrRsf) == 0) icsr &= ~IcsrRsf;
            if(!initWriteUnlocked) return;
            var requested = (value & IcsrInit) != 0;
            if(requested && !initRequested)
            {
                initRequested = true;
                calendarRunning = false;
                initDelay = InitializationEntryDelayRtcCyclesLocked();
                icsr |= IcsrInit;
                icsr &= ~(IcsrInitf | IcsrRsf);
                initTr = currentTr;
                initDr = currentDr;
            }
            else if(!requested && initRequested)
            {
                initRequested = false;
                initActive = false;
                initDelay = 0;
                icsr &= ~(IcsrInit | IcsrInitf | IcsrRsf);
                icsr = (icsr & ~(IcsrBinMask | IcsrBcduMask))
                    | (value & (IcsrBinMask | IcsrBcduMask));
                currentTr = initTr;
                currentDr = initDr;
                currentSsr = (icsr & IcsrBinMask) == 0
                    ? PredivS : UInt32.MaxValue;
                if(((currentDr >> 16) & 0xFFU) != 0) icsr |= IcsrInits;
                restartDelay = InitializationExitDelayRtcCyclesLocked();
            }
            else if(initActive)
            {
                icsr = (icsr & ~(IcsrBinMask | IcsrBcduMask))
                    | (value & (IcsrBinMask | IcsrBcduMask))
                    | IcsrInit | IcsrInitf;
            }
        }

        private uint ReadIcsrLocked()
        {
            var result = icsr | 0x3U;
            if((cr & CrBypassShadow) != 0) result &= ~IcsrRsf;
            return result;
        }

        private uint InitializationEntryDelayRtcCyclesLocked()
        {
            if((calr & CalrLpcal) == 0)
            {
                return InitializationEntryRtcCycles;
            }
            // AN4759/RM0456 publish only "up to two ck_apre cycles".
            // Resolve that nondeterministic synchronizer phase to its stated
            // worst case, expressed on the sole raw-RTCCLK timebase.
            initializationSynchronizationBoundCount++;
            return 2U * (PredivA + 1U);
        }

        private uint InitializationExitDelayRtcCyclesLocked()
        {
            if((calr & CalrLpcal) == 0)
            {
                return InitializationExitRtcCycles;
            }
            // LPCAL restart is documented as up to two RTCCLK plus one
            // ck_apre cycle. The exact internal synchronizer phase is not
            // public, so use the published upper bound and count that choice.
            initializationSynchronizationBoundCount++;
            return 2U + PredivA + 1U;
        }

        private void WriteCrLocked(uint value, bool secure, bool privileged)
        {
            var writable = CrWritableMask;
            uint accessMask = UInt32.MaxValue;
            RestrictRtcCrCategoryLocked(ref accessMask,
                CrAlarmAEnable | CrAlarmAInterruptEnable | CrAlarmAAutoClear,
                RtcProtectionAlarmA, secure, privileged);
            RestrictRtcCrCategoryLocked(ref accessMask,
                CrAlarmBEnable | CrAlarmBInterruptEnable | CrAlarmBAutoClear,
                RtcProtectionAlarmB, secure, privileged);
            RestrictRtcCrCategoryLocked(ref accessMask,
                CrWakeupClockMask | CrWakeupEnable | CrWakeupInterruptEnable,
                RtcProtectionWakeup, secure, privileged);
            RestrictRtcCrCategoryLocked(ref accessMask,
                CrTimestampEdge | CrTimestampEnable
                    | CrTimestampInterruptEnable
                    | CrInternalTimestampEnable | CrTamperTimestampEnable,
                RtcProtectionTimestamp, secure, privileged);
            RestrictRtcCrCategoryLocked(ref accessMask,
                CrReferenceClockEnable | CrAddHour | CrSubtractHour,
                RtcProtectionCalibration, secure, privileged);
            RestrictRtcCrCategoryLocked(ref accessMask, CrFormat12Hour,
                RtcProtectionInit, secure, privileged);
            if(accessMask != UInt32.MaxValue)
            {
                deniedRtcWriteCount++;
            }
            writable &= accessMask;
            var protectedMask = CrReferenceClockEnable | CrFormat12Hour
                | CrAddHour | CrSubtractHour;
            if(!calibrationWriteUnlocked)
            {
                writable &= ~(CrReferenceClockEnable | CrAddHour
                    | CrSubtractHour);
            }
            if(!initWriteUnlocked || !initActive)
            {
                writable &= ~CrFormat12Hour;
            }
            // WUCKSEL can change only while WUTE=0 and WUTWF=1.
            if((cr & CrWakeupEnable) != 0
                || (ReadIcsrLocked() & IcsrWutwf) == 0)
            {
                writable &= ~CrWakeupClockMask;
            }
            if((value & protectedMask & ~writable) != (cr & protectedMask))
            {
                rtcWriteSequenceViolationCount++;
            }
            var requested = (cr & ~writable) | (value & writable);
            pendingCr = requested;
            crDelay = ControlSynchronizationRtcCycles;
        }

        private void RestrictRtcCrCategoryLocked(ref uint accessMask,
            uint fieldMask, uint category, bool secure, bool privileged)
        {
            if(!RtcCategoryAccessAllowedLocked(category, secure, privileged))
            {
                accessMask &= ~fieldMask;
            }
        }

        private void CommitCrLocked()
        {
            var old = cr;
            cr = pendingCr;
            if((cr & CrAddHour) != 0)
            {
                AddCalendarHoursLocked(1);
                cr &= ~CrAddHour;
            }
            if((cr & CrSubtractHour) != 0)
            {
                AddCalendarHoursLocked(-1);
                cr &= ~CrSubtractHour;
            }
            if((old & CrWakeupEnable) != (cr & CrWakeupEnable))
            {
                icsr &= ~IcsrWutwf;
                wutWriteDelay = WakeupWriteSynchronizationCyclesLocked();
                if((cr & CrWakeupEnable) != 0)
                {
                    ReloadWakeupCounterLocked();
                    wakeupDividerCounter = 0;
                }
            }
            if((cr & CrBypassShadow) != 0) icsr &= ~IcsrRsf;
        }

        private uint WakeupWriteSynchronizationCyclesLocked()
        {
            var selector = (int)(cr & CrWakeupClockMask);
            if(selector <= 3) return (16U >> selector) + 1U;
            return PredivA + 2U;
        }

        private void AddCalendarHoursLocked(int change)
        {
            var hour = FromBcd((int)((currentTr >> 16) & 0x3F));
            var fmt12 = (cr & CrFormat12Hour) != 0;
            var pm = (currentTr & (1U << 22)) != 0;
            if(fmt12)
            {
                hour %= 12;
                if(pm) hour += 12;
            }
            hour = (hour + change + 24) % 24;
            if(fmt12)
            {
                pm = hour >= 12;
                hour %= 12;
                if(hour == 0) hour = 12;
            }
            else pm = false;
            currentTr = (currentTr & ~0x007F0000U)
                | (uint)(ToBcd(hour) << 16) | (pm ? 1U << 22 : 0);
        }

        private void WriteRtcProtectionKeyLocked(uint value, bool secure,
            bool privileged)
        {
            if(!dbpWriteEnabled) { dbpWriteViolationCount++; return; }
            var initAllowed = RtcCategoryAccessAllowedLocked(
                RtcProtectionInit, secure, privileged);
            var calAllowed = RtcCategoryAccessAllowedLocked(
                RtcProtectionCalibration, secure, privileged);
            if(!initAllowed && !calAllowed) return;
            var key = value & 0xFFU;
            if(wprKeyStage == 0 && key == 0xCA)
            {
                wprKeyStage = 1;
                return;
            }
            if(wprKeyStage == 1 && key == 0x53)
            {
                if(initAllowed) initWriteUnlocked = true;
                if(calAllowed) calibrationWriteUnlocked = true;
                wprKeyStage = 0;
                return;
            }
            wprKeyStage = 0;
            initWriteUnlocked = false;
            calibrationWriteUnlocked = false;
        }

        private uint ReadCalendarLocked(CalendarPart part)
        {
            var bypass = (cr & CrBypassShadow) != 0;
            if(!bypass) es0499ShadowReadRiskCount++;
            uint ssr;
            uint tr;
            uint dr;
            if(bypass)
            {
                ssr = currentSsr;
                tr = currentTr;
                dr = currentDr;
            }
            else if(shadowReadLocked)
            {
                ssr = readLatchSsr;
                tr = readLatchTr;
                dr = readLatchDr;
            }
            else
            {
                ssr = shadowSsr;
                tr = shadowTr;
                dr = shadowDr;
                if(part != CalendarPart.Date)
                {
                    readLatchSsr = ssr;
                    readLatchTr = tr;
                    readLatchDr = dr;
                    shadowReadLocked = true;
                }
            }
            if(part == CalendarPart.Date) shadowReadLocked = false;
            switch(part)
            {
            case CalendarPart.Subseconds: return ssr;
            case CalendarPart.Time: return tr;
            default: return dr;
            }
        }

        private void CopyCalendarToShadowLocked()
        {
            shadowSsr = currentSsr;
            shadowTr = currentTr;
            shadowDr = currentDr;
            icsr |= IcsrRsf;
        }

        private void ClearRtcFlagsLocked(uint value, bool secure,
            bool privileged)
        {
            var clear = value & RtcStatusMask;
            if(!RtcCategoryAccessAllowedLocked(RtcProtectionAlarmA,
                secure, privileged))
            {
                clear &= ~(RtcStatusAlarmA | RtcStatusSsru);
            }
            if(!RtcCategoryAccessAllowedLocked(RtcProtectionAlarmB,
                secure, privileged)) clear &= ~RtcStatusAlarmB;
            if(!RtcCategoryAccessAllowedLocked(RtcProtectionWakeup,
                secure, privileged)) clear &= ~RtcStatusWakeup;
            if(!RtcCategoryAccessAllowedLocked(RtcProtectionTimestamp,
                secure, privileged))
            {
                clear &= ~(RtcStatusTimestamp | RtcStatusTimestampOverflow
                    | RtcStatusInternalTimestamp);
            }
            if(debugHalted && (clear & (RtcStatusAlarmA | RtcStatusAlarmB)) != 0)
            {
                if(((alarmASsr | alarmBSsr) & AlarmSsrCompareMask) != 0)
                {
                    var repeated = clear & rtcStatus
                        & (RtcStatusAlarmA | RtcStatusAlarmB);
                    clear &= ~repeated;
                    if(repeated != 0) es0499DebugAlarmRepeatCount++;
                }
            }
            rtcStatus &= ~clear;
            UpdateInterruptsLocked();
        }

        private void WriteTampCr1Locked(uint value)
        {
            var requested = value & TamperStatusMask;
            var activeConfigured = tampAtcr1 & 0xFFU;
            var activeOld = tampCr1 & activeConfigured;
            var activeNew = requested & activeConfigured;
            if(activeOld != 0 && activeNew != 0 && activeOld != activeNew)
            {
                tampProgrammingViolationCount++;
                requested = (requested & ~activeConfigured) | activeOld;
            }
            tampCr1 = requested;
            if(activeOld != activeNew)
            {
                ResetActiveTamperCadenceLocked();
                if(activeOld != 0 && activeNew == 0)
                {
                    // INITS is retained, but RM0456 requires a fresh 128-bit
                    // seed before a disabled active-tamper set is functional
                    // again.
                    activeTamperNeedsSeedAfterReenable = true;
                }
            }
        }

        private void WriteAtcr1Locked(uint value)
        {
            if((tampCr1 & tampAtcr1 & 0xFFU) != 0)
            {
                tampProgrammingViolationCount++;
                return;
            }
            tampAtcr1 = value & Atcr1Mask;
            var selector = (tampAtcr1 >> 16) & 0xFU;
            if(selector > 7
                && !(selector == 11
                    && activeTamperPrescalerExtensionSupported))
            {
                activeTamperUnknownRevisionCount++;
            }
            ResetActiveTamperCadenceLocked();
            // Mirror ATOSEL1..4 low two bits into ATCR2.
            for(var index = 0; index < 4; index++)
            {
                var low = (tampAtcr1 >> (8 + index * 2)) & 0x3U;
                var shift = 8 + index * 3;
                tampAtcr2 = (tampAtcr2 & ~(0x3U << shift))
                    | (low << shift);
            }
        }

        private void WriteAtcr2Locked(uint value)
        {
            if((tampCr1 & tampAtcr1 & 0xFFU) != 0)
            {
                tampProgrammingViolationCount++;
                return;
            }
            tampAtcr2 = value & 0xFFFFFF00U;
            for(var index = 0; index < 4; index++)
            {
                var low = (tampAtcr2 >> (8 + index * 3)) & 0x3U;
                var shift = 8 + index * 2;
                tampAtcr1 = (tampAtcr1 & ~(0x3U << shift))
                    | (low << shift);
            }
        }

        private void WriteActiveSeedLocked(uint value)
        {
            if((tampCr1 & tampAtcr1 & 0xFFU) == 0)
            {
                tampProgrammingViolationCount++;
                return;
            }
            if(activeSeedRunning)
            {
                tampProgrammingViolationCount++;
                return;
            }
            if(activeSeedWords == 0)
            {
                activeSeedAccumulator = 0;
            }
            activeSeedAccumulator ^= RotateLeft(value,
                (activeSeedWords & 3) * 7);
            activeSeedWords++;
            tampAtor |= AtorSeedf;
            if(activeSeedWords < ActiveSeedWords) return;

            activeSeedRunning = true;
            activeSeedClock.Limit = ActiveSeedAbsorbApbCycles;
            activeSeedClock.ResetValue();
            UpdateActiveSeedClockStateLocked();
        }

        private void WriteTampSeccfgrLocked(uint value, bool privileged)
        {
            var writable = TampSeccfgrMask;
            if((tampSeccfgr & SeccfgrBhklock) != 0)
            {
                writable &= ~SeccfgrBhklock;
                value |= SeccfgrBhklock;
            }
            if((tampPrivcr & (1U << 29)) != 0 && !privileged)
            {
                writable &= ~0x00FF00FFU;
            }
            if((tampPrivcr & (1U << 30)) != 0 && !privileged)
            {
                writable &= ~0x00FFFFFFU;
            }
            tampSeccfgr = (tampSeccfgr & ~writable) | (value & writable);
            UpdateInterruptsLocked();
        }

        private bool CanAccessBusLocked(long offset, long size)
        {
            if(offset < 0 || offset >= size || (offset & 3) != 0)
            {
                return false;
            }
            return apbClockEnabled && !backupDomainResetAsserted;
        }

        private bool CanReadRtcRegisterLocked(long offset, bool secure,
            bool privileged)
        {
            if(offset == RtcSeccfgrOffset || offset == RtcPrivcrOffset
                || offset == RtcMisrOffset) return true;
            if((rtcSeccfgr & RtcProtectionGlobal) != 0 && !secure) return false;
            if((rtcPrivcr & RtcProtectionGlobal) != 0 && !privileged) return false;
            return RtcCategoryAccessAllowedLocked(
                RtcCategoryForOffset(offset), secure, privileged);
        }

        private bool CanWriteRtcRegisterLocked(long offset, bool secure,
            bool privileged)
        {
            if(offset == RtcSeccfgrOffset) return secure;
            if(offset == RtcPrivcrOffset) return privileged;
            if((rtcSeccfgr & RtcProtectionGlobal) != 0 && !secure) return false;
            if((rtcPrivcr & RtcProtectionGlobal) != 0 && !privileged) return false;
            return RtcCategoryAccessAllowedLocked(
                RtcCategoryForOffset(offset), secure, privileged);
        }

        private bool RtcCategoryAccessAllowedLocked(uint category,
            bool secure, bool privileged)
        {
            return ((rtcSeccfgr & category) == 0 || secure)
                && ((rtcPrivcr & category) == 0 || privileged);
        }

        private static uint RtcCategoryForOffset(long offset)
        {
            switch(offset)
            {
            case RtcAlrmarOffset:
            case RtcAlrmassrOffset:
            case RtcAlrabinrOffset: return RtcProtectionAlarmA;
            case RtcAlrmbrOffset:
            case RtcAlrmbssrOffset:
            case RtcAlrbbinrOffset: return RtcProtectionAlarmB;
            case RtcWutrOffset: return RtcProtectionWakeup;
            case RtcTstrOffset:
            case RtcTsdrOffset:
            case RtcTsssrOffset: return RtcProtectionTimestamp;
            case RtcCalrOffset:
            case RtcShiftrOffset: return RtcProtectionCalibration;
            case RtcTrOffset:
            case RtcDrOffset:
            case RtcPrerOffset:
            case RtcIcsrOffset: return RtcProtectionInit;
            default: return 0;
            }
        }

        private bool CanReadTampRegisterLocked(long offset, bool secure,
            bool privileged)
        {
            if(offset == TampSeccfgrOffset || offset == TampPrivcrOffset
                || offset == TampMisrOffset) return true;
            if(offset == TampCount1rOffset)
            {
                return ((tampSeccfgr & (1U << 15)) == 0 || secure)
                    && ((tampPrivcr & (1U << 15)) == 0 || privileged);
            }
            return ((tampSeccfgr & SeccfgrTampsec) == 0 || secure)
                && ((tampPrivcr & (1U << 31)) == 0 || privileged);
        }

        private bool CanWriteTampRegisterLocked(long offset, bool secure,
            bool privileged)
        {
            if(offset == TampSeccfgrOffset) return secure;
            if(offset == TampPrivcrOffset) return privileged;
            return CanReadTampRegisterLocked(offset, secure, privileged);
        }

        private uint NonSecureRtcMaskedStatusLocked()
        {
            var enabled = RtcEnabledStatusLocked();
            if((rtcSeccfgr & RtcProtectionGlobal) != 0) return 0;
            uint secureFlags = 0;
            if((rtcSeccfgr & RtcProtectionAlarmA) != 0)
                secureFlags |= RtcStatusAlarmA | RtcStatusSsru;
            if((rtcSeccfgr & RtcProtectionAlarmB) != 0)
                secureFlags |= RtcStatusAlarmB;
            if((rtcSeccfgr & RtcProtectionWakeup) != 0)
                secureFlags |= RtcStatusWakeup;
            if((rtcSeccfgr & RtcProtectionTimestamp) != 0)
                secureFlags |= RtcStatusTimestamp | RtcStatusTimestampOverflow
                    | RtcStatusInternalTimestamp;
            return enabled & ~secureFlags;
        }

        private uint SecureRtcMaskedStatusLocked()
        {
            var enabled = RtcEnabledStatusLocked();
            if((rtcSeccfgr & RtcProtectionGlobal) != 0) return enabled;
            uint secureFlags = 0;
            if((rtcSeccfgr & RtcProtectionAlarmA) != 0)
                secureFlags |= RtcStatusAlarmA | RtcStatusSsru;
            if((rtcSeccfgr & RtcProtectionAlarmB) != 0)
                secureFlags |= RtcStatusAlarmB;
            if((rtcSeccfgr & RtcProtectionWakeup) != 0)
                secureFlags |= RtcStatusWakeup;
            if((rtcSeccfgr & RtcProtectionTimestamp) != 0)
                secureFlags |= RtcStatusTimestamp | RtcStatusTimestampOverflow
                    | RtcStatusInternalTimestamp;
            return enabled & secureFlags;
        }

        private uint RtcEnabledStatusLocked()
        {
            uint mask = 0;
            if((cr & CrAlarmAInterruptEnable) != 0) mask |= RtcStatusAlarmA;
            if((cr & CrAlarmBInterruptEnable) != 0) mask |= RtcStatusAlarmB;
            if((cr & CrWakeupInterruptEnable) != 0) mask |= RtcStatusWakeup;
            if((cr & CrTimestampInterruptEnable) != 0)
                mask |= RtcStatusTimestamp | RtcStatusTimestampOverflow
                    | RtcStatusInternalTimestamp;
            if((cr & CrSsruInterruptEnable) != 0) mask |= RtcStatusSsru;
            return rtcStatus & mask;
        }

        private uint NonSecureTampMaskedStatusLocked()
        {
            return (tampSeccfgr & SeccfgrTampsec) == 0
                ? tampStatus & tampIer : 0;
        }

        private uint SecureTampMaskedStatusLocked()
        {
            return (tampSeccfgr & SeccfgrTampsec) != 0
                ? tampStatus & tampIer : 0;
        }

        private void UpdateInterruptsLocked()
        {
            var nsRtc = NonSecureRtcMaskedStatusLocked() != 0;
            var sRtc = SecureRtcMaskedStatusLocked() != 0;
            var nsTamp = NonSecureTampMaskedStatusLocked() != 0;
            var sTamp = SecureTampMaskedStatusLocked() != 0;
            NonSecureRtcIRQ.Set(nsRtc);
            SecureRtcIRQ.Set(sRtc);
            NonSecureTamperIRQ.Set(nsTamp);
            SecureTamperIRQ.Set(sTamp);
            Wakeup.Set(nsRtc || sRtc || nsTamp || sTamp);
        }

        private void UpdateClockStateLocked()
        {
            var lowPowerAllowsClock = true;
            if(shutdownMode)
            {
                lowPowerAllowsClock = clockSource == ClockSourceLse;
            }
            else if(stopMode || standbyMode)
            {
                lowPowerAllowsClock = clockSource == ClockSourceLse
                    || clockSource == ClockSourceLsi;
            }
            rawClock.Enabled = clockEnabled && !backupDomainResetAsserted
                && clockSource != ClockSourceNone && lowPowerAllowsClock;
        }

        private void UpdateActiveSeedClockStateLocked()
        {
            // Seed absorption is specified in TAMP APB clock cycles, not in
            // RTCCLK/CK_ATPRE cycles. Gating PCLK3 therefore pauses the exact
            // one-shot countdown without allowing RTC edges to complete it.
            activeSeedClock.Enabled = activeSeedRunning && apbClockEnabled
                && !backupDomainResetAsserted && !stopMode
                && !standbyMode && !shutdownMode;
        }

        private void ClearPulseOutputsLocked()
        {
            TamperEvent.Set(false);
            EraseSecrets.Set(false);
            AlarmAEvent.Set(false);
            AlarmBEvent.Set(false);
            WakeupTimerEvent.Set(false);
            tamperPulseClear = eventPulseClear = false;
        }

        private static uint InternalIndexToFlag(int index)
        {
            switch(index)
            {
            case 1: return 1U << 16;
            case 2: return 1U << 17;
            case 3: return 1U << 18;
            case 5: return 1U << 20;
            case 6: return 1U << 21;
            case 7: return 1U << 22;
            case 8: return 1U << 23;
            case 9: return 1U << 24;
            case 11: return 1U << 26;
            case 12: return 1U << 27;
            case 13: return 1U << 28;
            default: return 0;
            }
        }

        private static int PopCount(uint value)
        {
            var count = 0;
            while(value != 0)
            {
                value &= value - 1;
                count++;
            }
            return count;
        }

        private static uint RotateLeft(uint value, int amount)
        {
            amount &= 31;
            return (value << amount) | (value >> (32 - amount));
        }

        private static int FromBcd(int value)
        {
            return ((value >> 4) & 0xF) * 10 + (value & 0xF);
        }

        private static int ToBcd(int value)
        {
            return ((value / 10) << 4) | (value % 10);
        }

        private static int DaysInMonth(int year, int month)
        {
            switch(month)
            {
            case 2: return (year & 3) == 0 ? 29 : 28;
            case 4:
            case 6:
            case 9:
            case 11: return 30;
            default: return 31;
            }
        }

        private uint PredivA => (prer >> 16) & 0x7FU;
        private uint PredivS => prer & 0x7FFFU;

        private enum CalendarPart
        {
            Subseconds,
            Time,
            Date,
        }

        private readonly object locker = new object();
        private readonly LimitTimer rawClock;
        private readonly LimitTimer activeSeedClock;
        private readonly GPIO[] tamperOutputs;
        private readonly bool activeTamperPrescalerExtensionSupported;
        private readonly ISTM32U5BackupDomainClockProvider clockProvider;
        private readonly uint[] backupRegisters = new uint[BackupRegisterCount];
        private readonly bool[] externalTamperInputs = new bool[ExternalTamperCount];
        private readonly bool[] internalTamperInputs = new bool[16];
        private readonly int[] passiveConsecutiveSamples = new int[ExternalTamperCount];
        private readonly uint[] activeMismatchHistory = new uint[ExternalTamperCount];
        private readonly bool[] activeBaseOutputLevels = new bool[ExternalTamperCount];
        private readonly bool[] activeOutputLevels = new bool[ExternalTamperCount];

        private ulong kernelClockFrequency;
        private ulong apbClockFrequency;
        private bool clockEnabled;
        private bool rtcEnableLevel;
        private bool apbClockEnabled;
        private int clockSource;
        private bool dbpWriteEnabled;
        private bool backupDomainResetAsserted;
        private bool stopMode;
        private bool standbyMode;
        private bool shutdownMode;
        private bool debugHalted;
        private bool debugConnected;
        private bool vbatMode;

        private uint currentTr, currentDr, currentSsr;
        private uint shadowTr, shadowDr, shadowSsr;
        private uint readLatchTr, readLatchDr, readLatchSsr;
        private uint initTr, initDr;
        private uint timestampTr, timestampDr, timestampSsr;
        private uint prer, wutr, cr, pendingCr, rtcPrivcr, rtcSeccfgr;
        private uint calr, pendingShift, icsr, rtcStatus;
        private uint alarmA, alarmASsr, alarmB, alarmBSsr;
        private uint alarmABinary, alarmBBinary;
        private uint asyncCounter, shadowDivider, wakeupCounter;
        private uint wakeupDividerCounter, passiveSampleDivider, activeClockDivider;
        private uint activePrngDivider, activeOutputDivider;
        private uint initDelay, restartDelay, crDelay, wutWriteDelay;
        private uint calibrationDelay, timestampDelay;
        private bool initWriteUnlocked, calibrationWriteUnlocked;
        private int wprKeyStage;
        private bool initRequested, initActive, calendarRunning;
        private bool shadowReadLocked, timestampPending, timestampPendingInternal;
        private bool rtcTimestampInput, rtcReferenceInput, rtcInternalTimestampInput;
        private bool alarmAMatchedThisApre, alarmBMatchedThisApre;
        private bool suppressAlarmASsclrOnce, suppressAlarmBSsclrOnce;

        private uint tampCr1, tampCr2, tampCr3, tampFltcr;
        private uint tampAtcr1, tampAtcr2, tampAtor, tampSeccfgr, tampPrivcr;
        private uint tampIer, tampStatus, monotonicCounter, tampErcfgr;
        private int activeSeedWords;
        private int activePrngBitOffset;
        private uint activeSeedAccumulator, activePrngState, activePrngByte;
        private bool activeSeedRunning, activeOutputComplement;
        private bool activeTamperNeedsSeedAfterReenable;
        private bool potentialBackupBlocked;
        private bool tamperPulseClear, eventPulseClear;

        private ulong kernelEdgeCount, calendarSecondCount, calendarOverflowCount;
        private ulong backupEraseCount, softwareBackupEraseCount;
        private ulong confirmedTamperCount, potentialTamperCount;
        private ulong deniedRtcReadCount, deniedRtcWriteCount;
        private ulong deniedTampReadCount, deniedTampWriteCount;
        private ulong dbpWriteViolationCount, rtcWriteSequenceViolationCount;
        private ulong tampProgrammingViolationCount, blockedBackupAccessCount;
        private ulong maskedTamperTriggerCount;
        private ulong clockSourceSwitchWithoutBackupResetCount;
        private ulong smoothCalibrationApproximationCount;
        private ulong shiftBoundaryApproximationCount;
        private ulong referenceClockUnsupportedEventCount;
        private ulong activeTamperPrngApproximationCount;
        private ulong activeTamperUnknownRevisionCount;
        private ulong initializationSynchronizationBoundCount;
        private ulong es0499DebugAlarmRepeatCount;
        private ulong es0499BinarySsclrSuppressionCount;
        private ulong es0499ShadowReadRiskCount;
        private ulong es0499ParasiticItamp6Count;
        private ulong unsupportedRtcAccessCount, unsupportedTampAccessCount;
        private ulong unsupportedSignalCount;
        private ulong typedClockUpdateCount, typedClockContractViolationCount;

        public const int ClockEnableInput = 0;
        public const int ApbClockEnableInput = 1;
        public const int BackupDomainResetInput = 2;
        public const int DbpWriteEnableInput = 3;
        public const int StopModeInput = 4;
        public const int StandbyModeInput = 5;
        public const int ShutdownModeInput = 6;
        public const int DebugHaltInput = 7;
        public const int DebugConnectedInput = 8;
        public const int VbatModeInput = 9;

        public const int ClockSourceNone = 0;
        public const int ClockSourceLse = 1;
        public const int ClockSourceLsi = 2;
        public const int ClockSourceHse32 = 3;

        public const int RtcTimestampInput = 0;
        public const int RtcReferenceClockInput = 1;
        public const int RtcInternalTimestampInput = 2;
        public const int InternalTamperSignalBase = 16;

        private const int ExternalTamperCount = 8;
        private const int BackupRegisterCount = 32;
        private const long RtcWindowSize = 0x400;
        private const long TampWindowSize = 0x400;
        private const int InitializationEntryRtcCycles = 2;
        private const int InitializationExitRtcCycles = 4;
        private const int ControlSynchronizationRtcCycles = 2;
        private const int ShadowSynchronizationRtcCycles = 2;
        private const int ActiveSeedWords = 4;
        private const ulong ActiveSeedAbsorbApbCycles = 184;
        private const uint ActivePrngCkAtpreCycles = 9;

        private const long RtcTrOffset = 0x00;
        private const long RtcDrOffset = 0x04;
        private const long RtcSsrOffset = 0x08;
        private const long RtcIcsrOffset = 0x0C;
        private const long RtcPrerOffset = 0x10;
        private const long RtcWutrOffset = 0x14;
        private const long RtcCrOffset = 0x18;
        private const long RtcPrivcrOffset = 0x1C;
        private const long RtcSeccfgrOffset = 0x20;
        private const long RtcWprOffset = 0x24;
        private const long RtcCalrOffset = 0x28;
        private const long RtcShiftrOffset = 0x2C;
        private const long RtcTstrOffset = 0x30;
        private const long RtcTsdrOffset = 0x34;
        private const long RtcTsssrOffset = 0x38;
        private const long RtcAlrmarOffset = 0x40;
        private const long RtcAlrmassrOffset = 0x44;
        private const long RtcAlrmbrOffset = 0x48;
        private const long RtcAlrmbssrOffset = 0x4C;
        private const long RtcSrOffset = 0x50;
        private const long RtcMisrOffset = 0x54;
        private const long RtcSmisrOffset = 0x58;
        private const long RtcScrOffset = 0x5C;
        private const long RtcAlrabinrOffset = 0x70;
        private const long RtcAlrbbinrOffset = 0x74;

        private const long TampCr1Offset = 0x00;
        private const long TampCr2Offset = 0x04;
        private const long TampCr3Offset = 0x08;
        private const long TampFltcrOffset = 0x0C;
        private const long TampAtcr1Offset = 0x10;
        private const long TampAtseedrOffset = 0x14;
        private const long TampAtorOffset = 0x18;
        private const long TampAtcr2Offset = 0x1C;
        private const long TampSeccfgrOffset = 0x20;
        private const long TampPrivcrOffset = 0x24;
        private const long TampIerOffset = 0x2C;
        private const long TampSrOffset = 0x30;
        private const long TampMisrOffset = 0x34;
        private const long TampSmisrOffset = 0x38;
        private const long TampScrOffset = 0x3C;
        private const long TampCount1rOffset = 0x40;
        private const long TampErcfgrOffset = 0x54;
        private const long TampBackupBase = 0x100;

        private const uint ResetDate = 0x00002101U;
        private const uint ResetPrer = 0x007F00FFU;
        private const uint ResetWutr = 0x0000FFFFU;
        private const uint ResetIcsr = 0x00000007U;
        private const uint ResetAtcr1 = 0x00070000U;
        private const uint TimeMask = 0x007F7F7FU;
        private const uint DateMask = 0x00FFFF3FU;
        private const uint PrerMask = 0x007F7FFFU;
        private const uint CalrMask = 0x0000F1FFU;
        private const uint CalrLpcal = 1U << 12;
        private const uint SmoothCalibrationMask = CalrMask & ~CalrLpcal;
        private const uint ShiftMask = 0x80007FFFU;
        private const uint AlarmSsrMask = 0x8F007FFFU;
        private const uint AlarmSsrCompareMask = 0x0F000000U;
        private const uint AlarmSsrClear = 0x80000000U;

        private const uint IcsrWutwf = 1U << 2;
        private const uint IcsrShpf = 1U << 3;
        private const uint IcsrInits = 1U << 4;
        private const uint IcsrRsf = 1U << 5;
        private const uint IcsrInitf = 1U << 6;
        private const uint IcsrInit = 1U << 7;
        private const uint IcsrBinMask = 3U << 8;
        private const uint IcsrBcduMask = 7U << 10;
        private const uint IcsrRecalpf = 1U << 16;

        private const uint CrWakeupClockMask = 7U;
        private const uint CrTimestampEdge = 1U << 3;
        private const uint CrReferenceClockEnable = 1U << 4;
        private const uint CrBypassShadow = 1U << 5;
        private const uint CrFormat12Hour = 1U << 6;
        private const uint CrSsruInterruptEnable = 1U << 7;
        private const uint CrAlarmAEnable = 1U << 8;
        private const uint CrAlarmBEnable = 1U << 9;
        private const uint CrWakeupEnable = 1U << 10;
        private const uint CrTimestampEnable = 1U << 11;
        private const uint CrAlarmAInterruptEnable = 1U << 12;
        private const uint CrAlarmBInterruptEnable = 1U << 13;
        private const uint CrWakeupInterruptEnable = 1U << 14;
        private const uint CrTimestampInterruptEnable = 1U << 15;
        private const uint CrAddHour = 1U << 16;
        private const uint CrSubtractHour = 1U << 17;
        private const uint CrInternalTimestampEnable = 1U << 24;
        private const uint CrTamperTimestampEnable = 1U << 25;
        private const uint CrAlarmAAutoClear = 1U << 27;
        private const uint CrAlarmBAutoClear = 1U << 28;
        private const uint CrWritableMask = 0xFFFFFFFFU;

        private const uint RtcStatusAlarmA = 1U << 0;
        private const uint RtcStatusAlarmB = 1U << 1;
        private const uint RtcStatusWakeup = 1U << 2;
        private const uint RtcStatusTimestamp = 1U << 3;
        private const uint RtcStatusTimestampOverflow = 1U << 4;
        private const uint RtcStatusInternalTimestamp = 1U << 5;
        private const uint RtcStatusSsru = 1U << 6;
        private const uint RtcStatusMask = 0x7FU;

        private const uint RtcProtectionAlarmA = 1U << 0;
        private const uint RtcProtectionAlarmB = 1U << 1;
        private const uint RtcProtectionWakeup = 1U << 2;
        private const uint RtcProtectionTimestamp = 1U << 3;
        private const uint RtcProtectionCalibration = 1U << 13;
        private const uint RtcProtectionInit = 1U << 14;
        private const uint RtcProtectionGlobal = 1U << 15;
        private const uint RtcProtectionMask = 0x0000E00FU;

        private const uint InternalTamperMask = 0x1DF7U;
        private const uint TamperStatusMask = 0x1DF700FFU;
        private const uint Itamp6Flag = 1U << 21;
        private const uint Cr2Block = 1U << 22;
        private const uint Cr2Erase = 1U << 23;
        private const uint Cr2StoredMask = 0xFF4700FFU;
        private const uint Atcr1Mask = 0xC70FFFFFU;
        private const uint AtorSeedf = 1U << 14;
        private const uint AtorInits = 1U << 15;
        private const uint SeccfgrBhklock = 1U << 30;
        private const uint SeccfgrTampsec = 1U << 31;
        private const uint TampSeccfgrMask = 0xC0FF80FFU;
        private const uint TampPrivMask = 0xE0008000U;
    }

    public sealed class STM32U5_RTC : IDoubleWordPeripheral,
        IKnownSize, IGPIOReceiver
    {
        public STM32U5_RTC(STM32U5_BackupDomain domain,
            bool secureAlias = true, bool privilegedAccess = true)
        {
            this.domain = domain ?? throw new ArgumentNullException(nameof(domain));
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
        }

        public uint ReadDoubleWord(long offset)
        {
            return domain.ReadRtc(offset, secureAlias, privilegedAccess);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            domain.WriteRtc(offset, value, secureAlias, privilegedAccess);
        }

        // The physical backup domain receives reset separately; resetting an
        // address view must not duplicate a backup-domain reset.
        public void Reset() { }

        public void OnGPIO(int number, bool value)
        {
            domain.OnRtcSignal(number, value);
        }

        // Control/diagnostic forwarding keeps the physical state observable
        // even when the domain object is instantiated at @none in a REPL.
        public void SetDbpWriteEnabled(bool enabled) { domain.SetDbpWriteEnabled(enabled); }
        public void SetBackupDomainReset(bool asserted) { domain.SetBackupDomainReset(asserted); }
        public void SystemReset() { domain.SystemReset(); }
        public void SetClockEnabled(bool enabled) { domain.SetClockEnabled(enabled); }
        public void SetApbClockEnabled(bool enabled) { domain.SetApbClockEnabled(enabled); }
        public void SetClockSource(int source, ulong frequency) { domain.SetClockSource(source, frequency); }
        public void SetApbClockFrequency(ulong frequency) { domain.SetApbClockFrequency(frequency); }
        public void SetStopMode(bool enabled) { domain.SetStopMode(enabled); }
        public void SetStandbyMode(bool enabled) { domain.SetStandbyMode(enabled); }
        public void SetShutdownMode(bool enabled) { domain.SetShutdownMode(enabled); }
        public void SetDebugHalted(bool enabled) { domain.SetDebugHalted(enabled); }
        public void SetDebugConnected(bool enabled) { domain.SetDebugConnected(enabled); }
        public void SetVbatMode(bool enabled) { domain.SetVbatMode(enabled); }
        public ulong GetKernelEdgeCount() { return domain.GetKernelEdgeCount(); }
        public ulong GetCalendarSecondCount() { return domain.GetCalendarSecondCount(); }
        public uint GetCurrentSubseconds() { return domain.GetCurrentSubseconds(); }
        public uint GetCurrentTime() { return domain.GetCurrentTime(); }
        public uint GetCurrentDate() { return domain.GetCurrentDate(); }
        public uint GetWakeupCounter() { return domain.GetWakeupCounter(); }
        public bool GetClockRunning() { return domain.GetClockRunning(); }
        public bool GetCalendarRunning() { return domain.GetCalendarRunning(); }
        public bool GetDbpWriteEnabled() { return domain.GetDbpWriteEnabled(); }
        public bool GetBackupDomainResetAsserted() { return domain.GetBackupDomainResetAsserted(); }
        public int GetClockSource() { return domain.GetClockSource(); }
        public ulong GetKernelClockFrequency() { return domain.GetKernelClockFrequency(); }
        public ulong GetApbClockFrequency() { return domain.GetApbClockFrequency(); }
        public bool GetRtcEnableLevel() { return domain.GetRtcEnableLevel(); }
        public bool GetRtcApbClockEnableLevel() { return domain.GetRtcApbClockEnableLevel(); }
        public ulong GetTypedClockUpdateCount() { return domain.GetTypedClockUpdateCount(); }
        public ulong GetTypedClockContractViolationCount() { return domain.GetTypedClockContractViolationCount(); }
        public bool GetStopMode() { return domain.GetStopMode(); }
        public bool GetStandbyMode() { return domain.GetStandbyMode(); }
        public bool GetShutdownMode() { return domain.GetShutdownMode(); }
        public ulong GetBackupEraseCount() { return domain.GetBackupEraseCount(); }
        public ulong GetConfirmedTamperCount() { return domain.GetConfirmedTamperCount(); }
        public ulong GetPotentialTamperCount() { return domain.GetPotentialTamperCount(); }
        public ulong GetMaskedTamperTriggerCount() { return domain.GetMaskedTamperTriggerCount(); }
        public ulong GetBlockedBackupAccessCount() { return domain.GetBlockedBackupAccessCount(); }
        public ulong GetCalendarOverflowCount() { return domain.GetCalendarOverflowCount(); }
        public ulong GetDeniedRtcReadCount() { return domain.GetDeniedRtcReadCount(); }
        public ulong GetDeniedRtcWriteCount() { return domain.GetDeniedRtcWriteCount(); }
        public ulong GetDeniedTampReadCount() { return domain.GetDeniedTampReadCount(); }
        public ulong GetDeniedTampWriteCount() { return domain.GetDeniedTampWriteCount(); }
        public ulong GetDbpWriteViolationCount() { return domain.GetDbpWriteViolationCount(); }
        public ulong GetRtcWriteSequenceViolationCount() { return domain.GetRtcWriteSequenceViolationCount(); }
        public ulong GetTampProgrammingViolationCount() { return domain.GetTampProgrammingViolationCount(); }
        public ulong GetClockSourceSwitchWithoutBackupResetCount() { return domain.GetClockSourceSwitchWithoutBackupResetCount(); }
        public ulong GetSmoothCalibrationApproximationCount() { return domain.GetSmoothCalibrationApproximationCount(); }
        public ulong GetShiftBoundaryApproximationCount() { return domain.GetShiftBoundaryApproximationCount(); }
        public ulong GetReferenceClockUnsupportedEventCount() { return domain.GetReferenceClockUnsupportedEventCount(); }
        public ulong GetActiveTamperPrngApproximationCount() { return domain.GetActiveTamperPrngApproximationCount(); }
        public ulong GetActiveTamperUnknownRevisionCount() { return domain.GetActiveTamperUnknownRevisionCount(); }
        public ulong GetInitializationSynchronizationBoundCount() { return domain.GetInitializationSynchronizationBoundCount(); }
        public bool GetActiveSeedRunning() { return domain.GetActiveSeedRunning(); }
        public int GetActiveSeedWordCount() { return domain.GetActiveSeedWordCount(); }
        public uint GetActiveTamperEnableMask() { return domain.GetActiveTamperEnableMask(); }
        public ulong GetEs0499DebugAlarmRepeatCount() { return domain.GetEs0499DebugAlarmRepeatCount(); }
        public ulong GetEs0499BinarySsclrSuppressionCount() { return domain.GetEs0499BinarySsclrSuppressionCount(); }
        public ulong GetEs0499ShadowReadRiskCount() { return domain.GetEs0499ShadowReadRiskCount(); }
        public ulong GetEs0499ParasiticItamp6Count() { return domain.GetEs0499ParasiticItamp6Count(); }
        public ulong GetUnsupportedRtcAccessCount() { return domain.GetUnsupportedRtcAccessCount(); }
        public ulong GetUnsupportedTampAccessCount() { return domain.GetUnsupportedTampAccessCount(); }
        public ulong GetUnsupportedSignalCount() { return domain.GetUnsupportedSignalCount(); }
        public ulong GetBehavioralGapEventCount() { return domain.GetBehavioralGapEventCount(); }
        public string TimingBoundary => domain.TimingBoundary;

        public GPIO IRQ => secureAlias
            ? domain.SecureRtcIRQ : domain.NonSecureRtcIRQ;
        public GPIO Wakeup => domain.Wakeup;
        public GPIO AlarmAEvent => domain.AlarmAEvent;
        public GPIO AlarmBEvent => domain.AlarmBEvent;
        public GPIO WakeupTimerEvent => domain.WakeupTimerEvent;
        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public ulong ExpectedBase => secureAlias ? 0x56007800UL : 0x46007800UL;
        public int GlobalIrqNumber => secureAlias ? 3 : 2;
        public long Size => 0x400;

        private readonly STM32U5_BackupDomain domain;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
    }

    public sealed class STM32U5_TAMP : IDoubleWordPeripheral,
        IKnownSize, IGPIOReceiver
    {
        public STM32U5_TAMP(STM32U5_BackupDomain domain,
            bool secureAlias = true, bool privilegedAccess = true)
        {
            this.domain = domain ?? throw new ArgumentNullException(nameof(domain));
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
        }

        public uint ReadDoubleWord(long offset)
        {
            return domain.ReadTamp(offset, secureAlias, privilegedAccess);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            domain.WriteTamp(offset, value, secureAlias, privilegedAccess);
        }

        public void Reset() { }

        public void OnGPIO(int number, bool value)
        {
            domain.OnTampSignal(number, value);
        }

        public GPIO IRQ => secureAlias
            ? domain.SecureTamperIRQ : domain.NonSecureTamperIRQ;
        public GPIO Wakeup => domain.Wakeup;
        public GPIO TamperEvent => domain.TamperEvent;
        public GPIO EraseSecrets => domain.EraseSecrets;
        public GPIO TamperOutput1 => domain.TamperOutput1;
        public GPIO TamperOutput2 => domain.TamperOutput2;
        public GPIO TamperOutput3 => domain.TamperOutput3;
        public GPIO TamperOutput4 => domain.TamperOutput4;
        public GPIO TamperOutput5 => domain.TamperOutput5;
        public GPIO TamperOutput6 => domain.TamperOutput6;
        public GPIO TamperOutput7 => domain.TamperOutput7;
        public GPIO TamperOutput8 => domain.TamperOutput8;
        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public ulong ExpectedBase => secureAlias ? 0x56007C00UL : 0x46007C00UL;
        public int GlobalIrqNumber => 4;
        public long Size => 0x400;

        private readonly STM32U5_BackupDomain domain;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
    }
}
