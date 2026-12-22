// STM32U575 system configuration controller behavioral model.
//
// Sources:
//   * RM0456 Rev 7, chapter 15 and interrupt table
//   * stm32u575xx.h from STM32CubeU5
//   * STM32U575 CMSIS-SVD 2.2, with exact-part corrections described below
//   * ES0499 Rev 12 (no SYSCFG-specific functional erratum)
//
// This is intentionally an exact U575 programmer's view, not the union view
// accidentally exposed by STM32U575.svd 2.2.  U575 has no SYSCFG_MEMRMP,
// no SYSCFG_EXTICR registers and no OTG_HS PHY registers.  Cortex-M33 boots
// directly from the option-byte-selected address (there is no 0x0 code-remap
// requirement); that selection belongs to the boot fabric. EXTICR1..4 live in
// EXTI on this part.
// The SVD also carries U59x reset values for CFGR1, CCCSR and CCCR; RM0456's
// U535/545/575/585 reset values are used here.
//
// Compensation-cell readiness is driven only by Renode virtual HCLK edges and
// the HSI-ready hardware input.  Public documentation does not specify the
// analog PVT convergence latency or resulting trim code, so both are explicit
// constructor parameters and the model reports behavioral-partial timing.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_SYSCFG : IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver, ISTM32U5HClockConsumer
    {
        public STM32U5_SYSCFG(IMachine machine,
            bool secureAlias = true,
            bool privilegedAccess = true,
            bool trustZoneEnabled = true,
            ulong hclkFrequency = 160000000,
            bool clockEnabled = false,
            bool hsiReady = false,
            ulong compensationReadyHclkCycles = 4,
            uint compensationValue1 = 0x78,
            uint compensationValue2 = 0x78,
            ulong bootVectorAddress = 0x0C000000,
            STM32U5_SYSCFG sharedSyscfg = null,
            ISTM32U5HClockProvider clockProvider = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            this.secureAlias = secureAlias;
            this.privilegedAccess = privilegedAccess;
            if(sharedSyscfg != null)
            {
                if(clockProvider != null)
                {
                    throw new ConstructionException(
                        "Only the physical STM32U5 SYSCFG may register an HCLK provider");
                }
                state = sharedSyscfg.state;
                return;
            }
            var initialHclk = clockProvider == null
                ? hclkFrequency : clockProvider.GetHClockFrequency();
            state = new PhysicalState(machine, this, initialHclk,
                clockEnabled, hsiReady, trustZoneEnabled,
                compensationReadyHclkCycles, compensationValue1,
                compensationValue2, bootVectorAddress);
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

        // Renode machine reset represents a system reset.  RM0456 explicitly
        // retains MESR.MCLR and RSSCMDR across it.
        public void Reset()
        {
            state.SystemReset();
        }

        public void PowerOnReset()
        {
            state.PowerOnReset();
        }

        public void OnGPIO(int number, bool value)
        {
            state.OnGPIO(number, value);
        }

        public void SetClockEnabled(bool enabled) =>
            state.SetClockEnabled(enabled);
        public void SetReset(bool asserted) => state.SetReset(asserted);
        public void SetHsiReady(bool ready) => state.SetHsiReady(ready);
        public void SetHClockFrequency(ulong frequency) =>
            state.SetHClockFrequency(frequency);

        void ISTM32U5HClockConsumer.UpdateHClockFrequency(ulong frequency)
        {
            state.SetHClockFrequency(frequency);
        }

        public GPIO FpuIRQ => state.FpuIRQ;
        public GPIO SecurityIllegalAccess => state.SecurityIllegalAccess;
        public GPIO CoreLockupBreak => state.CoreLockupBreak;
        public GPIO SramEccBreak => state.SramEccBreak;
        public GPIO PvdBreak => state.PvdBreak;
        public GPIO FlashEccBreak => state.FlashEccBreak;
        public GPIO LockNonSecureVtor => state.LockNonSecureVtor;
        public GPIO LockNonSecureMpu => state.LockNonSecureMpu;
        public GPIO LockSecureVtorAircr => state.LockSecureVtorAircr;
        public GPIO LockSecureMpu => state.LockSecureMpu;
        public GPIO LockSau => state.LockSau;
        public GPIO AnalogBoosterEnable => state.AnalogBoosterEnable;
        public GPIO AnalogSwitchVddSelect => state.AnalogSwitchVddSelect;
        public GPIO PB6FastModePlus => state.PB6FastModePlus;
        public GPIO PB7FastModePlus => state.PB7FastModePlus;
        public GPIO PB8FastModePlus => state.PB8FastModePlus;
        public GPIO PB9FastModePlus => state.PB9FastModePlus;
        public GPIO RSSCommandRequest => state.RSSCommandRequest;

        public bool SecureAlias => secureAlias;
        public bool PrivilegedAccess => privilegedAccess;
        public bool TrustZoneEnabled => state.TrustZoneEnabled;
        public bool ClockEnabled => state.ClockEnabled;
        public bool ResetAsserted => state.ResetAsserted;
        public bool HsiReady => state.HsiReady;
        public ulong HclkFrequency => state.HclkFrequency;
        public ulong CompensationReadyHclkCycles =>
            state.CompensationReadyHclkCycles;
        public ulong CompensationScheduleCount =>
            state.CompensationScheduleCount;
        public ulong CompensationCompletionCount =>
            state.CompensationCompletionCount;
        public ulong SecurityViolationCount => state.SecurityViolationCount;
        public ulong PrivilegeViolationCount => state.PrivilegeViolationCount;
        public ulong ReservedBitWriteCount => state.ReservedBitWriteCount;
        public ulong UnsupportedAccessCount => state.UnsupportedAccessCount;
        public ulong ClockGatedAccessCount => state.ClockGatedAccessCount;
        public ulong UnimplementedRssCommandCount =>
            state.UnimplementedRssCommandCount;
        public ulong AnalogPvtApproximationCount =>
            state.AnalogPvtApproximationCount;
        public uint GpioBSecureMask => state.GpioBSecureMask;
        public bool Adc12Secure => state.Adc12Secure;
        public bool Adc4Secure => state.Adc4Secure;

        public long Size => RegisterWindowSize;
        public ulong ExpectedNonSecureBase => NonSecureBase;
        public ulong ExpectedSecureBase => SecureBase;
        public int FpuIrqNumber => 95;
        public long RccResetOffset => 0x80;
        public uint RccResetMask => 1U << 1;
        public long RccEnableOffset => 0xA8;
        public uint RccEnableMask => 1U << 1;
        public long RccSleepEnableOffset => 0xD0;
        public uint RccSleepEnableMask => 1U << 1;
        public int FpuExceptionFirstInput => FpuExceptionInputBase;
        public int CoreLockupInput => CoreLockupInputValue;
        public int SramEccInput => SramEccInputValue;
        public int PvdInput => PvdInputValue;
        public int FlashEccInput => FlashEccInputValue;
        public int GpioBPin6SecureInput => GpioBPin6SecureInputValue;
        public int Adc12SecureInput => Adc12SecureInputValue;
        public int Adc4SecureInput => Adc4SecureInputValue;
        public int ClockEnableInput => ClockEnableInputValue;
        public int ResetInput => ResetInputValue;
        public int HsiReadyInput => HsiReadyInputValue;
        public int MemoryEraseCompleteInput => MemoryEraseCompleteInputValue;
        public int IcacheEraseCompleteInput => IcacheEraseCompleteInputValue;

        public bool HasMemrmpRegister => false;
        public bool HasExticrRegisters => false;
        public bool HasOtgHsPhyRegisters => false;
        public bool HasBootAliasMapping => false;
        public ulong BootVectorAddress => state.BootVectorAddress;
        public ulong ExtiNonSecureBase => 0x46022000UL;
        public ulong ExtiSecureBase => 0x56022000UL;
        public string BootRemapOwner =>
            "FLASH boot-address option bytes plus reset/boot fabric; Cortex-M33 starts at that address and STM32U575 SYSCFG has no MEMRMP";
        public string ExticrOwner =>
            "EXTI_EXTICR1..4 at EXTI + 0x60..0x6C; not SYSCFG";
        public bool UsesVirtualTime => true;
        public bool IsCycleAccurate => false;
        public bool TimingIsPartial => true;
        public string TimingBoundary =>
            "CCCSR RDY1/RDY2 use a configurable virtual-HCLK boundary and require HSI ready; public RM0456 does not specify analog PVT convergence cycles";
        public string AnalogBoundary =>
            "CCVR values are explicit fixture/board inputs; silicon PVT trim generation and pad analog behavior require unpublished AMS/PVT data";
        public string UnsupportedBoundary =>
            "RSS command execution, CPU PPB write suppression, timer-break fanout, boot-address latching and EXTI routing require their owning blocks; SYSCFG exposes hardware control/event signals only";

        private readonly PhysicalState state;
        private readonly bool secureAlias;
        private readonly bool privilegedAccess;

        private const long RegisterWindowSize = 0x400;
        private const ulong NonSecureBase = 0x46000400UL;
        private const ulong SecureBase = 0x56000400UL;

        private const int FpuExceptionInputBase = 0;
        private const int CoreLockupInputValue = 6;
        private const int SramEccInputValue = 7;
        private const int PvdInputValue = 8;
        private const int FlashEccInputValue = 9;
        private const int GpioBPin6SecureInputValue = 16;
        private const int Adc12SecureInputValue = 20;
        private const int Adc4SecureInputValue = 21;
        private const int ClockEnableInputValue = 22;
        private const int ResetInputValue = 23;
        private const int HsiReadyInputValue = 24;
        private const int MemoryEraseCompleteInputValue = 25;
        private const int IcacheEraseCompleteInputValue = 26;

        private sealed class PhysicalState
        {
            public PhysicalState(IMachine machine, IPeripheral owner,
                ulong hclkFrequency, bool clockEnabled, bool hsiReady,
                bool trustZoneEnabled, ulong compensationReadyHclkCycles,
                uint compensationValue1, uint compensationValue2,
                ulong bootVectorAddress)
            {
                if(hclkFrequency == 0)
                {
                    throw new ConstructionException(
                        "STM32U5 SYSCFG HCLK frequency must be non-zero");
                }
                if(compensationReadyHclkCycles == 0)
                {
                    throw new ConstructionException(
                        "STM32U5 SYSCFG compensation delay must be non-zero");
                }
                if(compensationValue1 > 0xFF || compensationValue2 > 0xFF)
                {
                    throw new ConstructionException(
                        "STM32U5 SYSCFG compensation values must be 8-bit");
                }
                HclkFrequency = hclkFrequency;
                ClockEnabled = clockEnabled;
                HsiReady = hsiReady;
                TrustZoneEnabled = trustZoneEnabled;
                CompensationReadyHclkCycles = compensationReadyHclkCycles;
                this.compensationValue1 = compensationValue1;
                this.compensationValue2 = compensationValue2;
                BootVectorAddress = bootVectorAddress;

                FpuIRQ = new GPIO();
                SecurityIllegalAccess = new GPIO();
                CoreLockupBreak = new GPIO();
                SramEccBreak = new GPIO();
                PvdBreak = new GPIO();
                FlashEccBreak = new GPIO();
                LockNonSecureVtor = new GPIO();
                LockNonSecureMpu = new GPIO();
                LockSecureVtorAircr = new GPIO();
                LockSecureMpu = new GPIO();
                LockSau = new GPIO();
                AnalogBoosterEnable = new GPIO();
                AnalogSwitchVddSelect = new GPIO();
                PB6FastModePlus = new GPIO();
                PB7FastModePlus = new GPIO();
                PB8FastModePlus = new GPIO();
                PB9FastModePlus = new GPIO();
                RSSCommandRequest = new GPIO();

                compensationTimer1 = CreateCompensationTimer(machine, owner,
                    "stm32u5SyscfgCompensation1", () => CompleteCell(0));
                compensationTimer2 = CreateCompensationTimer(machine, owner,
                    "stm32u5SyscfgCompensation2", () => CompleteCell(1));
                PowerOnReset();
            }

            public uint Read(long offset, bool secure, bool privileged)
            {
                lock(locker)
                {
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return 0;
                    }
                    if(!IsDefinedOffset(offset))
                    {
                        UnsupportedAccessCount++;
                        return 0;
                    }
                    if(!CanReadLocked(offset, secure, privileged))
                    {
                        return 0;
                    }
                    switch(offset)
                    {
                    case SecureConfigurationOffset:
                        return TrustZoneEnabled ? secureConfiguration : 0;
                    case Configuration1Offset:
                        return ReadConfiguration1Locked(secure);
                    case FpuInterruptMaskOffset:
                        return fpuInterruptMask;
                    case NonSecureCpuLockOffset:
                        return nonSecureCpuLock;
                    case SecureCpuLockOffset:
                        return secureCpuLock;
                    case Configuration2Offset:
                        return configuration2;
                    case MemoryEraseStatusOffset:
                        return memoryEraseStatus;
                    case CompensationControlOffset:
                        return compensationControl
                            | (compensationReady1 ? CompensationReady1 : 0U)
                            | (compensationReady2 ? CompensationReady2 : 0U);
                    case CompensationValueOffset:
                        return (compensationReady1 ? compensationValue1 : 0U)
                            | (compensationReady2
                                ? compensationValue2 << 8 : 0U);
                    case CompensationCodeOffset:
                        return compensationCode;
                    case RssCommandOffset:
                        return rssCommand;
                    default:
                        UnsupportedAccessCount++;
                        return 0;
                    }
                }
            }

            public void Write(long offset, uint value, bool secure,
                bool privileged)
            {
                lock(locker)
                {
                    if(!BusAccessibleLocked())
                    {
                        ClockGatedAccessCount++;
                        return;
                    }
                    if(!IsDefinedOffset(offset))
                    {
                        UnsupportedAccessCount++;
                        return;
                    }
                    switch(offset)
                    {
                    case SecureConfigurationOffset:
                        WriteSecureConfigurationLocked(value, secure,
                            privileged);
                        return;
                    case Configuration1Offset:
                        WriteConfiguration1Locked(value, secure);
                        return;
                    case FpuInterruptMaskOffset:
                        if(!CanAccessFpuLocked(secure, privileged)) return;
                        CountReservedBits(value, FpuInterruptMaskMask);
                        fpuInterruptMask = value & FpuInterruptMaskMask;
                        UpdateFpuIrqLocked();
                        return;
                    case NonSecureCpuLockOffset:
                        if(!RequirePrivilegeLocked(privileged)) return;
                        CountReservedBits(value, NonSecureCpuLockMask);
                        nonSecureCpuLock |= value & NonSecureCpuLockMask;
                        UpdateLockOutputsLocked();
                        return;
                    case SecureCpuLockOffset:
                        if(!CanAccessSecureCpuLockLocked(secure, privileged))
                            return;
                        CountReservedBits(value, SecureCpuLockMask);
                        secureCpuLock |= value & SecureCpuLockMask;
                        UpdateLockOutputsLocked();
                        return;
                    case Configuration2Offset:
                        if(!CanAccessClassBLocked(secure)) return;
                        CountReservedBits(value, Configuration2Mask);
                        configuration2 |= value & Configuration2Mask;
                        UpdateBreakOutputsLocked();
                        return;
                    case MemoryEraseStatusOffset:
                        if(!CanAccessSyscfgSecLocked(secure)) return;
                        CountReservedBits(value, MemoryEraseStatusMask);
                        memoryEraseStatus &= ~(value & MemoryEraseStatusMask);
                        return;
                    case CompensationControlOffset:
                        if(!CanAccessSyscfgSecLocked(secure)) return;
                        CountReservedBits(value, CompensationControlMask);
                        WriteCompensationControlLocked(value);
                        return;
                    case CompensationValueOffset:
                        // Read-only PVT output.
                        UnsupportedAccessCount++;
                        return;
                    case CompensationCodeOffset:
                        if(!CanAccessSyscfgSecLocked(secure)) return;
                        CountReservedBits(value, CompensationCodeMask);
                        compensationCode = value & CompensationCodeMask;
                        return;
                    case RssCommandOffset:
                        if(!CanAccessRssLocked(secure)) return;
                        CountReservedBits(value, RssCommandMask);
                        rssCommand = value & RssCommandMask;
                        if(rssCommand != 0)
                        {
                            UnimplementedRssCommandCount++;
                            RSSCommandRequest.Blink();
                        }
                        return;
                    }
                }
            }

            public void OnGPIO(int number, bool value)
            {
                lock(locker)
                {
                    if(number >= FpuExceptionInputBase
                        && number < FpuExceptionInputBase + 6)
                    {
                        fpuExceptions[number - FpuExceptionInputBase] = value;
                        UpdateFpuIrqLocked();
                        return;
                    }
                    switch(number)
                    {
                    case CoreLockupInputValue:
                        coreLockup = value;
                        UpdateBreakOutputsLocked();
                        return;
                    case SramEccInputValue:
                        sramEcc = value;
                        UpdateBreakOutputsLocked();
                        return;
                    case PvdInputValue:
                        pvd = value;
                        UpdateBreakOutputsLocked();
                        return;
                    case FlashEccInputValue:
                        flashEcc = value;
                        UpdateBreakOutputsLocked();
                        return;
                    case GpioBPin6SecureInputValue:
                    case GpioBPin6SecureInputValue + 1:
                    case GpioBPin6SecureInputValue + 2:
                    case GpioBPin6SecureInputValue + 3:
                        var pin = number - GpioBPin6SecureInputValue + 6;
                        if(value) GpioBSecureMask |= 1U << pin;
                        else GpioBSecureMask &= ~(1U << pin);
                        return;
                    case Adc12SecureInputValue:
                        Adc12Secure = value;
                        return;
                    case Adc4SecureInputValue:
                        Adc4Secure = value;
                        return;
                    case ClockEnableInputValue:
                        SetClockEnabledLocked(value);
                        return;
                    case ResetInputValue:
                        SetResetLocked(value);
                        return;
                    case HsiReadyInputValue:
                        SetHsiReadyLocked(value);
                        return;
                    case MemoryEraseCompleteInputValue:
                        if(value) memoryEraseStatus |= MemoryEraseComplete;
                        return;
                    case IcacheEraseCompleteInputValue:
                        if(value) memoryEraseStatus |= IcacheEraseComplete;
                        return;
                    default:
                        UnsupportedAccessCount++;
                        return;
                    }
                }
            }

            public void PowerOnReset()
            {
                lock(locker)
                {
                    ResetRegistersLocked(false, 0, 0);
                    ResetAsserted = false;
                    SecurityViolationCount = 0;
                    PrivilegeViolationCount = 0;
                    ReservedBitWriteCount = 0;
                    UnsupportedAccessCount = 0;
                    ClockGatedAccessCount = 0;
                    UnimplementedRssCommandCount = 0;
                    AnalogPvtApproximationCount = 0;
                    CompensationScheduleCount = 0;
                    CompensationCompletionCount = 0;
                }
            }

            public void SystemReset()
            {
                lock(locker)
                {
                    var retainedMclr = memoryEraseStatus
                        & MemoryEraseComplete;
                    var retainedRssCommand = rssCommand;
                    ResetRegistersLocked(false, retainedMclr,
                        retainedRssCommand);
                    ResetAsserted = false;
                }
            }

            public void SetClockEnabled(bool enabled)
            {
                lock(locker) { SetClockEnabledLocked(enabled); }
            }

            public void SetReset(bool asserted)
            {
                lock(locker) { SetResetLocked(asserted); }
            }

            public void SetHsiReady(bool ready)
            {
                lock(locker) { SetHsiReadyLocked(ready); }
            }

            public void SetHClockFrequency(ulong frequency)
            {
                if(frequency == 0)
                {
                    throw new ConstructionException(
                        "STM32U5 SYSCFG HCLK frequency must be non-zero");
                }
                lock(locker)
                {
                    HclkFrequency = frequency;
                    compensationTimer1.Frequency = frequency;
                    compensationTimer2.Frequency = frequency;
                }
            }

            public readonly GPIO FpuIRQ;
            public readonly GPIO SecurityIllegalAccess;
            public readonly GPIO CoreLockupBreak;
            public readonly GPIO SramEccBreak;
            public readonly GPIO PvdBreak;
            public readonly GPIO FlashEccBreak;
            public readonly GPIO LockNonSecureVtor;
            public readonly GPIO LockNonSecureMpu;
            public readonly GPIO LockSecureVtorAircr;
            public readonly GPIO LockSecureMpu;
            public readonly GPIO LockSau;
            public readonly GPIO AnalogBoosterEnable;
            public readonly GPIO AnalogSwitchVddSelect;
            public readonly GPIO PB6FastModePlus;
            public readonly GPIO PB7FastModePlus;
            public readonly GPIO PB8FastModePlus;
            public readonly GPIO PB9FastModePlus;
            public readonly GPIO RSSCommandRequest;

            public bool TrustZoneEnabled { get; private set; }
            public bool ClockEnabled { get; private set; }
            public bool ResetAsserted { get; private set; }
            public bool HsiReady { get; private set; }
            public ulong HclkFrequency { get; private set; }
            public ulong CompensationReadyHclkCycles { get; private set; }
            public ulong BootVectorAddress { get; private set; }
            public uint GpioBSecureMask { get; private set; }
            public bool Adc12Secure { get; private set; }
            public bool Adc4Secure { get; private set; }
            public ulong CompensationScheduleCount { get; private set; }
            public ulong CompensationCompletionCount { get; private set; }
            public ulong SecurityViolationCount { get; private set; }
            public ulong PrivilegeViolationCount { get; private set; }
            public ulong ReservedBitWriteCount { get; private set; }
            public ulong UnsupportedAccessCount { get; private set; }
            public ulong ClockGatedAccessCount { get; private set; }
            public ulong UnimplementedRssCommandCount { get; private set; }
            public ulong AnalogPvtApproximationCount { get; private set; }

            private LimitTimer CreateCompensationTimer(IMachine machine,
                IPeripheral owner, string name, Action callback)
            {
                var timer = new LimitTimer(machine.ClockSource,
                    frequency: HclkFrequency,
                    owner: owner,
                    localName: name,
                    limit: CompensationReadyHclkCycles,
                    direction: Direction.Ascending,
                    enabled: false,
                    workMode: WorkMode.OneShot,
                    eventEnabled: true,
                    autoUpdate: false);
                timer.LimitReached += callback;
                return timer;
            }

            private bool BusAccessibleLocked()
            {
                return ClockEnabled && !ResetAsserted;
            }

            private static bool IsDefinedOffset(long offset)
            {
                return offset == SecureConfigurationOffset
                    || offset == Configuration1Offset
                    || offset == FpuInterruptMaskOffset
                    || offset == NonSecureCpuLockOffset
                    || offset == SecureCpuLockOffset
                    || offset == Configuration2Offset
                    || offset == MemoryEraseStatusOffset
                    || offset == CompensationControlOffset
                    || offset == CompensationValueOffset
                    || offset == CompensationCodeOffset
                    || offset == RssCommandOffset;
            }

            private bool CanReadLocked(long offset, bool secure,
                bool privileged)
            {
                if(offset == SecureConfigurationOffset)
                {
                    return true;
                }
                if(offset == Configuration1Offset)
                {
                    return true;
                }
                if(offset == FpuInterruptMaskOffset)
                {
                    return CanAccessFpuLocked(secure, privileged);
                }
                if(offset == NonSecureCpuLockOffset)
                {
                    return RequirePrivilegeLocked(privileged);
                }
                if(offset == SecureCpuLockOffset)
                {
                    return CanAccessSecureCpuLockLocked(secure, privileged);
                }
                if(offset == Configuration2Offset)
                {
                    return CanAccessClassBLocked(secure);
                }
                if(offset == MemoryEraseStatusOffset
                    || offset == CompensationControlOffset
                    || offset == CompensationValueOffset
                    || offset == CompensationCodeOffset)
                {
                    return CanAccessSyscfgSecLocked(secure);
                }
                if(offset == RssCommandOffset)
                {
                    return CanAccessRssLocked(secure);
                }
                return true;
            }

            private bool CanAccessFpuLocked(bool secure, bool privileged)
            {
                if(!privileged)
                {
                    RecordPrivilegeViolationLocked();
                    return false;
                }
                if(TrustZoneEnabled && (secureConfiguration & FpuSecure) != 0
                    && !secure)
                {
                    RecordSecurityViolationLocked();
                    return false;
                }
                return true;
            }

            private bool CanAccessSecureCpuLockLocked(bool secure,
                bool privileged)
            {
                if(!TrustZoneEnabled)
                {
                    return false;
                }
                if(!secure)
                {
                    RecordSecurityViolationLocked();
                    return false;
                }
                return RequirePrivilegeLocked(privileged);
            }

            private bool CanAccessClassBLocked(bool secure)
            {
                if(TrustZoneEnabled
                    && (secureConfiguration & ClassBSecure) != 0
                    && !secure)
                {
                    RecordSecurityViolationLocked();
                    return false;
                }
                return true;
            }

            private bool CanAccessSyscfgSecLocked(bool secure)
            {
                if(TrustZoneEnabled
                    && (secureConfiguration & SyscfgSecure) != 0
                    && !secure)
                {
                    RecordSecurityViolationLocked();
                    return false;
                }
                return true;
            }

            private bool CanAccessRssLocked(bool secure)
            {
                if(!TrustZoneEnabled) return false;
                if(!secure)
                {
                    RecordSecurityViolationLocked();
                    return false;
                }
                return true;
            }

            private bool RequirePrivilegeLocked(bool privileged)
            {
                if(privileged) return true;
                RecordPrivilegeViolationLocked();
                return false;
            }

            private uint ReadConfiguration1Locked(bool secure)
            {
                if(!TrustZoneEnabled || secure) return configuration1;
                var securedMask = Configuration1SecureMaskLocked();
                if(securedMask != 0) RecordSecurityViolationLocked();
                return configuration1 & ~securedMask;
            }

            private void WriteSecureConfigurationLocked(uint value,
                bool secure, bool privileged)
            {
                if(!TrustZoneEnabled) return;
                if(!secure)
                {
                    RecordSecurityViolationLocked();
                    return;
                }
                CountReservedBits(value, SecureConfigurationMask);
                var writable = SecureConfigurationMask;
                if(!privileged)
                {
                    writable &= ~FpuSecure;
                    if((value & FpuSecure) != (secureConfiguration & FpuSecure))
                    {
                        RecordPrivilegeViolationLocked();
                    }
                }
                secureConfiguration = (secureConfiguration & ~writable)
                    | (value & writable);
                UpdateFpuIrqLocked();
            }

            private void WriteConfiguration1Locked(uint value, bool secure)
            {
                CountReservedBits(value, Configuration1Mask);
                var writable = Configuration1Mask;
                if(TrustZoneEnabled && !secure)
                {
                    var secured = Configuration1SecureMaskLocked();
                    if(secured != 0) RecordSecurityViolationLocked();
                    writable &= ~secured;
                }
                configuration1 = (configuration1 & ~writable)
                    | (value & writable);
                UpdateConfiguration1OutputsLocked();
            }

            private uint Configuration1SecureMaskLocked()
            {
                var result = 0U;
                if(Adc12Secure || Adc4Secure)
                {
                    result |= AnalogSwitchConfigurationMask;
                }
                for(var pin = 6; pin <= 9; pin++)
                {
                    if((GpioBSecureMask & (1U << pin)) != 0)
                    {
                        result |= 1U << (16 + pin - 6);
                    }
                }
                return result;
            }

            private void WriteCompensationControlLocked(uint value)
            {
                var oldValue = compensationControl;
                compensationControl = value & CompensationControlMask;
                ReconcileCellLocked(0, (oldValue & CompensationEnable1) != 0,
                    (compensationControl & CompensationEnable1) != 0);
                ReconcileCellLocked(1, (oldValue & CompensationEnable2) != 0,
                    (compensationControl & CompensationEnable2) != 0);
            }

            private void ReconcileCellLocked(int cell, bool wasEnabled,
                bool enabled)
            {
                if(!enabled)
                {
                    SetCellReadyLocked(cell, false);
                    StopCellTimerLocked(cell);
                    return;
                }
                if(!wasEnabled || !CellReadyLocked(cell))
                {
                    ScheduleCellLocked(cell);
                }
            }

            private void ScheduleCellLocked(int cell)
            {
                SetCellReadyLocked(cell, false);
                StopCellTimerLocked(cell);
                if(!HsiReady || ResetAsserted) return;
                var timer = cell == 0 ? compensationTimer1
                    : compensationTimer2;
                timer.Frequency = HclkFrequency;
                timer.Limit = CompensationReadyHclkCycles;
                timer.ResetValue();
                timer.Enabled = true;
                CompensationScheduleCount++;
                AnalogPvtApproximationCount++;
            }

            private void CompleteCell(int cell)
            {
                lock(locker)
                {
                    var enableMask = cell == 0 ? CompensationEnable1
                        : CompensationEnable2;
                    if(!ResetAsserted && HsiReady
                        && (compensationControl & enableMask) != 0)
                    {
                        SetCellReadyLocked(cell, true);
                        CompensationCompletionCount++;
                    }
                }
            }

            private bool CellReadyLocked(int cell)
            {
                return cell == 0 ? compensationReady1 : compensationReady2;
            }

            private void SetCellReadyLocked(int cell, bool value)
            {
                if(cell == 0) compensationReady1 = value;
                else compensationReady2 = value;
            }

            private void StopCellTimerLocked(int cell)
            {
                var timer = cell == 0 ? compensationTimer1
                    : compensationTimer2;
                timer.Enabled = false;
                timer.ResetValue();
            }

            private void SetClockEnabledLocked(bool enabled)
            {
                ClockEnabled = enabled;
            }

            private void SetResetLocked(bool asserted)
            {
                if(asserted == ResetAsserted) return;
                if(asserted)
                {
                    // RCC's held peripheral reset uses the register reset
                    // image.  MESR.MCLR/RSSCMDR retention is specified only
                    // for system reset and is therefore not applied here.
                    ResetRegistersLocked(true, 0, 0);
                    ResetAsserted = true;
                }
                else
                {
                    ResetAsserted = false;
                }
            }

            private void SetHsiReadyLocked(bool ready)
            {
                if(ready == HsiReady) return;
                HsiReady = ready;
                if(!ready)
                {
                    SetCellReadyLocked(0, false);
                    SetCellReadyLocked(1, false);
                    StopCellTimerLocked(0);
                    StopCellTimerLocked(1);
                    return;
                }
                if((compensationControl & CompensationEnable1) != 0)
                    ScheduleCellLocked(0);
                if((compensationControl & CompensationEnable2) != 0)
                    ScheduleCellLocked(1);
            }

            private void ResetRegistersLocked(bool heldReset,
                uint retainedMclr, uint retainedRssCommand)
            {
                secureConfiguration = SecureConfigurationReset;
                configuration1 = Configuration1Reset;
                fpuInterruptMask = FpuInterruptMaskReset;
                nonSecureCpuLock = NonSecureCpuLockReset;
                secureCpuLock = SecureCpuLockReset;
                configuration2 = Configuration2Reset;
                memoryEraseStatus = retainedMclr & MemoryEraseComplete;
                compensationControl = CompensationControlReset;
                compensationCode = CompensationCodeReset;
                rssCommand = retainedRssCommand & RssCommandMask;
                compensationReady1 = false;
                compensationReady2 = false;
                StopCellTimerLocked(0);
                StopCellTimerLocked(1);
                Array.Clear(fpuExceptions, 0, fpuExceptions.Length);
                coreLockup = false;
                sramEcc = false;
                pvd = false;
                flashEcc = false;
                UpdateAllOutputsLocked();
            }

            private void UpdateAllOutputsLocked()
            {
                UpdateFpuIrqLocked();
                UpdateBreakOutputsLocked();
                UpdateLockOutputsLocked();
                UpdateConfiguration1OutputsLocked();
            }

            private void UpdateFpuIrqLocked()
            {
                var level = false;
                for(var index = 0; index < fpuExceptions.Length; index++)
                {
                    if(fpuExceptions[index]
                        && (fpuInterruptMask & (1U << index)) != 0)
                    {
                        level = true;
                    }
                }
                FpuIRQ.Set(level);
            }

            private void UpdateBreakOutputsLocked()
            {
                CoreLockupBreak.Set(coreLockup
                    && (configuration2 & CoreLockupLock) != 0);
                SramEccBreak.Set(sramEcc
                    && (configuration2 & SramEccLock) != 0);
                PvdBreak.Set(pvd && (configuration2 & PvdLock) != 0);
                FlashEccBreak.Set(flashEcc
                    && (configuration2 & FlashEccLock) != 0);
            }

            private void UpdateLockOutputsLocked()
            {
                LockNonSecureVtor.Set((nonSecureCpuLock & 1U) != 0);
                LockNonSecureMpu.Set((nonSecureCpuLock & 2U) != 0);
                LockSecureVtorAircr.Set((secureCpuLock & 1U) != 0);
                LockSecureMpu.Set((secureCpuLock & 2U) != 0);
                LockSau.Set((secureCpuLock & 4U) != 0);
            }

            private void UpdateConfiguration1OutputsLocked()
            {
                AnalogBoosterEnable.Set((configuration1 & (1U << 8)) != 0);
                AnalogSwitchVddSelect.Set((configuration1 & (1U << 9)) != 0);
                PB6FastModePlus.Set((configuration1 & (1U << 16)) != 0);
                PB7FastModePlus.Set((configuration1 & (1U << 17)) != 0);
                PB8FastModePlus.Set((configuration1 & (1U << 18)) != 0);
                PB9FastModePlus.Set((configuration1 & (1U << 19)) != 0);
            }

            private void RecordSecurityViolationLocked()
            {
                SecurityViolationCount++;
                SecurityIllegalAccess.Blink();
            }

            private void RecordPrivilegeViolationLocked()
            {
                PrivilegeViolationCount++;
            }

            private void CountReservedBits(uint value, uint mask)
            {
                if((value & ~mask) != 0) ReservedBitWriteCount++;
            }

            private readonly object locker = new object();
            private readonly bool[] fpuExceptions = new bool[6];
            private readonly uint compensationValue1;
            private readonly uint compensationValue2;
            private readonly LimitTimer compensationTimer1;
            private readonly LimitTimer compensationTimer2;

            private uint secureConfiguration;
            private uint configuration1;
            private uint fpuInterruptMask;
            private uint nonSecureCpuLock;
            private uint secureCpuLock;
            private uint configuration2;
            private uint memoryEraseStatus;
            private uint compensationControl;
            private uint compensationCode;
            private uint rssCommand;
            private bool compensationReady1;
            private bool compensationReady2;
            private bool coreLockup;
            private bool sramEcc;
            private bool pvd;
            private bool flashEcc;

            private const long SecureConfigurationOffset = 0x00;
            private const long Configuration1Offset = 0x04;
            private const long FpuInterruptMaskOffset = 0x08;
            private const long NonSecureCpuLockOffset = 0x0C;
            private const long SecureCpuLockOffset = 0x10;
            private const long Configuration2Offset = 0x14;
            private const long MemoryEraseStatusOffset = 0x18;
            private const long CompensationControlOffset = 0x1C;
            private const long CompensationValueOffset = 0x20;
            private const long CompensationCodeOffset = 0x24;
            private const long RssCommandOffset = 0x2C;

            private const uint SecureConfigurationReset = 0x00000000U;
            private const uint Configuration1Reset = 0x00000000U;
            private const uint FpuInterruptMaskReset = 0x0000001FU;
            private const uint NonSecureCpuLockReset = 0x00000000U;
            private const uint SecureCpuLockReset = 0x00000000U;
            private const uint Configuration2Reset = 0x00000000U;
            private const uint CompensationControlReset = 0x0000000AU;
            private const uint CompensationCodeReset = 0x00007878U;

            private const uint SecureConfigurationMask = 0x0000000BU;
            private const uint Configuration1Mask = 0x000F0300U;
            private const uint FpuInterruptMaskMask = 0x0000003FU;
            private const uint NonSecureCpuLockMask = 0x00000003U;
            private const uint SecureCpuLockMask = 0x00000007U;
            private const uint Configuration2Mask = 0x0000000FU;
            private const uint MemoryEraseStatusMask = 0x00010001U;
            private const uint CompensationControlMask = 0x0000000FU;
            private const uint CompensationCodeMask = 0x0000FFFFU;
            private const uint RssCommandMask = 0x0000FFFFU;

            private const uint SyscfgSecure = 1U << 0;
            private const uint ClassBSecure = 1U << 1;
            private const uint FpuSecure = 1U << 3;
            private const uint AnalogSwitchConfigurationMask = 3U << 8;
            private const uint CoreLockupLock = 1U << 0;
            private const uint SramEccLock = 1U << 1;
            private const uint PvdLock = 1U << 2;
            private const uint FlashEccLock = 1U << 3;
            private const uint MemoryEraseComplete = 1U << 0;
            private const uint IcacheEraseComplete = 1U << 16;
            private const uint CompensationEnable1 = 1U << 0;
            private const uint CompensationEnable2 = 1U << 2;
            private const uint CompensationReady1 = 1U << 8;
            private const uint CompensationReady2 = 1U << 9;
        }
    }
}
