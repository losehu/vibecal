// STM32U575 DCACHE1 behavioral-partial model.
//
// The register image, cache geometry and functional policies come from
// RM0456 Rev 7 section 9 and the exact STM32U575 CMSIS/SVD view:
// * 4-KiB, two-way set-associative cache with 16-byte lines (128 sets);
// * read and write-back allocate, write-through does not allocate;
// * full invalidate and clean/invalidate range commands, sticky flags and IRQ;
// * four saturating hardware monitor counters;
// * one physical state shared by Secure/non-secure register frontends;
// * optional GTZC1 SEC/PRIV/LCK enforcement for DCACHE1_REG (event 71,
//   TZIC1 IER3/SR3/FCR3 bit 7).
//
// STM32U5_DCACHEPort is a real SystemBus data path, not a firmware-reporting
// hook.  Every miss fills data from its configured backing SystemBus range and
// every clean/dirty eviction writes the actual cached bytes back.  Separate
// ports represent MPU-derived cacheable/bufferable attributes because Renode's
// generic memory-peripheral API does not carry the Arm AHB lookup/bufferable
// attributes.
//
// Public documentation does not specify maintenance latency, refill/bus wait
// timing, the reset value/polarity of the pLRU state, or physical SRAM/refill-
// buffer behavior.  The model schedules a deterministic 128-HCLK tag scan and
// exposes a separate counter for every such approximation.  It therefore does
// not claim whole-chip or die-level cycle accuracy.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_DCACHE : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ISTM32U5HClockConsumer
    {
        public STM32U5_DCACHE(IMachine machine,
            ulong hclkFrequency = 160000000,
            bool secureAlias = true,
            bool privilegedAccess = true,
            STM32U5_DCACHE sharedDcache = null,
            bool clockEnabled = false,
            ISTM32U5HClockProvider clockProvider = null,
            STM32U5_GTZC_TZSC accessController = null,
            STM32U5_GTZC_TZIC violationController = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
            sysbus = machine.GetSystemBus(this);

            if(sharedDcache != null)
            {
                if(clockProvider != null || accessController != null
                    || violationController != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U575 DCACHE1 frontend may "
                        + "own clock or GTZC links");
                }
                state = sharedDcache.state;
                return;
            }

            if(accessController != null && accessController.Instance != 1)
            {
                throw new ConstructionException(
                    "STM32U575 DCACHE1 register protection belongs to GTZC1");
            }
            if(violationController != null && violationController.Instance != 1)
            {
                throw new ConstructionException(
                    "STM32U575 DCACHE1 illegal-access event belongs to GTZC1");
            }
            if(clockProvider != null)
            {
                hclkFrequency = clockProvider.GetHClockFrequency();
            }
            if(hclkFrequency == 0)
            {
                throw new ConstructionException(
                    "STM32U575 DCACHE1 HCLK must be greater than zero");
            }

            state = new DCACHEState(machine, this, hclkFrequency,
                clockEnabled, accessController, violationController);
            if(clockProvider != null)
            {
                clockProvider.RegisterHClockConsumer(this);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!IsAlignedRegister(offset))
            {
                state.CountUnsupportedRegisterAccess();
                this.NoisyLog("Invalid DCACHE1 register read at 0x{0:X}",
                    offset);
                return 0;
            }
            GetTransactionAttributes(out var secure, out var privileged);
            return state.ReadRegister(offset, secure, privileged);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!IsAlignedRegister(offset))
            {
                state.CountUnsupportedRegisterAccess();
                this.NoisyLog(
                    "Invalid DCACHE1 register write at 0x{0:X}: 0x{1:X8}",
                    offset, value);
                return;
            }
            GetTransactionAttributes(out var secure, out var privileged);
            state.WriteRegister(offset, value, secure, privileged);
        }

        public void Reset()
        {
            state.Reset();
        }

        // GPIO 0 is RCC_AHB1ENR.DCACHE1EN. GPIO 1 is the held peripheral reset
        // input used by the reset fabric/system reset path. There is no
        // DCACHE1RST bit in STM32U575 RCC_AHB1RSTR.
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
                state.CountUnsupportedRegisterAccess();
                this.NoisyLog("Ignoring unknown DCACHE1 input {0}", number);
                break;
            }
        }

        public void SetClockEnabled(bool enabled) =>
            state.SetClockEnabled(enabled);
        public void SetReset(bool asserted) => state.SetReset(asserted);
        public void SetHClockFrequency(ulong frequency) =>
            state.SetHClockFrequency(frequency);

        // ES0499 section 2.2.11. The corrupt value is not specified by ST, so
        // the first affected read remains functionally correct and increments
        // an explicit unrepresentable-silicon-data counter.
        public void NotifyStop2Or3Entry() => state.NotifyStop2Or3Entry();
        public void NotifyStop2Or3Exit() => state.NotifyStop2Or3Exit();

        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public ulong GetHClockFrequency() => state.HClockFrequency;
        public ulong GetScheduledHClockCycles() =>
            state.ScheduledHClockCycles;
        public ulong GetTotalScheduledHClockCycles() =>
            state.TotalScheduledHClockCycles;
        public uint GetValidLineCount() => state.ValidLineCount;
        public uint GetDirtyLineCount() => state.DirtyLineCount;
        public ulong GetEvictionCount() => state.EvictionCount;
        public ulong GetWritebackCount() => state.WritebackCount;
        public ulong GetIllegalRegisterAccessCount() =>
            state.IllegalRegisterAccessCount;
        public ulong GetRejectedCommandCount() => state.RejectedCommandCount;
        public ulong GetUnsupportedRegisterAccessCount() =>
            state.UnsupportedRegisterAccessCount;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetBusyCacheableRejectCount() =>
            state.BusyCacheableRejectCount;
        public ulong GetReplacementApproximationCount() =>
            state.ReplacementApproximationCount;
        public ulong GetFillTimingApproximationCount() =>
            state.FillTimingApproximationCount;
        public ulong GetBusStallApproximationCount() =>
            state.BusStallApproximationCount;
        public ulong GetPhysicalLineApproximationCount() =>
            state.PhysicalLineApproximationCount;
        public ulong GetMaintenanceTimingApproximationCount() =>
            state.MaintenanceTimingApproximationCount;
        public ulong GetMaintenanceInterleavingApproximationCount() =>
            state.MaintenanceInterleavingApproximationCount;
        public ulong GetPrivilegeAttributeApproximationCount() =>
            state.PrivilegeAttributeApproximationCount;
        public ulong GetEs0499UnrepresentableCorruptionCount() =>
            state.Es0499UnrepresentableCorruptionCount;
        public ulong GetDataPortRejectedAccessCount() =>
            state.DataPortRejectedAccessCount;
        public ulong GetApproximationCount() => state.ApproximationCount;

        public void ClearEvictionDiagnostic() =>
            state.ClearEvictionDiagnostic();
        public void ClearApproximationCounters() =>
            state.ClearApproximationCounters();

        public bool SupportsRealSystemBusDataPath() => true;
        public bool SupportsReadAllocate() => true;
        public bool SupportsWriteBackAllocate() => true;
        public bool SupportsWriteThroughNoAllocate() => true;
        public bool SupportsHitUnderMiss() => false;
        public bool UsesVirtualTime() => true;
        public bool IsCycleAccurate() => false;
        public bool IsAccessControlConnected() =>
            state.AccessControlConnected;
        public bool ModelsEs0499UnspecifiedCorruptValue() => false;
        public string GetFidelityStatus() =>
            "behavioral-partial: exact U575 register/cache policies and real "
            + "SystemBus data; replacement seed, refill/stall/physical-line "
            + "details and maintenance latency are explicit approximations; "
            + "hit-under-miss and ES0499 corrupt data value are not fabricated";
        public string GetMaintenanceTimingModel() =>
            "virtual HCLK: deterministic 128-cycle tag-index scan; RM0456 "
            + "publishes no completion latency, so every command increments "
            + "MaintenanceTimingApproximationCount";

        public GPIO IRQ => state.IRQ;
        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public long Size => RegisterWindowSize;

        void ISTM32U5HClockConsumer.UpdateHClockFrequency(ulong frequency)
        {
            state.SetHClockFrequency(frequency);
        }

        internal uint ReadDataPort(uint address, uint backingAddress,
            int width, bool cacheable, bool writeBack, bool secure,
            bool privileged)
        {
            return state.ReadData(address, backingAddress, width, cacheable,
                writeBack, secure, privileged);
        }

        internal void WriteDataPort(uint address, uint backingAddress,
            int width, uint value, bool cacheable, bool writeBack,
            bool secure, bool privileged)
        {
            state.WriteData(address, backingAddress, width, value, cacheable,
                writeBack, secure, privileged);
        }

        internal void RejectDataPortAccess()
        {
            state.CountDataPortRejectedAccess();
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

        private static bool IsAlignedRegister(long offset)
        {
            return offset >= 0 && offset < RegisterWindowSize
                && (offset & 0x3) == 0;
        }

        private sealed class DCACHEState
        {
            public DCACHEState(IMachine machine, STM32U5_DCACHE owner,
                ulong hclkFrequency, bool clockEnabled,
                STM32U5_GTZC_TZSC accessController,
                STM32U5_GTZC_TZIC violationController)
            {
                this.owner = owner;
                this.hclkFrequency = hclkFrequency;
                this.clockEnabled = clockEnabled;
                this.accessController = accessController;
                this.violationController = violationController;
                bus = machine.GetSystemBus(owner);
                IRQ = new GPIO();
                lines = new CacheLine[WayCount, SetCount];
                nextVictim = new byte[SetCount];
                for(var way = 0; way < WayCount; way++)
                {
                    for(var set = 0; set < SetCount; set++)
                    {
                        lines[way, set] = new CacheLine();
                    }
                }
                maintenanceTimer = new LimitTimer(machine.ClockSource,
                    frequency: hclkFrequency,
                    owner: owner,
                    localName: "stm32u575DcacheMaintenance",
                    limit: UInt64.MaxValue,
                    direction: Direction.Ascending,
                    enabled: false,
                    workMode: WorkMode.OneShot,
                    eventEnabled: true,
                    autoUpdate: false);
                maintenanceTimer.LimitReached += CompleteMaintenance;
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    resetAsserted = false;
                    ResetRegistersLocked(true);
                    StartResetReleaseInvalidateLocked();
                }
            }

            public uint ReadRegister(long offset, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!AuthorizeRegisterAccessLocked(secure, privileged))
                    {
                        return 0;
                    }
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return 0;
                    }
                    switch(offset)
                    {
                    case ControlOffset:
                        return control;
                    case StatusOffset:
                        return StatusValueLocked();
                    case InterruptEnableOffset:
                        return interruptEnable;
                    case FlagClearOffset:
                        return 0;
                    case ReadHitMonitorOffset:
                        return readHitMonitor;
                    case ReadMissMonitorOffset:
                        return readMissMonitor;
                    case WriteHitMonitorOffset:
                        return writeHitMonitor;
                    case WriteMissMonitorOffset:
                        return writeMissMonitor;
                    case CommandStartAddressOffset:
                        return commandStartAddress;
                    case CommandEndAddressOffset:
                        return commandEndAddress;
                    default:
                        unsupportedRegisterAccessCount++;
                        return 0;
                    }
                }
            }

            public void WriteRegister(long offset, uint value, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!AuthorizeRegisterAccessLocked(secure, privileged))
                    {
                        return;
                    }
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
                        break; // read-only
                    case InterruptEnableOffset:
                        interruptEnable = value & InterruptEnableMask;
                        break;
                    case FlagClearOffset:
                        if((value & FlagBusyEnd) != 0)
                        {
                            busyEndFlag = false;
                        }
                        if((value & FlagError) != 0)
                        {
                            errorFlag = false;
                        }
                        if((value & FlagCommandEnd) != 0)
                        {
                            commandEndFlag = false;
                        }
                        break;
                    case ReadHitMonitorOffset:
                    case ReadMissMonitorOffset:
                    case WriteHitMonitorOffset:
                    case WriteMissMonitorOffset:
                        break; // read-only
                    case CommandStartAddressOffset:
                        commandStartAddress = value & CommandAddressMask;
                        break;
                    case CommandEndAddressOffset:
                        commandEndAddress = value & CommandAddressMask;
                        break;
                    default:
                        unsupportedRegisterAccessCount++;
                        break;
                    }
                    UpdateInterruptLocked();
                }
            }

            public uint ReadData(uint address, uint backingAddress, int width,
                bool cacheable, bool writeBack, bool secure, bool privileged)
            {
                lock(locker)
                {
                    if(!ValidateDataAccessLocked(address, width))
                    {
                        return 0;
                    }
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return 0;
                    }
                    TrackEs0499ReadLocked(address);
                    if(!cacheable || !EnabledLocked())
                    {
                        return ReadBackingLocked(backingAddress, width);
                    }
                    if(busyFull)
                    {
                        // Hardware stalls cacheable AHB requests. A Renode
                        // memory peripheral cannot hold HREADY low, so reject
                        // deterministically and make that loss visible.
                        busyCacheableRejectCount++;
                        return 0;
                    }
                    if(busyCommand)
                    {
                        maintenanceInterleavingApproximationCount++;
                    }

                    var lineAddress = address & ~LineOffsetMask;
                    var backingLineAddress = backingAddress
                        - (address - lineAddress);
                    var line = FindLineLocked(lineAddress);
                    var hit = line != null;
                    if(line == null)
                    {
                        line = FillLineLocked(lineAddress,
                            backingLineAddress, privileged);
                    }
                    CountReadMonitorLocked(hit);
                    lastAccessedLine = lineAddress;
                    hasLastAccessedLine = true;
                    return ReadLineValue(line, (int)(address & LineOffsetMask),
                        width);
                }
            }

            public void WriteData(uint address, uint backingAddress, int width,
                uint value, bool cacheable, bool writeBack, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!ValidateDataAccessLocked(address, width))
                    {
                        return;
                    }
                    if(!BusAccessibleLocked())
                    {
                        clockGatedAccessCount++;
                        return;
                    }
                    if(!cacheable || !EnabledLocked())
                    {
                        WriteBackingLocked(backingAddress, width, value);
                        return;
                    }
                    if(busyFull)
                    {
                        busyCacheableRejectCount++;
                        return;
                    }
                    if(busyCommand)
                    {
                        maintenanceInterleavingApproximationCount++;
                    }

                    var lineAddress = address & ~LineOffsetMask;
                    var backingLineAddress = backingAddress
                        - (address - lineAddress);
                    var line = FindLineLocked(lineAddress);
                    var hit = line != null;
                    CountWriteMonitorLocked(hit);
                    if(writeBack)
                    {
                        if(line == null)
                        {
                            line = FillLineLocked(lineAddress,
                                backingLineAddress, privileged);
                        }
                        WriteLineValue(line,
                            (int)(address & LineOffsetMask), width, value);
                        line.Dirty = true;
                    }
                    else
                    {
                        // Write-through is write-around on a miss.
                        if(line != null)
                        {
                            WriteLineValue(line,
                                (int)(address & LineOffsetMask), width, value);
                        }
                        WriteBackingLocked(backingAddress, width, value);
                    }
                    lastAccessedLine = lineAddress;
                    hasLastAccessedLine = true;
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
                    if(pendingOperation != MaintenanceOperation.None)
                    {
                        maintenanceTimer.Enabled = enabled && !resetAsserted;
                    }
                    UpdateInterruptLocked();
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
                        ResetRegistersLocked(false);
                    }
                    else
                    {
                        StartResetReleaseInvalidateLocked();
                    }
                    UpdateInterruptLocked();
                }
            }

            public void SetHClockFrequency(ulong frequency)
            {
                if(frequency == 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(frequency));
                }
                lock(locker)
                {
                    hclkFrequency = frequency;
                    maintenanceTimer.Frequency = frequency;
                }
            }

            public void NotifyStop2Or3Entry()
            {
                lock(locker)
                {
                    stopEntryLine = lastAccessedLine;
                    stopEntryLineValid = EnabledLocked()
                        && hasLastAccessedLine;
                    es0499Armed = false;
                }
            }

            public void NotifyStop2Or3Exit()
            {
                lock(locker)
                {
                    es0499Armed = stopEntryLineValid && EnabledLocked();
                }
            }

            public void CountUnsupportedRegisterAccess()
            {
                lock(locker)
                {
                    unsupportedRegisterAccessCount++;
                }
            }

            public void CountDataPortRejectedAccess()
            {
                lock(locker)
                {
                    dataPortRejectedAccessCount++;
                }
            }

            public void ClearEvictionDiagnostic()
            {
                lock(locker)
                {
                    evictionCount = 0;
                }
            }

            public void ClearApproximationCounters()
            {
                lock(locker)
                {
                    replacementApproximationCount = 0;
                    fillTimingApproximationCount = 0;
                    busStallApproximationCount = 0;
                    physicalLineApproximationCount = 0;
                    maintenanceTimingApproximationCount = 0;
                    maintenanceInterleavingApproximationCount = 0;
                    privilegeAttributeApproximationCount = 0;
                    es0499UnrepresentableCorruptionCount = 0;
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
            public ulong ScheduledHClockCycles
            {
                get { lock(locker) { return scheduledHClockCycles; } }
            }
            public ulong TotalScheduledHClockCycles
            {
                get { lock(locker) { return totalScheduledHClockCycles; } }
            }
            public uint ValidLineCount
            {
                get { lock(locker) { return CountLinesLocked(false); } }
            }
            public uint DirtyLineCount
            {
                get { lock(locker) { return CountLinesLocked(true); } }
            }
            public ulong EvictionCount
            {
                get { lock(locker) { return evictionCount; } }
            }
            public ulong WritebackCount
            {
                get { lock(locker) { return writebackCount; } }
            }
            public ulong IllegalRegisterAccessCount
            {
                get { lock(locker) { return illegalRegisterAccessCount; } }
            }
            public ulong RejectedCommandCount
            {
                get { lock(locker) { return rejectedCommandCount; } }
            }
            public ulong UnsupportedRegisterAccessCount
            {
                get { lock(locker) { return unsupportedRegisterAccessCount; } }
            }
            public ulong ClockGatedAccessCount
            {
                get { lock(locker) { return clockGatedAccessCount; } }
            }
            public ulong BusyCacheableRejectCount
            {
                get { lock(locker) { return busyCacheableRejectCount; } }
            }
            public ulong ReplacementApproximationCount
            {
                get { lock(locker) { return replacementApproximationCount; } }
            }
            public ulong FillTimingApproximationCount
            {
                get { lock(locker) { return fillTimingApproximationCount; } }
            }
            public ulong BusStallApproximationCount
            {
                get { lock(locker) { return busStallApproximationCount; } }
            }
            public ulong PhysicalLineApproximationCount
            {
                get { lock(locker) { return physicalLineApproximationCount; } }
            }
            public ulong MaintenanceTimingApproximationCount
            {
                get { lock(locker) { return maintenanceTimingApproximationCount; } }
            }
            public ulong MaintenanceInterleavingApproximationCount
            {
                get { lock(locker) { return maintenanceInterleavingApproximationCount; } }
            }
            public ulong PrivilegeAttributeApproximationCount
            {
                get { lock(locker) { return privilegeAttributeApproximationCount; } }
            }
            public ulong Es0499UnrepresentableCorruptionCount
            {
                get { lock(locker) { return es0499UnrepresentableCorruptionCount; } }
            }
            public ulong DataPortRejectedAccessCount
            {
                get { lock(locker) { return dataPortRejectedAccessCount; } }
            }
            public ulong ApproximationCount
            {
                get
                {
                    lock(locker)
                    {
                        return replacementApproximationCount
                            + fillTimingApproximationCount
                            + busStallApproximationCount
                            + physicalLineApproximationCount
                            + maintenanceTimingApproximationCount
                            + maintenanceInterleavingApproximationCount
                            + privilegeAttributeApproximationCount
                            + es0499UnrepresentableCorruptionCount;
                    }
                }
            }
            public bool AccessControlConnected => accessController != null;
            public GPIO IRQ { get; }

            private void ResetRegistersLocked(bool clearDiagnostics)
            {
                StopMaintenanceLocked();
                control = 0;
                interruptEnable = 0;
                commandStartAddress = 0;
                commandEndAddress = 0;
                readHitMonitor = 0;
                readMissMonitor = 0;
                writeHitMonitor = 0;
                writeMissMonitor = 0;
                busyFull = false;
                busyCommand = false;
                busyEndFlag = false;
                errorFlag = false;
                commandEndFlag = false;
                disableInvalidatePending = false;
                hasLastAccessedLine = false;
                stopEntryLineValid = false;
                es0499Armed = false;
                Array.Clear(nextVictim, 0, nextVictim.Length);
                InvalidateAllLocked();
                scheduledHClockCycles = 0;
                totalScheduledHClockCycles = 0;
                if(clearDiagnostics)
                {
                    evictionCount = 0;
                    writebackCount = 0;
                    illegalRegisterAccessCount = 0;
                    rejectedCommandCount = 0;
                    unsupportedRegisterAccessCount = 0;
                    clockGatedAccessCount = 0;
                    busyCacheableRejectCount = 0;
                    dataPortRejectedAccessCount = 0;
                    ClearApproximationCountersLocked();
                }
                UpdateInterruptLocked();
            }

            private void StartResetReleaseInvalidateLocked()
            {
                // Reset release starts with SR=BUSYF and ends with
                // SR=BSYENDF while EN remains zero (RM0456 9.4.2).
                ScheduleMaintenanceLocked(MaintenanceOperation.ResetInvalidate,
                    TagScanCycles, true);
            }

            private void WriteControlLocked(uint value)
            {
                var oldControl = control;
                var wasEnabled = (oldControl & ControlEnable) != 0;
                var requestedEnable = (value & ControlEnable) != 0;

                var newControl = oldControl;
                if(!wasEnabled)
                {
                    newControl = (newControl & ~ControlBurst)
                        | (value & ControlBurst);
                }
                else if(((oldControl ^ value) & ControlBurst) != 0)
                {
                    rejectedCommandCount++;
                }

                if(!busyCommand)
                {
                    newControl = (newControl & ~ControlCommandMask)
                        | (value & ControlCommandMask);
                }
                else if(((oldControl ^ value) & ControlCommandMask) != 0)
                {
                    rejectedCommandCount++;
                }

                newControl = (newControl & ~ControlMonitorMask)
                    | (value & ControlMonitorMask);
                newControl = (newControl & ~ControlEnable)
                    | (value & ControlEnable);
                // CACHEINV and STARTCMD are write actions and always read zero.
                newControl &= ~(ControlInvalidate | ControlStartCommand);
                control = newControl & ControlReadableMask;

                ApplyMonitorResetLocked(value);

                if(wasEnabled && !requestedEnable)
                {
                    if(busyCommand || busyFull)
                    {
                        disableInvalidatePending = true;
                    }
                    else
                    {
                        InvalidateAllLocked();
                    }
                    es0499Armed = false;
                }

                if((value & ControlInvalidate) != 0)
                {
                    if(requestedEnable && !busyFull && !busyCommand)
                    {
                        ScheduleMaintenanceLocked(
                            MaintenanceOperation.FullInvalidate,
                            TagScanCycles, true);
                    }
                    else
                    {
                        rejectedCommandCount++;
                    }
                }

                if((value & ControlStartCommand) != 0)
                {
                    var command = (control & ControlCommandMask)
                        >> ControlCommandShift;
                    if(requestedEnable && !busyCommand && !busyFull
                        && command >= 1 && command <= 3)
                    {
                        var operation = command == 1
                            ? MaintenanceOperation.CleanRange
                            : command == 2
                                ? MaintenanceOperation.InvalidateRange
                                : MaintenanceOperation.CleanInvalidateRange;
                        ScheduleMaintenanceLocked(operation, TagScanCycles,
                            false);
                    }
                    else
                    {
                        rejectedCommandCount++;
                    }
                }
            }

            private void ApplyMonitorResetLocked(uint value)
            {
                if((value & ControlReadHitReset) != 0)
                {
                    readHitMonitor = 0;
                }
                if((value & ControlReadMissReset) != 0)
                {
                    readMissMonitor = 0;
                }
                if((value & ControlWriteHitReset) != 0)
                {
                    writeHitMonitor = 0;
                }
                if((value & ControlWriteMissReset) != 0)
                {
                    writeMissMonitor = 0;
                }
            }

            private void ScheduleMaintenanceLocked(MaintenanceOperation operation,
                ulong cycles, bool full)
            {
                StopMaintenanceLocked();
                pendingOperation = operation;
                busyFull = full;
                busyCommand = !full;
                scheduledHClockCycles = cycles;
                totalScheduledHClockCycles += cycles;
                maintenanceTimingApproximationCount++;
                maintenanceTimer.Frequency = hclkFrequency;
                maintenanceTimer.Limit = cycles;
                maintenanceTimer.ResetValue();
                maintenanceTimer.Enabled = clockEnabled && !resetAsserted;
                UpdateInterruptLocked();
            }

            private void CompleteMaintenance()
            {
                lock(locker)
                {
                    maintenanceTimer.Enabled = false;
                    maintenanceTimer.ClearInterrupt();
                    if(resetAsserted)
                    {
                        return;
                    }
                    var completed = pendingOperation;
                    pendingOperation = MaintenanceOperation.None;
                    scheduledHClockCycles = 0;
                    if(completed == MaintenanceOperation.ResetInvalidate
                        || completed == MaintenanceOperation.FullInvalidate)
                    {
                        InvalidateAllLocked();
                        busyFull = false;
                        busyEndFlag = true;
                    }
                    else if(completed != MaintenanceOperation.None)
                    {
                        ApplyRangeMaintenanceLocked(completed);
                        busyCommand = false;
                        commandEndFlag = true;
                    }
                    if(disableInvalidatePending)
                    {
                        InvalidateAllLocked();
                        disableInvalidatePending = false;
                    }
                    UpdateInterruptLocked();
                }
            }

            private void ApplyRangeMaintenanceLocked(
                MaintenanceOperation operation)
            {
                for(var way = 0; way < WayCount; way++)
                {
                    for(var set = 0; set < SetCount; set++)
                    {
                        var line = lines[way, set];
                        if(!line.Valid
                            || line.LineAddress < commandStartAddress
                            || line.LineAddress > commandEndAddress)
                        {
                            continue;
                        }
                        var clean = operation == MaintenanceOperation.CleanRange
                            || operation
                                == MaintenanceOperation.CleanInvalidateRange;
                        var invalidate = operation
                                == MaintenanceOperation.InvalidateRange
                            || operation
                                == MaintenanceOperation.CleanInvalidateRange;
                        if(clean && line.Dirty)
                        {
                            if(TryWriteBackLineLocked(line))
                            {
                                line.Dirty = false;
                            }
                        }
                        if(invalidate)
                        {
                            ClearLine(line);
                        }
                    }
                }
            }

            private CacheLine FillLineLocked(uint lineAddress,
                uint backingLineAddress, bool privileged)
            {
                var set = SetIndex(lineAddress);
                var way = SelectFillWayLocked(set);
                var line = lines[way, set];
                if(line.Valid)
                {
                    evictionCount++;
                    if(line.Dirty)
                    {
                        TryWriteBackLineLocked(line);
                    }
                }

                ClearLine(line);
                var fetched = new uint[WordsPerLine];
                try
                {
                    for(var word = 0; word < WordsPerLine; word++)
                    {
                        fetched[word] = ReadBackingLocked(
                            backingLineAddress + (uint)(word * 4), 4);
                    }
                }
                catch
                {
                    ClearLine(line);
                    throw;
                }
                for(var word = 0; word < WordsPerLine; word++)
                {
                    var value = fetched[word];
                    var offset = word * 4;
                    line.Data[offset] = (byte)value;
                    line.Data[offset + 1] = (byte)(value >> 8);
                    line.Data[offset + 2] = (byte)(value >> 16);
                    line.Data[offset + 3] = (byte)(value >> 24);
                }
                line.Valid = true;
                line.Dirty = false;
                line.Privileged = privileged;
                line.LineAddress = lineAddress;
                line.BackingLineAddress = backingLineAddress;
                nextVictim[set] = (byte)(way ^ 1);
                fillTimingApproximationCount++;
                physicalLineApproximationCount++;
                return line;
            }

            private int SelectFillWayLocked(int set)
            {
                for(var way = 0; way < WayCount; way++)
                {
                    if(!lines[way, set].Valid)
                    {
                        nextVictim[set] = (byte)(way ^ 1);
                        // The public RM specifies pLRU-t, but not its reset
                        // seed or internal refill-buffer tie breaking.
                        replacementApproximationCount++;
                        return way;
                    }
                }
                replacementApproximationCount++;
                return nextVictim[set];
            }

            private bool TryWriteBackLineLocked(CacheLine line)
            {
                try
                {
                    for(var word = 0; word < WordsPerLine; word++)
                    {
                        var offset = word * 4;
                        var value = (uint)(line.Data[offset]
                            | (line.Data[offset + 1] << 8)
                            | (line.Data[offset + 2] << 16)
                            | (line.Data[offset + 3] << 24));
                        WriteBackingLocked(
                            line.BackingLineAddress + (uint)offset, 4, value);
                    }
                    writebackCount++;
                    physicalLineApproximationCount++;
                    // Generic SystemBus writes cannot attach the saved HPROT
                    // privilege bit. Count every self-generated writeback.
                    privilegeAttributeApproximationCount++;
                    return true;
                }
                catch(Exception exception)
                {
                    errorFlag = true;
                    owner.Log(LogLevel.Warning,
                        "DCACHE1 self-generated writeback failed: {0}",
                        exception.Message);
                    UpdateInterruptLocked();
                    return false;
                }
            }

            private CacheLine FindLineLocked(uint lineAddress)
            {
                var set = SetIndex(lineAddress);
                for(var way = 0; way < WayCount; way++)
                {
                    var line = lines[way, set];
                    if(line.Valid && line.LineAddress == lineAddress)
                    {
                        nextVictim[set] = (byte)(way ^ 1);
                        return line;
                    }
                }
                return null;
            }

            private uint ReadBackingLocked(uint address, int width)
            {
                busStallApproximationCount++;
                switch(width)
                {
                case 1:
                    return bus.ReadByte(address, owner);
                case 2:
                    return bus.ReadWord(address, owner);
                case 4:
                    return bus.ReadDoubleWord(address, owner);
                default:
                    throw new ArgumentOutOfRangeException(nameof(width));
                }
            }

            private void WriteBackingLocked(uint address, int width,
                uint value)
            {
                busStallApproximationCount++;
                switch(width)
                {
                case 1:
                    bus.WriteByte(address, (byte)value, owner);
                    break;
                case 2:
                    bus.WriteWord(address, (ushort)value, owner);
                    break;
                case 4:
                    bus.WriteDoubleWord(address, value, owner);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(width));
                }
            }

            private bool ValidateDataAccessLocked(uint address, int width)
            {
                if((width != 1 && width != 2 && width != 4)
                    || (address & (uint)(width - 1)) != 0
                    || (address & LineOffsetMask) + width > LineSize)
                {
                    dataPortRejectedAccessCount++;
                    return false;
                }
                return true;
            }

            private bool AuthorizeRegisterAccessLocked(bool secure,
                bool privileged)
            {
                if(accessController == null
                    || accessController.CanAccessPeripheral(
                        Dcache1AttributeInput, secure, privileged))
                {
                    return true;
                }
                illegalRegisterAccessCount++;
                if(violationController != null)
                {
                    violationController.ReportIllegalAccess(
                        Dcache1IllegalAccessEventInput);
                }
                return false;
            }

            private void CountReadMonitorLocked(bool hit)
            {
                if(hit)
                {
                    if((control & ControlReadHitEnable) != 0
                        && (control & ControlReadHitReset) == 0)
                    {
                        readHitMonitor = SaturatingIncrement(readHitMonitor,
                            UInt32.MaxValue);
                    }
                }
                else if((control & ControlReadMissEnable) != 0
                    && (control & ControlReadMissReset) == 0)
                {
                    readMissMonitor = SaturatingIncrement(readMissMonitor,
                        UInt16.MaxValue);
                }
            }

            private void CountWriteMonitorLocked(bool hit)
            {
                if(hit)
                {
                    if((control & ControlWriteHitEnable) != 0
                        && (control & ControlWriteHitReset) == 0)
                    {
                        writeHitMonitor = SaturatingIncrement(writeHitMonitor,
                            UInt32.MaxValue);
                    }
                }
                else if((control & ControlWriteMissEnable) != 0
                    && (control & ControlWriteMissReset) == 0)
                {
                    writeMissMonitor = SaturatingIncrement(writeMissMonitor,
                        UInt16.MaxValue);
                }
            }

            private void TrackEs0499ReadLocked(uint address)
            {
                if(!es0499Armed)
                {
                    return;
                }
                var lineAddress = address & ~LineOffsetMask;
                if(lineAddress == stopEntryLine)
                {
                    es0499UnrepresentableCorruptionCount++;
                }
                // The erratum identifies the first post-exit access. Its
                // corrupt bit pattern is undocumented, so never invent one.
                es0499Armed = false;
            }

            private uint StatusValueLocked()
            {
                var result = 0U;
                if(busyFull) result |= FlagBusy;
                if(busyEndFlag) result |= FlagBusyEnd;
                if(errorFlag) result |= FlagError;
                if(busyCommand) result |= FlagBusyCommand;
                if(commandEndFlag) result |= FlagCommandEnd;
                return result;
            }

            private void UpdateInterruptLocked()
            {
                if(!clockEnabled || resetAsserted)
                {
                    IRQ.Set(false);
                    return;
                }
                IRQ.Set((busyEndFlag
                        && (interruptEnable & InterruptBusyEnd) != 0)
                    || (errorFlag
                        && (interruptEnable & InterruptError) != 0)
                    || (commandEndFlag
                        && (interruptEnable & InterruptCommandEnd) != 0));
            }

            private bool BusAccessibleLocked()
            {
                return clockEnabled && !resetAsserted;
            }

            private bool EnabledLocked()
            {
                return (control & ControlEnable) != 0;
            }

            private void StopMaintenanceLocked()
            {
                maintenanceTimer.Enabled = false;
                maintenanceTimer.ClearInterrupt();
                pendingOperation = MaintenanceOperation.None;
            }

            private void InvalidateAllLocked()
            {
                for(var way = 0; way < WayCount; way++)
                {
                    for(var set = 0; set < SetCount; set++)
                    {
                        ClearLine(lines[way, set]);
                    }
                }
            }

            private uint CountLinesLocked(bool dirtyOnly)
            {
                var count = 0U;
                for(var way = 0; way < WayCount; way++)
                {
                    for(var set = 0; set < SetCount; set++)
                    {
                        var line = lines[way, set];
                        if(line.Valid && (!dirtyOnly || line.Dirty))
                        {
                            count++;
                        }
                    }
                }
                return count;
            }

            private void ClearApproximationCountersLocked()
            {
                replacementApproximationCount = 0;
                fillTimingApproximationCount = 0;
                busStallApproximationCount = 0;
                physicalLineApproximationCount = 0;
                maintenanceTimingApproximationCount = 0;
                maintenanceInterleavingApproximationCount = 0;
                privilegeAttributeApproximationCount = 0;
                es0499UnrepresentableCorruptionCount = 0;
            }

            private static int SetIndex(uint lineAddress)
            {
                return (int)((lineAddress >> LineOffsetBits)
                    & (SetCount - 1));
            }

            private static uint ReadLineValue(CacheLine line, int offset,
                int width)
            {
                var result = 0U;
                for(var index = 0; index < width; index++)
                {
                    result |= (uint)line.Data[offset + index] << (8 * index);
                }
                return result;
            }

            private static void WriteLineValue(CacheLine line, int offset,
                int width, uint value)
            {
                for(var index = 0; index < width; index++)
                {
                    line.Data[offset + index] = (byte)(value >> (8 * index));
                }
            }

            private static void ClearLine(CacheLine line)
            {
                line.Valid = false;
                line.Dirty = false;
                line.Privileged = false;
                line.LineAddress = 0;
                line.BackingLineAddress = 0;
                Array.Clear(line.Data, 0, line.Data.Length);
            }

            private static uint SaturatingIncrement(uint value, uint maximum)
            {
                return value < maximum ? value + 1U : maximum;
            }

            private sealed class CacheLine
            {
                public readonly byte[] Data = new byte[LineSize];
                public bool Valid;
                public bool Dirty;
                public bool Privileged;
                public uint LineAddress;
                public uint BackingLineAddress;
            }

            private enum MaintenanceOperation
            {
                None,
                ResetInvalidate,
                FullInvalidate,
                CleanRange,
                InvalidateRange,
                CleanInvalidateRange,
            }

            private readonly object locker = new object();
            private readonly STM32U5_DCACHE owner;
            private readonly IBusController bus;
            private readonly LimitTimer maintenanceTimer;
            private readonly STM32U5_GTZC_TZSC accessController;
            private readonly STM32U5_GTZC_TZIC violationController;
            private readonly CacheLine[,] lines;
            private readonly byte[] nextVictim;

            private ulong hclkFrequency;
            private bool clockEnabled;
            private bool resetAsserted;
            private uint control;
            private uint interruptEnable;
            private uint commandStartAddress;
            private uint commandEndAddress;
            private uint readHitMonitor;
            private uint readMissMonitor;
            private uint writeHitMonitor;
            private uint writeMissMonitor;
            private bool busyFull;
            private bool busyCommand;
            private bool busyEndFlag;
            private bool errorFlag;
            private bool commandEndFlag;
            private bool disableInvalidatePending;
            private MaintenanceOperation pendingOperation;
            private ulong scheduledHClockCycles;
            private ulong totalScheduledHClockCycles;
            private bool hasLastAccessedLine;
            private uint lastAccessedLine;
            private bool stopEntryLineValid;
            private uint stopEntryLine;
            private bool es0499Armed;

            private ulong evictionCount;
            private ulong writebackCount;
            private ulong illegalRegisterAccessCount;
            private ulong rejectedCommandCount;
            private ulong unsupportedRegisterAccessCount;
            private ulong clockGatedAccessCount;
            private ulong busyCacheableRejectCount;
            private ulong dataPortRejectedAccessCount;
            private ulong replacementApproximationCount;
            private ulong fillTimingApproximationCount;
            private ulong busStallApproximationCount;
            private ulong physicalLineApproximationCount;
            private ulong maintenanceTimingApproximationCount;
            private ulong maintenanceInterleavingApproximationCount;
            private ulong privilegeAttributeApproximationCount;
            private ulong es0499UnrepresentableCorruptionCount;

            private const int WayCount = 2;
            private const int SetCount = 128;
            private const int LineSize = 16;
            private const int WordsPerLine = LineSize / 4;
            private const int LineOffsetBits = 4;
            private const uint LineOffsetMask = LineSize - 1;
            private const ulong TagScanCycles = SetCount;

            private const uint ControlEnable = 1U << 0;
            private const uint ControlInvalidate = 1U << 1;
            private const int ControlCommandShift = 8;
            private const uint ControlCommandMask = 7U << ControlCommandShift;
            private const uint ControlStartCommand = 1U << 11;
            private const uint ControlReadHitEnable = 1U << 16;
            private const uint ControlReadMissEnable = 1U << 17;
            private const uint ControlReadHitReset = 1U << 18;
            private const uint ControlReadMissReset = 1U << 19;
            private const uint ControlWriteHitEnable = 1U << 20;
            private const uint ControlWriteMissEnable = 1U << 21;
            private const uint ControlWriteHitReset = 1U << 22;
            private const uint ControlWriteMissReset = 1U << 23;
            private const uint ControlBurst = 1U << 31;
            private const uint ControlMonitorMask = 0x00FF0000U;
            private const uint ControlReadableMask = ControlBurst
                | ControlMonitorMask | ControlCommandMask | ControlEnable;

            private const uint FlagBusy = 1U << 0;
            private const uint FlagBusyEnd = 1U << 1;
            private const uint FlagError = 1U << 2;
            private const uint FlagBusyCommand = 1U << 3;
            private const uint FlagCommandEnd = 1U << 4;
            private const uint InterruptBusyEnd = 1U << 1;
            private const uint InterruptError = 1U << 2;
            private const uint InterruptCommandEnd = 1U << 4;
            private const uint InterruptEnableMask = InterruptBusyEnd
                | InterruptError | InterruptCommandEnd;
            private const uint CommandAddressMask = 0xFFFFFFF0U;

            // CFGR3 and TZIC IER3/SR3/FCR3 are both zero-based word index 2.
            private const int Dcache1AttributeInput = 2 * 32 + 7;
            private const int Dcache1IllegalAccessEventInput = 2 * 32 + 7;
        }

        private readonly IBusController sysbus;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
        private readonly DCACHEState state;

        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;
        private const long RegisterWindowSize = 0x400;
        private const long ControlOffset = 0x000;
        private const long StatusOffset = 0x004;
        private const long InterruptEnableOffset = 0x008;
        private const long FlagClearOffset = 0x00C;
        private const long ReadHitMonitorOffset = 0x010;
        private const long ReadMissMonitorOffset = 0x014;
        private const long WriteHitMonitorOffset = 0x020;
        private const long WriteMissMonitorOffset = 0x024;
        private const long CommandStartAddressOffset = 0x028;
        private const long CommandEndAddressOffset = 0x02C;
    }

    // A cacheable SystemBus aperture. cachedAddressBase is the address seen by
    // software/tags/maintenance commands; backingAddressBase is where the real
    // storage peripheral is registered. This split avoids two peripherals at
    // one Renode address while retaining the architecturally visible address.
    public sealed class STM32U5_DCACHEPort : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_DCACHEPort(IMachine machine, STM32U5_DCACHE dcache,
            uint cachedAddressBase, uint backingAddressBase,
            long size = 0x1000, bool cacheable = true,
            bool writeBack = true, bool secureAccess = true,
            bool privilegedAccess = true)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(dcache == null)
            {
                throw new ArgumentNullException(nameof(dcache));
            }
            if(size <= 0 || (cachedAddressBase & 0xFU) != 0
                || (backingAddressBase & 0xFU) != 0
                || (ulong)cachedAddressBase + (ulong)size > 0x100000000UL
                || (ulong)backingAddressBase + (ulong)size > 0x100000000UL)
            {
                throw new ConstructionException(
                    "DCACHE data aperture bases must be 16-byte aligned and "
                    + "the range must fit in the 32-bit address space");
            }
            // DCACHE1 physically sees only the U575 external-RAM window.
            if(cachedAddressBase < ExternalRamBase
                || (ulong)cachedAddressBase + (ulong)size - 1
                    > ExternalRamEnd)
            {
                throw new ConstructionException(
                    "STM32U575 DCACHE1 caches only 0x60000000..0xAFFFFFFF");
            }
            this.dcache = dcache;
            this.cachedAddressBase = cachedAddressBase;
            this.backingAddressBase = backingAddressBase;
            this.size = size;
            this.cacheable = cacheable;
            this.writeBack = writeBack;
            this.secureAccess = secureAccess;
            this.privilegedAccess = privilegedAccess;
            sysbus = machine.GetSystemBus(this);
        }

        public byte ReadByte(long offset)
        {
            return (byte)Read(offset, 1);
        }

        public ushort ReadWord(long offset)
        {
            return (ushort)Read(offset, 2);
        }

        public uint ReadDoubleWord(long offset)
        {
            return Read(offset, 4);
        }

        public void WriteByte(long offset, byte value)
        {
            Write(offset, 1, value);
        }

        public void WriteWord(long offset, ushort value)
        {
            Write(offset, 2, value);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Write(offset, 4, value);
        }

        public void Reset()
        {
            // The aperture owns no state; the physical control model resets it.
        }

        public bool Cacheable => cacheable;
        public bool WriteBack => writeBack;
        public uint CachedAddressBase => cachedAddressBase;
        public uint BackingAddressBase => backingAddressBase;
        public long Size => size;

        private uint Read(long offset, int width)
        {
            if(!ValidateOffset(offset, width))
            {
                dcache.RejectDataPortAccess();
                this.NoisyLog("Invalid DCACHE aperture read at 0x{0:X}",
                    offset);
                return 0;
            }
            GetTransactionAttributes(out var secure, out var privileged);
            return dcache.ReadDataPort(
                cachedAddressBase + (uint)offset,
                backingAddressBase + (uint)offset,
                width, cacheable, writeBack, secure, privileged);
        }

        private void Write(long offset, int width, uint value)
        {
            if(!ValidateOffset(offset, width))
            {
                dcache.RejectDataPortAccess();
                this.NoisyLog("Invalid DCACHE aperture write at 0x{0:X}",
                    offset);
                return;
            }
            GetTransactionAttributes(out var secure, out var privileged);
            dcache.WriteDataPort(
                cachedAddressBase + (uint)offset,
                backingAddressBase + (uint)offset,
                width, value, cacheable, writeBack, secure, privileged);
        }

        private bool ValidateOffset(long offset, int width)
        {
            return offset >= 0 && offset <= size - width
                && (offset & (width - 1)) == 0;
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
            secure = secureAccess;
            privileged = privilegedAccess;
        }

        private readonly IBusController sysbus;
        private readonly STM32U5_DCACHE dcache;
        private readonly uint cachedAddressBase;
        private readonly uint backingAddressBase;
        private readonly long size;
        private readonly bool cacheable;
        private readonly bool writeBack;
        private readonly bool secureAccess;
        private readonly bool privilegedAccess;

        private const uint ExternalRamBase = 0x60000000U;
        private const ulong ExternalRamEnd = 0xAFFFFFFFUL;
    }
}
