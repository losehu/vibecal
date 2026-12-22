// STM32U575 2-MiB dual-bank embedded Flash model.
//
// The physical array and its secure/non-secure register views are deliberately
// separate objects. Both memory aliases must register the same
// STM32U5_FlashArray, while two STM32U5_FlashRegisters frontends select the
// fallback transaction security used by monitor/debug accesses. CPU accesses
// use Cortex-M33 transaction attribution instead.
//
// This first behavioral stage implements the architecturally observable main
// memory operations: erased 0xFF state, 128-bit normal programming, 128-byte
// burst programming, page/bank erase, key/lock sequences, WDW/error/EOP flags,
// W1C status bits and level interrupts. It does not fabricate OTP programming,
// option-byte loading/programming, ECC codewords, WRP/HDP/RDP/TZEN/privilege
// enforcement, power/PVT or cycle timing behavior. Those omissions are exposed
// through counters and comments rather than papered over with firmware address
// or PC hooks.

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.Memory;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    // ArrayMemory is intentional. Renode 1.16.1 has no IExecutableIO marker;
    // its translation backend recognizes ArrayMemory/IMemory as executable.
    // The inherited bulk WriteBytes path remains a host image-loading path
    // (LoadELF/LoadBinary). Guest CPU and DMA transactions use the narrow bus
    // methods overridden below and therefore cannot bypass the Flash program
    // state machine.
    public class STM32U5_FlashArray : ArrayMemory
    {
        public STM32U5_FlashArray(IMachine machine, long size = FlashSize)
            : base(ValidateSize(size), ErasedByte)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }

            sysbus = machine.GetSystemBus(this);
            NonSecureIRQ = new GPIO();
            SecureIRQ = new GPIO();
            ResetController();
        }

        // A reset never erases embedded Flash. ArrayMemory.Reset() is already
        // a no-op in Renode 1.16.1; this method documents that silicon rule and
        // keeps direct host calls equally explicit.
        public new void Reset()
        {
        }

        public override void WriteByte(long offset, byte value)
        {
            ProgramAccess(offset, value, 1);
        }

        public override void WriteWord(long offset, ushort value)
        {
            ProgramAccess(offset, value, 2);
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            ProgramAccess(offset, value, 4);
        }

        public override void WriteQuadWord(long offset, ulong value)
        {
            // STM32U575 accepts four successive 32-bit writes, not an 8-byte
            // bus write, for both normal and burst programming.
            ProgramAccess(offset, value, 8);
        }

        public GPIO NonSecureIRQ { get; }
        public GPIO SecureIRQ { get; }

        public ulong ProgramOperationCount
        {
            get
            {
                lock(locker)
                {
                    return programOperationCount;
                }
            }
        }

        public ulong PageEraseOperationCount
        {
            get
            {
                lock(locker)
                {
                    return pageEraseOperationCount;
                }
            }
        }

        public ulong BankEraseOperationCount
        {
            get
            {
                lock(locker)
                {
                    return bankEraseOperationCount;
                }
            }
        }

        public ulong RejectedOperationCount
        {
            get
            {
                lock(locker)
                {
                    return rejectedOperationCount;
                }
            }
        }

        public ulong UnsupportedOptionOrProtectionOperationCount
        {
            get
            {
                lock(locker)
                {
                    return unsupportedOptionOrProtectionOperationCount;
                }
            }
        }

        public ulong UnsupportedEccOperationCount
        {
            get
            {
                lock(locker)
                {
                    return unsupportedEccOperationCount;
                }
            }
        }

        public ulong UnsupportedPowerOperationCount
        {
            get
            {
                lock(locker)
                {
                    return unsupportedPowerOperationCount;
                }
            }
        }

        internal void ResetController()
        {
            lock(locker)
            {
                accessControl = 0;
                nonSecureStatus = 0;
                secureStatus = 0;
                nonSecureControl = NonSecureControlReset;
                secureControl = SecureControlReset;
                eccRegister = 0;

                nonSecureKeyStage = 0;
                secureKeyStage = 0;
                optionKeyStage = 0;
                nonSecureKeySequenceBlocked = false;
                secureKeySequenceBlocked = false;
                optionKeySequenceBlocked = false;

                ClearWriteBufferLocked();
                programOperationCount = 0;
                pageEraseOperationCount = 0;
                bankEraseOperationCount = 0;
                rejectedOperationCount = 0;
                unsupportedOptionOrProtectionOperationCount = 0;
                unsupportedEccOperationCount = 0;
                unsupportedPowerOperationCount = 0;
                UpdateInterruptsLocked();
            }
        }

        internal uint ReadRegister(long offset, bool secureAccess)
        {
            lock(locker)
            {
                switch(offset)
                {
                case AccessControlOffset:
                    return accessControl;
                case NonSecureKeyOffset:
                case OptionKeyOffset:
                case PowerDownBank1KeyOffset:
                case PowerDownBank2KeyOffset:
                    return 0; // write-only
                case SecureKeyOffset:
                    return 0; // secure and write-only (RAZ to every reader)
                case NonSecureStatusOffset:
                    return nonSecureStatus;
                case SecureStatusOffset:
                    return secureAccess ? secureStatus : 0U;
                case NonSecureControlOffset:
                    return nonSecureControl;
                case SecureControlOffset:
                    return secureAccess ? secureControl : 0U;
                case EccOffset:
                    return eccRegister;
                case OperationStatusOffset:
                    // No asynchronous operation is invented in this untimed
                    // first stage, so interrupted-operation fields are zero.
                    return 0;
                default:
                    if(IsOptionOrProtectionRegister(offset))
                    {
                        // Option bytes are die/board provisioning state. A
                        // made-up reset image would be less faithful than an
                        // explicit unavailable value.
                        return 0;
                    }
                    this.NoisyLog("Read from undefined FLASH offset 0x{0:X}", offset);
                    return 0;
                }
            }
        }

        internal void WriteRegister(long offset, uint value, uint writeMask,
            bool secureAccess)
        {
            lock(locker)
            {
                switch(offset)
                {
                case AccessControlOffset:
                    accessControl = (accessControl & ~(AccessControlWritableMask & writeMask))
                        | (value & AccessControlWritableMask & writeMask);
                    return;
                case NonSecureKeyOffset:
                    WriteMainKeyLocked(secure: false, value, writeMask);
                    return;
                case SecureKeyOffset:
                    if(secureAccess)
                    {
                        WriteMainKeyLocked(secure: true, value, writeMask);
                    }
                    return;
                case OptionKeyOffset:
                    WriteOptionKeyLocked(value, writeMask);
                    return;
                case PowerDownBank1KeyOffset:
                case PowerDownBank2KeyOffset:
                    // Bank power-down/wakeup latency and key consumption are
                    // outside this first main-memory operation stage.
                    unsupportedPowerOperationCount++;
                    return;
                case NonSecureStatusOffset:
                    nonSecureStatus &= ~(value & writeMask & NonSecureStatusW1CMask);
                    UpdateInterruptsLocked();
                    return;
                case SecureStatusOffset:
                    if(secureAccess)
                    {
                        secureStatus &= ~(value & writeMask & SecureStatusW1CMask);
                        UpdateInterruptsLocked();
                    }
                    return;
                case NonSecureControlOffset:
                    WriteControlLocked(secureOperation: false, value, writeMask,
                        secureAccess);
                    return;
                case SecureControlOffset:
                    if(secureAccess)
                    {
                        WriteControlLocked(secureOperation: true, value, writeMask,
                            secureAccess: true);
                    }
                    return;
                case EccOffset:
                    WriteEccLocked(value, writeMask);
                    return;
                case OperationStatusOffset:
                    return; // read-only
                default:
                    if(IsOptionOrProtectionRegister(offset))
                    {
                        unsupportedOptionOrProtectionOperationCount++;
                        this.NoisyLog(
                            "Ignoring unsupported FLASH option/protection write at 0x{0:X}: 0x{1:X8}",
                            offset, value & writeMask);
                        return;
                    }
                    this.NoisyLog(
                        "Write to undefined FLASH offset 0x{0:X}: 0x{1:X8}",
                        offset, value & writeMask);
                    return;
                }
            }
        }

        private void ProgramAccess(long offset, ulong value, int width)
        {
            lock(locker)
            {
                var secureOperation = IsSecureTransactionLocked();
                var control = secureOperation ? secureControl : nonSecureControl;

                if(offset < 0 || offset > FlashSize - width)
                {
                    RejectLocked(secureOperation, StatusProgrammingSequenceError,
                        "program address outside the U575 Flash array");
                    return;
                }
                if((control & ControlProgram) == 0)
                {
                    RejectLocked(secureOperation, StatusProgrammingSequenceError,
                        "data write while PG is clear");
                    return;
                }
                if((control & (ControlPageErase | ControlMassEraseBank1
                    | ControlMassEraseBank2)) != 0)
                {
                    RejectLocked(secureOperation, StatusProgrammingSequenceError,
                        "program requested while an erase mode is selected");
                    return;
                }
                if(width != 4)
                {
                    RejectLocked(secureOperation, StatusSizeError,
                        "Flash programming requires a 32-bit bus write");
                    return;
                }
                if(HasProgrammingErrorLocked(secureOperation))
                {
                    RejectLocked(secureOperation, StatusProgrammingSequenceError,
                        "previous programming error was not cleared");
                    return;
                }

                var wordsRequired = (control & ControlBurstWrite) != 0
                    ? BurstWordCount
                    : NormalWordCount;
                var alignment = wordsRequired * sizeof(uint);
                if(writeBufferCount == 0)
                {
                    if((offset & (alignment - 1)) != 0)
                    {
                        RejectLocked(secureOperation, StatusAlignmentError,
                            "first Flash write is not aligned to its programming unit");
                        return;
                    }
                    writeBufferStart = offset;
                    writeBufferSecure = secureOperation;
                    writeBufferWordsRequired = wordsRequired;
                }
                else if(writeBufferSecure != secureOperation
                    || writeBufferWordsRequired != wordsRequired
                    || offset != writeBufferStart + writeBufferCount * sizeof(uint))
                {
                    RejectLocked(secureOperation, StatusAlignmentError,
                        "Flash programming words are not consecutive in one unit");
                    return;
                }

                writeBuffer[writeBufferCount++] = (uint)value;
                SetSharedStatusBitsLocked(StatusWaitDataToWrite);
                if(writeBufferCount != writeBufferWordsRequired)
                {
                    UpdateInterruptsLocked();
                    return;
                }

                CommitWriteBufferLocked();
            }
        }

        private void CommitWriteBufferLocked()
        {
            var secureOperation = writeBufferSecure;
            SetSharedStatusBitsLocked(StatusBusy);
            ClearSharedStatusBitsLocked(StatusWaitDataToWrite);

            var allInputZero = true;
            var allDestinationErased = true;
            for(var wordIndex = 0; wordIndex < writeBufferWordsRequired; wordIndex++)
            {
                var value = writeBuffer[wordIndex];
                allInputZero &= value == 0;
                var byteOffset = (int)writeBufferStart + wordIndex * sizeof(uint);
                for(var byteIndex = 0; byteIndex < sizeof(uint); byteIndex++)
                {
                    allDestinationErased &= array[byteOffset + byteIndex] == ErasedByte;
                }
            }

            // RM0456 permits programming an erased unit, plus a full-zero
            // programming value for an already programmed unit. Applying AND
            // preserves the physical one-to-zero invariant in both cases.
            if(!allDestinationErased && !allInputZero)
            {
                ClearSharedStatusBitsLocked(StatusBusy);
                RejectLocked(secureOperation, StatusProgrammingError,
                    "programming unit is not erased and input is not full zero");
                return;
            }

            for(var wordIndex = 0; wordIndex < writeBufferWordsRequired; wordIndex++)
            {
                var value = writeBuffer[wordIndex];
                var byteOffset = (int)writeBufferStart + wordIndex * sizeof(uint);
                for(var byteIndex = 0; byteIndex < sizeof(uint); byteIndex++)
                {
                    array[byteOffset + byteIndex] &= (byte)(value >> (8 * byteIndex));
                }
            }

            programOperationCount++;
            ClearWriteBufferLocked();
            ClearSharedStatusBitsLocked(StatusBusy | StatusWaitDataToWrite);
            CompleteOperationLocked(secureOperation);
        }

        private void WriteMainKeyLocked(bool secure, uint value, uint writeMask)
        {
            if(secure)
            {
                WriteMainKeyStateLocked(ref secureControl, ref secureKeyStage,
                    ref secureKeySequenceBlocked, true, value, writeMask);
            }
            else
            {
                WriteMainKeyStateLocked(ref nonSecureControl,
                    ref nonSecureKeyStage, ref nonSecureKeySequenceBlocked,
                    false, value, writeMask);
            }
        }

        private void WriteMainKeyStateLocked(ref uint control, ref int stage,
            ref bool blocked, bool secure, uint value, uint writeMask)
        {

            if((control & ControlLock) == 0 || blocked)
            {
                return;
            }
            if(writeMask != uint.MaxValue)
            {
                blocked = true;
                stage = 0;
                return;
            }
            if(stage == 0 && value == MainKey1)
            {
                stage = 1;
                return;
            }
            if(stage == 1 && value == MainKey2)
            {
                control &= ~ControlLock;
                stage = 0;
                return;
            }

            // RM0456 specifies that an unsuccessful sequence cannot be retried
            // until system reset (and produces a bus fault on silicon). Renode
            // 1.16.1's peripheral API cannot raise that precise AHB fault, so
            // the lockout is modeled and the missing fault is logged.
            blocked = true;
            stage = 0;
            this.NoisyLog("Wrong FLASH {0} key sequence; locked until reset",
                secure ? "secure" : "nonsecure");
        }

        private void WriteOptionKeyLocked(uint value, uint writeMask)
        {
            if((nonSecureControl & ControlLock) != 0
                || (nonSecureControl & ControlOptionLock) == 0
                || optionKeySequenceBlocked)
            {
                return;
            }
            if(writeMask != uint.MaxValue)
            {
                optionKeySequenceBlocked = true;
                optionKeyStage = 0;
                return;
            }
            if(optionKeyStage == 0 && value == OptionKey1)
            {
                optionKeyStage = 1;
                return;
            }
            if(optionKeyStage == 1 && value == OptionKey2)
            {
                nonSecureControl &= ~ControlOptionLock;
                optionKeyStage = 0;
                return;
            }

            optionKeySequenceBlocked = true;
            optionKeyStage = 0;
            this.NoisyLog("Wrong FLASH option key sequence; locked until reset");
        }

        private void WriteControlLocked(bool secureOperation, uint value,
            uint writeMask, bool secureAccess)
        {
            if(secureOperation)
            {
                WriteControlStateLocked(ref secureControl, true,
                    value, writeMask, secureAccess);
            }
            else
            {
                WriteControlStateLocked(ref nonSecureControl,
                    false, value, writeMask, secureAccess);
            }
        }

        private void WriteControlStateLocked(ref uint control,
            bool secureOperation, uint value, uint writeMask, bool secureAccess)
        {
            var writableMask = secureOperation
                ? SecureControlWritableMask
                : NonSecureControlWritableMask;

            if((control & ControlLock) != 0)
            {
                return;
            }

            var ordinaryMask = writableMask & writeMask
                & ~(ControlLock | ControlOptionLock | ControlStart
                    | ControlOptionStart);
            control = (control & ~ordinaryMask) | (value & ordinaryMask);

            if(!secureOperation && (writeMask & ControlOptionLock) != 0
                && (value & ControlOptionLock) != 0)
            {
                control |= ControlOptionLock;
            }

            if(!secureOperation && (writeMask & ControlOptionStart) != 0
                && (value & ControlOptionStart) != 0)
            {
                if((control & ControlOptionLock) != 0
                    || writeBufferCount != 0)
                {
                    RejectLocked(false, StatusProgrammingSequenceError,
                        "option start while locked or write buffer is pending");
                }
                else
                {
                    unsupportedOptionOrProtectionOperationCount++;
                    RejectLocked(false, StatusOptionWriteError,
                        "option-byte programming is not implemented");
                }
            }

            if(!secureOperation && (writeMask & ControlOptionByteLaunch) != 0
                && (value & ControlOptionByteLaunch) != 0)
            {
                unsupportedOptionOrProtectionOperationCount++;
                this.NoisyLog(
                    "Ignoring unsupported FLASH option-byte reload request");
            }

            if(secureOperation && (writeMask & ControlInvertSecurity) != 0
                && (value & ControlInvertSecurity) != 0)
            {
                unsupportedOptionOrProtectionOperationCount++;
                this.NoisyLog(
                    "FLASH SECCR.INV is stored, but Flash security attribution is not yet enforced");
            }

            if((writeMask & ControlStart) != 0 && (value & ControlStart) != 0)
            {
                // A secure transaction is not allowed to launch NSCR.STRT.
                if(!secureOperation && secureAccess)
                {
                    RejectLocked(false, StatusProgrammingSequenceError,
                        "secure transaction attempted NSCR.STRT");
                }
                else
                {
                    ExecuteEraseLocked(secureOperation);
                }
            }

            if((writeMask & ControlLock) != 0 && (value & ControlLock) != 0)
            {
                control |= ControlLock;
                if(!secureOperation)
                {
                    control |= ControlOptionLock;
                }
            }
        }

        private void ExecuteEraseLocked(bool secureOperation)
        {
            var control = secureOperation ? secureControl : nonSecureControl;
            var pageErase = (control & ControlPageErase) != 0;
            var bank1 = (control & ControlMassEraseBank1) != 0;
            var bank2 = (control & ControlMassEraseBank2) != 0;

            if(writeBufferCount != 0 || HasProgrammingErrorLocked(secureOperation)
                || (control & ControlProgram) != 0
                || (!pageErase && !bank1 && !bank2)
                || (pageErase && (bank1 || bank2)))
            {
                RejectLocked(secureOperation, StatusProgrammingSequenceError,
                    "invalid or overlapping Flash erase selection");
                ClearStartBitLocked(secureOperation);
                return;
            }

            SetSharedStatusBitsLocked(StatusBusy);
            if(pageErase)
            {
                var page = (int)((control & ControlPageNumberMask)
                    >> ControlPageNumberShift);
                if(page >= PagesPerBank)
                {
                    ClearSharedStatusBitsLocked(StatusBusy);
                    RejectLocked(secureOperation, StatusProgrammingSequenceError,
                        "page number is outside the U575 bank geometry");
                    ClearStartBitLocked(secureOperation);
                    return;
                }
                var selectedBank = (control & ControlBankSelect) != 0 ? 1 : 0;
                Array.Fill(array, ErasedByte,
                    selectedBank * BankSize + page * PageSize, PageSize);
                pageEraseOperationCount++;
            }
            else
            {
                if(bank1)
                {
                    Array.Fill(array, ErasedByte, 0, BankSize);
                    bankEraseOperationCount++;
                }
                if(bank2)
                {
                    Array.Fill(array, ErasedByte, BankSize, BankSize);
                    bankEraseOperationCount++;
                }
            }

            ClearSharedStatusBitsLocked(StatusBusy);
            ClearStartBitLocked(secureOperation);
            CompleteOperationLocked(secureOperation);
        }

        private void CompleteOperationLocked(bool secureOperation)
        {
            var control = secureOperation ? secureControl : nonSecureControl;
            if((control & ControlEndOfOperationInterruptEnable) != 0)
            {
                if(secureOperation)
                {
                    secureStatus |= StatusEndOfOperation;
                }
                else
                {
                    nonSecureStatus |= StatusEndOfOperation;
                }
            }
            UpdateInterruptsLocked();
        }

        private void RejectLocked(bool secureOperation, uint error,
            string description)
        {
            rejectedOperationCount++;
            ClearWriteBufferLocked();
            ClearSharedStatusBitsLocked(StatusBusy | StatusWaitDataToWrite);

            if(secureOperation)
            {
                secureStatus |= error;
            }
            else
            {
                nonSecureStatus |= error;
            }
            var control = secureOperation ? secureControl : nonSecureControl;
            if((control & ControlErrorInterruptEnable) != 0)
            {
                if(secureOperation)
                {
                    secureStatus |= StatusOperationError;
                }
                else
                {
                    nonSecureStatus |= StatusOperationError;
                }
            }
            this.NoisyLog("Rejected {0} FLASH operation: {1}",
                secureOperation ? "secure" : "nonsecure", description);
            UpdateInterruptsLocked();
        }

        private void WriteEccLocked(uint value, uint writeMask)
        {
            // The interrupt-enable and documented W1C flags have the correct
            // programmer view, but no ECC codeword/fault model is invented.
            var writable = EccInterruptEnable & writeMask;
            eccRegister = (eccRegister & ~writable) | (value & writable);
            eccRegister &= ~(value & writeMask & EccW1CMask);
            if((value & writeMask & ~(EccInterruptEnable | EccW1CMask)) != 0)
            {
                unsupportedEccOperationCount++;
            }
            UpdateInterruptsLocked();
        }

        private bool HasProgrammingErrorLocked(bool secureOperation)
        {
            var status = secureOperation ? secureStatus : nonSecureStatus;
            return (status & (secureOperation
                ? SecureProgrammingErrorMask
                : NonSecureProgrammingErrorMask)) != 0;
        }

        private bool IsSecureTransactionLocked()
        {
            if(!sysbus.TryGetCurrentContextState<CortexM.ContextState>(out _,
                out var state))
            {
                // Debug/monitor and the current GPDMA model carry no Arm
                // security metadata. Treating such narrow accesses as
                // nonsecure is conservative; secure DMA attribution remains
                // an explicit whole-chip integration gap.
                return false;
            }
            return (bool)state.AttributionSecure;
        }

        private void SetSharedStatusBitsLocked(uint bits)
        {
            nonSecureStatus |= bits;
            secureStatus |= bits;
        }

        private void ClearSharedStatusBitsLocked(uint bits)
        {
            nonSecureStatus &= ~bits;
            secureStatus &= ~bits;
        }

        private void ClearStartBitLocked(bool secureOperation)
        {
            if(secureOperation)
            {
                secureControl &= ~ControlStart;
            }
            else
            {
                nonSecureControl &= ~ControlStart;
            }
        }

        private void ClearWriteBufferLocked()
        {
            Array.Clear(writeBuffer, 0, writeBuffer.Length);
            writeBufferStart = 0;
            writeBufferCount = 0;
            writeBufferWordsRequired = 0;
            writeBufferSecure = false;
        }

        private void UpdateInterruptsLocked()
        {
            NonSecureIRQ.Set((nonSecureStatus
                & (StatusEndOfOperation | StatusOperationError)) != 0
                || ((eccRegister & EccCorrected) != 0
                    && (eccRegister & EccInterruptEnable) != 0));
            SecureIRQ.Set((secureStatus
                & (StatusEndOfOperation | StatusOperationError)) != 0);
        }

        private static bool IsOptionOrProtectionRegister(long offset)
        {
            return offset >= OptionRegisterOffset
                && offset <= LastDefinedRegisterOffset
                && (offset & 0x3) == 0;
        }

        private static ulong ValidateSize(long size)
        {
            if(size != FlashSize)
            {
                throw new ArgumentOutOfRangeException(nameof(size),
                    "STM32U575 Flash size must be exactly 2 MiB");
            }
            return (ulong)size;
        }

        private readonly object locker = new object();
        private readonly IBusController sysbus;
        private readonly uint[] writeBuffer = new uint[BurstWordCount];

        private uint accessControl;
        private uint nonSecureStatus;
        private uint secureStatus;
        private uint nonSecureControl;
        private uint secureControl;
        private uint eccRegister;
        private int nonSecureKeyStage;
        private int secureKeyStage;
        private int optionKeyStage;
        private bool nonSecureKeySequenceBlocked;
        private bool secureKeySequenceBlocked;
        private bool optionKeySequenceBlocked;
        private long writeBufferStart;
        private int writeBufferCount;
        private int writeBufferWordsRequired;
        private bool writeBufferSecure;
        private ulong programOperationCount;
        private ulong pageEraseOperationCount;
        private ulong bankEraseOperationCount;
        private ulong rejectedOperationCount;
        private ulong unsupportedOptionOrProtectionOperationCount;
        private ulong unsupportedEccOperationCount;
        private ulong unsupportedPowerOperationCount;

        public const long FlashSize = 0x200000;
        public const int BankSize = 0x100000;
        public const int PageSize = 0x2000;
        public const int PagesPerBank = 128;

        private const byte ErasedByte = 0xFF;
        private const int NormalWordCount = 4;
        private const int BurstWordCount = 32;

        private const long AccessControlOffset = 0x00;
        private const long NonSecureKeyOffset = 0x08;
        private const long SecureKeyOffset = 0x0C;
        private const long OptionKeyOffset = 0x10;
        private const long PowerDownBank1KeyOffset = 0x18;
        private const long PowerDownBank2KeyOffset = 0x1C;
        private const long NonSecureStatusOffset = 0x20;
        private const long SecureStatusOffset = 0x24;
        private const long NonSecureControlOffset = 0x28;
        private const long SecureControlOffset = 0x2C;
        private const long EccOffset = 0x30;
        private const long OperationStatusOffset = 0x34;
        private const long OptionRegisterOffset = 0x40;
        private const long LastDefinedRegisterOffset = 0x10C;

        private const uint MainKey1 = 0x45670123;
        private const uint MainKey2 = 0xCDEF89AB;
        private const uint OptionKey1 = 0x08192A3B;
        private const uint OptionKey2 = 0x4C5D6E7F;

        private const uint AccessControlWritableMask = 0x0000790F;

        private const uint StatusEndOfOperation = 1U << 0;
        private const uint StatusOperationError = 1U << 1;
        private const uint StatusProgrammingError = 1U << 3;
        private const uint StatusWriteProtectionError = 1U << 4;
        private const uint StatusAlignmentError = 1U << 5;
        private const uint StatusSizeError = 1U << 6;
        private const uint StatusProgrammingSequenceError = 1U << 7;
        private const uint StatusOptionWriteError = 1U << 13;
        private const uint StatusBusy = 1U << 16;
        private const uint StatusWaitDataToWrite = 1U << 17;
        private const uint NonSecureStatusW1CMask = StatusEndOfOperation
            | StatusOperationError | StatusProgrammingError
            | StatusWriteProtectionError | StatusAlignmentError
            | StatusSizeError | StatusProgrammingSequenceError
            | StatusOptionWriteError;
        private const uint SecureStatusW1CMask = StatusEndOfOperation
            | StatusOperationError | StatusProgrammingError
            | StatusWriteProtectionError | StatusAlignmentError
            | StatusSizeError | StatusProgrammingSequenceError;
        private const uint NonSecureProgrammingErrorMask =
            StatusProgrammingError | StatusWriteProtectionError
            | StatusAlignmentError | StatusSizeError
            | StatusProgrammingSequenceError | StatusOptionWriteError;
        private const uint SecureProgrammingErrorMask =
            StatusProgrammingError | StatusWriteProtectionError
            | StatusAlignmentError | StatusSizeError
            | StatusProgrammingSequenceError;

        private const uint ControlProgram = 1U << 0;
        private const uint ControlPageErase = 1U << 1;
        private const uint ControlMassEraseBank1 = 1U << 2;
        private const int ControlPageNumberShift = 3;
        private const uint ControlPageNumberMask = 0xFFU << ControlPageNumberShift;
        private const uint ControlBankSelect = 1U << 11;
        private const uint ControlBurstWrite = 1U << 14;
        private const uint ControlMassEraseBank2 = 1U << 15;
        private const uint ControlStart = 1U << 16;
        private const uint ControlOptionStart = 1U << 17;
        private const uint ControlEndOfOperationInterruptEnable = 1U << 24;
        private const uint ControlErrorInterruptEnable = 1U << 25;
        private const uint ControlOptionByteLaunch = 1U << 27;
        private const uint ControlInvertSecurity = 1U << 29;
        private const uint ControlOptionLock = 1U << 30;
        private const uint ControlLock = 1U << 31;
        private const uint CommonControlWritableMask = ControlProgram
            | ControlPageErase | ControlMassEraseBank1 | ControlPageNumberMask
            | ControlBankSelect | ControlBurstWrite | ControlMassEraseBank2
            | ControlStart | ControlEndOfOperationInterruptEnable
            | ControlErrorInterruptEnable | ControlLock;
        private const uint NonSecureControlWritableMask =
            CommonControlWritableMask | ControlOptionStart | ControlOptionLock;
        private const uint SecureControlWritableMask =
            CommonControlWritableMask | ControlInvertSecurity;
        private const uint NonSecureControlReset = ControlLock | ControlOptionLock;
        private const uint SecureControlReset = ControlLock;

        private const uint EccCorrected = 1U << 30;
        private const uint EccDetected = 1U << 31;
        private const uint EccInterruptEnable = 1U << 24;
        private const uint EccW1CMask = EccCorrected | EccDetected;
    }

    // One instance is registered at 0x40022000 (secureAlias=false) and another
    // at 0x50022000 (secureAlias=true). Both point to the same FlashArray.
    public class STM32U5_FlashRegisters : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_FlashRegisters(IMachine machine, STM32U5_FlashArray flash,
            bool secureAlias = false)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(flash == null)
            {
                throw new ArgumentNullException(nameof(flash));
            }
            this.flash = flash;
            this.secureAlias = secureAlias;
            sysbus = machine.GetSystemBus(this);
        }

        public void Reset()
        {
            flash.ResetController();
        }

        public byte ReadByte(long offset)
        {
            var alignedOffset = offset & ~0x3L;
            var shift = (int)(offset & 0x3) * 8;
            return (byte)(ReadAligned(alignedOffset) >> shift);
        }

        public ushort ReadWord(long offset)
        {
            if((offset & 0x3) == 0x3)
            {
                this.NoisyLog("Unaligned FLASH register half-word read at 0x{0:X}", offset);
                return 0;
            }
            var alignedOffset = offset & ~0x3L;
            var shift = (int)(offset & 0x3) * 8;
            return (ushort)(ReadAligned(alignedOffset) >> shift);
        }

        public uint ReadDoubleWord(long offset)
        {
            if((offset & 0x3) != 0)
            {
                this.NoisyLog("Unaligned FLASH register word read at 0x{0:X}", offset);
                return 0;
            }
            return ReadAligned(offset);
        }

        public void WriteByte(long offset, byte value)
        {
            var alignedOffset = offset & ~0x3L;
            var shift = (int)(offset & 0x3) * 8;
            WriteAligned(alignedOffset, (uint)value << shift, 0xFFU << shift);
        }

        public void WriteWord(long offset, ushort value)
        {
            if((offset & 0x3) == 0x3)
            {
                this.NoisyLog("Unaligned FLASH register half-word write at 0x{0:X}", offset);
                return;
            }
            var alignedOffset = offset & ~0x3L;
            var shift = (int)(offset & 0x3) * 8;
            WriteAligned(alignedOffset, (uint)value << shift, 0xFFFFU << shift);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if((offset & 0x3) != 0)
            {
                this.NoisyLog("Unaligned FLASH register word write at 0x{0:X}", offset);
                return;
            }
            WriteAligned(offset, value, uint.MaxValue);
        }

        public GPIO IRQ => secureAlias ? flash.SecureIRQ : flash.NonSecureIRQ;

        public long Size => RegisterWindowSize;

        private uint ReadAligned(long offset)
        {
            if(offset < 0 || offset >= RegisterWindowSize)
            {
                this.NoisyLog("FLASH register read outside window at 0x{0:X}", offset);
                return 0;
            }
            return flash.ReadRegister(offset, IsSecureAccess());
        }

        private void WriteAligned(long offset, uint value, uint mask)
        {
            if(offset < 0 || offset >= RegisterWindowSize)
            {
                this.NoisyLog("FLASH register write outside window at 0x{0:X}", offset);
                return;
            }
            flash.WriteRegister(offset, value, mask, IsSecureAccess());
        }

        private bool IsSecureAccess()
        {
            if(sysbus.TryGetCurrentContextState<CortexM.ContextState>(out _,
                out var state))
            {
                return (bool)state.AttributionSecure;
            }
            return secureAlias;
        }

        private readonly STM32U5_FlashArray flash;
        private readonly bool secureAlias;
        private readonly IBusController sysbus;

        private const long RegisterWindowSize = 0x400;
    }
}
