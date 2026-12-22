// STM32U575 IWDG and WWDG behavioral models.
//
// Sources:
//   * RM0456 Rev 7, chapters 61 and 62
//   * STM32U575 CMSIS-SVD and stm32u575xx.h
//
// Both wrappers support the secure and non-secure address views by sharing a
// single physical state object. Time advances exclusively through Renode's
// virtual clock; register reads never consume watchdog cycles.

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_IWDG : IDoubleWordPeripheral,
        IWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public STM32U5_IWDG(IMachine machine,
            ulong lsiFrequency = 32000,
            bool lsiFrequencyIsMeasured = false,
            IDoubleWordPeripheral rcc = null,
            bool kernelClockAvailable = true,
            bool hardwareStart = false,
            bool secureAlias = true,
            STM32U5_IWDG sharedWatchdog = null)
        {
            if(lsiFrequency == 0)
            {
                throw new ArgumentException("IWDG LSI frequency must be non-zero");
            }
            this.secureAlias = secureAlias;
            if(sharedWatchdog != null)
            {
                state = sharedWatchdog.state;
            }
            else
            {
                state = new IndependentState(machine, this, lsiFrequency,
                    lsiFrequencyIsMeasured, rcc, kernelClockAvailable,
                    hardwareStart);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            return state.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            state.Write(offset, value, UInt32.MaxValue);
        }

        public ushort ReadWord(long offset)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 1) != 0)
            {
                state.RecordUnsupportedAccess();
                return 0;
            }
            var aligned = offset & ~3L;
            var shift = (int)((offset & 2) * 8);
            return (ushort)(state.Read(aligned) >> shift);
        }

        public void WriteWord(long offset, ushort value)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 1) != 0)
            {
                state.RecordUnsupportedAccess();
                return;
            }
            var aligned = offset & ~3L;
            var shift = (int)((offset & 2) * 8);
            state.Write(aligned, (uint)value << shift, 0xFFFFU << shift);
        }

        public void Reset()
        {
            state.Reset();
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ResetInput:
                state.SetReset(value);
                break;
            case ApbClockAvailableInput:
                state.SetApbClockAvailable(value);
                break;
            case BackupDomainResetInput:
                state.SetBackupDomainReset(value);
                break;
            case KernelClockAvailableInput:
                state.SetKernelClockAvailable(value);
                break;
            default:
                state.RecordUnsupportedAccess();
                break;
            }
        }

        public GPIO IRQ => state.IRQ;
        public GPIO Wakeup => state.Wakeup;
        public GPIO EffectiveStopWakeup => state.EffectiveStopWakeup;
        public GPIO LsiForceOn => state.LsiForceOn;
        public GPIO ResetCause => state.ResetCause;
        public GPIO ResetRequest => state.ResetRequest;
        public bool SecureAlias => secureAlias;
        public bool Running => state.Running;
        public bool WriteAccessEnabled => state.WriteAccessEnabled;
        public bool HardwareStart => state.HardwareStart;
        public ulong LsiFrequency => state.LsiFrequency;
        public bool LsiFrequencyIsMeasured => state.LsiFrequencyIsMeasured;
        public uint CurrentCounter => state.CurrentCounter;
        public uint ActivePrescalerDivider => state.ActivePrescalerDivider;
        public ulong ResetEventCount => state.ResetEventCount;
        public ulong TimeoutResetCount => state.TimeoutResetCount;
        public ulong WindowResetCount => state.WindowResetCount;
        public ulong WriteProtectionViolationCount =>
            state.WriteProtectionViolationCount;
        public ulong BusyUpdateViolationCount => state.BusyUpdateViolationCount;
        public ulong IgnoredRefreshCount => state.IgnoredRefreshCount;
        public ulong LsiPvtApproximationCount =>
            state.LsiPvtApproximationCount;
        public ulong SynchronizationBoundChoiceCount =>
            state.SynchronizationBoundChoiceCount;
        public ulong Es0499StopWakeupSuppressionCount =>
            state.Es0499StopWakeupSuppressionCount;
        public ulong Es0499BackupResetClockStopCount =>
            state.Es0499BackupResetClockStopCount;
        public ulong Es0499BackupResetResynchronizationCount =>
            state.Es0499BackupResetResynchronizationCount;
        public bool LsiForcedOn => state.LsiForcedOn;
        public bool KernelClockAvailable => state.KernelClockAvailable;
        public ulong LsiForceRequestCount => state.LsiForceRequestCount;
        public uint RccResetCauseMask => RccIwdgResetFlag;
        public uint LastResetCause => state.LastResetCause;
        public bool PendingRccResetCause => state.PendingRccResetCause;
        public ulong UnsupportedRegisterAccessCount =>
            state.UnsupportedRegisterAccessCount;
        public string TimingBoundary =>
            "LSI frequency varies with silicon, voltage and temperature unless "
            + "a measured frequency is supplied; RM0456 CDC delays are ranges, "
            + "so this deterministic model selects their documented maxima; "
            + "ES0499 2.18.1 suppresses effective Stop wakeup and 2.18.2 "
            + "stops the LSI while RCC_BDCR.BDRST is asserted";
        public long Size => RegisterWindowSize;

        private sealed class IndependentState
        {
            public IndependentState(IMachine machine, IPeripheral owner,
                ulong lsiFrequency, bool lsiFrequencyIsMeasured,
                IDoubleWordPeripheral rcc, bool kernelClockAvailable,
                bool hardwareStart)
            {
                this.lsiFrequency = lsiFrequency;
                this.lsiFrequencyIsMeasured = lsiFrequencyIsMeasured;
                this.rcc = rcc;
                initialKernelClockAvailable = kernelClockAvailable;
                this.kernelClockAvailable = kernelClockAvailable;
                this.hardwareStart = hardwareStart;
                IRQ = new GPIO();
                Wakeup = new GPIO();
                EffectiveStopWakeup = new GPIO();
                LsiForceOn = new GPIO();
                ResetCause = new GPIO();
                ResetRequest = new GPIO();
                updateTimers = new LimitTimer[4];
                for(var index = 0; index < updateTimers.Length; index++)
                {
                    var captured = index;
                    updateTimers[index] = CreateTimer(machine, owner,
                        $"iwdgUpdate{index}", OnUpdateCompleted,
                        captured);
                }
                counterTimer = CreateTimer(machine, owner, "iwdgCounter",
                    OnCounterTick);
                refreshTimer = CreateTimer(machine, owner, "iwdgRefresh",
                    OnRefreshCompleted);
                automaticRefreshTimer = CreateTimer(machine, owner,
                    "iwdgAutomaticRefresh", OnAutomaticRefreshCompleted);
                violationTimer = CreateTimer(machine, owner,
                    "iwdgWindowViolation", OnWindowViolation);
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    resetAsserted = false;
                    ResetRegistersLocked(startHardware: hardwareStart);
                }
            }

            public void SetReset(bool asserted)
            {
                lock(locker)
                {
                    if(asserted && !resetAsserted)
                    {
                        resetAsserted = true;
                        ResetRegistersLocked(startHardware: false);
                        resetAsserted = true;
                    }
                    else if(!asserted && resetAsserted)
                    {
                        resetAsserted = false;
                        if(hardwareStart)
                        {
                            StartLocked();
                        }
                    }
                }
            }

            public void SetApbClockAvailable(bool available)
            {
                lock(locker)
                {
                    apbClockAvailable = available;
                    UpdateInterruptsLocked();
                }
            }

            public void SetBackupDomainReset(bool asserted)
            {
                lock(locker)
                {
                    backupDomainResetGpio = asserted;
                    SetBackupDomainResetLocked(backupDomainResetGpio
                        || backupDomainResetRcc);
                }
            }

            public void SetKernelClockAvailable(bool available)
            {
                lock(locker)
                {
                    var wasBlocked = KernelClockBlockedLocked();
                    kernelClockAvailable = available;
                    var isBlocked = KernelClockBlockedLocked();
                    if(!wasBlocked && isBlocked)
                    {
                        PauseTimersLocked();
                    }
                    else if(wasBlocked && !isBlocked)
                    {
                        ResumePausedTimersLocked();
                    }
                }
            }

            public uint Read(long offset)
            {
                lock(locker)
                {
                    ObserveRccBackupResetLocked();
                    if(offset < 0 || offset >= RegisterWindowSize
                        || (offset & 3) != 0)
                    {
                        unsupportedRegisterAccessCount++;
                        return 0;
                    }
                    switch(offset)
                    {
                    case KeyOffset: return 0;
                    case PrescalerOffset: return prescaler;
                    case ReloadOffset: return reload;
                    case StatusOffset: return status;
                    case WindowOffset: return window;
                    case EarlyWakeupOffset:
                        return earlyWakeup & (EarlyWakeupTimeMask
                            | EarlyWakeupEnable);
                    default:
                        unsupportedRegisterAccessCount++;
                        return 0;
                    }
                }
            }

            public void Write(long offset, uint value, uint writeMask)
            {
                lock(locker)
                {
                    ObserveRccBackupResetLocked();
                    if(resetAsserted)
                    {
                        return;
                    }
                    if(offset < 0 || offset >= RegisterWindowSize
                        || (offset & 3) != 0)
                    {
                        unsupportedRegisterAccessCount++;
                        return;
                    }
                    switch(offset)
                    {
                    case KeyOffset:
                        if((writeMask & 0xFFFFU) != 0)
                        {
                            WriteKeyLocked(value & writeMask & 0xFFFFU);
                        }
                        break;
                    case PrescalerOffset:
                        WriteProtectedRegisterLocked(UpdateKind.Prescaler,
                            value, writeMask, PrescalerMask);
                        break;
                    case ReloadOffset:
                        WriteProtectedRegisterLocked(UpdateKind.Reload,
                            value, writeMask, TwelveBitMask);
                        break;
                    case StatusOffset:
                        // Read-only.
                        break;
                    case WindowOffset:
                        WriteProtectedRegisterLocked(UpdateKind.Window,
                            value, writeMask, TwelveBitMask);
                        break;
                    case EarlyWakeupOffset:
                        WriteEarlyWakeupLocked(value, writeMask);
                        break;
                    default:
                        unsupportedRegisterAccessCount++;
                        break;
                    }
                }
            }

            public void RecordUnsupportedAccess()
            {
                lock(locker)
                {
                    unsupportedRegisterAccessCount++;
                }
            }

            public GPIO IRQ { get; }
            public GPIO Wakeup { get; }
            public GPIO EffectiveStopWakeup { get; }
            public GPIO LsiForceOn { get; }
            public GPIO ResetCause { get; }
            public GPIO ResetRequest { get; }
            public bool Running { get { lock(locker) return running; } }
            public bool WriteAccessEnabled
            {
                get { lock(locker) return writeAccessEnabled; }
            }
            public bool HardwareStart => hardwareStart;
            public ulong LsiFrequency => lsiFrequency;
            public bool LsiFrequencyIsMeasured => lsiFrequencyIsMeasured;
            public uint CurrentCounter
            {
                get { lock(locker) return counter; }
            }
            public uint ActivePrescalerDivider
            {
                get { lock(locker) return PrescalerDivider(prescaler); }
            }
            public ulong ResetEventCount
            {
                get { lock(locker) return resetEventCount; }
            }
            public ulong TimeoutResetCount
            {
                get { lock(locker) return timeoutResetCount; }
            }
            public ulong WindowResetCount
            {
                get { lock(locker) return windowResetCount; }
            }
            public ulong WriteProtectionViolationCount
            {
                get { lock(locker) return writeProtectionViolationCount; }
            }
            public ulong BusyUpdateViolationCount
            {
                get { lock(locker) return busyUpdateViolationCount; }
            }
            public ulong IgnoredRefreshCount
            {
                get { lock(locker) return ignoredRefreshCount; }
            }
            public ulong LsiPvtApproximationCount
            {
                get { lock(locker) return lsiPvtApproximationCount; }
            }
            public ulong SynchronizationBoundChoiceCount
            {
                get { lock(locker) return synchronizationBoundChoiceCount; }
            }
            public ulong Es0499StopWakeupSuppressionCount
            {
                get { lock(locker) return es0499StopWakeupSuppressionCount; }
            }
            public ulong Es0499BackupResetClockStopCount
            {
                get { lock(locker) return es0499BackupResetClockStopCount; }
            }
            public ulong Es0499BackupResetResynchronizationCount
            {
                get
                {
                    lock(locker)
                    {
                        return es0499BackupResetResynchronizationCount;
                    }
                }
            }
            public bool LsiForcedOn
            {
                get { lock(locker) return LsiForceOn.IsSet; }
            }
            public bool KernelClockAvailable
            {
                get { lock(locker) return kernelClockAvailable; }
            }
            public ulong LsiForceRequestCount
            {
                get { lock(locker) return lsiForceRequestCount; }
            }
            public uint LastResetCause
            {
                get { lock(locker) return (uint)lastResetCause; }
            }
            public bool PendingRccResetCause
            {
                get { lock(locker) return ResetCause.IsSet; }
            }
            public ulong UnsupportedRegisterAccessCount
            {
                get { lock(locker) return unsupportedRegisterAccessCount; }
            }

            private static LimitTimer CreateTimer(IMachine machine,
                IPeripheral owner, string name, Action callback,
                int ignored = 0)
            {
                var timer = new LimitTimer(machine.ClockSource,
                    frequency: 1, owner: owner, localName: name,
                    limit: UInt64.MaxValue, direction: Direction.Ascending,
                    enabled: false, workMode: WorkMode.OneShot,
                    eventEnabled: true, autoUpdate: false);
                timer.LimitReached += callback;
                return timer;
            }

            private LimitTimer CreateTimer(IMachine machine,
                IPeripheral owner, string name, Action<int> callback,
                int argument)
            {
                return CreateTimer(machine, owner, name,
                    () => callback(argument));
            }

            private void ResetRegistersLocked(bool startHardware)
            {
                StopAllTimersLocked();
                SetLsiForceLocked(false);
                writeAccessEnabled = false;
                running = false;
                apbClockAvailable = true;
                kernelClockAvailable = initialKernelClockAvailable;
                backupDomainResetAsserted = false;
                backupDomainResetGpio = false;
                backupDomainResetRcc = false;
                Array.Clear(pausedUpdateTimers, 0, pausedUpdateTimers.Length);
                pausedCounterTimer = false;
                pausedRefreshTimer = false;
                pausedAutomaticRefreshTimer = false;
                pausedViolationTimer = false;
                backupResetInterruptedTiming = false;
                prescaler = 0;
                reload = TwelveBitMask;
                window = TwelveBitMask;
                earlyWakeup = 0;
                status = 0;
                counter = TwelveBitMask;
                Array.Clear(pendingValues, 0, pendingValues.Length);
                resetEventCount = 0;
                timeoutResetCount = 0;
                windowResetCount = 0;
                writeProtectionViolationCount = 0;
                busyUpdateViolationCount = 0;
                ignoredRefreshCount = 0;
                lsiPvtApproximationCount = 0;
                lsiPvtApproximationRecorded = false;
                synchronizationBoundChoiceCount = 0;
                es0499StopWakeupSuppressionCount = 0;
                es0499BackupResetClockStopCount = 0;
                es0499BackupResetResynchronizationCount = 0;
                lsiForceRequestCount = 0;
                lastResetCause = ResetReason.None;
                unsupportedRegisterAccessCount = 0;
                IRQ.Unset();
                Wakeup.Unset();
                EffectiveStopWakeup.Unset();
                ResetCause.Unset();
                ResetRequest.Unset();
                if(startHardware && !resetAsserted)
                {
                    StartLocked();
                }
            }

            private void StopAllTimersLocked()
            {
                foreach(var timer in updateTimers)
                {
                    StopTimer(timer);
                }
                StopTimer(counterTimer);
                StopTimer(refreshTimer);
                StopTimer(automaticRefreshTimer);
                StopTimer(violationTimer);
            }

            private static void StopTimer(LimitTimer timer)
            {
                timer.Enabled = false;
                timer.ClearInterrupt();
            }

            private void ScheduleTimerLocked(LimitTimer timer, ulong cycles)
            {
                timer.Enabled = false;
                timer.ClearInterrupt();
                if(KernelClockBlockedLocked())
                {
                    MarkPausedTimerLocked(timer);
                    return;
                }
                timer.Frequency = lsiFrequency;
                timer.Limit = Math.Max(1UL, cycles);
                timer.ResetValue();
                timer.Enabled = true;
            }

            private void WriteKeyLocked(uint key)
            {
                if(key == UnlockKey)
                {
                    writeAccessEnabled = true;
                    return;
                }
                writeAccessEnabled = false;
                if(key == StartKey)
                {
                    StartLocked();
                }
                else if(key == ReloadKey)
                {
                    IssueRefreshLocked();
                }
            }

            private void StartLocked()
            {
                if(running || ResetRequest.IsSet)
                {
                    return;
                }
                running = true;
                counter = TwelveBitMask;
                if(!backupDomainResetAsserted)
                {
                    SetLsiForceLocked(true);
                }
                RecordLsiBoundaryLocked();
                ScheduleCounterTickLocked();
            }

            private void WriteProtectedRegisterLocked(UpdateKind kind,
                uint value, uint writeMask, uint fieldMask)
            {
                if(!writeAccessEnabled)
                {
                    writeProtectionViolationCount++;
                    return;
                }
                var index = (int)kind;
                var statusBit = 1U << index;
                if((status & statusBit) != 0)
                {
                    busyUpdateViolationCount++;
                    return;
                }
                var oldValue = ValueForKindLocked(kind);
                var effectiveMask = writeMask & fieldMask;
                if(effectiveMask == 0)
                {
                    return;
                }
                pendingValues[index] = (oldValue & ~effectiveMask)
                    | (value & effectiveMask);
                status |= statusBit;
                // RM0456 gives a range. Selecting the documented maximum is
                // deterministic but cannot reveal the target's CDC phase.
                synchronizationBoundChoiceCount++;
                RecordLsiBoundaryLocked();
                ScheduleTimerLocked(updateTimers[index], UpdateDelayCycles);
            }

            private void WriteEarlyWakeupLocked(uint value, uint writeMask)
            {
                var effective = value & writeMask;
                var acknowledge = (effective & EarlyWakeupClear) != 0;
                if(acknowledge)
                {
                    status &= ~EarlyWakeupFlag;
                    UpdateInterruptsLocked();
                }

                var configMask = writeMask
                    & (EarlyWakeupTimeMask | EarlyWakeupEnable);
                if(configMask != 0)
                {
                    if(!writeAccessEnabled)
                    {
                        // EWIC remains an operational acknowledgement even
                        // after KR has locked the configuration fields.
                        if((effective & ~EarlyWakeupClear) != 0)
                        {
                            writeProtectionViolationCount++;
                        }
                    }
                    else
                    {
                        WriteProtectedRegisterLocked(UpdateKind.EarlyWakeup,
                            value, writeMask,
                            EarlyWakeupTimeMask | EarlyWakeupEnable);
                    }
                }

                // RM0456 61.6: writing EWCR also refreshes IWDCNT. EWIC is
                // used by the HAL after configuration is locked, so the
                // acknowledgement path is intentionally accepted above.
                if(acknowledge || (writeAccessEnabled && configMask != 0))
                {
                    IssueRefreshLocked();
                }
            }

            private uint ValueForKindLocked(UpdateKind kind)
            {
                switch(kind)
                {
                case UpdateKind.Prescaler: return prescaler;
                case UpdateKind.Reload: return reload;
                case UpdateKind.Window: return window;
                default: return earlyWakeup;
                }
            }

            private void OnUpdateCompleted(int index)
            {
                lock(locker)
                {
                    var timer = updateTimers[index];
                    StopTimer(timer);
                    var kind = (UpdateKind)index;
                    var value = pendingValues[index];
                    switch(kind)
                    {
                    case UpdateKind.Prescaler:
                        prescaler = value & PrescalerMask;
                        break;
                    case UpdateKind.Reload:
                        reload = value & TwelveBitMask;
                        break;
                    case UpdateKind.Window:
                        window = value & TwelveBitMask;
                        ScheduleAutomaticRefreshLocked();
                        break;
                    case UpdateKind.EarlyWakeup:
                        earlyWakeup = value
                            & (EarlyWakeupTimeMask | EarlyWakeupEnable);
                        EvaluateEarlyWakeupLocked();
                        break;
                    }
                    status &= ~(1U << index);
                }
            }

            private void ScheduleCounterTickLocked()
            {
                if(!running || resetAsserted || KernelClockBlockedLocked()
                    || ResetRequest.IsSet)
                {
                    StopTimer(counterTimer);
                    return;
                }
                ScheduleTimerLocked(counterTimer,
                    PrescalerDivider(prescaler));
            }

            private void OnCounterTick()
            {
                lock(locker)
                {
                    StopTimer(counterTimer);
                    if(!running || resetAsserted || ResetRequest.IsSet)
                    {
                        return;
                    }
                    if(counter != 0)
                    {
                        counter--;
                    }
                    if(counter == 0)
                    {
                        AssertResetLocked(windowViolation: false);
                        return;
                    }
                    EvaluateEarlyWakeupLocked();
                    ScheduleCounterTickLocked();
                }
            }

            private void IssueRefreshLocked()
            {
                if(refreshTimer.Enabled || automaticRefreshTimer.Enabled
                    || violationTimer.Enabled)
                {
                    ignoredRefreshCount++;
                    return;
                }
                var divider = PrescalerDivider(prescaler);
                if(running && window != TwelveBitMask
                    && counter > window + 1)
                {
                    synchronizationBoundChoiceCount++;
                    RecordLsiBoundaryLocked();
                    ScheduleTimerLocked(violationTimer, divider);
                    return;
                }
                if(running && counter <= 1)
                {
                    ignoredRefreshCount++;
                    return;
                }
                synchronizationBoundChoiceCount++;
                RecordLsiBoundaryLocked();
                // Deterministic documented maximum: 2 Tk + 1 Tp.
                ScheduleTimerLocked(refreshTimer, 2UL + divider);
            }

            private void OnRefreshCompleted()
            {
                lock(locker)
                {
                    StopTimer(refreshTimer);
                    ApplyReloadLocked();
                }
            }

            private void ScheduleAutomaticRefreshLocked()
            {
                synchronizationBoundChoiceCount++;
                RecordLsiBoundaryLocked();
                ScheduleTimerLocked(automaticRefreshTimer,
                    PrescalerDivider(prescaler));
            }

            private void OnAutomaticRefreshCompleted()
            {
                lock(locker)
                {
                    StopTimer(automaticRefreshTimer);
                    ApplyReloadLocked();
                }
            }

            private void ApplyReloadLocked()
            {
                counter = reload;
                EvaluateEarlyWakeupLocked();
                if(running)
                {
                    ScheduleCounterTickLocked();
                }
            }

            private void OnWindowViolation()
            {
                lock(locker)
                {
                    StopTimer(violationTimer);
                    AssertResetLocked(windowViolation: true);
                }
            }

            private void AssertResetLocked(bool windowViolation)
            {
                if(ResetRequest.IsSet)
                {
                    return;
                }
                running = false;
                StopTimer(counterTimer);
                StopTimer(refreshTimer);
                StopTimer(automaticRefreshTimer);
                StopTimer(violationTimer);
                resetEventCount++;
                if(windowViolation)
                {
                    windowResetCount++;
                    lastResetCause = ResetReason.Window;
                }
                else
                {
                    timeoutResetCount++;
                    lastResetCause = ResetReason.Timeout;
                }
                ResetCause.Set();
                var sink = rcc as ISTM32U5WatchdogRccSink;
                sink?.LatchWatchdogResetCause(RccIwdgResetFlag);
                ResetRequest.Set();
            }

            private void UpdateInterruptsLocked()
            {
                var pending = (status & EarlyWakeupFlag) != 0
                    && (earlyWakeup & EarlyWakeupEnable) != 0;
                if(pending && !Wakeup.IsSet)
                {
                    // ES0499 2.18.1: the IWDG EWI is visible internally but
                    // does not wake STM32U575 from Stop 0/1/2 (nor Stop 3).
                    es0499StopWakeupSuppressionCount++;
                }
                Wakeup.Set(pending);
                EffectiveStopWakeup.Unset();
                IRQ.Set(pending && apbClockAvailable);
            }

            private void EvaluateEarlyWakeupLocked()
            {
                var comparator = earlyWakeup & EarlyWakeupTimeMask;
                if((earlyWakeup & EarlyWakeupEnable) != 0
                    && comparator > 1
                    && counter <= comparator - 1)
                {
                    status |= EarlyWakeupFlag;
                }
                UpdateInterruptsLocked();
            }

            private void ObserveRccBackupResetLocked()
            {
                if(rcc == null)
                {
                    return;
                }
                backupDomainResetRcc = (rcc.ReadDoubleWord(RccBdcrOffset)
                    & RccBackupDomainReset) != 0;
                SetBackupDomainResetLocked(backupDomainResetGpio
                    || backupDomainResetRcc);
            }

            private void SetBackupDomainResetLocked(bool asserted)
            {
                if(asserted == backupDomainResetAsserted)
                {
                    return;
                }
                var wasBlocked = KernelClockBlockedLocked();
                if(asserted)
                {
                    backupDomainResetAsserted = true;
                    if(!wasBlocked)
                    {
                        PauseTimersLocked();
                    }
                    backupResetInterruptedTiming = AnyPausedTimerLocked();
                    SetLsiForceLocked(false);
                    es0499BackupResetClockStopCount++;
                    return;
                }

                backupDomainResetAsserted = false;
                if(running && !ResetRequest.IsSet)
                {
                    SetLsiForceLocked(true);
                }
                if(!KernelClockBlockedLocked())
                {
                    ResumePausedTimersLocked();
                }
            }

            private void PauseTimersLocked()
            {
                for(var index = 0; index < updateTimers.Length; index++)
                {
                    pausedUpdateTimers[index] |= updateTimers[index].Enabled;
                }
                pausedCounterTimer |= counterTimer.Enabled;
                pausedRefreshTimer |= refreshTimer.Enabled;
                pausedAutomaticRefreshTimer |= automaticRefreshTimer.Enabled;
                pausedViolationTimer |= violationTimer.Enabled;
                StopAllTimersLocked();
            }

            private void ResumePausedTimersLocked()
            {
                var anyTimerWasPaused = false;
                for(var index = 0; index < updateTimers.Length; index++)
                {
                    if(!pausedUpdateTimers[index])
                    {
                        continue;
                    }
                    pausedUpdateTimers[index] = false;
                    ScheduleTimerLocked(updateTimers[index], UpdateDelayCycles);
                    anyTimerWasPaused = true;
                }
                if(pausedCounterTimer)
                {
                    pausedCounterTimer = false;
                    ScheduleCounterTickLocked();
                    anyTimerWasPaused = true;
                }
                if(pausedRefreshTimer)
                {
                    pausedRefreshTimer = false;
                    ScheduleTimerLocked(refreshTimer,
                        2UL + PrescalerDivider(prescaler));
                    anyTimerWasPaused = true;
                }
                if(pausedAutomaticRefreshTimer)
                {
                    pausedAutomaticRefreshTimer = false;
                    ScheduleTimerLocked(automaticRefreshTimer,
                        PrescalerDivider(prescaler));
                    anyTimerWasPaused = true;
                }
                if(pausedViolationTimer)
                {
                    pausedViolationTimer = false;
                    ScheduleTimerLocked(violationTimer,
                        PrescalerDivider(prescaler));
                    anyTimerWasPaused = true;
                }
                if(anyTimerWasPaused && backupResetInterruptedTiming)
                {
                    // The erratum exposes no recoverable CDC/prescaler phase.
                    // Resume at the conservative full operation boundary.
                    es0499BackupResetResynchronizationCount++;
                    synchronizationBoundChoiceCount++;
                }
                backupResetInterruptedTiming = false;
            }

            private bool AnyPausedTimerLocked()
            {
                if(pausedCounterTimer || pausedRefreshTimer
                    || pausedAutomaticRefreshTimer || pausedViolationTimer)
                {
                    return true;
                }
                foreach(var paused in pausedUpdateTimers)
                {
                    if(paused)
                    {
                        return true;
                    }
                }
                return false;
            }

            private bool KernelClockBlockedLocked()
            {
                return backupDomainResetAsserted || !kernelClockAvailable;
            }

            private void MarkPausedTimerLocked(LimitTimer timer)
            {
                for(var index = 0; index < updateTimers.Length; index++)
                {
                    if(ReferenceEquals(timer, updateTimers[index]))
                    {
                        pausedUpdateTimers[index] = true;
                        return;
                    }
                }
                if(ReferenceEquals(timer, counterTimer))
                {
                    pausedCounterTimer = true;
                }
                else if(ReferenceEquals(timer, refreshTimer))
                {
                    pausedRefreshTimer = true;
                }
                else if(ReferenceEquals(timer, automaticRefreshTimer))
                {
                    pausedAutomaticRefreshTimer = true;
                }
                else if(ReferenceEquals(timer, violationTimer))
                {
                    pausedViolationTimer = true;
                }
            }

            private void SetLsiForceLocked(bool forcedOn)
            {
                if(LsiForceOn.IsSet == forcedOn)
                {
                    return;
                }
                LsiForceOn.Set(forcedOn);
                if(forcedOn)
                {
                    lsiForceRequestCount++;
                }
                var sink = rcc as ISTM32U5WatchdogRccSink;
                sink?.SetIndependentWatchdogLsiForcedOn(forcedOn);
            }

            private void RecordLsiBoundaryLocked()
            {
                if(!lsiFrequencyIsMeasured
                    && !lsiPvtApproximationRecorded)
                {
                    lsiPvtApproximationRecorded = true;
                    lsiPvtApproximationCount++;
                }
            }

            private static uint PrescalerDivider(uint encoding)
            {
                if(encoding >= 8)
                {
                    return 1024;
                }
                return 4U << (int)encoding;
            }

            private readonly object locker = new object();
            private readonly ulong lsiFrequency;
            private readonly bool lsiFrequencyIsMeasured;
            private readonly IDoubleWordPeripheral rcc;
            private readonly bool initialKernelClockAvailable;
            private readonly bool hardwareStart;
            private readonly LimitTimer[] updateTimers;
            private readonly LimitTimer counterTimer;
            private readonly LimitTimer refreshTimer;
            private readonly LimitTimer automaticRefreshTimer;
            private readonly LimitTimer violationTimer;
            private readonly uint[] pendingValues = new uint[4];
            private readonly bool[] pausedUpdateTimers = new bool[4];

            private bool resetAsserted;
            private bool apbClockAvailable;
            private bool backupDomainResetAsserted;
            private bool backupDomainResetGpio;
            private bool backupDomainResetRcc;
            private bool kernelClockAvailable;
            private bool backupResetInterruptedTiming;
            private bool pausedCounterTimer;
            private bool pausedRefreshTimer;
            private bool pausedAutomaticRefreshTimer;
            private bool pausedViolationTimer;
            private bool writeAccessEnabled;
            private bool running;
            private bool lsiPvtApproximationRecorded;
            private uint prescaler;
            private uint reload;
            private uint window;
            private uint earlyWakeup;
            private uint status;
            private uint counter;
            private ulong resetEventCount;
            private ulong timeoutResetCount;
            private ulong windowResetCount;
            private ulong writeProtectionViolationCount;
            private ulong busyUpdateViolationCount;
            private ulong ignoredRefreshCount;
            private ulong lsiPvtApproximationCount;
            private ulong synchronizationBoundChoiceCount;
            private ulong es0499StopWakeupSuppressionCount;
            private ulong es0499BackupResetClockStopCount;
            private ulong es0499BackupResetResynchronizationCount;
            private ulong lsiForceRequestCount;
            private ulong unsupportedRegisterAccessCount;
            private ResetReason lastResetCause;

            private enum UpdateKind
            {
                Prescaler = 0,
                Reload = 1,
                Window = 2,
                EarlyWakeup = 3,
            }

            private enum ResetReason : uint
            {
                None = 0,
                Timeout = 1,
                Window = 2,
            }
        }

        private readonly IndependentState state;
        private readonly bool secureAlias;

        private const int ResetInput = 0;
        private const int ApbClockAvailableInput = 1;
        private const int BackupDomainResetInput = 2;
        private const int KernelClockAvailableInput = 3;
        private const long RegisterWindowSize = 0x400;
        private const long KeyOffset = 0x00;
        private const long PrescalerOffset = 0x04;
        private const long ReloadOffset = 0x08;
        private const long StatusOffset = 0x0C;
        private const long WindowOffset = 0x10;
        private const long EarlyWakeupOffset = 0x14;
        private const uint TwelveBitMask = 0xFFF;
        private const uint PrescalerMask = 0xF;
        private const uint EarlyWakeupTimeMask = 0xFFF;
        private const uint EarlyWakeupClear = 1U << 14;
        private const uint EarlyWakeupEnable = 1U << 15;
        private const uint EarlyWakeupFlag = 1U << 14;
        private const uint ReloadKey = 0xAAAA;
        private const uint UnlockKey = 0x5555;
        private const uint StartKey = 0xCCCC;
        private const long RccBdcrOffset = 0xF0;
        private const uint RccBackupDomainReset = 1U << 16;
        private const uint RccIwdgResetFlag = 1U << 29;
        private const ulong UpdateDelayCycles = 6;
    }

    public sealed class STM32U5_WWDG : IDoubleWordPeripheral,
        IWordPeripheral, IKnownSize, IGPIOReceiver,
        ISTM32U5WwdgClockConsumer
    {
        public STM32U5_WWDG(IMachine machine,
            ulong pclkFrequency = 160000000,
            IDoubleWordPeripheral rcc = null,
            bool clockEnabled = true,
            bool hardwareStart = false,
            bool secureAlias = true,
            STM32U5_WWDG sharedWatchdog = null)
        {
            if(pclkFrequency == 0)
            {
                throw new ArgumentException("WWDG PCLK frequency must be non-zero");
            }
            this.secureAlias = secureAlias;
            if(sharedWatchdog != null)
            {
                state = sharedWatchdog.state;
            }
            else
            {
                var clockProvider = rcc as ISTM32U5WwdgClockProvider;
                if(clockProvider != null)
                {
                    pclkFrequency = clockProvider
                        .GetWindowWatchdogPclkFrequency();
                }
                state = new WindowState(machine, this, pclkFrequency,
                    rcc, clockEnabled, hardwareStart);
                clockProvider?.RegisterWindowWatchdogClockConsumer(this);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            return state.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            state.Write(offset, value, UInt32.MaxValue);
        }

        public ushort ReadWord(long offset)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 1) != 0)
            {
                state.RecordUnsupportedAccess();
                return 0;
            }
            var aligned = offset & ~3L;
            var shift = (int)((offset & 2) * 8);
            return (ushort)(state.Read(aligned) >> shift);
        }

        public void WriteWord(long offset, ushort value)
        {
            if(offset < 0 || offset >= RegisterWindowSize
                || (offset & 1) != 0)
            {
                state.RecordUnsupportedAccess();
                return;
            }
            var aligned = offset & ~3L;
            var shift = (int)((offset & 2) * 8);
            state.Write(aligned, (uint)value << shift, 0xFFFFU << shift);
        }

        public void Reset()
        {
            state.Reset();
        }

        public void SetClockEnabled(bool enabled)
        {
            state.SetManualClockEnabled(enabled);
        }

        public void SetPclkFrequency(ulong frequency)
        {
            state.SetPclkFrequency(frequency);
        }

        public void UpdateWindowWatchdogPclkFrequency(ulong frequency)
        {
            SetPclkFrequency(frequency);
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ClockEnableInput:
                SetClockEnabled(value);
                break;
            case SystemResetInput:
                state.SetSystemReset(value);
                break;
            default:
                state.RecordUnsupportedAccess();
                break;
            }
        }

        public GPIO IRQ => state.IRQ;
        public GPIO ResetCause => state.ResetCause;
        public GPIO ResetRequest => state.ResetRequest;
        public bool SecureAlias => secureAlias;
        public bool Running => state.Running;
        public bool HardwareStart => state.HardwareStart;
        public ulong PclkFrequency => state.PclkFrequency;
        public uint CurrentCounter => state.CurrentCounter;
        public uint PrescalerDivider => state.PrescalerDivider;
        public ulong ResetEventCount => state.ResetEventCount;
        public ulong TimeoutResetCount => state.TimeoutResetCount;
        public ulong WindowResetCount => state.WindowResetCount;
        public ulong InvalidCounterResetCount =>
            state.InvalidCounterResetCount;
        public ulong RccGateTransitionCount => state.RccGateTransitionCount;
        public ulong PrescalerPhaseApproximationCount =>
            state.PrescalerPhaseApproximationCount;
        public uint RccResetCauseMask => RccWwdgResetFlag;
        public uint LastResetCause => state.LastResetCause;
        public bool PendingRccResetCause => state.PendingRccResetCause;
        public ulong UnsupportedRegisterAccessCount =>
            state.UnsupportedRegisterAccessCount;
        public int RccPeripheralResetBitPresent => 0;
        public string RccResetBoundary =>
            "STM32U575 has RCC_APB1ENR1.WWDGEN but no "
            + "RCC_APB1RSTR1.WWDGRST; WDGA/EWI clear only on system reset";
        public string TimingBoundary =>
            "RM0456 specifies a min/max WWDG timeout because the 4096-PCLK "
            + "prescaler phase is not observable when WWDG_CR is written; "
            + "the model preserves its virtual phase and counts each such "
            + "boundary choice";
        public long Size => RegisterWindowSize;

        private sealed class WindowState
        {
            public WindowState(IMachine machine, IPeripheral owner,
                ulong pclkFrequency, IDoubleWordPeripheral rcc,
                bool clockEnabled, bool hardwareStart)
            {
                this.pclkFrequency = pclkFrequency;
                this.rcc = rcc;
                manualClockEnabled = clockEnabled;
                this.hardwareStart = hardwareStart;
                IRQ = new GPIO();
                ResetCause = new GPIO();
                ResetRequest = new GPIO();
                counterTimer = new LimitTimer(machine.ClockSource,
                    frequency: pclkFrequency, owner: owner,
                    localName: "wwdgCounter", limit: UInt64.MaxValue,
                    direction: Direction.Ascending, enabled: false,
                    workMode: WorkMode.OneShot, eventEnabled: true,
                    autoUpdate: false);
                counterTimer.LimitReached += OnCounterTick;
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    systemResetAsserted = false;
                    ResetRegistersLocked(startHardware: hardwareStart);
                }
            }

            public void SetSystemReset(bool asserted)
            {
                lock(locker)
                {
                    if(asserted && !systemResetAsserted)
                    {
                        systemResetAsserted = true;
                        ResetRegistersLocked(startHardware: false);
                        systemResetAsserted = true;
                    }
                    else if(!asserted && systemResetAsserted)
                    {
                        systemResetAsserted = false;
                        if(hardwareStart)
                        {
                            control |= ActivationBit;
                        }
                        ObserveClockGateLocked();
                        ScheduleTickLocked(restartFullPeriod: true);
                    }
                }
            }

            public void SetManualClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    CaptureElapsedAndStopLocked();
                    manualClockEnabled = enabled;
                    ObserveClockGateLocked();
                    if(lastObservedClockEnabled)
                    {
                        ScheduleTickLocked(restartFullPeriod: false);
                    }
                }
            }

            public void SetPclkFrequency(ulong frequency)
            {
                if(frequency == 0)
                {
                    throw new ArgumentException("WWDG PCLK frequency must be non-zero");
                }
                lock(locker)
                {
                    CaptureElapsedAndStopLocked();
                    pclkFrequency = frequency;
                    if(lastObservedClockEnabled)
                    {
                        ScheduleTickLocked(restartFullPeriod: false);
                    }
                }
            }

            public uint Read(long offset)
            {
                lock(locker)
                {
                    ObserveClockGateLocked();
                    if(offset < 0 || offset >= RegisterWindowSize
                        || (offset & 3) != 0)
                    {
                        unsupportedRegisterAccessCount++;
                        return 0;
                    }
                    switch(offset)
                    {
                    case ControlOffset: return control & ControlMask;
                    case ConfigurationOffset:
                        return configuration & ConfigurationMask;
                    case StatusOffset: return status & StatusFlag;
                    default:
                        unsupportedRegisterAccessCount++;
                        return 0;
                    }
                }
            }

            public void Write(long offset, uint value, uint writeMask)
            {
                lock(locker)
                {
                    ObserveClockGateLocked();
                    if(systemResetAsserted)
                    {
                        return;
                    }
                    if(offset < 0 || offset >= RegisterWindowSize
                        || (offset & 3) != 0)
                    {
                        unsupportedRegisterAccessCount++;
                        return;
                    }
                    switch(offset)
                    {
                    case ControlOffset:
                        WriteControlLocked(value, writeMask);
                        break;
                    case ConfigurationOffset:
                        WriteConfigurationLocked(value, writeMask);
                        break;
                    case StatusOffset:
                        if((writeMask & StatusFlag) != 0
                            && (value & StatusFlag) == 0)
                        {
                            status &= ~StatusFlag;
                            UpdateInterruptLocked();
                        }
                        break;
                    default:
                        unsupportedRegisterAccessCount++;
                        break;
                    }
                }
            }

            public void RecordUnsupportedAccess()
            {
                lock(locker)
                {
                    unsupportedRegisterAccessCount++;
                }
            }

            public GPIO IRQ { get; }
            public GPIO ResetCause { get; }
            public GPIO ResetRequest { get; }
            public bool Running
            {
                get { lock(locker) return (control & ActivationBit) != 0; }
            }
            public bool HardwareStart => hardwareStart;
            public ulong PclkFrequency
            {
                get { lock(locker) return pclkFrequency; }
            }
            public uint CurrentCounter
            {
                get { lock(locker) return control & CounterMask; }
            }
            public uint PrescalerDivider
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
            public ulong ResetEventCount
            {
                get { lock(locker) return resetEventCount; }
            }
            public ulong TimeoutResetCount
            {
                get { lock(locker) return timeoutResetCount; }
            }
            public ulong WindowResetCount
            {
                get { lock(locker) return windowResetCount; }
            }
            public ulong InvalidCounterResetCount
            {
                get { lock(locker) return invalidCounterResetCount; }
            }
            public ulong RccGateTransitionCount
            {
                get { lock(locker) return rccGateTransitionCount; }
            }
            public ulong PrescalerPhaseApproximationCount
            {
                get { lock(locker) return prescalerPhaseApproximationCount; }
            }
            public uint LastResetCause
            {
                get { lock(locker) return (uint)lastResetCause; }
            }
            public bool PendingRccResetCause
            {
                get { lock(locker) return ResetCause.IsSet; }
            }
            public ulong UnsupportedRegisterAccessCount
            {
                get { lock(locker) return unsupportedRegisterAccessCount; }
            }

            private void ResetRegistersLocked(bool startHardware)
            {
                StopCounterLocked();
                control = CounterMask;
                if(startHardware)
                {
                    control |= ActivationBit;
                }
                configuration = CounterMask;
                status = 0;
                remainingPclkCycles = CounterTickCyclesLocked();
                resetEventCount = 0;
                timeoutResetCount = 0;
                windowResetCount = 0;
                invalidCounterResetCount = 0;
                rccGateTransitionCount = 0;
                prescalerPhaseApproximationCount = 0;
                lastResetCause = ResetReason.None;
                unsupportedRegisterAccessCount = 0;
                IRQ.Unset();
                ResetCause.Unset();
                ResetRequest.Unset();
                lastObservedClockEnabled = ClockEnabledFromSourcesLocked();
                if(lastObservedClockEnabled && !systemResetAsserted)
                {
                    ScheduleTickLocked(restartFullPeriod: true);
                }
            }

            private void WriteControlLocked(uint value, uint writeMask)
            {
                var effectiveMask = writeMask & ControlMask;
                if(effectiveMask == 0)
                {
                    return;
                }
                if(counterTimer.Enabled)
                {
                    // RM0456 exposes only a timeout range after a CR write:
                    // the internal 4096-PCLK prescaler phase is unknowable.
                    prescalerPhaseApproximationCount++;
                }
                var wasEnabled = (control & ActivationBit) != 0;
                var oldCounter = control & CounterMask;
                var requested = (control & ~effectiveMask)
                    | (value & effectiveMask);
                var newCounter = requested & CounterMask;
                var enable = wasEnabled
                    || (requested & ActivationBit) != 0;

                // Window checking applies to reloads after activation. The
                // first WDGA-setting write is the documented enable action.
                if(wasEnabled
                    && oldCounter > (configuration & WindowMask))
                {
                    AssertResetLocked(ResetReason.Window);
                    return;
                }
                control = newCounter | (enable ? ActivationBit : 0U);
                if(enable && newCounter < 0x40)
                {
                    AssertResetLocked(ResetReason.InvalidCounter);
                    return;
                }
                ScheduleTickLocked(restartFullPeriod: false);
            }

            private void WriteConfigurationLocked(uint value, uint writeMask)
            {
                var oldPrescaler = configuration & PrescalerMask;
                var writableMask = writeMask & ConfigurationMask;
                if(writableMask == 0)
                {
                    return;
                }
                var candidate = (configuration & ~writableMask)
                    | (value & writableMask);
                // EWI is set-only and clears only on system reset.
                candidate = (candidate & ~EarlyWakeupEnable)
                    | ((configuration | value) & EarlyWakeupEnable);
                configuration = candidate & ConfigurationMask;
                if((configuration & PrescalerMask) != oldPrescaler)
                {
                    if(counterTimer.Enabled && counterTimer.Value != 0)
                    {
                        // RM0456 explicitly states that CR-write timeout has
                        // a min/max spread from unknown prescaler phase. A
                        // mid-period WDGTB change is likewise not observable
                        // through public registers, so restart deterministically.
                        prescalerPhaseApproximationCount++;
                    }
                    CaptureElapsedAndStopLocked();
                    remainingPclkCycles = CounterTickCyclesLocked();
                    if(lastObservedClockEnabled)
                    {
                        ScheduleTickLocked(restartFullPeriod: false);
                    }
                }
                UpdateInterruptLocked();
            }

            private void OnCounterTick()
            {
                lock(locker)
                {
                    StopCounterLocked();
                    remainingPclkCycles = 0;
                    if(systemResetAsserted || ResetRequest.IsSet)
                    {
                        return;
                    }
                    ObserveClockGateLocked();
                    if(!lastObservedClockEnabled)
                    {
                        return;
                    }
                    var counter = control & CounterMask;
                    counter = counter == 0 ? CounterMask : counter - 1;
                    control = (control & ActivationBit) | counter;
                    if((control & ActivationBit) != 0)
                    {
                        if(counter == 0x40)
                        {
                            status |= StatusFlag;
                            UpdateInterruptLocked();
                        }
                        else if(counter < 0x40)
                        {
                            AssertResetLocked(ResetReason.Timeout);
                            return;
                        }
                    }
                    ScheduleTickLocked(restartFullPeriod: true);
                }
            }

            private void AssertResetLocked(ResetReason reason)
            {
                if(ResetRequest.IsSet)
                {
                    return;
                }
                StopCounterLocked();
                resetEventCount++;
                switch(reason)
                {
                case ResetReason.Timeout:
                    timeoutResetCount++;
                    break;
                case ResetReason.Window:
                    windowResetCount++;
                    break;
                default:
                    invalidCounterResetCount++;
                    break;
                }
                lastResetCause = reason;
                ResetCause.Set();
                var sink = rcc as ISTM32U5WatchdogRccSink;
                sink?.LatchWatchdogResetCause(RccWwdgResetFlag);
                ResetRequest.Set();
            }

            private void UpdateInterruptLocked()
            {
                IRQ.Set((status & StatusFlag) != 0
                    && (configuration & EarlyWakeupEnable) != 0);
            }

            private void ObserveClockGateLocked()
            {
                var observed = ClockEnabledFromSourcesLocked();
                if(observed == lastObservedClockEnabled)
                {
                    return;
                }
                CaptureElapsedAndStopLocked();
                lastObservedClockEnabled = observed;
                rccGateTransitionCount++;
                if(observed && !systemResetAsserted
                    && !ResetRequest.IsSet)
                {
                    ScheduleTickLocked(restartFullPeriod: false);
                }
            }

            private bool ClockEnabledFromSourcesLocked()
            {
                if(!manualClockEnabled)
                {
                    return false;
                }
                return rcc == null
                    || (rcc.ReadDoubleWord(RccApb1EnableOffset)
                        & RccEnableMask) != 0;
            }

            private void CaptureElapsedAndStopLocked()
            {
                if(!counterTimer.Enabled)
                {
                    return;
                }
                var elapsed = counterTimer.Value;
                var limit = counterTimer.Limit;
                remainingPclkCycles = elapsed >= limit ? 1 : limit - elapsed;
                StopCounterLocked();
            }

            private void ScheduleTickLocked(bool restartFullPeriod)
            {
                if(systemResetAsserted || ResetRequest.IsSet
                    || !lastObservedClockEnabled)
                {
                    return;
                }
                StopCounterLocked();
                if(restartFullPeriod || remainingPclkCycles == 0)
                {
                    remainingPclkCycles = CounterTickCyclesLocked();
                }
                counterTimer.Frequency = pclkFrequency;
                counterTimer.Limit = Math.Max(1UL, remainingPclkCycles);
                counterTimer.ResetValue();
                counterTimer.Enabled = true;
            }

            private void StopCounterLocked()
            {
                counterTimer.Enabled = false;
                counterTimer.ClearInterrupt();
            }

            private ulong CounterTickCyclesLocked()
            {
                var exponent = (int)((configuration & PrescalerMask)
                    >> PrescalerShift);
                return 4096UL << exponent;
            }

            private readonly object locker = new object();
            private readonly IDoubleWordPeripheral rcc;
            private readonly bool hardwareStart;
            private readonly LimitTimer counterTimer;

            private bool manualClockEnabled;
            private bool systemResetAsserted;
            private bool lastObservedClockEnabled;
            private ulong pclkFrequency;
            private ulong remainingPclkCycles;
            private uint control;
            private uint configuration;
            private uint status;
            private ulong resetEventCount;
            private ulong timeoutResetCount;
            private ulong windowResetCount;
            private ulong invalidCounterResetCount;
            private ulong rccGateTransitionCount;
            private ulong prescalerPhaseApproximationCount;
            private ulong unsupportedRegisterAccessCount;
            private ResetReason lastResetCause;

            private enum ResetReason : uint
            {
                None = 0,
                Timeout = 1,
                Window = 2,
                InvalidCounter = 3,
            }
        }

        private readonly WindowState state;
        private readonly bool secureAlias;

        private const int ClockEnableInput = 0;
        private const int SystemResetInput = 1;
        private const long RegisterWindowSize = 0x400;
        private const long ControlOffset = 0x00;
        private const long ConfigurationOffset = 0x04;
        private const long StatusOffset = 0x08;
        private const long RccApb1EnableOffset = 0x9C;
        private const uint RccEnableMask = 1U << 11;
        private const uint RccWwdgResetFlag = 1U << 30;
        private const uint CounterMask = 0x7F;
        private const uint ActivationBit = 1U << 7;
        private const uint ControlMask = CounterMask | ActivationBit;
        private const uint WindowMask = 0x7F;
        private const int PrescalerShift = 11;
        private const uint PrescalerMask = 7U << PrescalerShift;
        private const uint EarlyWakeupEnable = 1U << 9;
        private const uint ConfigurationMask = WindowMask | PrescalerMask
            | EarlyWakeupEnable;
        private const uint StatusFlag = 1U << 0;
    }

    // Converts the watchdog reset wires into a whole-machine system reset.
    // Each watchdog has already synchronously latched its RCC_CSR cause through
    // ISTM32U5WatchdogRccSink before asserting this input, so RequestReset()
    // cannot erase or misattribute the source.
    public sealed class STM32U5_WatchdogSystemResetController : IPeripheral,
        IGPIOReceiver
    {
        public STM32U5_WatchdogSystemResetController(IMachine machine)
        {
            this.machine = machine;
        }

        public void OnGPIO(int number, bool value)
        {
            if(number < 0 || number > 1)
            {
                unsupportedInputCount++;
                return;
            }
            if(value && !asserted[number])
            {
                asserted[number] = true;
                resetRequestCount++;
                lastSource = (uint)number + 1U;
                machine.RequestReset();
            }
            else if(!value)
            {
                asserted[number] = false;
            }
        }

        public void Reset()
        {
            asserted[0] = false;
            asserted[1] = false;
        }

        public ulong ResetRequestCount => resetRequestCount;
        public uint LastSource => lastSource;
        public ulong UnsupportedInputCount => unsupportedInputCount;
        public string ResetPulseBoundary =>
            "Renode applies the requested system reset atomically; the "
            + "STM32U575 internal NRST pulse is at least 20 us, but no public "
            + "state is executable during that pulse";

        private readonly IMachine machine;
        private readonly bool[] asserted = new bool[2];
        private ulong resetRequestCount;
        private ulong unsupportedInputCount;
        private uint lastSource;
    }
}
