// STM32U575 SPI1/SPI2/SPI3 programmer-visible behavioral model.
//
// This model deliberately follows the transaction abstraction used by
// Renode 1.16.1's MIT-licensed STM32H7_SPI/STM32WBA_SPI models: a completed
// serial byte is exchanged with an attached ISPIPeripheral.  It is not a
// blind alias of STM32WBA_SPI, because RM0456 and the U575 SVD differ in
// observable ways that the stock class cannot be configured to represent:
//
// * U575 CFG1 resets to 0x00070007 (the stock model resets it to zero);
// * MASTER is a normal read/write bit and resets to slave mode (the stock
//   model forces it high on every read);
// * SPI3 has an 8-byte FIFO, only 8/16-bit data, a 10-bit TSIZE and no
//   CTSIZE, while SPI1/2 have 16-byte FIFOs and 4..32-bit data;
// * RCC APB interface-clock gating and reset are externally observable.
//
// Implemented behavior includes CPU byte/halfword/word FIFO packing, master
// full-duplex and simplex transfers through a real ISPIPeripheral, finite and
// endless TSIZE handling, FIFO/status flags, W1C flags, IRQ and DMA request
// levels, S/NS alias sharing (one object can have two bus registrations), and
// active-high RCC clock/reset inputs.  The ISPIPeripheral API has no SCK-edge,
// NSS-pin, CPOL/CPHA, RDY, contention, bit-level or electrical timing channel;
// each exchanged frame therefore increments UntimedFrameCount.  Slave mode,
// TI framing, hardware CRC, autonomous triggers and exact FIFO arbitration
// remain explicit behavioral-partial boundaries rather than fabricated state.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.SPI;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_SPI :
        NullRegistrationPointPeripheralContainer<ISPIPeripheral>,
        IBytePeripheral, IWordPeripheral, IDoubleWordPeripheral, IKnownSize,
        IGPIOReceiver
    {
        public STM32U5_SPI(IMachine machine, int spiNumber = 1,
            bool clockEnabled = true) : base(machine)
        {
            if(spiNumber < 1 || spiNumber > 3)
            {
                throw new ConstructionException(
                    "STM32U575 SPI instance number must be 1, 2 or 3");
            }

            this.spiNumber = spiNumber;
            this.clockEnabled = clockEnabled;
            txFifo = new Queue<uint>();
            rxFifo = new Queue<uint>();
            IRQ = new GPIO();
            RxDMARequest = new GPIO();
            TxDMARequest = new GPIO();
            Reset();
        }

        public override void Reset()
        {
            lock(locker)
            {
                ResetStateLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!CanAccessLocked(offset, 4, false))
                {
                    return 0;
                }
                if(offset == ReceiveDataOffset)
                {
                    return ReadReceiveDataLocked(4);
                }
                return ReadRegisterLocked(offset);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!CanAccessLocked(offset, 4, true))
                {
                    return;
                }
                if(offset == TransmitDataOffset)
                {
                    WriteTransmitDataLocked(value, 4);
                    return;
                }
                WriteRegisterLocked(offset, value, UInt32.MaxValue);
            }
        }

        public ushort ReadWord(long offset)
        {
            lock(locker)
            {
                if(!CanAccessLocked(offset, 2, false))
                {
                    return 0;
                }
                if(offset == ReceiveDataOffset)
                {
                    return (ushort)ReadReceiveDataLocked(2);
                }
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 2, out aligned, out shift)
                    || IsDataRegister(aligned))
                {
                    invalidAccessCount++;
                    return 0;
                }
                return (ushort)(ReadRegisterLocked(aligned) >> shift);
            }
        }

        public void WriteWord(long offset, ushort value)
        {
            lock(locker)
            {
                if(!CanAccessLocked(offset, 2, true))
                {
                    return;
                }
                if(offset == TransmitDataOffset)
                {
                    WriteTransmitDataLocked(value, 2);
                    return;
                }
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 2, out aligned, out shift)
                    || IsDataRegister(aligned))
                {
                    invalidAccessCount++;
                    return;
                }
                WriteRegisterLocked(aligned, (uint)value << shift,
                    0xFFFFU << shift);
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                if(!CanAccessLocked(offset, 1, false))
                {
                    return 0;
                }
                if(offset == ReceiveDataOffset)
                {
                    return (byte)ReadReceiveDataLocked(1);
                }
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 1, out aligned, out shift)
                    || IsDataRegister(aligned))
                {
                    invalidAccessCount++;
                    return 0;
                }
                return (byte)(ReadRegisterLocked(aligned) >> shift);
            }
        }

        public void WriteByte(long offset, byte value)
        {
            lock(locker)
            {
                if(!CanAccessLocked(offset, 1, true))
                {
                    return;
                }
                if(offset == TransmitDataOffset)
                {
                    WriteTransmitDataLocked(value, 1);
                    return;
                }
                long aligned;
                int shift;
                if(!TryDecodePartialAccess(offset, 1, out aligned, out shift)
                    || IsDataRegister(aligned))
                {
                    invalidAccessCount++;
                    return;
                }
                WriteRegisterLocked(aligned, (uint)value << shift,
                    0xFFU << shift);
            }
        }

        public void OnGPIO(int number, bool value)
        {
            lock(locker)
            {
                switch(number)
                {
                case ClockEnableInput:
                    clockEnabled = value;
                    UpdateOutputsLocked();
                    break;
                case ResetInput:
                    if(value && !resetAsserted)
                    {
                        ResetStateLocked();
                    }
                    resetAsserted = value;
                    UpdateOutputsLocked();
                    break;
                default:
                    invalidAccessCount++;
                    this.NoisyLog("Ignoring unknown SPI{0} GPIO input {1}",
                        spiNumber, number);
                    break;
                }
            }
        }

        public int GetSPINumber()
        {
            return spiNumber;
        }

        public bool GetClockEnabled()
        {
            lock(locker)
            {
                return clockEnabled;
            }
        }

        public bool GetResetAsserted()
        {
            lock(locker)
            {
                return resetAsserted;
            }
        }

        public bool HasConnectedPeripheral()
        {
            return RegisteredPeripheral != null;
        }

        public ulong GetTransmittedFrameCount()
        {
            lock(locker)
            {
                return transmittedFrameCount;
            }
        }

        public ulong GetTransmittedByteCount()
        {
            lock(locker)
            {
                return transmittedByteCount;
            }
        }

        public ulong GetUntimedFrameCount()
        {
            lock(locker)
            {
                return untimedFrameCount;
            }
        }

        public ulong GetClockGatedAccessCount()
        {
            lock(locker)
            {
                return clockGatedAccessCount;
            }
        }

        public ulong GetInvalidAccessCount()
        {
            lock(locker)
            {
                return invalidAccessCount;
            }
        }

        public ulong GetUnsupportedModeUseCount()
        {
            lock(locker)
            {
                return unsupportedModeUseCount;
            }
        }

        public ulong GetConfigurationViolationCount()
        {
            lock(locker)
            {
                return configurationViolationCount;
            }
        }

        public ulong GetTransmitFifoFrameCount()
        {
            lock(locker)
            {
                return (ulong)txFifo.Count;
            }
        }

        public ulong GetReceiveFifoFrameCount()
        {
            lock(locker)
            {
                return (ulong)rxFifo.Count;
            }
        }

        public GPIO IRQ { get; private set; }
        public GPIO RxDMARequest { get; private set; }
        public GPIO TxDMARequest { get; private set; }

        public long Size => RegisterWindowSize;

        private void ResetStateLocked()
        {
            if((cr1 & ControlPeripheralEnable) != 0)
            {
                RegisteredPeripheral?.FinishTransmission();
            }
            cr1 = 0;
            cr2 = 0;
            cfg1 = Configuration1Reset;
            cfg2 = 0;
            ier = 0;
            autoControl = 0;
            crcPolynomial = CRCPolynomialReset;
            transmitterCrc = 0;
            receiverCrc = 0;
            underrunData = 0;
            txFifo.Clear();
            rxFifo.Clear();
            transferredInCurrentTransaction = 0;
            endOfTransfer = false;
            transmissionTransferFilled = false;
            underrun = false;
            overrun = false;
            crcError = false;
            frameError = false;
            modeFault = false;
            suspended = false;
            unsupportedBoundaryRecorded = false;
            transmittedFrameCount = 0;
            transmittedByteCount = 0;
            untimedFrameCount = 0;
            clockGatedAccessCount = 0;
            invalidAccessCount = 0;
            unsupportedModeUseCount = 0;
            configurationViolationCount = 0;
            IRQ.Unset();
            RxDMARequest.Unset();
            TxDMARequest.Unset();
        }

        private bool CanAccessLocked(long offset, int width, bool write)
        {
            if(offset < 0 || offset + width > RegisterWindowSize
                || (width == 4 && (offset & 0x3) != 0)
                || (width == 2 && (offset & 0x1) != 0))
            {
                invalidAccessCount++;
                this.NoisyLog("Invalid SPI{0} {1}-byte {2} at 0x{3:X}",
                    spiNumber, width, write ? "write" : "read", offset);
                return false;
            }
            if(resetAsserted)
            {
                return false;
            }
            if(!clockEnabled)
            {
                clockGatedAccessCount++;
                this.NoisyLog("Ignoring SPI{0} access while RCC APB clock is disabled: offset=0x{1:X}",
                    spiNumber, offset);
                return false;
            }
            return true;
        }

        private uint ReadRegisterLocked(long offset)
        {
            switch(offset)
            {
            case Control1Offset:
                return cr1 & Control1Mask;
            case Control2Offset:
                return cr2 & TransmissionSizeMask;
            case Configuration1Offset:
                return cfg1;
            case Configuration2Offset:
                return cfg2;
            case InterruptEnableOffset:
                return ier;
            case StatusOffset:
                return StatusLocked();
            case InterruptClearOffset:
            case TransmitDataOffset:
                return 0;
            case AutonomousControlOffset:
                return autoControl;
            case ReceiveDataOffset:
                return ReadReceiveDataLocked(4);
            case CRCPolynomialOffset:
                return crcPolynomial;
            case TransmitterCRCOffset:
                return transmitterCrc;
            case ReceiverCRCOffset:
                return receiverCrc;
            case UnderrunDataOffset:
                return underrunData;
            default:
                invalidAccessCount++;
                this.NoisyLog("Read from reserved SPI{0} offset 0x{1:X}",
                    spiNumber, offset);
                return 0;
            }
        }

        private void WriteRegisterLocked(long offset, uint value,
            uint writeMask)
        {
            switch(offset)
            {
            case Control1Offset:
                WriteControl1Locked(value, writeMask);
                break;
            case Control2Offset:
                if(PeripheralEnabledLocked())
                {
                    RecordConfigurationViolationLocked(offset);
                    break;
                }
                cr2 = Merge(cr2, value, writeMask) & TransmissionSizeMask;
                transferredInCurrentTransaction = 0;
                endOfTransfer = false;
                transmissionTransferFilled = false;
                break;
            case Configuration1Offset:
                WriteConfiguration1Locked(value, writeMask);
                break;
            case Configuration2Offset:
                WriteConfiguration2Locked(value, writeMask);
                break;
            case InterruptEnableOffset:
                ier = Merge(ier, value, writeMask) & InterruptEnableMask;
                break;
            case StatusOffset:
            case TransmitterCRCOffset:
            case ReceiverCRCOffset:
                invalidAccessCount++;
                this.NoisyLog("Ignoring write to read-only SPI{0} offset 0x{1:X}",
                    spiNumber, offset);
                break;
            case InterruptClearOffset:
                ClearStatusFlagsLocked(value & writeMask);
                break;
            case AutonomousControlOffset:
                autoControl = Merge(autoControl, value, writeMask)
                    & AutonomousControlMask;
                break;
            case TransmitDataOffset:
                WriteTransmitDataLocked(value, 4);
                break;
            case ReceiveDataOffset:
                invalidAccessCount++;
                this.NoisyLog("Ignoring write to SPI{0}.RXDR", spiNumber);
                break;
            case CRCPolynomialOffset:
                if(PeripheralEnabledLocked())
                {
                    RecordConfigurationViolationLocked(offset);
                    break;
                }
                crcPolynomial = Merge(crcPolynomial, value, writeMask);
                break;
            case UnderrunDataOffset:
                if(PeripheralEnabledLocked())
                {
                    RecordConfigurationViolationLocked(offset);
                    break;
                }
                underrunData = Merge(underrunData, value, writeMask);
                break;
            default:
                invalidAccessCount++;
                this.NoisyLog("Write to reserved SPI{0} offset 0x{1:X}: 0x{2:X8}",
                    spiNumber, offset, value);
                break;
            }
            UpdateOutputsLocked();
        }

        private void WriteControl1Locked(uint value, uint writeMask)
        {
            var oldEnabled = PeripheralEnabledLocked();
            var oldIOLock = (cr1 & ControlIOLock) != 0;
            var ordinaryMask = writeMask & Control1OrdinaryMask;
            cr1 = Merge(cr1, value, ordinaryMask) & Control1Mask;

            // IOLOCK can be set only while disabled and is cleared only by
            // peripheral reset. Preserve an already locked value.
            if(oldIOLock)
            {
                cr1 |= ControlIOLock;
            }
            else if((cr1 & ControlIOLock) != 0 && oldEnabled)
            {
                cr1 &= ~ControlIOLock;
                configurationViolationCount++;
            }

            var enabled = PeripheralEnabledLocked();
            if(oldEnabled && !enabled)
            {
                RegisteredPeripheral?.FinishTransmission();
                FlushFifosLocked();
                cr1 &= ~(ControlStart | ControlIOLock);
                transferredInCurrentTransaction = 0;
                unsupportedBoundaryRecorded = false;
            }

            if((writeMask & ControlStart) != 0
                && (value & ControlStart) != 0)
            {
                if(enabled && MasterModeLocked())
                {
                    cr1 |= ControlStart;
                    endOfTransfer = false;
                    suspended = false;
                    unsupportedBoundaryRecorded = false;
                    TryTransferLocked();
                }
                else
                {
                    configurationViolationCount++;
                }
            }

            if((writeMask & ControlSuspend) != 0
                && (value & ControlSuspend) != 0 && enabled)
            {
                cr1 &= ~ControlStart;
                suspended = true;
                RegisteredPeripheral?.FinishTransmission();
            }
        }

        private void WriteConfiguration1Locked(uint value, uint writeMask)
        {
            if(PeripheralEnabledLocked())
            {
                // RM0456 makes only RXDMAEN/TXDMAEN writable while SPE=1.
                var dmaMask = Configuration1ReceiveDMAEnable
                    | Configuration1TransmitDMAEnable;
                var forbiddenMask = writeMask & ~dmaMask
                    & Configuration1Mask;
                if(((cfg1 ^ value) & forbiddenMask) != 0)
                {
                    RecordConfigurationViolationLocked(
                        Configuration1Offset);
                }
                cfg1 = Merge(cfg1, value, writeMask & dmaMask);
                return;
            }
            cfg1 = Merge(cfg1, value, writeMask) & Configuration1Mask;
            var bits = FrameBitsLocked();
            if(bits < 4 || bits > 32
                || (spiNumber == 3 && bits != 8 && bits != 16))
            {
                configurationViolationCount++;
            }
            if(FifoThresholdFramesLocked() > MaximumThresholdFrames)
            {
                configurationViolationCount++;
            }
        }

        private void WriteConfiguration2Locked(uint value, uint writeMask)
        {
            if(PeripheralEnabledLocked())
            {
                RecordConfigurationViolationLocked(Configuration2Offset);
                return;
            }
            if((cr1 & ControlIOLock) != 0)
            {
                configurationViolationCount++;
                return;
            }
            cfg2 = Merge(cfg2, value, writeMask) & Configuration2Mask;
        }

        private void WriteTransmitDataLocked(uint value, int accessBytes)
        {
            if(!PeripheralEnabledLocked())
            {
                invalidAccessCount++;
                this.NoisyLog("Ignoring SPI{0}.TXDR write while SPE=0",
                    spiNumber);
                return;
            }
            if(!FrameConfigurationValidLocked())
            {
                configurationViolationCount++;
                return;
            }

            var frameBytes = FrameStorageBytesLocked();
            if(accessBytes < frameBytes)
            {
                invalidAccessCount++;
                this.NoisyLog("SPI{0}.TXDR {1}-byte access is smaller than the {2}-byte frame",
                    spiNumber, accessBytes, frameBytes);
                return;
            }
            var frames = Math.Max(1, accessBytes / frameBytes);
            var mask = FrameMaskLocked();
            for(var index = 0; index < frames; index++)
            {
                if(FiniteTransferFilledLocked())
                {
                    break;
                }
                if((txFifo.Count + 1) * frameBytes > FifoCapacityBytes)
                {
                    // A write without enough FIFO space loses the excess data.
                    invalidAccessCount++;
                    break;
                }
                var shift = index * frameBytes * 8;
                txFifo.Enqueue((value >> shift) & mask);
            }
            if(TransmissionSizeLocked() != 0
                && (ulong)txFifo.Count + transferredInCurrentTransaction
                    >= TransmissionSizeLocked())
            {
                transmissionTransferFilled = true;
                // RM0456: TXTF hardware-clears TXPIE and DXPIE.
                ier &= ~(InterruptTransmitPacket | InterruptDuplexPacket);
            }
            TryTransferLocked();
            UpdateOutputsLocked();
        }

        private uint ReadReceiveDataLocked(int accessBytes)
        {
            if(!PeripheralEnabledLocked())
            {
                return 0;
            }
            if(!FrameConfigurationValidLocked())
            {
                configurationViolationCount++;
                return 0;
            }
            var frameBytes = FrameStorageBytesLocked();
            if(accessBytes < frameBytes)
            {
                invalidAccessCount++;
                this.NoisyLog("SPI{0}.RXDR {1}-byte access is smaller than the {2}-byte frame",
                    spiNumber, accessBytes, frameBytes);
                return 0;
            }
            var frames = Math.Max(1, accessBytes / frameBytes);
            var result = 0U;
            for(var index = 0; index < frames; index++)
            {
                uint frame;
                if(!rxFifo.TryDequeue(out frame))
                {
                    break;
                }
                result |= frame << (index * frameBytes * 8);
            }
            TryTransferLocked();
            UpdateOutputsLocked();
            return result;
        }

        private void TryTransferLocked()
        {
            if(!PeripheralEnabledLocked() || !MasterModeLocked()
                || (cr1 & ControlStart) == 0)
            {
                return;
            }

            var protocol = (cfg2 >> Configuration2ProtocolShift) & 0x7U;
            var communication = (cfg2 >> Configuration2CommunicationShift)
                & 0x3U;
            if(protocol != 0)
            {
                RecordUnsupportedModeUseLocked();
                return;
            }

            var receiveOnly = communication == CommunicationSimplexReceiver
                || (communication == CommunicationHalfDuplex
                    && (cr1 & ControlHalfDuplexDirection) == 0);
            if(receiveOnly)
            {
                TransferReceiveOnlyLocked();
                return;
            }
            if(communication != CommunicationFullDuplex
                && communication != CommunicationSimplexTransmitter
                && communication != CommunicationHalfDuplex)
            {
                RecordUnsupportedModeUseLocked();
                return;
            }

            while(txFifo.Count != 0 && !FiniteTransferCompleteLocked())
            {
                var receives = communication == CommunicationFullDuplex;
                if(receives && !CanStoreReceivedFrameLocked()
                    && (cr1 & ControlMasterAutomaticSuspend) != 0)
                {
                    break;
                }
                var frame = txFifo.Dequeue();
                TransferFrameLocked(frame, receives);
            }
            CompleteTransferIfNeededLocked();
            UpdateOutputsLocked();
        }

        private void TransferReceiveOnlyLocked()
        {
            var size = TransmissionSizeLocked();
            if(size == 0)
            {
                RecordUnsupportedModeUseLocked();
                return;
            }
            while(!FiniteTransferCompleteLocked()
                && CanStoreReceivedFrameLocked())
            {
                TransferFrameLocked(0, true);
            }
            CompleteTransferIfNeededLocked();
            UpdateOutputsLocked();
        }

        private void TransferFrameLocked(uint frame, bool storeReceive)
        {
            if((cfg1 & Configuration1CRCEnable) != 0)
            {
                // Data still crosses the modeled byte bus, but the CRC frame
                // and checker are not invented.
                RecordUnsupportedModeUseLocked();
            }

            var bytes = FrameStorageBytesLocked();
            var response = 0U;
            var leastSignificantFirst =
                (cfg2 & Configuration2LeastSignificantFirst) != 0;
            for(var wireIndex = 0; wireIndex < bytes; wireIndex++)
            {
                var storageIndex = leastSignificantFirst
                    ? wireIndex : bytes - wireIndex - 1;
                var outgoing = (byte)(frame >> (storageIndex * 8));
                var incoming = RegisteredPeripheral?.Transmit(outgoing) ?? 0;
                response |= (uint)incoming << (storageIndex * 8);
                transmittedByteCount++;
            }
            response &= FrameMaskLocked();
            if(storeReceive)
            {
                if(CanStoreReceivedFrameLocked())
                {
                    rxFifo.Enqueue(response);
                }
                else
                {
                    overrun = true;
                }
            }
            transferredInCurrentTransaction++;
            transmittedFrameCount++;
            // Renode's ISPIPeripheral exchanges a completed byte and exposes
            // no clock-edge time. Keep this boundary machine-readable.
            untimedFrameCount++;
        }

        private void CompleteTransferIfNeededLocked()
        {
            if(!FiniteTransferCompleteLocked())
            {
                return;
            }
            endOfTransfer = true;
            transmissionTransferFilled = true;
            cr1 &= ~ControlStart;
            RegisteredPeripheral?.FinishTransmission();
        }

        private void ClearStatusFlagsLocked(uint value)
        {
            if((value & StatusEndOfTransfer) != 0)
            {
                endOfTransfer = false;
            }
            if((value & StatusTransmissionTransferFilled) != 0)
            {
                transmissionTransferFilled = false;
            }
            if((value & StatusUnderrun) != 0)
            {
                underrun = false;
            }
            if((value & StatusOverrun) != 0)
            {
                overrun = false;
            }
            if((value & StatusCRCError) != 0)
            {
                crcError = false;
            }
            if((value & StatusFrameError) != 0)
            {
                frameError = false;
            }
            if((value & StatusModeFault) != 0)
            {
                modeFault = false;
            }
            if((value & StatusSuspended) != 0)
            {
                suspended = false;
            }
        }

        private uint StatusLocked()
        {
            var status = 0U;
            var receivePacket = ReceivePacketAvailableLocked();
            var transmitPacket = TransmitPacketAvailableLocked();
            var communication = (cfg2 >> Configuration2CommunicationShift)
                & 0x3U;
            if(receivePacket)
            {
                status |= StatusReceivePacket;
            }
            if(transmitPacket)
            {
                status |= StatusTransmitPacket;
            }
            if(receivePacket && transmitPacket
                && communication == CommunicationFullDuplex)
            {
                status |= StatusDuplexPacket;
            }
            if(endOfTransfer)
            {
                status |= StatusEndOfTransfer;
            }
            if(transmissionTransferFilled)
            {
                status |= StatusTransmissionTransferFilled;
            }
            if(underrun)
            {
                status |= StatusUnderrun;
            }
            if(overrun)
            {
                status |= StatusOverrun;
            }
            if(crcError)
            {
                status |= StatusCRCError;
            }
            if(frameError)
            {
                status |= StatusFrameError;
            }
            if(modeFault)
            {
                status |= StatusModeFault;
            }
            if(suspended)
            {
                status |= StatusSuspended;
            }
            if(txFifo.Count == 0)
            {
                status |= StatusTransmitComplete;
            }
            var receiveBytes = rxFifo.Count * FrameStorageBytesLocked();
            status |= (uint)(receiveBytes & 0x3) << StatusReceivePackingShift;
            if(receiveBytes >= 4)
            {
                status |= StatusReceiveWordNotEmpty;
            }
            if(spiNumber != 3)
            {
                var size = TransmissionSizeLocked();
                var remaining = size == 0 || transferredInCurrentTransaction >= size
                    ? 0UL : size - transferredInCurrentTransaction;
                status |= (uint)remaining << StatusCurrentTransferSizeShift;
            }
            return status;
        }

        private void UpdateOutputsLocked()
        {
            if(resetAsserted)
            {
                IRQ.Unset();
                RxDMARequest.Unset();
                TxDMARequest.Unset();
                return;
            }

            var status = StatusLocked();
            var irq = PeripheralEnabledLocked() && (
                (status & StatusReceivePacket) != 0
                    && (ier & InterruptReceivePacket) != 0
                || (status & StatusTransmitPacket) != 0
                    && (ier & InterruptTransmitPacket) != 0
                || (status & StatusDuplexPacket) != 0
                    && (ier & InterruptDuplexPacket) != 0
                || (status & (StatusEndOfTransfer | StatusSuspended
                        | StatusTransmitComplete)) != 0
                    && (ier & InterruptEndOfTransfer) != 0
                || (status & StatusTransmissionTransferFilled) != 0
                    && (ier & InterruptTransmissionTransferFilled) != 0
                || (status & StatusUnderrun) != 0
                    && (ier & InterruptUnderrun) != 0
                || (status & StatusOverrun) != 0
                    && (ier & InterruptOverrun) != 0
                || (status & StatusCRCError) != 0
                    && (ier & InterruptCRCError) != 0
                || (status & StatusFrameError) != 0
                    && (ier & InterruptFrameError) != 0
                || (status & StatusModeFault) != 0
                    && (ier & InterruptModeFault) != 0);
            IRQ.Set(irq);
            RxDMARequest.Set(clockEnabled && PeripheralEnabledLocked()
                && (cfg1 & Configuration1ReceiveDMAEnable) != 0
                && (status & StatusReceivePacket) != 0);
            TxDMARequest.Set(clockEnabled && PeripheralEnabledLocked()
                && (cfg1 & Configuration1TransmitDMAEnable) != 0
                && (status & StatusTransmitPacket) != 0);
        }

        private void FlushFifosLocked()
        {
            txFifo.Clear();
            rxFifo.Clear();
            overrun = false;
            underrun = false;
        }

        private bool ReceivePacketAvailableLocked()
        {
            return rxFifo.Count >= EffectiveFifoThresholdFramesLocked();
        }

        private bool TransmitPacketAvailableLocked()
        {
            var freeBytes = FifoCapacityBytes
                - txFifo.Count * FrameStorageBytesLocked();
            return freeBytes >= EffectiveFifoThresholdFramesLocked()
                * FrameStorageBytesLocked();
        }

        private bool CanStoreReceivedFrameLocked()
        {
            return (rxFifo.Count + 1) * FrameStorageBytesLocked()
                <= FifoCapacityBytes;
        }

        private bool FiniteTransferFilledLocked()
        {
            var size = TransmissionSizeLocked();
            return size != 0 && transferredInCurrentTransaction
                + (ulong)txFifo.Count >= size;
        }

        private bool FiniteTransferCompleteLocked()
        {
            var size = TransmissionSizeLocked();
            return size != 0 && transferredInCurrentTransaction >= size;
        }

        private bool PeripheralEnabledLocked()
        {
            return (cr1 & ControlPeripheralEnable) != 0;
        }

        private bool MasterModeLocked()
        {
            return (cfg2 & Configuration2Master) != 0;
        }

        private int FrameBitsLocked()
        {
            return (int)(cfg1 & Configuration1DataSizeMask) + 1;
        }

        private int FrameStorageBytesLocked()
        {
            return Math.Max(1, (FrameBitsLocked() + 7) / 8);
        }

        private uint FrameMaskLocked()
        {
            var bits = FrameBitsLocked();
            return bits >= 32 ? UInt32.MaxValue : (1U << bits) - 1U;
        }

        private bool FrameConfigurationValidLocked()
        {
            var bits = FrameBitsLocked();
            return bits >= 4 && bits <= 32
                && (spiNumber != 3 || bits == 8 || bits == 16);
        }

        private int FifoThresholdFramesLocked()
        {
            return (int)((cfg1 & Configuration1FifoThresholdMask)
                >> Configuration1FifoThresholdShift) + 1;
        }

        private int EffectiveFifoThresholdFramesLocked()
        {
            return Math.Min(FifoThresholdFramesLocked(),
                MaximumThresholdFrames);
        }

        private int FifoCapacityBytes => spiNumber == 3 ? 8 : 16;
        private int MaximumThresholdFrames => spiNumber == 3 ? 4 : 16;

        private ulong TransmissionSizeLocked()
        {
            return cr2 & TransmissionSizeMask;
        }

        private uint TransmissionSizeMask => spiNumber == 3
            ? 0x3FFU : 0xFFFFU;

        private void RecordConfigurationViolationLocked(long offset)
        {
            configurationViolationCount++;
            this.NoisyLog("Ignoring SPI{0} configuration write at 0x{1:X} while SPE=1",
                spiNumber, offset);
        }

        private void RecordUnsupportedModeUseLocked()
        {
            if(unsupportedBoundaryRecorded)
            {
                return;
            }
            unsupportedBoundaryRecorded = true;
            unsupportedModeUseCount++;
        }

        private static uint Merge(uint oldValue, uint value, uint mask)
        {
            return (oldValue & ~mask) | (value & mask);
        }

        private static bool TryDecodePartialAccess(long offset, int width,
            out long aligned, out int shift)
        {
            aligned = offset & ~0x3L;
            shift = (int)((offset & 0x3L) * 8);
            return offset >= 0 && offset + width <= RegisterWindowSize
                && shift + width * 8 <= 32;
        }

        private static bool IsDataRegister(long offset)
        {
            return offset == TransmitDataOffset || offset == ReceiveDataOffset;
        }

        private readonly int spiNumber;
        private readonly Queue<uint> txFifo;
        private readonly Queue<uint> rxFifo;
        private readonly object locker = new object();

        private uint cr1;
        private uint cr2;
        private uint cfg1;
        private uint cfg2;
        private uint ier;
        private uint autoControl;
        private uint crcPolynomial;
        private uint transmitterCrc;
        private uint receiverCrc;
        private uint underrunData;
        private ulong transferredInCurrentTransaction;

        private bool clockEnabled;
        private bool resetAsserted;
        private bool endOfTransfer;
        private bool transmissionTransferFilled;
        private bool underrun;
        private bool overrun;
        private bool crcError;
        private bool frameError;
        private bool modeFault;
        private bool suspended;
        private bool unsupportedBoundaryRecorded;

        private ulong transmittedFrameCount;
        private ulong transmittedByteCount;
        private ulong untimedFrameCount;
        private ulong clockGatedAccessCount;
        private ulong invalidAccessCount;
        private ulong unsupportedModeUseCount;
        private ulong configurationViolationCount;

        private const long RegisterWindowSize = 0x400;
        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;

        private const long Control1Offset = 0x00;
        private const long Control2Offset = 0x04;
        private const long Configuration1Offset = 0x08;
        private const long Configuration2Offset = 0x0C;
        private const long InterruptEnableOffset = 0x10;
        private const long StatusOffset = 0x14;
        private const long InterruptClearOffset = 0x18;
        private const long AutonomousControlOffset = 0x1C;
        private const long TransmitDataOffset = 0x20;
        private const long ReceiveDataOffset = 0x30;
        private const long CRCPolynomialOffset = 0x40;
        private const long TransmitterCRCOffset = 0x44;
        private const long ReceiverCRCOffset = 0x48;
        private const long UnderrunDataOffset = 0x4C;

        private const uint Configuration1Reset = 0x00070007U;
        private const uint CRCPolynomialReset = 0x00000107U;

        private const uint ControlPeripheralEnable = 1U << 0;
        private const uint ControlMasterAutomaticSuspend = 1U << 8;
        private const uint ControlStart = 1U << 9;
        private const uint ControlSuspend = 1U << 10;
        private const uint ControlHalfDuplexDirection = 1U << 11;
        private const uint ControlIOLock = 1U << 16;
        private const uint Control1OrdinaryMask = ControlPeripheralEnable
            | ControlMasterAutomaticSuspend | ControlHalfDuplexDirection
            | (0x1FU << 12) | ControlIOLock;
        private const uint Control1Mask = Control1OrdinaryMask | ControlStart;

        private const uint Configuration1DataSizeMask = 0x1FU;
        private const int Configuration1FifoThresholdShift = 5;
        private const uint Configuration1FifoThresholdMask = 0xFU
            << Configuration1FifoThresholdShift;
        private const uint Configuration1ReceiveDMAEnable = 1U << 14;
        private const uint Configuration1TransmitDMAEnable = 1U << 15;
        private const uint Configuration1CRCEnable = 1U << 22;
        private const uint Configuration1Mask = 0xF05FC3FFU;

        private const int Configuration2CommunicationShift = 17;
        private const int Configuration2ProtocolShift = 19;
        private const uint Configuration2Master = 1U << 22;
        private const uint Configuration2LeastSignificantFirst = 1U << 23;
        private const uint Configuration2Mask = 0xF7FEE0FFU;

        private const uint AutonomousControlMask = 0x003F0000U;

        private const uint InterruptReceivePacket = 1U << 0;
        private const uint InterruptTransmitPacket = 1U << 1;
        private const uint InterruptDuplexPacket = 1U << 2;
        private const uint InterruptEndOfTransfer = 1U << 3;
        private const uint InterruptTransmissionTransferFilled = 1U << 4;
        private const uint InterruptUnderrun = 1U << 5;
        private const uint InterruptOverrun = 1U << 6;
        private const uint InterruptCRCError = 1U << 7;
        private const uint InterruptFrameError = 1U << 8;
        private const uint InterruptModeFault = 1U << 9;
        private const uint InterruptEnableMask = 0x3FFU;

        private const uint StatusReceivePacket = 1U << 0;
        private const uint StatusTransmitPacket = 1U << 1;
        private const uint StatusDuplexPacket = 1U << 2;
        private const uint StatusEndOfTransfer = 1U << 3;
        private const uint StatusTransmissionTransferFilled = 1U << 4;
        private const uint StatusUnderrun = 1U << 5;
        private const uint StatusOverrun = 1U << 6;
        private const uint StatusCRCError = 1U << 7;
        private const uint StatusFrameError = 1U << 8;
        private const uint StatusModeFault = 1U << 9;
        private const uint StatusSuspended = 1U << 11;
        private const uint StatusTransmitComplete = 1U << 12;
        private const int StatusReceivePackingShift = 13;
        private const uint StatusReceiveWordNotEmpty = 1U << 15;
        private const int StatusCurrentTransferSizeShift = 16;

        private const uint CommunicationFullDuplex = 0;
        private const uint CommunicationSimplexTransmitter = 1;
        private const uint CommunicationSimplexReceiver = 2;
        private const uint CommunicationHalfDuplex = 3;
    }
}
