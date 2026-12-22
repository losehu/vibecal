// STM32U575 GTZC1/GTZC2 TZSC and TZIC behavioral model.
//
// This model implements the U575-specific programmer view and the first-stage
// security behavior documented by RM0456: peripheral secure/privileged
// attributes, sticky TZSC locks, watermark configuration locks, TZIC event
// latching, W1C flag clearing and level interrupts.  Secure and non-secure bus
// aliases are represented by two frontends sharing one state object so monitor
// transactions retain their alias attribution; Cortex-M33 transactions use
// Renode's live security/privilege context instead.
//
// Peripheral firewall enforcement and external-memory watermark filtering must
// be performed by the target peripheral/memory model.  Public attribute-query
// methods and TZIC GPIO event inputs are supplied for that integration.  This
// file does not use firmware PCs, addresses, callbacks or state injection.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_GTZC_TZIC : IDoubleWordPeripheral,
        IKnownSize, IGPIOReceiver
    {
        public STM32U5_GTZC_TZIC(IMachine machine, int instance,
            bool secureAlias = true,
            STM32U5_GTZC_TZIC sharedController = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            ValidateInstance(instance);
            if(sharedController != null)
            {
                if(sharedController.Instance != instance)
                {
                    throw new ArgumentException(
                        "A TZIC alias must share the same GTZC instance",
                        nameof(sharedController));
                }
                state = sharedController.state;
            }
            else
            {
                state = new TZICState(instance);
            }

            Instance = instance;
            this.secureAlias = secureAlias;
            sysbus = machine.GetSystemBus(this);
        }

        public void Reset()
        {
            state.Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!IsAlignedInWindow(offset))
            {
                this.NoisyLog("Unaligned/out-of-range TZIC read at 0x{0:X}", offset);
                return 0;
            }
            if(!TryAuthorizeAccess())
            {
                return 0;
            }
            return state.Read(offset);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!IsAlignedInWindow(offset))
            {
                this.NoisyLog("Unaligned/out-of-range TZIC write at 0x{0:X}", offset);
                return;
            }
            if(!TryAuthorizeAccess())
            {
                return;
            }
            state.Write(offset, value);
        }

        // Event input number = 32 * (SR register index) + bit number.
        // A pulse from STM32U5_MPCBBMemory.SecurityViolation therefore wires
        // directly to Sram1EventInput, Sram2EventInput, etc.  Low levels do not
        // clear a latched event; firmware clears it through FCRx.
        public void OnGPIO(int number, bool value)
        {
            if(value)
            {
                state.Report(number);
            }
        }

        public void ReportIllegalAccess(int eventInput)
        {
            state.Report(eventInput);
        }

        public bool IsEventImplemented(int eventInput)
        {
            return state.IsImplemented(eventInput);
        }

        public GPIO IRQ => state.IRQ;

        public int Instance { get; }

        public ulong IllegalAccessEventCount => state.IllegalAccessEventCount;

        public ulong UnsupportedEventCount => state.UnsupportedEventCount;

        public int LastEventInput => state.LastEventInput;

        public long Size => RegisterWindowSize;

        // U575-specific event input numbers (RM0456 / stm32u575xx.h).
        public const int GTZC1_TZSCEventInput = 3 * 32 + 14;
        public const int GTZC1_TZICEventInput = 3 * 32 + 15;
        public const int GTZC1_Sram1EventInput = 3 * 32 + 24;
        public const int GTZC1_Mpcbb1RegistersEventInput = 3 * 32 + 25;
        public const int GTZC1_Sram2EventInput = 3 * 32 + 26;
        public const int GTZC1_Mpcbb2RegistersEventInput = 3 * 32 + 27;
        public const int GTZC1_Sram3EventInput = 3 * 32 + 28;
        public const int GTZC1_Mpcbb3RegistersEventInput = 3 * 32 + 29;
        public const int GTZC2_TZSCEventInput = 1 * 32 + 14;
        public const int GTZC2_TZICEventInput = 1 * 32 + 15;
        public const int GTZC2_Sram4EventInput = 1 * 32 + 24;
        public const int GTZC2_Mpcbb4RegistersEventInput = 1 * 32 + 25;

        private bool TryAuthorizeAccess()
        {
            GetTransactionAttributes(out var secure, out var privileged);
            if(!secure)
            {
                // TZIC is an always-secure peripheral.  Every NS transaction
                // raises its own illegal-access source, even if IER masks it.
                state.Report(state.SelfEventInput);
                return false;
            }
            // Illegal unprivileged data access is architecturally silent.
            return privileged;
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
            privileged = true;
        }

        private static bool IsAlignedInWindow(long offset)
        {
            return offset >= 0 && offset < RegisterWindowSize
                && (offset & 0x3) == 0;
        }

        private static void ValidateInstance(int instance)
        {
            if(instance != 1 && instance != 2)
            {
                throw new ArgumentOutOfRangeException(nameof(instance),
                    "STM32U575 implements GTZC instances 1 and 2 only");
            }
        }

        private sealed class TZICState
        {
            public TZICState(int instance)
            {
                registerCount = instance == 1 ? 4 : 2;
                validMasks = instance == 1
                    ? GTZC1ValidMasks
                    : GTZC2ValidMasks;
                SelfEventInput = instance == 1
                    ? GTZC1_TZICEventInput
                    : GTZC2_TZICEventInput;
                enables = new uint[registerCount];
                status = new uint[registerCount];
                IRQ = new GPIO();
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    Array.Clear(enables, 0, enables.Length);
                    Array.Clear(status, 0, status.Length);
                    illegalAccessEventCount = 0;
                    unsupportedEventCount = 0;
                    lastEventInput = -1;
                    IRQ.Set(false);
                }
            }

            public uint Read(long offset)
            {
                lock(locker)
                {
                    var enableIndex = RegisterIndex(offset, EnableBaseOffset);
                    if(enableIndex >= 0 && enableIndex < registerCount)
                    {
                        return enables[enableIndex];
                    }
                    var statusIndex = RegisterIndex(offset, StatusBaseOffset);
                    if(statusIndex >= 0 && statusIndex < registerCount)
                    {
                        return status[statusIndex];
                    }
                    var clearIndex = RegisterIndex(offset, ClearBaseOffset);
                    if(clearIndex >= 0 && clearIndex < registerCount)
                    {
                        return 0; // FCRx are write-only.
                    }
                    return 0;
                }
            }

            public void Write(long offset, uint value)
            {
                lock(locker)
                {
                    var enableIndex = RegisterIndex(offset, EnableBaseOffset);
                    if(enableIndex >= 0 && enableIndex < registerCount)
                    {
                        enables[enableIndex] = value & validMasks[enableIndex];
                        UpdateInterruptLocked();
                        return;
                    }
                    var statusIndex = RegisterIndex(offset, StatusBaseOffset);
                    if(statusIndex >= 0 && statusIndex < registerCount)
                    {
                        return; // SRx are read-only.
                    }
                    var clearIndex = RegisterIndex(offset, ClearBaseOffset);
                    if(clearIndex >= 0 && clearIndex < registerCount)
                    {
                        status[clearIndex] &= ~(value & validMasks[clearIndex]);
                        UpdateInterruptLocked();
                    }
                }
            }

            public void Report(int eventInput)
            {
                lock(locker)
                {
                    if(!IsImplementedLocked(eventInput))
                    {
                        unsupportedEventCount++;
                        return;
                    }
                    var register = eventInput / BitsPerRegister;
                    var bit = eventInput % BitsPerRegister;
                    status[register] |= 1U << bit;
                    illegalAccessEventCount++;
                    lastEventInput = eventInput;
                    UpdateInterruptLocked();
                }
            }

            public bool IsImplemented(int eventInput)
            {
                lock(locker)
                {
                    return IsImplementedLocked(eventInput);
                }
            }

            public ulong IllegalAccessEventCount
            {
                get
                {
                    lock(locker)
                    {
                        return illegalAccessEventCount;
                    }
                }
            }

            public ulong UnsupportedEventCount
            {
                get
                {
                    lock(locker)
                    {
                        return unsupportedEventCount;
                    }
                }
            }

            public int LastEventInput
            {
                get
                {
                    lock(locker)
                    {
                        return lastEventInput;
                    }
                }
            }

            public GPIO IRQ { get; }

            public int SelfEventInput { get; }

            private bool IsImplementedLocked(int eventInput)
            {
                if(eventInput < 0 || eventInput >= registerCount * BitsPerRegister)
                {
                    return false;
                }
                var register = eventInput / BitsPerRegister;
                var bit = eventInput % BitsPerRegister;
                return (validMasks[register] & (1U << bit)) != 0;
            }

            private void UpdateInterruptLocked()
            {
                var asserted = false;
                for(var index = 0; index < registerCount; index++)
                {
                    asserted |= (status[index] & enables[index]) != 0;
                }
                IRQ.Set(asserted);
            }

            private int RegisterIndex(long offset, long baseOffset)
            {
                var relative = offset - baseOffset;
                if(relative < 0 || (relative & 0x3) != 0)
                {
                    return -1;
                }
                return (int)(relative / 4);
            }

            private readonly object locker = new object();
            private readonly int registerCount;
            private readonly uint[] validMasks;
            private readonly uint[] enables;
            private readonly uint[] status;
            private ulong illegalAccessEventCount;
            private ulong unsupportedEventCount;
            private int lastEventInput;

            private static readonly uint[] GTZC1ValidMasks =
            {
                // Device-specific U575 masks. The family-wide U575/U585 SVD
                // also exposes AES/PKA/SAES/OTFDEC bits that are reserved on
                // U575 and therefore deliberately absent here.
                0x000FFFFFU,
                0x000001FFU,
                0x007F37FFU,
                0x3F0FC007U,
            };

            private static readonly uint[] GTZC2ValidMasks =
            {
                0x00001BFFU,
                0x0300C07FU,
            };
        }

        private readonly IBusController sysbus;
        private readonly bool secureAlias;
        private readonly TZICState state;

        private const int BitsPerRegister = 32;
        private const long RegisterWindowSize = 0x400;
        private const long EnableBaseOffset = 0x00;
        private const long StatusBaseOffset = 0x10;
        private const long ClearBaseOffset = 0x20;
    }

    public sealed class STM32U5_GTZC_TZSC : IDoubleWordPeripheral,
        IKnownSize, INumberedGPIOOutput
    {
        public STM32U5_GTZC_TZSC(IMachine machine, int instance,
            bool secureAlias = true,
            STM32U5_GTZC_TZSC sharedController = null,
            STM32U5_GTZC_TZIC interruptController = null)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            ValidateInstance(instance);
            if(interruptController != null
                && interruptController.Instance != instance)
            {
                throw new ArgumentException(
                    "TZSC and TZIC must belong to the same GTZC instance",
                    nameof(interruptController));
            }
            if(sharedController != null)
            {
                if(sharedController.Instance != instance)
                {
                    throw new ArgumentException(
                        "A TZSC alias must share the same GTZC instance",
                        nameof(sharedController));
                }
                state = sharedController.state;
            }
            else
            {
                state = new TZSCState(instance, interruptController);
            }

            Instance = instance;
            this.secureAlias = secureAlias;
            sysbus = machine.GetSystemBus(this);
        }

        public void Reset()
        {
            state.Reset();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!IsAlignedInWindow(offset))
            {
                this.NoisyLog("Unaligned/out-of-range TZSC read at 0x{0:X}", offset);
                return 0;
            }
            GetTransactionAttributes(out var secure, out var privileged);
            return state.Read(offset, secure, privileged);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!IsAlignedInWindow(offset))
            {
                this.NoisyLog("Unaligned/out-of-range TZSC write at 0x{0:X}", offset);
                return;
            }
            GetTransactionAttributes(out var secure, out var privileged);
            state.Write(offset, value, secure, privileged);
        }

        public bool IsPeripheralSecure(int eventInput)
        {
            return state.IsPeripheralSecure(eventInput);
        }

        public bool IsPeripheralPrivileged(int eventInput)
        {
            return state.IsPeripheralPrivileged(eventInput);
        }

        public bool CanAccessPeripheral(int eventInput, bool transactionSecure,
            bool privileged)
        {
            return state.CanAccessPeripheral(eventInput, transactionSecure,
                privileged);
        }

        public ulong IllegalAccessCount => state.IllegalAccessCount;

        public ulong RestrictedBitWriteCount => state.RestrictedBitWriteCount;

        public ulong LockedWriteCount => state.LockedWriteCount;

        // Keys 0..127 use TZSC event-input numbering for the SECCFGR level;
        // the matching PRIVCFGR level is exported at key +128.  Targets can
        // therefore consume live attribution without monitor polling.
        public IReadOnlyDictionary<int, IGPIO> Connections =>
            state.Connections;

        public const int PrivilegeOutputBase = 128;

        public int Instance { get; }

        public long Size => RegisterWindowSize;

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
            privileged = true;
        }

        private static bool IsAlignedInWindow(long offset)
        {
            return offset >= 0 && offset < RegisterWindowSize
                && (offset & 0x3) == 0;
        }

        private static void ValidateInstance(int instance)
        {
            if(instance != 1 && instance != 2)
            {
                throw new ArgumentOutOfRangeException(nameof(instance),
                    "STM32U575 implements GTZC instances 1 and 2 only");
            }
        }

        private sealed class TZSCState
        {
            public TZSCState(int instance,
                STM32U5_GTZC_TZIC interruptController)
            {
                this.interruptController = interruptController;
                attributeRegisterCount = instance == 1 ? 3 : 1;
                attributeMasks = instance == 1
                    ? GTZC1AttributeMasks
                    : GTZC2AttributeMasks;
                selfEventInput = instance == 1
                    ? STM32U5_GTZC_TZIC.GTZC1_TZSCEventInput
                    : STM32U5_GTZC_TZIC.GTZC2_TZSCEventInput;
                security = new uint[attributeRegisterCount];
                privilege = new uint[attributeRegisterCount];
                var attributeConnections = new Dictionary<int, IGPIO>();
                for(var register = 0; register < attributeRegisterCount;
                    register++)
                {
                    for(var bit = 0; bit < BitsPerRegister; bit++)
                    {
                        if((attributeMasks[register] & (1U << bit)) == 0)
                        {
                            continue;
                        }
                        var eventInput = register * BitsPerRegister + bit;
                        attributeConnections[eventInput] = new GPIO();
                        attributeConnections[
                            PrivilegeOutputBase + eventInput] = new GPIO();
                    }
                }
                Connections = new ReadOnlyDictionary<int, IGPIO>(
                    attributeConnections);
                watermarkRegions = instance == 1
                    ? CreateGTZC1WatermarkRegions()
                    : Array.Empty<WatermarkRegion>();
                Reset();
            }

            public void Reset()
            {
                lock(locker)
                {
                    control = 0;
                    Array.Clear(security, 0, security.Length);
                    Array.Clear(privilege, 0, privilege.Length);
                    UpdateAttributeOutputsLocked();
                    foreach(var region in watermarkRegions)
                    {
                        region.Configuration = 0;
                        region.Range = 0;
                    }
                    illegalAccessCount = 0;
                    restrictedBitWriteCount = 0;
                    lockedWriteCount = 0;
                }
            }

            public uint Read(long offset, bool secureAccess,
                bool privilegedAccess)
            {
                lock(locker)
                {
                    if(offset == ControlOffset)
                    {
                        if(!AuthorizeSecurePrivilegedLocked(secureAccess,
                            privilegedAccess))
                        {
                            return 0;
                        }
                        return control;
                    }

                    var securityIndex = RegisterIndex(offset,
                        SecurityBaseOffset, attributeRegisterCount);
                    if(securityIndex >= 0)
                    {
                        // RM0456 explicitly authorizes every transaction type
                        // to read SECCFGRx and PRIVCFGRx.
                        return security[securityIndex];
                    }
                    var privilegeIndex = RegisterIndex(offset,
                        PrivilegeBaseOffset, attributeRegisterCount);
                    if(privilegeIndex >= 0)
                    {
                        return privilege[privilegeIndex];
                    }

                    var watermark = FindWatermark(offset, out var isRange);
                    if(watermark != null)
                    {
                        if(!AuthorizeSecurePrivilegedLocked(secureAccess,
                            privilegedAccess))
                        {
                            return 0;
                        }
                        return isRange
                            ? watermark.Range
                            : watermark.Configuration;
                    }
                    return 0;
                }
            }

            public void Write(long offset, uint value, bool secureAccess,
                bool privilegedAccess)
            {
                lock(locker)
                {
                    if(offset == ControlOffset)
                    {
                        if(!AuthorizeSecurePrivilegedLocked(secureAccess,
                            privilegedAccess))
                        {
                            return;
                        }
                        // LCK is set-only until system reset.
                        control |= value & ControlLock;
                        return;
                    }

                    var securityIndex = RegisterIndex(offset,
                        SecurityBaseOffset, attributeRegisterCount);
                    if(securityIndex >= 0)
                    {
                        WriteSecurityLocked(securityIndex, value,
                            secureAccess, privilegedAccess);
                        return;
                    }
                    var privilegeIndex = RegisterIndex(offset,
                        PrivilegeBaseOffset, attributeRegisterCount);
                    if(privilegeIndex >= 0)
                    {
                        WritePrivilegeLocked(privilegeIndex, value,
                            secureAccess, privilegedAccess);
                        return;
                    }

                    var watermark = FindWatermark(offset, out var isRange);
                    if(watermark != null)
                    {
                        if(!AuthorizeSecurePrivilegedLocked(secureAccess,
                            privilegedAccess))
                        {
                            return;
                        }
                        WriteWatermarkLocked(watermark, isRange, value);
                    }
                }
            }

            public bool IsPeripheralSecure(int eventInput)
            {
                lock(locker)
                {
                    DecodeAttributeEvent(eventInput, out var register,
                        out var bit);
                    return (security[register] & (1U << bit)) != 0;
                }
            }

            public bool IsPeripheralPrivileged(int eventInput)
            {
                lock(locker)
                {
                    DecodeAttributeEvent(eventInput, out var register,
                        out var bit);
                    return (privilege[register] & (1U << bit)) != 0;
                }
            }

            public bool CanAccessPeripheral(int eventInput,
                bool transactionSecure, bool privilegedAccess)
            {
                lock(locker)
                {
                    DecodeAttributeEvent(eventInput, out var register,
                        out var bit);
                    var mask = 1U << bit;
                    if((security[register] & mask) != 0 && !transactionSecure)
                    {
                        return false;
                    }
                    if((privilege[register] & mask) != 0 && !privilegedAccess)
                    {
                        return false;
                    }
                    return true;
                }
            }

            public ulong IllegalAccessCount
            {
                get
                {
                    lock(locker)
                    {
                        return illegalAccessCount;
                    }
                }
            }

            public ulong RestrictedBitWriteCount
            {
                get
                {
                    lock(locker)
                    {
                        return restrictedBitWriteCount;
                    }
                }
            }

            public ulong LockedWriteCount
            {
                get
                {
                    lock(locker)
                    {
                        return lockedWriteCount;
                    }
                }
            }

            public IReadOnlyDictionary<int, IGPIO> Connections { get; }

            private void WriteSecurityLocked(int index, uint value,
                bool secureAccess, bool privilegedAccess)
            {
                if(!secureAccess)
                {
                    RecordSecurityViolationLocked();
                    return;
                }
                var implementedMask = attributeMasks[index];
                var writableMask = privilegedAccess
                    ? implementedMask
                    : implementedMask & ~privilege[index];
                restrictedBitWriteCount += CountChangedBits(
                    security[index], value, implementedMask & ~writableMask);
                if((control & ControlLock) != 0)
                {
                    lockedWriteCount++;
                    return;
                }
                security[index] = (security[index] & ~writableMask)
                    | (value & writableMask);
                UpdateAttributeOutputsLocked(index);
            }

            private void WritePrivilegeLocked(int index, uint value,
                bool secureAccess, bool privilegedAccess)
            {
                var implementedMask = attributeMasks[index];
                var securityBlockedMask = secureAccess
                    ? 0U
                    : implementedMask & security[index];
                if(CountChangedBits(privilege[index], value,
                    securityBlockedMask) != 0)
                {
                    // Security has priority over privilege. This remains an
                    // ILA even when the same transaction is unprivileged or
                    // when the configuration has already been locked.
                    RecordSecurityViolationLocked();
                }
                if(!privilegedAccess)
                {
                    restrictedBitWriteCount += CountChangedBits(
                        privilege[index], value, implementedMask);
                    return;
                }

                var writableMask = secureAccess
                    ? implementedMask
                    : implementedMask & ~security[index];
                var blockedMask = implementedMask & ~writableMask;
                restrictedBitWriteCount += CountChangedBits(
                    privilege[index], value, blockedMask);
                if((control & ControlLock) != 0)
                {
                    lockedWriteCount++;
                    return;
                }
                privilege[index] = (privilege[index] & ~writableMask)
                    | (value & writableMask);
                UpdateAttributeOutputsLocked(index);
            }

            private void UpdateAttributeOutputsLocked(int onlyRegister = -1)
            {
                for(var register = 0; register < attributeRegisterCount;
                    register++)
                {
                    if(onlyRegister >= 0 && register != onlyRegister)
                    {
                        continue;
                    }
                    for(var bit = 0; bit < BitsPerRegister; bit++)
                    {
                        var mask = 1U << bit;
                        if((attributeMasks[register] & mask) == 0)
                        {
                            continue;
                        }
                        var eventInput = register * BitsPerRegister + bit;
                        Connections[eventInput].Set(
                            (security[register] & mask) != 0);
                        Connections[PrivilegeOutputBase + eventInput].Set(
                            (privilege[register] & mask) != 0);
                    }
                }
            }

            private void WriteWatermarkLocked(WatermarkRegion region,
                bool isRange, uint value)
            {
                if((region.Configuration & WatermarkLock) != 0)
                {
                    lockedWriteCount++;
                    return;
                }
                if(!isRange)
                {
                    var configuration = value & WatermarkConfigurationMask;
                    if(GetWatermarkLength(region.Range) == 0)
                    {
                        configuration &= ~WatermarkEnable;
                    }
                    region.Configuration = configuration;
                    return;
                }

                var start = (int)(value & WatermarkStartMask);
                var length = (int)((value & WatermarkLengthMask)
                    >> WatermarkLengthShift);
                if(start >= region.MaximumUnits)
                {
                    length = 0;
                }
                else if(length > region.MaximumUnits - start)
                {
                    length = region.MaximumUnits - start;
                }
                region.Range = (uint)start
                    | ((uint)length << WatermarkLengthShift);
                if(length == 0)
                {
                    region.Configuration &= ~WatermarkEnable;
                }
            }

            private bool AuthorizeSecurePrivilegedLocked(bool secureAccess,
                bool privilegedAccess)
            {
                if(!secureAccess)
                {
                    // SECCFGRx/PRIVCFGRx are the explicit public-read
                    // exception in RM0456 5.4.2. Other secure-only TZSC
                    // registers are RAZ/WI and raise the TZSC security ILA.
                    RecordSecurityViolationLocked();
                    return false;
                }
                // Illegal unprivileged data accesses are silent RAZ/WI.
                return privilegedAccess;
            }

            private void RecordSecurityViolationLocked()
            {
                illegalAccessCount++;
                interruptController?.ReportIllegalAccess(selfEventInput);
            }

            private void DecodeAttributeEvent(int eventInput,
                out int register, out int bit)
            {
                if(eventInput < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(eventInput));
                }
                register = eventInput / BitsPerRegister;
                bit = eventInput % BitsPerRegister;
                if(register >= attributeRegisterCount
                    || (attributeMasks[register] & (1U << bit)) == 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(eventInput),
                        "Event input is not a U575 TZSC-configurable peripheral");
                }
            }

            private WatermarkRegion FindWatermark(long offset,
                out bool isRange)
            {
                foreach(var region in watermarkRegions)
                {
                    if(offset == region.ConfigurationOffset)
                    {
                        isRange = false;
                        return region;
                    }
                    if(offset == region.RangeOffset)
                    {
                        isRange = true;
                        return region;
                    }
                }
                isRange = false;
                return null;
            }

            private static int RegisterIndex(long offset, long baseOffset,
                int count)
            {
                var relative = offset - baseOffset;
                if(relative < 0 || (relative & 0x3) != 0)
                {
                    return -1;
                }
                var index = (int)(relative / 4);
                return index < count ? index : -1;
            }

            private static ulong CountChangedBits(uint oldValue,
                uint newValue, uint mask)
            {
                var changed = (oldValue ^ newValue) & mask;
                ulong count = 0;
                while(changed != 0)
                {
                    changed &= changed - 1;
                    count++;
                }
                return count;
            }

            private static int GetWatermarkLength(uint range)
            {
                return (int)((range & WatermarkLengthMask)
                    >> WatermarkLengthShift);
            }

            private static WatermarkRegion[] CreateGTZC1WatermarkRegions()
            {
                return new[]
                {
                    new WatermarkRegion(0x40, 0x44, ExternalMemoryUnits),
                    new WatermarkRegion(0x48, 0x4C, ExternalMemoryUnits),
                    new WatermarkRegion(0x50, 0x54, ExternalMemoryUnits),
                    new WatermarkRegion(0x58, 0x5C, ExternalMemoryUnits),
                    new WatermarkRegion(0x60, 0x64, ExternalMemoryUnits),
                    new WatermarkRegion(0x70, 0x74, BackupSramUnits),
                    new WatermarkRegion(0x80, 0x84, ExternalMemoryUnits),
                    new WatermarkRegion(0x88, 0x8C, ExternalMemoryUnits),
                };
            }

            private sealed class WatermarkRegion
            {
                public WatermarkRegion(long configurationOffset,
                    long rangeOffset, int maximumUnits)
                {
                    ConfigurationOffset = configurationOffset;
                    RangeOffset = rangeOffset;
                    MaximumUnits = maximumUnits;
                }

                public long ConfigurationOffset { get; }
                public long RangeOffset { get; }
                public int MaximumUnits { get; }
                public uint Configuration { get; set; }
                public uint Range { get; set; }
            }

            private readonly object locker = new object();
            private readonly int attributeRegisterCount;
            private readonly uint[] attributeMasks;
            private readonly uint[] security;
            private readonly uint[] privilege;
            private readonly WatermarkRegion[] watermarkRegions;
            private readonly STM32U5_GTZC_TZIC interruptController;
            private readonly int selfEventInput;
            private uint control;
            private ulong illegalAccessCount;
            private ulong restrictedBitWriteCount;
            private ulong lockedWriteCount;

            private static readonly uint[] GTZC1AttributeMasks =
            {
                // Do not replace group 3 with the family-wide 0x007FFFFF:
                // bits 11, 14 and 15 are reserved on STM32U575.
                0x000FFFFFU,
                0x000001FFU,
                0x007F37FFU,
            };

            private static readonly uint[] GTZC2AttributeMasks =
            {
                0x00001BFFU,
            };
        }

        private readonly IBusController sysbus;
        private readonly bool secureAlias;
        private readonly TZSCState state;

        private const int BitsPerRegister = 32;
        private const int ExternalMemoryUnits = 0x800; // 256 MiB / 128 KiB
        private const int BackupSramUnits = 0x40;      // 2 KiB / 32 bytes
        private const long RegisterWindowSize = 0x400;
        private const long ControlOffset = 0x00;
        private const long SecurityBaseOffset = 0x10;
        private const long PrivilegeBaseOffset = 0x20;
        private const uint ControlLock = 1U << 0;
        private const uint WatermarkEnable = 1U << 0;
        private const uint WatermarkLock = 1U << 1;
        private const uint WatermarkConfigurationMask = 0x00000303U;
        private const uint WatermarkStartMask = 0x000007FFU;
        private const int WatermarkLengthShift = 16;
        private const uint WatermarkLengthMask = 0x0FFF0000U;
    }
}
