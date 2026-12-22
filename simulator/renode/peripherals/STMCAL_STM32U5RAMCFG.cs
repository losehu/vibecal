// STM32U575 RAM configuration controller behavioral model.
//
// This model follows RM0456 rev. 7 chapter 6 and the exact STM32U575 CMSIS
// memory map.  One physical controller is shared by Secure and Non-secure
// frontends.  Software erase is a real SystemBus write to the mapped SRAM,
// after exactly one virtual HCLK cycle per 32-bit word as specified by
// RM0456; no firmware variable or CPU register is patched.
//
// Public documentation does not disclose the SRAM ECC codeword layout,
// internal fault-injection circuitry, concurrent erase arbitration, PVT
// access time, or AHB stall implementation.  Those boundaries are rejected
// and counted instead of being advertised as successful cycle-accurate
// behavior.  ReportSingle/DoubleEccDetection are post-decoder hardware event
// inputs for a future ECC-capable SRAM backend; they are not guest-visible
// error-injection registers and never synthesize a codeword fault.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_RAMCFG : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ISTM32U5HClockConsumer
    {
        public STM32U5_RAMCFG(IMachine machine, bool secureAlias = true,
            bool privilegedAccess = true, ulong hclkFrequency = 160000000,
            bool clockEnabled = false, bool secureOnly = false,
            bool privilegedOnly = false, bool sram2EccOption = false,
            bool sram3EccOption = false, bool backupSramEccOption = false,
            STM32U5_RAMCFG sharedRamcfg = null,
            ISTM32U5HClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;

            if(sharedRamcfg != null)
            {
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 RAMCFG may register an "
                        + "HCLK provider");
                }
                state = sharedRamcfg.state;
                return;
            }

            if(clockProvider != null)
            {
                hclkFrequency = clockProvider.GetHClockFrequency();
            }
            if(hclkFrequency == 0)
            {
                throw new ConstructionException(
                    "STM32U5 RAMCFG HCLK frequency must be greater than zero");
            }
            state = new PhysicalState(machine, this, hclkFrequency,
                clockEnabled, secureOnly, privilegedOnly,
                sram2EccOption, sram3EccOption, backupSramEccOption);
            if(clockProvider != null)
            {
                clockProvider.RegisterHClockConsumer(this);
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            return state.Read(offset, secureAlias, privilegedAccess);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            state.Write(offset, value, secureAlias, privilegedAccess);
        }

        public void Reset()
        {
            state.Reset();
        }

        public void OnGPIO(int number, bool value)
        {
            switch(number)
            {
            case ClockEnableInputValue:
                state.SetClockEnabled(value);
                break;
            case ResetInputValue:
                state.SetReset(value);
                break;
            case SecureAttributionInputValue:
                state.SetSecureOnly(value);
                break;
            case PrivilegedAttributionInputValue:
                state.SetPrivilegedOnly(value);
                break;
            default:
                state.RecordUnsupportedSignal();
                break;
            }
        }

        public void SetClockEnabled(bool enabled) =>
            state.SetClockEnabled(enabled);
        public void SetReset(bool asserted) => state.SetReset(asserted);
        public void SetSecureOnly(bool enabled) => state.SetSecureOnly(enabled);
        public void SetPrivilegedOnly(bool enabled) =>
            state.SetPrivilegedOnly(enabled);
        public void SetHClockFrequency(ulong frequency) =>
            state.SetHClockFrequency(frequency);

        void ISTM32U5HClockConsumer.UpdateHClockFrequency(ulong frequency)
        {
            state.SetHClockFrequency(frequency);
        }

        // These are post-ECC-decoder event inputs.  A memory backend reports
        // an already detected error; RAMCFG then applies its documented flag,
        // address-latch, IRQ/NMI and clear semantics.
        public bool ReportSingleEccDetection(int memory, uint address) =>
            state.ReportEccDetection(memory, address, false);
        public bool ReportDoubleEccDetection(int memory, uint address) =>
            state.ReportEccDetection(memory, address, true);

        // Explicit refusals for information absent from public U575 material.
        public bool RejectUnknownEccCodewordInjection(int memory,
            uint address, uint xorMask) =>
            state.RejectUnknownEccCodewordInjection(memory, address, xorMask);
        public bool RejectParityFault(int memory, uint address) =>
            state.RejectParityFault(memory, address);
        public bool RejectPvtTimingRequest(int voltageMillivolts,
            int temperatureCelsius) =>
            state.RejectPvtTimingRequest(voltageMillivolts,
                temperatureCelsius);
        public bool RejectConcurrentEraseArbitrationRequest() =>
            state.RejectConcurrentEraseArbitrationRequest();

        public bool IsSram2PageWriteProtected(int page) =>
            state.IsSram2PageWriteProtected(page);
        public bool IsSram2WriteAllowed(ulong address) =>
            state.IsSram2WriteAllowed(address);
        public bool IsEraseBusy(int memory) => state.IsEraseBusy(memory);
        public ulong GetScheduledEraseHClockCycles(int memory) =>
            state.GetScheduledEraseHClockCycles(memory);
        public ulong GetMemorySize(int memory) =>
            state.GetMemorySize(memory);
        public ulong GetMemoryNonSecureBase(int memory) =>
            state.GetMemoryNonSecureBase(memory);
        public ulong GetMemorySecureBase(int memory) =>
            state.GetMemorySecureBase(memory);

        public GPIO IRQ => state.IRQ;
        public GPIO NMI => state.NMI;
        public GPIO SecurityIllegalAccess => state.SecurityIllegalAccess;
        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public bool GetClockEnabled() => state.ClockEnabled;
        public bool GetResetAsserted() => state.ResetAsserted;
        public bool GetSecureOnly() => state.SecureOnly;
        public bool GetPrivilegedOnly() => state.PrivilegedOnly;
        public ulong GetHClockFrequency() => state.HClockFrequency;

        public ulong GetCompletedEraseCount() => state.CompletedEraseCount;
        public ulong GetSystemBusEraseByteCount() =>
            state.SystemBusEraseByteCount;
        public ulong GetTotalScheduledEraseHClockCycles() =>
            state.TotalScheduledEraseHClockCycles;
        public ulong GetClockGatedAccessCount() =>
            state.ClockGatedAccessCount;
        public ulong GetSecurityViolationCount() =>
            state.SecurityViolationCount;
        public ulong GetPrivilegeViolationCount() =>
            state.PrivilegeViolationCount;
        public ulong GetUnsupportedRegisterAccessCount() =>
            state.UnsupportedRegisterAccessCount;
        public ulong GetReservedBitWriteCount() =>
            state.ReservedBitWriteCount;
        public ulong GetUnsupportedSignalCount() =>
            state.UnsupportedSignalCount;
        public ulong GetEraseKeyFailureCount() =>
            state.EraseKeyFailureCount;
        public ulong GetEraseLockedWriteCount() =>
            state.EraseLockedWriteCount;
        public ulong GetEccKeyFailureCount() => state.EccKeyFailureCount;
        public ulong GetEccLockedWriteCount() => state.EccLockedWriteCount;
        public ulong GetSetOnlyLockViolationCount() =>
            state.SetOnlyLockViolationCount;
        public ulong GetUnmappedMemoryEraseRejectCount() =>
            state.UnmappedMemoryEraseRejectCount;
        public ulong GetBusyEraseRejectCount() =>
            state.BusyEraseRejectCount;
        public ulong GetConcurrentEraseRejectCount() =>
            state.ConcurrentEraseRejectCount;
        public ulong GetAcceptedExternalEccEventCount() =>
            state.AcceptedExternalEccEventCount;
        public ulong GetRejectedEccEventCount() =>
            state.RejectedEccEventCount;
        public ulong GetUnknownEccCodewordRejectCount() =>
            state.UnknownEccCodewordRejectCount;
        public ulong GetParityFaultRejectCount() =>
            state.ParityFaultRejectCount;
        public ulong GetPvtTimingRejectCount() =>
            state.PvtTimingRejectCount;
        public ulong GetArbitrationModelRejectCount() =>
            state.ArbitrationModelRejectCount;
        public ulong GetEccEnableTimingApproximationCount() =>
            state.EccEnableTimingApproximationCount;
        public ulong GetRepeatedEccFlagSuppressCount() =>
            state.RepeatedEccFlagSuppressCount;

        public int ClockEnableInput => ClockEnableInputValue;
        public int ResetInput => ResetInputValue;
        public int SecureAttributionInput => SecureAttributionInputValue;
        public int PrivilegedAttributionInput =>
            PrivilegedAttributionInputValue;
        public long RccResetOffset => 0x60;
        public uint RccResetMask => 1U << 17;
        public long RccEnableOffset => 0x88;
        public uint RccEnableMask => 1U << 17;
        public long RccSleepEnableOffset => 0xB0;
        public uint RccSleepEnableMask => 1U << 17;
        public uint ProductionIrqNumber => 5U;
        public ulong ExpectedNonSecureBase => NonSecurePeripheralBase;
        public ulong ExpectedSecureBase => SecurePeripheralBase;
        public long Size => RegisterWindowSize;

        public bool SupportsSoftwareErase() => true;
        public bool SupportsEccStatusAndInterrupts() => true;
        public bool SupportsRamcfgParity() => false;
        public bool SupportsAutomaticEccCodewordDetection() => false;
        public bool EnforcesSram2WritesInMappedMemoryBackend() => false;
        public bool UsesSystemBusForErase() => true;
        public bool UsesVirtualTime() => true;
        public bool IsPublicEraseDurationCycleAccurate() => true;
        public bool IsCycleAccurate() => false;
        public string GetFidelityStatus() =>
            "behavioral-partial: exact U575 register/key/flag/IRQ semantics "
            + "and public one-HCLK-per-word erase duration; ECC codeword "
            + "decoder, SRAM2 target-side write blocking, AHB stalls, "
            + "concurrent arbitration and PVT timing are explicit gaps";
        public string GetEraseTimingModel() =>
            "virtual HCLK: SRAM1=49152, SRAM2=16384, SRAM3=131072, "
            + "SRAM4=4096 and BKPSRAM=512 cycles; clock gating pauses";
        public string GetEccBoundary() =>
            "SRAM2/SRAM3/BKPSRAM post-decoder events implement flags, "
            + "ALE address latching, IRQ/NMI and W1C; undocumented SECDED "
            + "codeword generation and physical fault injection are rejected";

        private sealed class PhysicalState
        {
            public PhysicalState(IMachine machine, STM32U5_RAMCFG owner,
                ulong hclkFrequency, bool clockEnabled, bool secureOnly,
                bool privilegedOnly, bool sram2EccOption,
                bool sram3EccOption, bool backupSramEccOption)
            {
                this.owner = owner;
                bus = machine.GetSystemBus(owner);
                this.hclkFrequency = hclkFrequency;
                this.clockEnabled = clockEnabled;
                this.secureOnly = secureOnly;
                this.privilegedOnly = privilegedOnly;
                memories = new MemoryState[MemoryCount];
                memories[0] = NewMemory(machine, 1, "sram1",
                    0x20000000UL, 0x30000000UL, 0x30000U, false, false);
                memories[1] = NewMemory(machine, 2, "sram2",
                    0x20030000UL, 0x30030000UL, 0x10000U, true,
                    sram2EccOption);
                memories[2] = NewMemory(machine, 3, "sram3",
                    0x20040000UL, 0x30040000UL, 0x80000U, true,
                    sram3EccOption);
                memories[3] = NewMemory(machine, 4, "sram4",
                    0x28000000UL, 0x38000000UL, 0x04000U, false, false);
                memories[4] = NewMemory(machine, 5, "bkpsram",
                    0x40036400UL, 0x50036400UL, 0x00800U, true,
                    backupSramEccOption);
                IRQ = new GPIO();
                NMI = new GPIO();
                SecurityIllegalAccess = new GPIO();
                Reset();
            }

            public uint Read(long offset, bool secure, bool privileged)
            {
                lock(locker)
                {
                    if(!CanAccessLocked(secure, privileged))
                    {
                        return 0;
                    }
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return 0;
                    }
                    if(!TryDecodeOffset(offset, out var memory,
                        out var registerOffset))
                    {
                        UnsupportedRegisterAccessCount++;
                        return 0;
                    }
                    return ReadRegisterLocked(memory, registerOffset);
                }
            }

            public void Write(long offset, uint value, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!CanAccessLocked(secure, privileged))
                    {
                        return;
                    }
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return;
                    }
                    if(!TryDecodeOffset(offset, out var memory,
                        out var registerOffset))
                    {
                        UnsupportedRegisterAccessCount++;
                        return;
                    }
                    WriteRegisterLocked(memory, registerOffset, value);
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

            public void SetClockEnabled(bool enabled)
            {
                lock(locker)
                {
                    clockEnabled = enabled;
                    foreach(var memory in memories)
                    {
                        memory.EraseOperation.SetClockEnabled(
                            enabled && !resetAsserted);
                    }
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
                    resetAsserted = asserted;
                    if(asserted)
                    {
                        ResetRegistersLocked(false);
                    }
                }
            }

            public void SetSecureOnly(bool enabled)
            {
                lock(locker)
                {
                    secureOnly = enabled;
                }
            }

            public void SetPrivilegedOnly(bool enabled)
            {
                lock(locker)
                {
                    privilegedOnly = enabled;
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
                    foreach(var memory in memories)
                    {
                        memory.EraseOperation.UpdateFrequency(frequency);
                    }
                }
            }

            public bool ReportEccDetection(int memoryNumber, uint address,
                bool doubleError)
            {
                lock(locker)
                {
                    if(!TryGetMemory(memoryNumber, out var memory)
                        || !memory.HasEcc || !memory.EccEnabled)
                    {
                        RejectedEccEventCount++;
                        return false;
                    }
                    var flag = doubleError ? DoubleErrorFlag
                        : SingleErrorFlag;
                    if((memory.InterruptStatus & flag) != 0)
                    {
                        RepeatedEccFlagSuppressCount++;
                        return false;
                    }
                    memory.InterruptStatus |= flag;
                    if(memory.AddressLatchEnabled)
                    {
                        if(doubleError
                            && (memory.InterruptEnable
                                & (DoubleErrorInterruptEnable
                                    | DoubleErrorNmiEnable)) != 0)
                        {
                            memory.DoubleErrorAddress = address;
                        }
                        else if(!doubleError
                            && (memory.InterruptEnable
                                & SingleErrorInterruptEnable) != 0)
                        {
                            memory.SingleErrorAddress = address;
                        }
                    }
                    AcceptedExternalEccEventCount++;
                    UpdateOutputsLocked();
                    return true;
                }
            }

            public bool RejectUnknownEccCodewordInjection(int memory,
                uint address, uint xorMask)
            {
                lock(locker)
                {
                    UnknownEccCodewordRejectCount++;
                    return false;
                }
            }

            public bool RejectParityFault(int memory, uint address)
            {
                lock(locker)
                {
                    ParityFaultRejectCount++;
                    return false;
                }
            }

            public bool RejectPvtTimingRequest(int voltageMillivolts,
                int temperatureCelsius)
            {
                lock(locker)
                {
                    PvtTimingRejectCount++;
                    return false;
                }
            }

            public bool RejectConcurrentEraseArbitrationRequest()
            {
                lock(locker)
                {
                    ArbitrationModelRejectCount++;
                    return false;
                }
            }

            public bool IsSram2PageWriteProtected(int page)
            {
                if(page < 0 || page >= 64)
                {
                    throw new ArgumentOutOfRangeException(nameof(page));
                }
                lock(locker)
                {
                    return page < 32
                        ? (memories[1].WriteProtection1
                            & (1U << page)) != 0
                        : (memories[1].WriteProtection2
                            & (1U << (page - 32))) != 0;
                }
            }

            public bool IsSram2WriteAllowed(ulong address)
            {
                if(address >= memories[1].SecureBase
                    && address < memories[1].SecureBase + memories[1].Size)
                {
                    address -= memories[1].SecureBase;
                }
                else if(address >= memories[1].NonSecureBase
                    && address < memories[1].NonSecureBase
                        + memories[1].Size)
                {
                    address -= memories[1].NonSecureBase;
                }
                else
                {
                    return false;
                }
                return !IsSram2PageWriteProtected((int)(address / 1024));
            }

            public bool IsEraseBusy(int memoryNumber)
            {
                lock(locker)
                {
                    return TryGetMemory(memoryNumber, out var memory)
                        && memory.EraseOperation.Busy;
                }
            }

            public ulong GetScheduledEraseHClockCycles(int memoryNumber)
            {
                lock(locker)
                {
                    if(!TryGetMemory(memoryNumber, out var memory))
                    {
                        return 0;
                    }
                    return memory.ScheduledEraseCycles;
                }
            }

            public ulong GetMemorySize(int memoryNumber)
            {
                lock(locker)
                {
                    return TryGetMemory(memoryNumber, out var memory)
                        ? memory.Size : 0;
                }
            }

            public ulong GetMemoryNonSecureBase(int memoryNumber)
            {
                lock(locker)
                {
                    return TryGetMemory(memoryNumber, out var memory)
                        ? memory.NonSecureBase : 0;
                }
            }

            public ulong GetMemorySecureBase(int memoryNumber)
            {
                lock(locker)
                {
                    return TryGetMemory(memoryNumber, out var memory)
                        ? memory.SecureBase : 0;
                }
            }

            public void RecordUnsupportedSignal()
            {
                lock(locker)
                {
                    UnsupportedSignalCount++;
                }
            }

            public GPIO IRQ { get; }
            public GPIO NMI { get; }
            public GPIO SecurityIllegalAccess { get; }
            public bool ClockEnabled { get { lock(locker) return clockEnabled; } }
            public bool ResetAsserted { get { lock(locker) return resetAsserted; } }
            public bool SecureOnly { get { lock(locker) return secureOnly; } }
            public bool PrivilegedOnly { get { lock(locker) return privilegedOnly; } }
            public ulong HClockFrequency { get { lock(locker) return hclkFrequency; } }

            public ulong CompletedEraseCount { get; private set; }
            public ulong SystemBusEraseByteCount { get; private set; }
            public ulong TotalScheduledEraseHClockCycles { get; private set; }
            public ulong ClockGatedAccessCount { get; private set; }
            public ulong SecurityViolationCount { get; private set; }
            public ulong PrivilegeViolationCount { get; private set; }
            public ulong UnsupportedRegisterAccessCount { get; private set; }
            public ulong ReservedBitWriteCount { get; private set; }
            public ulong UnsupportedSignalCount { get; private set; }
            public ulong EraseKeyFailureCount { get; private set; }
            public ulong EraseLockedWriteCount { get; private set; }
            public ulong EccKeyFailureCount { get; private set; }
            public ulong EccLockedWriteCount { get; private set; }
            public ulong SetOnlyLockViolationCount { get; private set; }
            public ulong UnmappedMemoryEraseRejectCount { get; private set; }
            public ulong BusyEraseRejectCount { get; private set; }
            public ulong ConcurrentEraseRejectCount { get; private set; }
            public ulong AcceptedExternalEccEventCount { get; private set; }
            public ulong RejectedEccEventCount { get; private set; }
            public ulong UnknownEccCodewordRejectCount { get; private set; }
            public ulong ParityFaultRejectCount { get; private set; }
            public ulong PvtTimingRejectCount { get; private set; }
            public ulong ArbitrationModelRejectCount { get; private set; }
            public ulong EccEnableTimingApproximationCount { get; private set; }
            public ulong RepeatedEccFlagSuppressCount { get; private set; }

            private MemoryState NewMemory(IMachine machine, int number,
                string name, ulong nonSecureBase, ulong secureBase, uint size,
                bool hasEcc, bool optionEccEnabled)
            {
                var memory = new MemoryState(number, nonSecureBase,
                    secureBase, size, hasEcc, optionEccEnabled);
                memory.EraseOperation = new HclkOperation(this, machine,
                    owner, "ramcfgErase_" + name,
                    () => CompleteErase(number));
                return memory;
            }

            private uint ReadRegisterLocked(MemoryState memory,
                long registerOffset)
            {
                switch(registerOffset)
                {
                case ControlOffset:
                    return memory.WaitStates
                        | (memory.EraseOperation.Busy ? EraseStart : 0U)
                        | (memory.HasEcc && memory.AddressLatchEnabled
                            ? AddressLatchEnable : 0U)
                        | (memory.HasEcc && memory.EccEnabled
                            ? EccEnable : 0U);
                case InterruptStatusOffset:
                    return memory.InterruptStatus
                        | (memory.EraseOperation.Busy ? EraseBusy : 0U);
                case InterruptEnableOffset:
                    if(memory.HasEcc) return memory.InterruptEnable;
                    break;
                case SingleErrorAddressOffset:
                    if(memory.HasEcc) return memory.SingleErrorAddress;
                    break;
                case DoubleErrorAddressOffset:
                    if(memory.HasEcc) return memory.DoubleErrorAddress;
                    break;
                case InterruptClearOffset:
                    if(memory.HasEcc)
                    {
                        return memory.InterruptStatus & ErrorFlags;
                    }
                    break;
                case WriteProtection1Offset:
                    if(memory.Number == 2) return memory.WriteProtection1;
                    break;
                case WriteProtection2Offset:
                    if(memory.Number == 2) return memory.WriteProtection2;
                    break;
                case EccKeyOffset:
                case EraseKeyOffset:
                    // Write-only key registers read as zero.
                    if(registerOffset == EraseKeyOffset || memory.HasEcc)
                    {
                        return 0;
                    }
                    break;
                }
                UnsupportedRegisterAccessCount++;
                return 0;
            }

            private void WriteRegisterLocked(MemoryState memory,
                long registerOffset, uint value)
            {
                switch(registerOffset)
                {
                case ControlOffset:
                    WriteControlLocked(memory, value);
                    return;
                case InterruptEnableOffset:
                    if(memory.HasEcc)
                    {
                        WriteInterruptEnableLocked(memory, value);
                        return;
                    }
                    break;
                case InterruptClearOffset:
                    if(memory.HasEcc)
                    {
                        CountReservedBits(value, ErrorFlags);
                        memory.InterruptStatus &= ~(value & ErrorFlags);
                        UpdateOutputsLocked();
                        return;
                    }
                    break;
                case WriteProtection1Offset:
                    if(memory.Number == 2)
                    {
                        memory.WriteProtection1 |= value;
                        return;
                    }
                    break;
                case WriteProtection2Offset:
                    if(memory.Number == 2)
                    {
                        memory.WriteProtection2 |= value;
                        return;
                    }
                    break;
                case EccKeyOffset:
                    if(memory.HasEcc)
                    {
                        WriteEccKeyLocked(memory, value);
                        return;
                    }
                    break;
                case EraseKeyOffset:
                    WriteEraseKeyLocked(memory, value);
                    return;
                case InterruptStatusOffset:
                case SingleErrorAddressOffset:
                case DoubleErrorAddressOffset:
                    UnsupportedRegisterAccessCount++;
                    return;
                }
                UnsupportedRegisterAccessCount++;
            }

            private void WriteControlLocked(MemoryState memory, uint value)
            {
                var mask = WaitStateMask | EraseStart;
                if(memory.HasEcc)
                {
                    mask |= AddressLatchEnable | EccEnable;
                }
                CountReservedBits(value, mask);
                memory.WaitStates = value & WaitStateMask;
                if(memory.HasEcc)
                {
                    memory.AddressLatchEnabled =
                        (value & AddressLatchEnable) != 0;
                    var requestedEcc = (value & EccEnable) != 0;
                    if(memory.EccEnabled && !requestedEcc)
                    {
                        if(memory.EccUnlocked)
                        {
                            memory.EccEnabled = false;
                        }
                        else
                        {
                            EccLockedWriteCount++;
                        }
                    }
                    else if(!memory.EccEnabled && requestedEcc)
                    {
                        memory.EccEnabled = true;
                        // RM0456 requires polling ECCE, but gives no public
                        // initialization-cycle formula.
                        EccEnableTimingApproximationCount++;
                    }
                    memory.EccUnlocked = false;
                }
                if((value & EraseStart) != 0)
                {
                    if(memory.EraseUnlocked)
                    {
                        StartEraseLocked(memory);
                    }
                    else
                    {
                        EraseLockedWriteCount++;
                    }
                    memory.EraseUnlocked = false;
                }
            }

            private void WriteInterruptEnableLocked(MemoryState memory,
                uint value)
            {
                CountReservedBits(value, InterruptEnableMask);
                var oldNmi = memory.InterruptEnable
                    & DoubleErrorNmiEnable;
                if(oldNmi != 0 && (value & DoubleErrorNmiEnable) == 0)
                {
                    SetOnlyLockViolationCount++;
                }
                memory.InterruptEnable = (value
                    & (SingleErrorInterruptEnable
                        | DoubleErrorInterruptEnable))
                    | oldNmi | (value & DoubleErrorNmiEnable);
                UpdateOutputsLocked();
            }

            private void WriteEccKeyLocked(MemoryState memory, uint value)
            {
                CountReservedBits(value, 0xFFU);
                var key = value & 0xFFU;
                if(memory.EccKeyStage == 0 && key == EccKey1)
                {
                    memory.EccKeyStage = 1;
                    memory.EccUnlocked = false;
                    return;
                }
                if(memory.EccKeyStage == 1 && key == EccKey2)
                {
                    memory.EccKeyStage = 0;
                    memory.EccUnlocked = true;
                    return;
                }
                memory.EccKeyStage = 0;
                memory.EccUnlocked = false;
                EccKeyFailureCount++;
            }

            private void WriteEraseKeyLocked(MemoryState memory, uint value)
            {
                CountReservedBits(value, 0xFFU);
                var key = value & 0xFFU;
                if(memory.EraseKeyStage == 0 && key == EraseKey1)
                {
                    memory.EraseKeyStage = 1;
                    memory.EraseUnlocked = false;
                    return;
                }
                if(memory.EraseKeyStage == 1 && key == EraseKey2)
                {
                    memory.EraseKeyStage = 0;
                    memory.EraseUnlocked = true;
                    return;
                }
                memory.EraseKeyStage = 0;
                memory.EraseUnlocked = false;
                EraseKeyFailureCount++;
            }

            private void StartEraseLocked(MemoryState memory)
            {
                if(memory.EraseOperation.Busy)
                {
                    BusyEraseRejectCount++;
                    return;
                }
                foreach(var other in memories)
                {
                    if(other != memory && other.EraseOperation.Busy)
                    {
                        // The public RM does not specify whether multiple
                        // arrays share an erase engine or how they arbitrate.
                        ConcurrentEraseRejectCount++;
                        return;
                    }
                }
                var first = bus.WhatIsAt(memory.NonSecureBase);
                var last = bus.WhatIsAt(memory.NonSecureBase
                    + memory.Size - 1);
                if(first == null || last == null
                    || !Object.ReferenceEquals(first.Peripheral,
                        last.Peripheral))
                {
                    UnmappedMemoryEraseRejectCount++;
                    return;
                }
                memory.ScheduledEraseCycles = memory.Size / 4U;
                TotalScheduledEraseHClockCycles +=
                    memory.ScheduledEraseCycles;
                memory.EraseOperation.Start(memory.ScheduledEraseCycles);
            }

            private void CompleteErase(int memoryNumber)
            {
                lock(locker)
                {
                    if(!TryGetMemory(memoryNumber, out var memory)
                        || resetAsserted)
                    {
                        return;
                    }
                    // This is intentionally a SystemBus transaction.  The
                    // zero buffer represents the SRAM erase engine's writes,
                    // not a firmware-state or CPU-register shortcut.
                    bus.WriteBytes(memory.ZeroBuffer, memory.NonSecureBase,
                        context: owner);
                    SystemBusEraseByteCount += memory.Size;
                    CompletedEraseCount++;
                }
            }

            private void ResetRegistersLocked(bool resetDiagnostics)
            {
                foreach(var memory in memories)
                {
                    memory.EraseOperation.Cancel();
                    memory.WaitStates = 0;
                    memory.AddressLatchEnabled = false;
                    memory.EccEnabled = memory.OptionEccEnabled;
                    memory.InterruptEnable = 0;
                    memory.InterruptStatus = 0;
                    memory.SingleErrorAddress = 0;
                    memory.DoubleErrorAddress = 0;
                    memory.WriteProtection1 = 0;
                    memory.WriteProtection2 = 0;
                    memory.EccKeyStage = 0;
                    memory.EraseKeyStage = 0;
                    memory.EccUnlocked = false;
                    memory.EraseUnlocked = false;
                    memory.ScheduledEraseCycles = 0;
                }
                if(resetDiagnostics)
                {
                    CompletedEraseCount = 0;
                    SystemBusEraseByteCount = 0;
                    TotalScheduledEraseHClockCycles = 0;
                    ClockGatedAccessCount = 0;
                    SecurityViolationCount = 0;
                    PrivilegeViolationCount = 0;
                    UnsupportedRegisterAccessCount = 0;
                    ReservedBitWriteCount = 0;
                    UnsupportedSignalCount = 0;
                    EraseKeyFailureCount = 0;
                    EraseLockedWriteCount = 0;
                    EccKeyFailureCount = 0;
                    EccLockedWriteCount = 0;
                    SetOnlyLockViolationCount = 0;
                    UnmappedMemoryEraseRejectCount = 0;
                    BusyEraseRejectCount = 0;
                    ConcurrentEraseRejectCount = 0;
                    AcceptedExternalEccEventCount = 0;
                    RejectedEccEventCount = 0;
                    UnknownEccCodewordRejectCount = 0;
                    ParityFaultRejectCount = 0;
                    PvtTimingRejectCount = 0;
                    ArbitrationModelRejectCount = 0;
                    EccEnableTimingApproximationCount = 0;
                    RepeatedEccFlagSuppressCount = 0;
                }
                UpdateOutputsLocked();
            }

            private bool CanAccessLocked(bool secure, bool privileged)
            {
                if(secureOnly && !secure)
                {
                    SecurityViolationCount++;
                    SecurityIllegalAccess.Blink();
                    return false;
                }
                if(privilegedOnly && !privileged)
                {
                    // RM0456 GTZC: illegal unprivileged data accesses are
                    // silent RAZ/WI and do not set the TZIC illegal flag.
                    PrivilegeViolationCount++;
                    return false;
                }
                return true;
            }

            private bool BusAccessibleLocked()
            {
                return clockEnabled && !resetAsserted;
            }

            private bool TryDecodeOffset(long offset, out MemoryState memory,
                out long registerOffset)
            {
                memory = null;
                registerOffset = 0;
                if(offset < 0 || offset >= RegisterWindowSize
                    || (offset & 3) != 0)
                {
                    return false;
                }
                var memoryNumber = (int)(offset / MemoryStride) + 1;
                if(memoryNumber < 1 || memoryNumber > MemoryCount)
                {
                    return false;
                }
                memory = memories[memoryNumber - 1];
                registerOffset = offset % MemoryStride;
                return true;
            }

            private bool TryGetMemory(int number, out MemoryState memory)
            {
                if(number < 1 || number > MemoryCount)
                {
                    memory = null;
                    return false;
                }
                memory = memories[number - 1];
                return true;
            }

            private void UpdateOutputsLocked()
            {
                var irq = false;
                var nmi = false;
                foreach(var memory in memories)
                {
                    if(!memory.HasEcc) continue;
                    irq |= (memory.InterruptStatus & SingleErrorFlag) != 0
                        && (memory.InterruptEnable
                            & SingleErrorInterruptEnable) != 0;
                    irq |= (memory.InterruptStatus & DoubleErrorFlag) != 0
                        && (memory.InterruptEnable
                            & DoubleErrorInterruptEnable) != 0
                        && (memory.InterruptEnable
                            & DoubleErrorNmiEnable) == 0;
                    nmi |= (memory.InterruptStatus & DoubleErrorFlag) != 0
                        && (memory.InterruptEnable
                            & DoubleErrorNmiEnable) != 0;
                }
                IRQ.Set(irq);
                NMI.Set(nmi);
            }

            private void CountReservedBits(uint value, uint mask)
            {
                ReservedBitWriteCount += CountBits(value & ~mask);
            }

            private static uint CountBits(uint value)
            {
                uint count = 0;
                while(value != 0)
                {
                    value &= value - 1;
                    count++;
                }
                return count;
            }

            private sealed class MemoryState
            {
                public MemoryState(int number, ulong nonSecureBase,
                    ulong secureBase, uint size, bool hasEcc,
                    bool optionEccEnabled)
                {
                    Number = number;
                    NonSecureBase = nonSecureBase;
                    SecureBase = secureBase;
                    Size = size;
                    HasEcc = hasEcc;
                    OptionEccEnabled = optionEccEnabled;
                    ZeroBuffer = new byte[size];
                }

                public readonly int Number;
                public readonly ulong NonSecureBase;
                public readonly ulong SecureBase;
                public readonly uint Size;
                public readonly bool HasEcc;
                public readonly bool OptionEccEnabled;
                public readonly byte[] ZeroBuffer;
                public HclkOperation EraseOperation;
                public uint WaitStates;
                public bool AddressLatchEnabled;
                public bool EccEnabled;
                public uint InterruptEnable;
                public uint InterruptStatus;
                public uint SingleErrorAddress;
                public uint DoubleErrorAddress;
                public uint WriteProtection1;
                public uint WriteProtection2;
                public int EccKeyStage;
                public int EraseKeyStage;
                public bool EccUnlocked;
                public bool EraseUnlocked;
                public ulong ScheduledEraseCycles;
            }

            private sealed class HclkOperation
            {
                public HclkOperation(PhysicalState parent, IMachine machine,
                    IPeripheral owner, string name, Action completion)
                {
                    this.parent = parent;
                    this.completion = completion;
                    timer = new LimitTimer(machine.ClockSource,
                        frequency: parent.hclkFrequency,
                        owner: owner,
                        localName: name,
                        limit: UInt64.MaxValue,
                        direction: Direction.Ascending,
                        enabled: false,
                        workMode: WorkMode.OneShot,
                        eventEnabled: true,
                        autoUpdate: false);
                    timer.LimitReached += Complete;
                }

                public bool Busy => busy;

                public void Start(ulong cycles)
                {
                    busy = true;
                    timer.Limit = cycles;
                    timer.ResetValue();
                    timer.Enabled = parent.clockEnabled
                        && !parent.resetAsserted;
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
                    if(busy) timer.Enabled = enabled;
                }

                public void UpdateFrequency(ulong frequency)
                {
                    timer.Frequency = frequency;
                }

                private void Complete()
                {
                    lock(parent.locker)
                    {
                        timer.Enabled = false;
                        timer.ClearInterrupt();
                        if(!busy) return;
                        busy = false;
                        completion();
                    }
                }

                private readonly PhysicalState parent;
                private readonly LimitTimer timer;
                private readonly Action completion;
                private bool busy;
            }

            private readonly object locker = new object();
            private readonly IPeripheral owner;
            private readonly IBusController bus;
            private readonly MemoryState[] memories;
            private ulong hclkFrequency;
            private bool clockEnabled;
            private bool resetAsserted;
            private bool secureOnly;
            private bool privilegedOnly;
        }

        private const long RegisterWindowSize = 0x1000;
        private const long MemoryStride = 0x40;
        private const int MemoryCount = 5;
        private const long ControlOffset = 0x00;
        private const long InterruptEnableOffset = 0x04;
        private const long InterruptStatusOffset = 0x08;
        private const long SingleErrorAddressOffset = 0x0C;
        private const long DoubleErrorAddressOffset = 0x10;
        private const long InterruptClearOffset = 0x14;
        private const long WriteProtection1Offset = 0x18;
        private const long WriteProtection2Offset = 0x1C;
        private const long EccKeyOffset = 0x24;
        private const long EraseKeyOffset = 0x28;

        private const uint EccEnable = 1U << 0;
        private const uint AddressLatchEnable = 1U << 4;
        private const uint EraseStart = 1U << 8;
        private const uint WaitStateMask = 7U << 16;
        private const uint SingleErrorFlag = 1U << 0;
        private const uint DoubleErrorFlag = 1U << 1;
        private const uint EraseBusy = 1U << 8;
        private const uint ErrorFlags = SingleErrorFlag | DoubleErrorFlag;
        private const uint SingleErrorInterruptEnable = 1U << 0;
        private const uint DoubleErrorInterruptEnable = 1U << 1;
        private const uint DoubleErrorNmiEnable = 1U << 3;
        private const uint InterruptEnableMask =
            SingleErrorInterruptEnable | DoubleErrorInterruptEnable
            | DoubleErrorNmiEnable;
        private const uint EccKey1 = 0xAEU;
        private const uint EccKey2 = 0x75U;
        private const uint EraseKey1 = 0xCAU;
        private const uint EraseKey2 = 0x53U;

        private const int ClockEnableInputValue = 0;
        private const int ResetInputValue = 1;
        private const int SecureAttributionInputValue = 2;
        private const int PrivilegedAttributionInputValue = 3;
        private const ulong NonSecurePeripheralBase = 0x40026000UL;
        private const ulong SecurePeripheralBase = 0x50026000UL;

        private readonly PhysicalState state;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;
    }
}
