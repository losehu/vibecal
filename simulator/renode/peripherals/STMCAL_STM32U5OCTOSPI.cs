// STM32U575 OCTOSPI1 + Winbond W25Q128 programmer-visible behavioral model.
//
// Fidelity scope:
// * OCTOSPI1 register layout and command sequencing used by STM32CubeU5 HAL;
// * indirect single-line SDR commands, FIFO-facing DR accesses, W1C FCR,
//   level IRQ, and the GPDMA request level;
// * controller transfer duration derived from the selected kernel clock,
//   prescaler, configured phase widths and dummy cycles;
// * W25Q128 JEDEC ID, status/WEL/WIP, ordinary/fast reads, 256-byte page
//   program, 4-KiB sector erase, and the 66h/99h software-reset sequence;
// * one physical controller/register state shared by secure/non-secure aliases.
//
// This is behavioral-partial, not die RTL or a board signal-integrity model.
// The public W25Q128 typical tPP/tSE values are deterministic defaults, not
// PVT guarantees. Read data is made visible after the complete serial frame
// rather than streamed through a cycle-by-cycle 32-byte FIFO. Quad/octal/DTR,
// automatic polling, memory-mapped/XIP, dual-memory, OTFDEC, protection/status
// registers 2/3, suspend/resume, SFDP, deep power-down and DMA arbitration are
// explicit gaps. There are no firmware-PC hooks, address hooks, read-count
// timers or direct writes into guest firmware state.

using System;
using System.Collections.Generic;
using System.IO;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_W25Q128 : IPeripheral
    {
        public STM32U5_W25Q128(
            IMachine machine,
            long size = DefaultSize,
            ulong pageProgramTimeMicroseconds = DefaultPageProgramTimeMicroseconds,
            ulong sectorEraseTimeMicroseconds = DefaultSectorEraseTimeMicroseconds,
            ulong resetTimeMicroseconds = DefaultResetTimeMicroseconds)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(size != DefaultSize)
            {
                throw new ConstructionException("W25Q128 capacity must be exactly 16 MiB");
            }
            if(pageProgramTimeMicroseconds == 0 || sectorEraseTimeMicroseconds == 0
                || resetTimeMicroseconds == 0)
            {
                throw new ConstructionException("W25Q128 operation times must be greater than zero");
            }

            storage = new byte[size];
            Array.Fill(storage, ErasedByte);
            this.pageProgramTimeMicroseconds = pageProgramTimeMicroseconds;
            this.sectorEraseTimeMicroseconds = sectorEraseTimeMicroseconds;
            this.resetTimeMicroseconds = resetTimeMicroseconds;

            operationTimer = new LimitTimer(
                machine.ClockSource,
                frequency: MicrosecondsPerSecond,
                owner: this,
                localName: "w25q128OperationClock",
                limit: UInt64.MaxValue,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: false);
            operationTimer.LimitReached += CompletePendingOperation;
            Reset();
        }

        // A reset clears only volatile device state. It deliberately preserves
        // the NOR array, just like software reset, reset pin, or board reset.
        public void Reset()
        {
            lock(locker)
            {
                operationTimer.Enabled = false;
                operationTimer.ClearInterrupt();
                pendingOperation = PendingFlashOperation.None;
                pendingAddress = 0;
                pendingProgramData = null;
                busy = false;
                writeEnableLatch = false;
                resetEnabled = false;
                programOperationCount = 0;
                sectorEraseOperationCount = 0;
                rejectedCommandCount = 0;
                unsupportedCommandCount = 0;
                resetAbortedOperationCount = 0;
            }
        }

        public byte GetStatusRegister1()
        {
            lock(locker)
            {
                return StatusRegister1Locked();
            }
        }

        public byte ReadMemoryByte(uint address)
        {
            lock(locker)
            {
                return storage[address & AddressMask];
            }
        }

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

        public ulong SectorEraseOperationCount
        {
            get
            {
                lock(locker)
                {
                    return sectorEraseOperationCount;
                }
            }
        }

        public ulong RejectedCommandCount
        {
            get
            {
                lock(locker)
                {
                    return rejectedCommandCount;
                }
            }
        }

        public ulong UnsupportedCommandCount
        {
            get
            {
                lock(locker)
                {
                    return unsupportedCommandCount;
                }
            }
        }

        public ulong ResetAbortedOperationCount
        {
            get
            {
                lock(locker)
                {
                    return resetAbortedOperationCount;
                }
            }
        }

        public bool IsBusy
        {
            get
            {
                lock(locker)
                {
                    return busy;
                }
            }
        }

        // Host-side image loading is intentionally separate from SPI program
        // commands. It is useful for fixtures and pre-populated board images,
        // and cannot be reached by guest register traffic.
        public void LoadBinary(string path, uint offset = 0)
        {
            var image = File.ReadAllBytes(path);
            lock(locker)
            {
                if(offset > storage.Length || image.Length > storage.Length - offset)
                {
                    throw new RecoverableException("W25Q128 image does not fit in the 16-MiB array");
                }
                Array.Copy(image, 0, storage, offset, image.Length);
            }
        }

        internal byte[] ExecuteRead(byte instruction, uint address, int length)
        {
            lock(locker)
            {
                if(length < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(length));
                }

                if(instruction != CommandResetDevice)
                {
                    resetEnabled = false;
                }

                var result = new byte[length];
                if(busy && pendingOperation == PendingFlashOperation.Reset)
                {
                    Array.Fill(result, ErasedByte);
                    rejectedCommandCount++;
                    return result;
                }

                if(instruction == CommandReadStatus1)
                {
                    var status = StatusRegister1Locked();
                    Array.Fill(result, status);
                    return result;
                }

                if(busy)
                {
                    Array.Fill(result, ErasedByte);
                    rejectedCommandCount++;
                    return result;
                }

                switch(instruction)
                {
                case CommandJedecId:
                    for(var index = 0; index < result.Length; index++)
                    {
                        result[index] = index < JedecId.Length ? JedecId[index] : ErasedByte;
                    }
                    break;
                case CommandReadData:
                case CommandFastRead:
                    for(var index = 0; index < result.Length; index++)
                    {
                        result[index] = storage[(address + (uint)index) & AddressMask];
                    }
                    break;
                default:
                    Array.Fill(result, ErasedByte);
                    unsupportedCommandCount++;
                    this.Log(LogLevel.Warning,
                        "Unsupported W25Q128 read command 0x{0:X2}; returning high bus", instruction);
                    break;
                }
                return result;
            }
        }

        internal void ExecuteNoData(byte instruction, uint address, bool hasAddress)
        {
            lock(locker)
            {
                if(instruction == CommandEnableReset)
                {
                    if(busy && pendingOperation == PendingFlashOperation.Reset)
                    {
                        rejectedCommandCount++;
                        return;
                    }
                    resetEnabled = true;
                    return;
                }

                if(instruction == CommandResetDevice)
                {
                    if(!resetEnabled)
                    {
                        rejectedCommandCount++;
                        return;
                    }
                    resetEnabled = false;
                    if(busy && pendingOperation != PendingFlashOperation.Reset)
                    {
                        // The data sheet warns that the resulting array contents
                        // are undefined. Do not fabricate a corruption pattern;
                        // discard the pending mutation and expose the event.
                        resetAbortedOperationCount++;
                    }
                    pendingProgramData = null;
                    pendingOperation = PendingFlashOperation.Reset;
                    busy = true;
                    writeEnableLatch = false;
                    ScheduleOperationLocked(resetTimeMicroseconds);
                    return;
                }

                resetEnabled = false;
                if(busy)
                {
                    rejectedCommandCount++;
                    return;
                }

                switch(instruction)
                {
                case CommandWriteEnable:
                    writeEnableLatch = true;
                    return;
                case CommandSectorErase4K:
                    if(!hasAddress || !writeEnableLatch)
                    {
                        rejectedCommandCount++;
                        return;
                    }
                    writeEnableLatch = false;
                    busy = true;
                    pendingAddress = address & AddressMask & ~(SectorSize - 1U);
                    pendingOperation = PendingFlashOperation.SectorErase;
                    ScheduleOperationLocked(sectorEraseTimeMicroseconds);
                    return;
                default:
                    unsupportedCommandCount++;
                    this.Log(LogLevel.Warning,
                        "Unsupported W25Q128 command without data: 0x{0:X2}", instruction);
                    return;
                }
            }
        }

        internal void ExecuteWrite(byte instruction, uint address, byte[] data)
        {
            lock(locker)
            {
                resetEnabled = false;
                if(busy || !writeEnableLatch || instruction != CommandPageProgram
                    || data == null || data.Length == 0)
                {
                    rejectedCommandCount++;
                    if(instruction != CommandPageProgram)
                    {
                        unsupportedCommandCount++;
                    }
                    return;
                }

                writeEnableLatch = false;
                busy = true;
                pendingAddress = address & AddressMask;
                pendingProgramData = (byte[])data.Clone();
                pendingOperation = PendingFlashOperation.PageProgram;
                ScheduleOperationLocked(pageProgramTimeMicroseconds);
            }
        }

        private void CompletePendingOperation()
        {
            lock(locker)
            {
                operationTimer.Enabled = false;
                operationTimer.ClearInterrupt();
                switch(pendingOperation)
                {
                case PendingFlashOperation.PageProgram:
                    if(pendingProgramData != null)
                    {
                        var pageBase = pendingAddress & ~(PageSize - 1U);
                        var pageOffset = pendingAddress & (PageSize - 1U);
                        var pageBuffer = new byte[PageSize];
                        var pageTouched = new bool[PageSize];
                        Array.Fill(pageBuffer, ErasedByte);
                        for(var index = 0; index < pendingProgramData.Length; index++)
                        {
                            // W25Q128 wraps excess Page Program bytes inside
                            // the selected 256-byte page. Later input replaces
                            // earlier page-buffer data before the NOR 1->0 step.
                            var offset = (pageOffset + (uint)index) & (PageSize - 1U);
                            pageBuffer[offset] = pendingProgramData[index];
                            pageTouched[offset] = true;
                        }
                        for(var offset = 0U; offset < PageSize; offset++)
                        {
                            if(!pageTouched[offset])
                            {
                                continue;
                            }
                            var destination = (pageBase + offset) & AddressMask;
                            storage[destination] &= pageBuffer[offset];
                        }
                        programOperationCount++;
                    }
                    break;
                case PendingFlashOperation.SectorErase:
                    Array.Fill(storage, ErasedByte, (int)pendingAddress, (int)SectorSize);
                    sectorEraseOperationCount++;
                    break;
                case PendingFlashOperation.Reset:
                    break;
                }

                pendingOperation = PendingFlashOperation.None;
                pendingProgramData = null;
                pendingAddress = 0;
                busy = false;
                writeEnableLatch = false;
                resetEnabled = false;
            }
        }

        private void ScheduleOperationLocked(ulong microseconds)
        {
            operationTimer.Enabled = false;
            operationTimer.ClearInterrupt();
            operationTimer.Frequency = MicrosecondsPerSecond;
            operationTimer.Limit = microseconds;
            operationTimer.ResetValue();
            operationTimer.Enabled = true;
        }

        private byte StatusRegister1Locked()
        {
            return (byte)((busy ? StatusBusy : 0) | (writeEnableLatch ? StatusWriteEnableLatch : 0));
        }

        private readonly byte[] storage;
        private readonly LimitTimer operationTimer;
        private readonly ulong pageProgramTimeMicroseconds;
        private readonly ulong sectorEraseTimeMicroseconds;
        private readonly ulong resetTimeMicroseconds;
        private readonly object locker = new object();

        private PendingFlashOperation pendingOperation;
        private byte[] pendingProgramData;
        private uint pendingAddress;
        private bool busy;
        private bool writeEnableLatch;
        private bool resetEnabled;
        private ulong programOperationCount;
        private ulong sectorEraseOperationCount;
        private ulong rejectedCommandCount;
        private ulong unsupportedCommandCount;
        private ulong resetAbortedOperationCount;

        private enum PendingFlashOperation
        {
            None,
            PageProgram,
            SectorErase,
            Reset,
        }

        public const long DefaultSize = 16 * 1024 * 1024;
        public const ulong DefaultPageProgramTimeMicroseconds = 700;
        public const ulong DefaultSectorEraseTimeMicroseconds = 45000;
        public const ulong DefaultResetTimeMicroseconds = 30;

        private const uint PageSize = 256;
        private const uint SectorSize = 4096;
        private const uint AddressMask = (uint)DefaultSize - 1U;
        private const byte ErasedByte = 0xFF;
        private const byte StatusBusy = 0x01;
        private const byte StatusWriteEnableLatch = 0x02;
        private const ulong MicrosecondsPerSecond = 1000000;

        private const byte CommandWriteEnable = 0x06;
        private const byte CommandReadStatus1 = 0x05;
        private const byte CommandPageProgram = 0x02;
        private const byte CommandReadData = 0x03;
        private const byte CommandFastRead = 0x0B;
        private const byte CommandSectorErase4K = 0x20;
        private const byte CommandJedecId = 0x9F;
        private const byte CommandEnableReset = 0x66;
        private const byte CommandResetDevice = 0x99;
        private static readonly byte[] JedecId = { 0xEF, 0x40, 0x18 };
    }

    public class STM32U5_OCTOSPI1 : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_OCTOSPI1(
            IMachine machine,
            STM32U5_W25Q128 flash,
            IDoubleWordPeripheral rcc = null,
            IDoubleWordPeripheral ospim = null,
            IDoubleWordPeripheral gpioA = null,
            IDoubleWordPeripheral gpioB = null,
            ulong manualKernelClockFrequency = 0,
            bool manualInterfaceClockEnabled = true,
            ulong sysclkFrequency = 160000000,
            ulong msikFrequency = 4000000,
            ulong pll1qFrequency = 0,
            ulong pll2qFrequency = 0)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(flash == null)
            {
                throw new ConstructionException("OCTOSPI1 requires a W25Q128 instance");
            }

            this.flash = flash;
            this.rcc = rcc;
            this.ospim = ospim;
            this.gpioA = gpioA;
            this.gpioB = gpioB;
            this.manualKernelClockFrequency = manualKernelClockFrequency;
            this.manualInterfaceClockEnabled = manualInterfaceClockEnabled;
            this.sysclkFrequency = sysclkFrequency;
            this.msikFrequency = msikFrequency;
            this.pll1qFrequency = pll1qFrequency;
            this.pll2qFrequency = pll2qFrequency;

            IRQ = new GPIO();
            DMARequest = new GPIO();
            transferTimer = new LimitTimer(
                machine.ClockSource,
                frequency: 1000000,
                owner: this,
                localName: "octospi1SerialClock",
                limit: UInt64.MaxValue,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: false);
            transferTimer.LimitReached += CompleteSerialTransfer;
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                transferTimer.Enabled = false;
                transferTimer.ClearInterrupt();
                cr = 0;
                dcr1 = 0;
                dcr2 = 0;
                dcr3 = 0;
                dcr4 = 0;
                statusFlags = 0;
                dlr = 0;
                ar = 0;
                psmkr = 0;
                psmar = 0;
                pir = 0;
                ccr = 0;
                tcr = 0;
                ir = 0;
                abr = 0;
                lptr = 0;
                wpccr = 0;
                wptcr = 0;
                wpir = 0;
                wpabr = 0;
                wccr = 0;
                wtcr = 0;
                wir = 0;
                wabr = 0;
                hlcr = 0;
                controllerState = ControllerState.Idle;
                pendingEvent = PendingControllerEvent.None;
                transmitData.Clear();
                receiveData = null;
                receiveIndex = 0;
                activeInstruction = 0;
                activeAddress = 0;
                activeHasAddress = false;
                activePathValid = false;
                interfaceClockGatedAccessCount = 0;
                invalidBoardPathCount = 0;
                unsupportedOperationCount = 0;
                overclockedFlashTransferCount = 0;
                completedTransferCount = 0;
                UpdateOutputsLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(offset == DataOffset)
                {
                    return ReadDataLocked(4);
                }
                return ReadRegisterLocked(offset);
            }
        }

        public ushort ReadWord(long offset)
        {
            lock(locker)
            {
                if(IsDataAccess(offset, 2))
                {
                    return (ushort)ReadDataLocked(2);
                }
                if(!TryDecodePartialAccess(offset, 2, out var alignedOffset, out var shift))
                {
                    return 0;
                }
                return (ushort)(ReadRegisterLocked(alignedOffset) >> shift);
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                if(IsDataAccess(offset, 1))
                {
                    return (byte)ReadDataLocked(1);
                }
                if(!TryDecodePartialAccess(offset, 1, out var alignedOffset, out var shift))
                {
                    return 0;
                }
                return (byte)(ReadRegisterLocked(alignedOffset) >> shift);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!InterfaceClockEnabledLocked())
                {
                    RecordClockGatedWriteLocked(offset);
                    return;
                }
                if(offset == DataOffset)
                {
                    WriteDataLocked(value, 4);
                    return;
                }
                WriteRegisterLocked(offset, value, UInt32.MaxValue);
            }
        }

        public void WriteWord(long offset, ushort value)
        {
            lock(locker)
            {
                if(!InterfaceClockEnabledLocked())
                {
                    RecordClockGatedWriteLocked(offset);
                    return;
                }
                if(IsDataAccess(offset, 2))
                {
                    WriteDataLocked(value, 2);
                    return;
                }
                if(!TryDecodePartialAccess(offset, 2, out var alignedOffset, out var shift))
                {
                    return;
                }
                WriteRegisterLocked(alignedOffset, (uint)value << shift, 0xFFFFU << shift);
            }
        }

        public void WriteByte(long offset, byte value)
        {
            lock(locker)
            {
                if(!InterfaceClockEnabledLocked())
                {
                    RecordClockGatedWriteLocked(offset);
                    return;
                }
                if(IsDataAccess(offset, 1))
                {
                    WriteDataLocked(value, 1);
                    return;
                }
                if(!TryDecodePartialAccess(offset, 1, out var alignedOffset, out var shift))
                {
                    return;
                }
                WriteRegisterLocked(alignedOffset, (uint)value << shift, 0xFFU << shift);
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

        public ulong GetKernelClockFrequency()
        {
            lock(locker)
            {
                return KernelClockFrequencyLocked();
            }
        }

        public ulong GetSerialClockFrequency()
        {
            lock(locker)
            {
                return SerialClockFrequencyLocked();
            }
        }

        public string GetState()
        {
            lock(locker)
            {
                return controllerState.ToString();
            }
        }

        public bool GetLastTransferPathValid()
        {
            lock(locker)
            {
                return activePathValid;
            }
        }

        public ulong InterfaceClockGatedAccessCount => interfaceClockGatedAccessCount;
        public ulong InvalidBoardPathCount => invalidBoardPathCount;
        public ulong UnsupportedOperationCount => unsupportedOperationCount;
        public ulong OverclockedFlashTransferCount => overclockedFlashTransferCount;
        public ulong CompletedTransferCount => completedTransferCount;
        // The standalone W25Q object is owned by this controller and is not a
        // bus device in the production machine tree. Expose its audit-only
        // counters here so runtime fidelity checks can still fail closed.
        public ulong FlashRejectedCommandCount => flash.RejectedCommandCount;
        public ulong FlashUnsupportedCommandCount => flash.UnsupportedCommandCount;
        public ulong FlashResetAbortedOperationCount => flash.ResetAbortedOperationCount;

        public GPIO IRQ { get; }
        public GPIO DMARequest { get; }
        public long Size => RegisterWindowSize;

        private uint ReadRegisterLocked(long offset)
        {
            switch(offset)
            {
            case ControlOffset:
                return cr & ~ControlAbort;
            case DeviceConfiguration1Offset:
                return dcr1;
            case DeviceConfiguration2Offset:
                return dcr2;
            case DeviceConfiguration3Offset:
                return dcr3;
            case DeviceConfiguration4Offset:
                return dcr4;
            case StatusOffset:
                return StatusLocked();
            case FlagClearOffset:
                return 0;
            case DataLengthOffset:
                return dlr;
            case AddressOffset:
                return ar;
            case PollingStatusMaskOffset:
                return psmkr;
            case PollingStatusMatchOffset:
                return psmar;
            case PollingIntervalOffset:
                return pir;
            case CommunicationConfigurationOffset:
                return ccr;
            case TimingConfigurationOffset:
                return tcr;
            case InstructionOffset:
                return ir;
            case AlternateBytesOffset:
                return abr;
            case LowPowerTimeoutOffset:
                return lptr;
            case WrapCommunicationConfigurationOffset:
                return wpccr;
            case WrapTimingConfigurationOffset:
                return wptcr;
            case WrapInstructionOffset:
                return wpir;
            case WrapAlternateBytesOffset:
                return wpabr;
            case WriteCommunicationConfigurationOffset:
                return wccr;
            case WriteTimingConfigurationOffset:
                return wtcr;
            case WriteInstructionOffset:
                return wir;
            case WriteAlternateBytesOffset:
                return wabr;
            case HyperbusLatencyConfigurationOffset:
                return hlcr;
            default:
                this.NoisyLog("Read from reserved OCTOSPI1 offset 0x{0:X}", offset);
                return 0;
            }
        }

        private void WriteRegisterLocked(long offset, uint value, uint writeMask)
        {
            switch(offset)
            {
            case ControlOffset:
                WriteControlLocked(value, writeMask);
                return;
            case StatusOffset:
                this.NoisyLog("Ignoring write to read-only OCTOSPI1.SR");
                return;
            case FlagClearOffset:
                statusFlags &= ~(value & writeMask & ClearableStatusMask);
                UpdateOutputsLocked();
                return;
            case DeviceConfiguration1Offset:
                if(ConfigurationWriteAllowedLocked())
                {
                    dcr1 = Merge(dcr1, value, writeMask, DeviceConfiguration1Mask);
                }
                return;
            case DeviceConfiguration2Offset:
                if(ConfigurationWriteAllowedLocked())
                {
                    dcr2 = Merge(dcr2, value, writeMask, DeviceConfiguration2Mask);
                }
                return;
            case DeviceConfiguration3Offset:
                if(ConfigurationWriteAllowedLocked())
                {
                    dcr3 = Merge(dcr3, value, writeMask, DeviceConfiguration3Mask);
                }
                return;
            case DeviceConfiguration4Offset:
                if(ConfigurationWriteAllowedLocked())
                {
                    dcr4 = Merge(dcr4, value, writeMask, UInt32.MaxValue);
                }
                return;
            case DataLengthOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    dlr = Merge(dlr, value, writeMask, UInt32.MaxValue);
                }
                return;
            case AddressOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    ar = Merge(ar, value, writeMask, UInt32.MaxValue);
                    if(writeMask == UInt32.MaxValue)
                    {
                        TryTriggerLocked(triggeredByAddress: true);
                    }
                }
                return;
            case PollingStatusMaskOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    psmkr = Merge(psmkr, value, writeMask, UInt32.MaxValue);
                }
                return;
            case PollingStatusMatchOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    psmar = Merge(psmar, value, writeMask, UInt32.MaxValue);
                }
                return;
            case PollingIntervalOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    pir = Merge(pir, value, writeMask, PollingIntervalMask);
                }
                return;
            case CommunicationConfigurationOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    ccr = Merge(ccr, value, writeMask, CommunicationConfigurationMask);
                    DiscardConfiguredTransferLocked();
                }
                return;
            case TimingConfigurationOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    tcr = Merge(tcr, value, writeMask, TimingConfigurationMask);
                }
                return;
            case InstructionOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    ir = Merge(ir, value, writeMask, UInt32.MaxValue);
                    if(writeMask == UInt32.MaxValue)
                    {
                        TryTriggerLocked(triggeredByAddress: false);
                    }
                }
                return;
            case AlternateBytesOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    abr = Merge(abr, value, writeMask, UInt32.MaxValue);
                }
                return;
            case LowPowerTimeoutOffset:
                if(ConfigurationWriteAllowedLocked())
                {
                    lptr = Merge(lptr, value, writeMask, LowPowerTimeoutMask);
                }
                return;
            case WrapCommunicationConfigurationOffset:
                wpccr = MergeUnsupportedRegisterLocked(wpccr, value, writeMask,
                    "wrap command configuration");
                return;
            case WrapTimingConfigurationOffset:
                wptcr = MergeUnsupportedRegisterLocked(wptcr, value, writeMask,
                    "wrap timing configuration");
                return;
            case WrapInstructionOffset:
                wpir = MergeUnsupportedRegisterLocked(wpir, value, writeMask,
                    "wrap instruction");
                return;
            case WrapAlternateBytesOffset:
                wpabr = MergeUnsupportedRegisterLocked(wpabr, value, writeMask,
                    "wrap alternate bytes");
                return;
            case WriteCommunicationConfigurationOffset:
                wccr = MergeUnsupportedRegisterLocked(wccr, value, writeMask,
                    "memory-mapped write configuration");
                return;
            case WriteTimingConfigurationOffset:
                wtcr = MergeUnsupportedRegisterLocked(wtcr, value, writeMask,
                    "memory-mapped write timing");
                return;
            case WriteInstructionOffset:
                wir = MergeUnsupportedRegisterLocked(wir, value, writeMask,
                    "memory-mapped write instruction");
                return;
            case WriteAlternateBytesOffset:
                wabr = MergeUnsupportedRegisterLocked(wabr, value, writeMask,
                    "memory-mapped write alternate bytes");
                return;
            case HyperbusLatencyConfigurationOffset:
                hlcr = MergeUnsupportedRegisterLocked(hlcr, value, writeMask,
                    "HyperBus latency configuration");
                return;
            default:
                this.NoisyLog("Write to reserved OCTOSPI1 offset 0x{0:X}: 0x{1:X8}",
                    offset, value & writeMask);
                return;
            }
        }

        private void WriteControlLocked(uint value, uint writeMask)
        {
            var oldControl = cr;
            cr = Merge(cr, value, writeMask, ControlWritableMask & ~ControlAbort);
            if((value & writeMask & ControlAbort) != 0)
            {
                AbortLocked();
            }

            var oldMode = oldControl & ControlFunctionalModeMask;
            var newMode = cr & ControlFunctionalModeMask;
            if(oldMode != newMode && controllerState == ControllerState.WriteCollecting
                && transmitData.Count == 0)
            {
                controllerState = ControllerState.Idle;
            }

            if(newMode == FunctionalModeAutomaticPolling)
            {
                unsupportedOperationCount++;
                this.Log(LogLevel.Warning,
                    "OCTOSPI1 automatic polling mode is register-visible but not executed by this model");
            }
            else if(newMode == FunctionalModeMemoryMapped)
            {
                unsupportedOperationCount++;
                this.Log(LogLevel.Warning,
                    "OCTOSPI1 memory-mapped/XIP mode is not implemented");
            }
            UpdateOutputsLocked();
        }

        private void TryTriggerLocked(bool triggeredByAddress)
        {
            var hasAddress = (ccr & CommunicationAddressModeMask) != 0;
            if(triggeredByAddress != hasAddress)
            {
                return;
            }
            if((cr & ControlEnable) == 0)
            {
                return;
            }
            if(IsControllerBusyLocked())
            {
                SetTransferErrorLocked("command trigger while OCTOSPI1 is busy");
                return;
            }

            var dataMode = ccr & CommunicationDataModeMask;
            var functionalMode = cr & ControlFunctionalModeMask;
            if(dataMode == 0)
            {
                if(functionalMode != FunctionalModeIndirectWrite)
                {
                    SetTransferErrorLocked("command without data outside indirect-write mode");
                    return;
                }
                StartNoDataTransferLocked(hasAddress);
                return;
            }

            if(functionalMode == FunctionalModeIndirectWrite)
            {
                ConfigureIndirectWriteLocked(hasAddress);
            }
            else if(functionalMode == FunctionalModeIndirectRead)
            {
                StartIndirectReadLocked(hasAddress);
            }
            else
            {
                unsupportedOperationCount++;
            }
        }

        private void StartNoDataTransferLocked(bool hasAddress)
        {
            if(!ValidateSupportedProtocolLocked(dataPhase: false))
            {
                return;
            }
            CaptureActiveCommandLocked(hasAddress);
            controllerState = ControllerState.SerialTransfer;
            pendingEvent = PendingControllerEvent.NoDataComplete;
            ScheduleSerialTransferLocked(SerialClocksLocked(0));
        }

        private void ConfigureIndirectWriteLocked(bool hasAddress)
        {
            if(!ValidateSupportedProtocolLocked(dataPhase: true))
            {
                return;
            }
            var length = TransferLengthLocked();
            if(length == 0 || length > MaximumBehavioralTransferLength)
            {
                SetTransferErrorLocked("indirect-write length is outside the behavioral limit");
                return;
            }
            CaptureActiveCommandLocked(hasAddress);
            transmitData.Clear();
            controllerState = ControllerState.WriteCollecting;
            pendingEvent = PendingControllerEvent.None;
            UpdateOutputsLocked();
        }

        private void StartIndirectReadLocked(bool hasAddress)
        {
            if(!ValidateSupportedProtocolLocked(dataPhase: true))
            {
                return;
            }
            var length = TransferLengthLocked();
            if(length == 0 || length > MaximumBehavioralTransferLength)
            {
                SetTransferErrorLocked("indirect-read length is outside the behavioral limit");
                return;
            }
            CaptureActiveCommandLocked(hasAddress);
            receiveData = null;
            receiveIndex = 0;
            controllerState = ControllerState.SerialTransfer;
            pendingEvent = PendingControllerEvent.ReadComplete;
            ScheduleSerialTransferLocked(SerialClocksLocked(length));
        }

        private void WriteDataLocked(uint value, int width)
        {
            if(controllerState != ControllerState.WriteCollecting)
            {
                SetTransferErrorLocked("DR write without an armed indirect-write command");
                return;
            }

            var expected = TransferLengthLocked();
            for(var index = 0; index < width && transmitData.Count < expected; index++)
            {
                transmitData.Add((byte)(value >> (8 * index)));
            }
            if(transmitData.Count > 0)
            {
                controllerState = ControllerState.WriteCollecting;
            }

            if(transmitData.Count == expected)
            {
                controllerState = ControllerState.SerialTransfer;
                pendingEvent = PendingControllerEvent.WriteComplete;
                ScheduleSerialTransferLocked(SerialClocksLocked(expected));
            }
            UpdateOutputsLocked();
        }

        private uint ReadDataLocked(int width)
        {
            if(receiveData == null || receiveIndex >= receiveData.Length)
            {
                SetTransferErrorLocked("DR read without available receive data");
                return 0;
            }

            uint result = 0;
            for(var index = 0; index < width && receiveIndex < receiveData.Length; index++)
            {
                result |= (uint)receiveData[receiveIndex++] << (8 * index);
            }
            if(receiveIndex >= receiveData.Length)
            {
                receiveData = null;
                receiveIndex = 0;
                controllerState = ControllerState.Idle;
            }
            UpdateOutputsLocked();
            return result;
        }

        private void CompleteSerialTransfer()
        {
            lock(locker)
            {
                transferTimer.Enabled = false;
                transferTimer.ClearInterrupt();
                var completed = pendingEvent;
                pendingEvent = PendingControllerEvent.None;

                switch(completed)
                {
                case PendingControllerEvent.NoDataComplete:
                    if(activePathValid)
                    {
                        flash.ExecuteNoData(activeInstruction, activeAddress, activeHasAddress);
                    }
                    controllerState = ControllerState.Idle;
                    statusFlags |= StatusTransferComplete;
                    completedTransferCount++;
                    break;
                case PendingControllerEvent.WriteComplete:
                    if(activePathValid)
                    {
                        flash.ExecuteWrite(activeInstruction, activeAddress, transmitData.ToArray());
                    }
                    transmitData.Clear();
                    controllerState = ControllerState.Idle;
                    statusFlags |= StatusTransferComplete;
                    completedTransferCount++;
                    break;
                case PendingControllerEvent.ReadComplete:
                    var length = (int)TransferLengthLocked();
                    receiveData = activePathValid
                        ? flash.ExecuteRead(activeInstruction, activeAddress, length)
                        : CreateHighBusResponse(length);
                    receiveIndex = 0;
                    controllerState = receiveData.Length == 0
                        ? ControllerState.Idle : ControllerState.ReadDataReady;
                    statusFlags |= StatusTransferComplete;
                    completedTransferCount++;
                    break;
                case PendingControllerEvent.AbortComplete:
                    controllerState = ControllerState.Idle;
                    statusFlags |= StatusTransferComplete;
                    break;
                }
                UpdateOutputsLocked();
            }
        }

        private void CaptureActiveCommandLocked(bool hasAddress)
        {
            activeInstruction = (byte)ir;
            activeAddress = ar & AddressMaskForConfigurationLocked();
            activeHasAddress = hasAddress;
            activePathValid = BoardPathValidLocked();
            if(!activePathValid)
            {
                invalidBoardPathCount++;
                this.Log(LogLevel.Warning,
                    "OCTOSPI1 frame is electrically disconnected by RCC/OCTOSPIM/GPIO configuration");
            }

            var serialFrequency = SerialClockFrequencyLocked();
            if(serialFrequency > W25Q128MaximumSerialFrequency)
            {
                // Controller hardware cannot detect setup/hold failure at the
                // external flash. Preserve deterministic digital data but make
                // the unsupported overclock visible to tests and logs.
                overclockedFlashTransferCount++;
                this.Log(LogLevel.Warning,
                    "OCTOSPI1 serial clock {0} Hz exceeds modeled W25Q128 133-MHz limit; digital response remains deterministic",
                    serialFrequency);
            }
        }

        private bool ValidateSupportedProtocolLocked(bool dataPhase)
        {
            var instructionMode = (ccr & CommunicationInstructionModeMask)
                >> CommunicationInstructionModeShift;
            var addressMode = (ccr & CommunicationAddressModeMask)
                >> CommunicationAddressModeShift;
            var dataMode = (ccr & CommunicationDataModeMask)
                >> CommunicationDataModeShift;
            var instructionSize = (ccr & CommunicationInstructionSizeMask)
                >> CommunicationInstructionSizeShift;
            var addressSize = (ccr & CommunicationAddressSizeMask)
                >> CommunicationAddressSizeShift;

            var valid = instructionMode == ModeOneLine
                && instructionSize == 0
                && (ccr & (CommunicationInstructionDtr | CommunicationAddressDtr
                    | CommunicationAlternateDtr | CommunicationDataDtr
                    | CommunicationDqsEnable | CommunicationSendInstructionOnce)) == 0
                && (ccr & CommunicationAlternateModeMask) == 0;
            if(addressMode != 0)
            {
                valid &= addressMode == ModeOneLine && addressSize == AddressSize24Bits;
            }
            if(dataPhase)
            {
                valid &= dataMode == ModeOneLine;
            }
            if((cr & (ControlDualMemory | ControlMemorySelect)) != 0)
            {
                valid = false;
            }

            if(valid)
            {
                return true;
            }
            unsupportedOperationCount++;
            SetTransferErrorLocked(
                "only single-line SDR, 8-bit opcode, optional 24-bit address W25Q128 frames are implemented");
            return false;
        }

        private ulong SerialClocksLocked(uint dataLength)
        {
            ulong clocks = 0;
            clocks += PhaseClocks(
                (ccr & CommunicationInstructionModeMask) >> CommunicationInstructionModeShift,
                8U * (((ccr & CommunicationInstructionSizeMask)
                    >> CommunicationInstructionSizeShift) + 1U),
                (ccr & CommunicationInstructionDtr) != 0);
            clocks += PhaseClocks(
                (ccr & CommunicationAddressModeMask) >> CommunicationAddressModeShift,
                8U * (((ccr & CommunicationAddressSizeMask)
                    >> CommunicationAddressSizeShift) + 1U),
                (ccr & CommunicationAddressDtr) != 0);
            clocks += PhaseClocks(
                (ccr & CommunicationAlternateModeMask) >> CommunicationAlternateModeShift,
                8U * (((ccr & CommunicationAlternateSizeMask)
                    >> CommunicationAlternateSizeShift) + 1U),
                (ccr & CommunicationAlternateDtr) != 0);
            clocks += tcr & TimingDummyCyclesMask;
            clocks += PhaseClocks(
                (ccr & CommunicationDataModeMask) >> CommunicationDataModeShift,
                8UL * dataLength,
                (ccr & CommunicationDataDtr) != 0);
            return Math.Max(1UL, clocks);
        }

        private static ulong PhaseClocks(ulong mode, ulong bits, bool dtr)
        {
            if(mode == 0 || bits == 0)
            {
                return 0;
            }
            ulong lines;
            switch(mode)
            {
            case 1:
                lines = 1;
                break;
            case 2:
                lines = 2;
                break;
            case 3:
                lines = 4;
                break;
            case 4:
                lines = 8;
                break;
            default:
                return 0;
            }
            var bitsPerClock = lines * (dtr ? 2UL : 1UL);
            return (bits + bitsPerClock - 1UL) / bitsPerClock;
        }

        private void ScheduleSerialTransferLocked(ulong clocks)
        {
            var frequency = SerialClockFrequencyLocked();
            if(frequency == 0)
            {
                this.Log(LogLevel.Warning,
                    "OCTOSPI1 transfer is stalled because ospi_ker_ck is not running");
                UpdateOutputsLocked();
                return;
            }
            transferTimer.Enabled = false;
            transferTimer.ClearInterrupt();
            transferTimer.Frequency = frequency;
            transferTimer.Limit = clocks;
            transferTimer.ResetValue();
            transferTimer.Enabled = true;
            UpdateOutputsLocked();
        }

        private void AbortLocked()
        {
            if(!IsControllerBusyLocked())
            {
                return;
            }
            transferTimer.Enabled = false;
            transferTimer.ClearInterrupt();
            pendingEvent = PendingControllerEvent.None;
            transmitData.Clear();
            receiveData = null;
            receiveIndex = 0;
            controllerState = ControllerState.Idle;
            // RM0456 exposes completion through TCF. No public abort-cycle
            // latency is invented here; completion occurs at this boundary.
            statusFlags |= StatusTransferComplete;
            UpdateOutputsLocked();
        }

        private bool ConfigurationWriteAllowedLocked()
        {
            if(IsControllerBusyLocked())
            {
                this.NoisyLog("Ignoring OCTOSPI1 configuration write while BUSY");
                return false;
            }
            return true;
        }

        private void DiscardConfiguredTransferLocked()
        {
            if(controllerState == ControllerState.WriteCollecting && transmitData.Count == 0)
            {
                controllerState = ControllerState.Idle;
            }
            receiveData = null;
            receiveIndex = 0;
            transmitData.Clear();
            UpdateOutputsLocked();
        }

        private void SetTransferErrorLocked(string reason)
        {
            statusFlags |= StatusTransferError;
            this.Log(LogLevel.Warning, "OCTOSPI1 transfer error: {0}", reason);
            UpdateOutputsLocked();
        }

        private uint StatusLocked()
        {
            uint value = statusFlags & ClearableStatusMask;
            if(IsControllerBusyLocked())
            {
                value |= StatusBusy;
            }
            var fifoLevel = ReceiveBytesRemainingLocked();
            value |= (uint)Math.Min(FifoCapacity, fifoLevel) << StatusFifoLevelShift;
            if(FifoThresholdFlagLocked())
            {
                value |= StatusFifoThreshold;
            }
            return value;
        }

        private bool FifoThresholdFlagLocked()
        {
            var threshold = ((cr & ControlFifoThresholdMask) >> ControlFifoThresholdShift) + 1U;
            if(controllerState == ControllerState.WriteCollecting)
            {
                return TransferLengthLocked() > (uint)transmitData.Count;
            }
            var remaining = ReceiveBytesRemainingLocked();
            return remaining >= threshold || (remaining > 0 && (statusFlags & StatusTransferComplete) != 0);
        }

        private uint ReceiveBytesRemainingLocked()
        {
            return receiveData == null ? 0U : (uint)(receiveData.Length - receiveIndex);
        }

        private bool IsControllerBusyLocked()
        {
            return controllerState == ControllerState.SerialTransfer
                || (controllerState == ControllerState.WriteCollecting
                    && transmitData.Count != 0);
        }

        private void UpdateOutputsLocked()
        {
            var status = StatusLocked();
            var interrupt = ((status & StatusTransferError) != 0 && (cr & ControlTransferErrorInterrupt) != 0)
                || ((status & StatusTransferComplete) != 0 && (cr & ControlTransferCompleteInterrupt) != 0)
                || ((status & StatusFifoThreshold) != 0 && (cr & ControlFifoThresholdInterrupt) != 0)
                || ((status & StatusMatch) != 0 && (cr & ControlStatusMatchInterrupt) != 0)
                || ((status & StatusTimeout) != 0 && (cr & ControlTimeoutInterrupt) != 0);
            IRQ.Set(interrupt);
            DMARequest.Set((cr & ControlDmaEnable) != 0 && (status & StatusFifoThreshold) != 0);
        }

        private bool BoardPathValidLocked()
        {
            if(!InterfaceClockEnabledLocked())
            {
                return false;
            }
            if(rcc != null)
            {
                var ahb2enr1 = rcc.ReadDoubleWord(RccAhb2Enable1Offset);
                if((ahb2enr1 & RccOctospiManagerEnable) == 0)
                {
                    return false;
                }
                if(gpioA != null || gpioB != null)
                {
                    if((ahb2enr1 & (RccGpioAEnable | RccGpioBEnable))
                        != (RccGpioAEnable | RccGpioBEnable))
                    {
                        return false;
                    }
                }
            }
            if(ospim != null)
            {
                var port1 = ospim.ReadDoubleWord(OctospiManagerPort1Offset);
                var required = OctospiManagerClockEnable | OctospiManagerChipSelectEnable
                    | OctospiManagerIoLowEnable;
                var wrongSource = OctospiManagerClockSource | OctospiManagerChipSelectSource
                    | OctospiManagerIoLowSource;
                if((port1 & required) != required || (port1 & wrongSource) != 0)
                {
                    return false;
                }
            }
            return ValidateGpioPortLocked(gpioA, new[]
                {
                    new GpioAlternate(3, 10),
                    new GpioAlternate(4, 3),
                    new GpioAlternate(6, 10),
                    new GpioAlternate(7, 10),
                })
                && ValidateGpioPortLocked(gpioB, new[]
                {
                    new GpioAlternate(0, 10),
                    new GpioAlternate(1, 10),
                });
        }

        private static bool ValidateGpioPortLocked(IDoubleWordPeripheral gpio,
            GpioAlternate[] pins)
        {
            if(gpio == null)
            {
                return true;
            }
            var moder = gpio.ReadDoubleWord(GpioModeOffset);
            var alternateLow = gpio.ReadDoubleWord(GpioAlternateLowOffset);
            var alternateHigh = gpio.ReadDoubleWord(GpioAlternateHighOffset);
            foreach(var pin in pins)
            {
                if(((moder >> (pin.Pin * 2)) & 0x3U) != GpioModeAlternate)
                {
                    return false;
                }
                var alternate = pin.Pin < 8
                    ? (alternateLow >> (pin.Pin * 4)) & 0xFU
                    : (alternateHigh >> ((pin.Pin - 8) * 4)) & 0xFU;
                if(alternate != pin.Alternate)
                {
                    return false;
                }
            }
            return true;
        }

        private bool InterfaceClockEnabledLocked()
        {
            return rcc == null
                ? manualInterfaceClockEnabled
                : (rcc.ReadDoubleWord(RccAhb2Enable2Offset) & RccOctospi1Enable) != 0;
        }

        private ulong KernelClockFrequencyLocked()
        {
            if(rcc == null)
            {
                return manualKernelClockFrequency;
            }
            var selection = (rcc.ReadDoubleWord(RccClockSelection2Offset)
                & RccOctospiSelectionMask) >> RccOctospiSelectionShift;
            var control = rcc.ReadDoubleWord(RccControlOffset);
            switch(selection)
            {
            case 0:
                return sysclkFrequency;
            case 1:
                return (control & RccMsikReady) != 0 ? msikFrequency : 0;
            case 2:
                return (control & RccPll1Ready) != 0 ? pll1qFrequency : 0;
            case 3:
                return (control & RccPll2Ready) != 0 ? pll2qFrequency : 0;
            default:
                return 0;
            }
        }

        private ulong SerialClockFrequencyLocked()
        {
            if(!InterfaceClockEnabledLocked())
            {
                return 0;
            }
            var divisor = (dcr2 & DeviceConfigurationPrescalerMask) + 1UL;
            return KernelClockFrequencyLocked() / divisor;
        }

        private uint AddressMaskForConfigurationLocked()
        {
            var deviceSizeCode = (dcr1 & DeviceConfigurationSizeMask)
                >> DeviceConfigurationSizeShift;
            if(deviceSizeCode >= 31)
            {
                return UInt32.MaxValue;
            }
            var addressBits = deviceSizeCode + 1U;
            return addressBits >= 32 ? UInt32.MaxValue : (1U << (int)addressBits) - 1U;
        }

        private uint TransferLengthLocked()
        {
            return dlr == UInt32.MaxValue ? UInt32.MaxValue : dlr + 1U;
        }

        private void RecordClockGatedWriteLocked(long offset)
        {
            interfaceClockGatedAccessCount++;
            this.NoisyLog("Ignoring OCTOSPI1 write while RCC interface clock is disabled: offset=0x{0:X}",
                offset);
        }

        private uint MergeUnsupportedRegisterLocked(uint oldValue, uint value,
            uint writeMask, string feature)
        {
            unsupportedOperationCount++;
            this.NoisyLog("OCTOSPI1 {0} is not behaviorally implemented", feature);
            return Merge(oldValue, value, writeMask, UInt32.MaxValue);
        }

        private static uint Merge(uint oldValue, uint value, uint accessMask, uint fieldMask)
        {
            var mask = accessMask & fieldMask;
            return (oldValue & ~mask) | (value & mask);
        }

        private bool TryDecodePartialAccess(long offset, int width,
            out long alignedOffset, out int shift)
        {
            alignedOffset = offset & ~3L;
            shift = (int)((offset & 3L) * 8);
            if(offset < 0 || offset + width > RegisterWindowSize
                || (offset & 3L) + width > sizeof(uint))
            {
                this.NoisyLog("Unaligned OCTOSPI1 partial access at 0x{0:X}, width={1}",
                    offset, width);
                return false;
            }
            return true;
        }

        private static bool IsDataAccess(long offset, int width)
        {
            return offset >= DataOffset && offset + width <= DataOffset + sizeof(uint);
        }

        private static byte[] CreateHighBusResponse(int length)
        {
            var result = new byte[length];
            Array.Fill(result, (byte)0xFF);
            return result;
        }

        private readonly STM32U5_W25Q128 flash;
        private readonly IDoubleWordPeripheral rcc;
        private readonly IDoubleWordPeripheral ospim;
        private readonly IDoubleWordPeripheral gpioA;
        private readonly IDoubleWordPeripheral gpioB;
        private readonly ulong sysclkFrequency;
        private readonly ulong msikFrequency;
        private readonly ulong pll1qFrequency;
        private readonly ulong pll2qFrequency;
        private readonly LimitTimer transferTimer;
        private readonly List<byte> transmitData = new List<byte>();
        private readonly object locker = new object();

        private ulong manualKernelClockFrequency;
        private bool manualInterfaceClockEnabled;
        private uint cr;
        private uint dcr1;
        private uint dcr2;
        private uint dcr3;
        private uint dcr4;
        private uint statusFlags;
        private uint dlr;
        private uint ar;
        private uint psmkr;
        private uint psmar;
        private uint pir;
        private uint ccr;
        private uint tcr;
        private uint ir;
        private uint abr;
        private uint lptr;
        private uint wpccr;
        private uint wptcr;
        private uint wpir;
        private uint wpabr;
        private uint wccr;
        private uint wtcr;
        private uint wir;
        private uint wabr;
        private uint hlcr;
        private byte[] receiveData;
        private int receiveIndex;
        private byte activeInstruction;
        private uint activeAddress;
        private bool activeHasAddress;
        private bool activePathValid;
        private ControllerState controllerState;
        private PendingControllerEvent pendingEvent;
        private ulong interfaceClockGatedAccessCount;
        private ulong invalidBoardPathCount;
        private ulong unsupportedOperationCount;
        private ulong overclockedFlashTransferCount;
        private ulong completedTransferCount;

        private readonly struct GpioAlternate
        {
            public GpioAlternate(int pin, uint alternate)
            {
                Pin = pin;
                Alternate = alternate;
            }

            public int Pin { get; }
            public uint Alternate { get; }
        }

        private enum ControllerState
        {
            Idle,
            WriteCollecting,
            SerialTransfer,
            ReadDataReady,
        }

        private enum PendingControllerEvent
        {
            None,
            NoDataComplete,
            WriteComplete,
            ReadComplete,
            AbortComplete,
        }

        private const long RegisterWindowSize = 0x400;
        private const long ControlOffset = 0x000;
        private const long DeviceConfiguration1Offset = 0x008;
        private const long DeviceConfiguration2Offset = 0x00C;
        private const long DeviceConfiguration3Offset = 0x010;
        private const long DeviceConfiguration4Offset = 0x014;
        private const long StatusOffset = 0x020;
        private const long FlagClearOffset = 0x024;
        private const long DataLengthOffset = 0x040;
        private const long AddressOffset = 0x048;
        private const long DataOffset = 0x050;
        private const long PollingStatusMaskOffset = 0x080;
        private const long PollingStatusMatchOffset = 0x088;
        private const long PollingIntervalOffset = 0x090;
        private const long CommunicationConfigurationOffset = 0x100;
        private const long TimingConfigurationOffset = 0x108;
        private const long InstructionOffset = 0x110;
        private const long AlternateBytesOffset = 0x120;
        private const long LowPowerTimeoutOffset = 0x130;
        private const long WrapCommunicationConfigurationOffset = 0x140;
        private const long WrapTimingConfigurationOffset = 0x148;
        private const long WrapInstructionOffset = 0x150;
        private const long WrapAlternateBytesOffset = 0x160;
        private const long WriteCommunicationConfigurationOffset = 0x180;
        private const long WriteTimingConfigurationOffset = 0x188;
        private const long WriteInstructionOffset = 0x190;
        private const long WriteAlternateBytesOffset = 0x1A0;
        private const long HyperbusLatencyConfigurationOffset = 0x200;

        private const uint ControlEnable = 1U << 0;
        private const uint ControlAbort = 1U << 1;
        private const uint ControlDmaEnable = 1U << 2;
        private const uint ControlTimeoutCounterEnable = 1U << 3;
        private const uint ControlDualMemory = 1U << 6;
        private const uint ControlMemorySelect = 1U << 7;
        private const int ControlFifoThresholdShift = 8;
        private const uint ControlFifoThresholdMask = 0x1FU << ControlFifoThresholdShift;
        private const uint ControlTransferErrorInterrupt = 1U << 16;
        private const uint ControlTransferCompleteInterrupt = 1U << 17;
        private const uint ControlFifoThresholdInterrupt = 1U << 18;
        private const uint ControlStatusMatchInterrupt = 1U << 19;
        private const uint ControlTimeoutInterrupt = 1U << 20;
        private const uint ControlAutomaticPollingStop = 1U << 22;
        private const uint ControlPollingMatchMode = 1U << 23;
        private const uint ControlFunctionalModeMask = 0x3U << 28;
        private const uint FunctionalModeIndirectWrite = 0U << 28;
        private const uint FunctionalModeIndirectRead = 1U << 28;
        private const uint FunctionalModeAutomaticPolling = 2U << 28;
        private const uint FunctionalModeMemoryMapped = 3U << 28;
        private const uint ControlWritableMask = ControlEnable | ControlDmaEnable
            | ControlTimeoutCounterEnable | ControlDualMemory | ControlMemorySelect
            | ControlFifoThresholdMask | ControlTransferErrorInterrupt
            | ControlTransferCompleteInterrupt | ControlFifoThresholdInterrupt
            | ControlStatusMatchInterrupt | ControlTimeoutInterrupt
            | ControlAutomaticPollingStop | ControlPollingMatchMode
            | ControlFunctionalModeMask;

        private const uint DeviceConfiguration1Mask = 0x071F3F0BU;
        private const uint DeviceConfiguration2Mask = 0x000700FFU;
        private const uint DeviceConfiguration3Mask = 0x001F00FFU;
        private const uint DeviceConfigurationPrescalerMask = 0xFFU;
        private const int DeviceConfigurationSizeShift = 16;
        private const uint DeviceConfigurationSizeMask = 0x1FU << DeviceConfigurationSizeShift;

        private const uint StatusTransferError = 1U << 0;
        private const uint StatusTransferComplete = 1U << 1;
        private const uint StatusFifoThreshold = 1U << 2;
        private const uint StatusMatch = 1U << 3;
        private const uint StatusTimeout = 1U << 4;
        private const uint StatusBusy = 1U << 5;
        private const int StatusFifoLevelShift = 8;
        private const uint ClearableStatusMask = StatusTransferError | StatusTransferComplete
            | StatusMatch | StatusTimeout;

        private const uint PollingIntervalMask = 0xFFFFU;
        private const int CommunicationInstructionModeShift = 0;
        private const uint CommunicationInstructionModeMask = 0x7U;
        private const uint CommunicationInstructionDtr = 1U << 3;
        private const int CommunicationInstructionSizeShift = 4;
        private const uint CommunicationInstructionSizeMask = 0x3U << CommunicationInstructionSizeShift;
        private const int CommunicationAddressModeShift = 8;
        private const uint CommunicationAddressModeMask = 0x7U << CommunicationAddressModeShift;
        private const uint CommunicationAddressDtr = 1U << 11;
        private const int CommunicationAddressSizeShift = 12;
        private const uint CommunicationAddressSizeMask = 0x3U << CommunicationAddressSizeShift;
        private const int CommunicationAlternateModeShift = 16;
        private const uint CommunicationAlternateModeMask = 0x7U << CommunicationAlternateModeShift;
        private const uint CommunicationAlternateDtr = 1U << 19;
        private const int CommunicationAlternateSizeShift = 20;
        private const uint CommunicationAlternateSizeMask = 0x3U << CommunicationAlternateSizeShift;
        private const int CommunicationDataModeShift = 24;
        private const uint CommunicationDataModeMask = 0x7U << CommunicationDataModeShift;
        private const uint CommunicationDataDtr = 1U << 27;
        private const uint CommunicationDqsEnable = 1U << 29;
        private const uint CommunicationSendInstructionOnce = 1U << 31;
        private const uint CommunicationConfigurationMask = 0xAF3F3F3FU;
        private const uint TimingDummyCyclesMask = 0x1FU;
        private const uint TimingConfigurationMask = TimingDummyCyclesMask | (1U << 28) | (1U << 30);
        private const uint LowPowerTimeoutMask = 0xFFFFU;
        private const uint ModeOneLine = 1U;
        private const uint AddressSize24Bits = 2U;

        private const int FifoCapacity = 32;
        private const uint MaximumBehavioralTransferLength = 16U * 1024U * 1024U;
        private const ulong W25Q128MaximumSerialFrequency = 133000000;

        private const long RccControlOffset = 0x000;
        private const long RccAhb2Enable1Offset = 0x08C;
        private const long RccAhb2Enable2Offset = 0x090;
        private const long RccClockSelection2Offset = 0x0E4;
        private const uint RccGpioAEnable = 1U << 0;
        private const uint RccGpioBEnable = 1U << 1;
        private const uint RccOctospiManagerEnable = 1U << 21;
        private const uint RccOctospi1Enable = 1U << 4;
        private const int RccOctospiSelectionShift = 20;
        private const uint RccOctospiSelectionMask = 0x3U << RccOctospiSelectionShift;
        private const uint RccMsikReady = 1U << 5;
        private const uint RccPll1Ready = 1U << 25;
        private const uint RccPll2Ready = 1U << 27;

        private const long OctospiManagerPort1Offset = 0x004;
        private const uint OctospiManagerClockEnable = 1U << 0;
        private const uint OctospiManagerClockSource = 1U << 1;
        private const uint OctospiManagerChipSelectEnable = 1U << 8;
        private const uint OctospiManagerChipSelectSource = 1U << 9;
        private const uint OctospiManagerIoLowEnable = 1U << 16;
        private const uint OctospiManagerIoLowSource = 0x3U << 17;

        private const long GpioModeOffset = 0x000;
        private const long GpioAlternateLowOffset = 0x020;
        private const long GpioAlternateHighOffset = 0x024;
        private const uint GpioModeAlternate = 2U;
    }
}
