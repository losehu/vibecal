// STM32U575 I2C1/I2C2/I2C3/I2C4 programmer-visible behavioral model.
//
// The register layout, reset values and writable masks below follow RM0456
// Rev 7 section 65.9 and ST's STM32U575 SVD.  This is intentionally not an
// alias of Renode 1.16.1's STM32F7_I2C: the U575 adds CR1.FMP,
// CR1.ADDRACLR/STOPFACLR and I2C_AUTOCR, and its bit masks and autonomous DMA
// requests are observably different.
//
// Controller transfers use Renode's real SimpleContainer<II2CPeripheral>
// address lookup.  Implemented behavior includes 7- and 10-bit addressing,
// START/repeated START/STOP, NBYTES, AUTOEND, RELOAD, TXDR/RXDR, TXIS/RXNE,
// TC/TCR/STOPF/NACKF, W1C status, event/error IRQs and TX/RX/event DMA request
// levels.  One physical object can be registered at both secure and
// non-secure bus aliases, so the two views share state rather than copying it.
// RCC-style clock-enable and reset inputs are active high on GPIO inputs 0
// and 1. GPIO inputs 2 and 3 represent externally detected BERR and ARLO
// events; they are testable protocol-detector inputs, not firmware state
// injection.
//
// II2CPeripheral is a transaction-level API.  It does not expose SCL/SDA
// edges, clock stretching, rise/fall time, analog/digital filter delay,
// per-byte ACK/NACK, arbitration or electrical contention.  Consequently all
// address and data phases complete synchronously at register accesses and are
// counted as untimed.  Target mode, SMBus/PEC, autonomous trigger inputs and
// pin-level timing remain explicit behavioral-partial boundaries; this model
// must not be described as cycle-accurate.

using System;
using System.Collections.Generic;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.I2C;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_I2C : SimpleContainer<II2CPeripheral>,
        IDoubleWordPeripheral, IKnownSize, IGPIOReceiver
    {
        public STM32U5_I2C(IMachine machine, int i2cNumber = 1,
            bool clockEnabled = true) : base(machine)
        {
            if(i2cNumber < 1 || i2cNumber > 4)
            {
                throw new ConstructionException(
                    "STM32U575 I2C instance number must be 1, 2, 3 or 4");
            }

            this.i2cNumber = i2cNumber;
            this.clockEnabled = clockEnabled;
            receiveData = new Queue<byte>();
            transmitChunk = new List<byte>();
            EventIRQ = new GPIO();
            ErrorIRQ = new GPIO();
            TxDMARequest = new GPIO();
            RxDMARequest = new GPIO();
            EventDMARequest = new GPIO();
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
                if(!CanAccessLocked(offset, false))
                {
                    return 0;
                }

                switch(offset)
                {
                case Control1Offset:
                    return control1;
                case Control2Offset:
                    return control2;
                case OwnAddress1Offset:
                    return ownAddress1;
                case OwnAddress2Offset:
                    return ownAddress2;
                case TimingOffset:
                    return timing;
                case TimeoutOffset:
                    return timeout;
                case InterruptAndStatusOffset:
                    return StatusLocked();
                case InterruptClearOffset:
                    return 0;
                case PacketErrorCheckingOffset:
                    return packetErrorChecking;
                case ReceiveDataOffset:
                    return ReadReceiveDataLocked();
                case TransmitDataOffset:
                    return transmitDataRegister;
                case AutonomousControlOffset:
                    return autonomousControl;
                default:
                    invalidAccessCount++;
                    this.NoisyLog("Read from reserved I2C{0} offset 0x{1:X}",
                        i2cNumber, offset);
                    return 0;
                }
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!CanAccessLocked(offset, true))
                {
                    return;
                }

                switch(offset)
                {
                case Control1Offset:
                    WriteControl1Locked(value);
                    break;
                case Control2Offset:
                    WriteControl2Locked(value);
                    break;
                case OwnAddress1Offset:
                    ownAddress1 = value & OwnAddress1Mask;
                    break;
                case OwnAddress2Offset:
                    ownAddress2 = value & OwnAddress2Mask;
                    break;
                case TimingOffset:
                    if(PeripheralEnabledLocked())
                    {
                        configurationViolationCount++;
                        this.Log(LogLevel.Warning,
                            "Ignoring I2C{0} TIMINGR write while PE=1", i2cNumber);
                    }
                    else
                    {
                        timing = value & TimingMask;
                    }
                    break;
                case TimeoutOffset:
                    timeout = value & TimeoutMask;
                    break;
                case InterruptAndStatusOffset:
                    WriteStatusLocked(value);
                    break;
                case InterruptClearOffset:
                    ClearInterruptFlagsLocked(value);
                    break;
                case PacketErrorCheckingOffset:
                case ReceiveDataOffset:
                    invalidAccessCount++;
                    this.NoisyLog("Ignoring write to read-only I2C{0} offset 0x{1:X}",
                        i2cNumber, offset);
                    break;
                case TransmitDataOffset:
                    WriteTransmitDataLocked((byte)value);
                    break;
                case AutonomousControlOffset:
                    WriteAutonomousControlLocked(value);
                    break;
                default:
                    invalidAccessCount++;
                    this.NoisyLog("Write to reserved I2C{0} offset 0x{1:X}: 0x{2:X8}",
                        i2cNumber, offset, value);
                    break;
                }

                UpdateOutputsLocked();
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
                    break;
                case ResetInput:
                    if(value && !resetAsserted)
                    {
                        ResetStateLocked();
                    }
                    resetAsserted = value;
                    break;
                case BusErrorInput:
                    if(value && !busErrorInputAsserted)
                    {
                        SignalBusErrorLocked();
                    }
                    busErrorInputAsserted = value;
                    break;
                case ArbitrationLostInput:
                    if(value && !arbitrationLostInputAsserted)
                    {
                        SignalArbitrationLostLocked();
                    }
                    arbitrationLostInputAsserted = value;
                    break;
                default:
                    invalidAccessCount++;
                    this.NoisyLog("Ignoring unknown I2C{0} GPIO input {1}",
                        i2cNumber, number);
                    break;
                }
                UpdateOutputsLocked();
            }
        }

        // These two methods represent outputs of a pin-level protocol detector.
        // They are useful to connect a future SCL/SDA model and make BERR/ARLO
        // W1C behavior testable without pretending II2CPeripheral has wires.
        public void SignalBusError()
        {
            lock(locker)
            {
                SignalBusErrorLocked();
                UpdateOutputsLocked();
            }
        }

        public void SignalArbitrationLost()
        {
            lock(locker)
            {
                SignalArbitrationLostLocked();
                UpdateOutputsLocked();
            }
        }

        public int GetI2CNumber()
        {
            return i2cNumber;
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

        public bool HasRegisteredTarget(int address)
        {
            II2CPeripheral target;
            return TryGetByAddress(address, out target);
        }

        public bool GetBusBusy()
        {
            lock(locker)
            {
                return busBusy;
            }
        }

        public int GetCurrentTargetAddress()
        {
            lock(locker)
            {
                return currentTargetAddress;
            }
        }

        public uint GetRemainingBytes()
        {
            lock(locker)
            {
                return remainingBytes;
            }
        }

        public ulong GetStartCount()
        {
            lock(locker)
            {
                return startCount;
            }
        }

        public ulong GetStopCount()
        {
            lock(locker)
            {
                return stopCount;
            }
        }

        public ulong GetNackCount()
        {
            lock(locker)
            {
                return nackCount;
            }
        }

        public ulong GetBusErrorCount()
        {
            lock(locker)
            {
                return busErrorCount;
            }
        }

        public ulong GetArbitrationLostCount()
        {
            lock(locker)
            {
                return arbitrationLostCount;
            }
        }

        public ulong GetTransferredByteCount()
        {
            lock(locker)
            {
                return transferredByteCount;
            }
        }

        public ulong GetUntimedAddressPhaseCount()
        {
            lock(locker)
            {
                return untimedAddressPhaseCount;
            }
        }

        public ulong GetUntimedDataByteCount()
        {
            lock(locker)
            {
                return untimedDataByteCount;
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

        public ulong GetConfigurationViolationCount()
        {
            lock(locker)
            {
                return configurationViolationCount;
            }
        }

        public ulong GetUnsupportedFeatureUseCount()
        {
            lock(locker)
            {
                return unsupportedFeatureUseCount;
            }
        }

        public bool IsCycleAccurate()
        {
            return false;
        }

        public GPIO EventIRQ { get; private set; }
        public GPIO ErrorIRQ { get; private set; }
        public GPIO TxDMARequest { get; private set; }
        public GPIO RxDMARequest { get; private set; }
        public GPIO EventDMARequest { get; private set; }

        public long Size => RegisterWindowSize;

        private void ResetStateLocked()
        {
            if(currentTarget != null && busBusy)
            {
                currentTarget.FinishTransmission();
            }

            control1 = 0;
            control2 = 0;
            ownAddress1 = 0;
            ownAddress2 = 0;
            timing = 0;
            timeout = 0;
            packetErrorChecking = 0;
            autonomousControl = 0;
            transmitDataRegister = 0;

            ResetCommunicationLocked(false);

            startCount = 0;
            stopCount = 0;
            nackCount = 0;
            busErrorCount = 0;
            arbitrationLostCount = 0;
            transferredByteCount = 0;
            untimedAddressPhaseCount = 0;
            untimedDataByteCount = 0;
            clockGatedAccessCount = 0;
            invalidAccessCount = 0;
            configurationViolationCount = 0;
            unsupportedFeatureUseCount = 0;
            busErrorInputAsserted = false;
            arbitrationLostInputAsserted = false;

            EventIRQ.Unset();
            ErrorIRQ.Unset();
            TxDMARequest.Unset();
            RxDMARequest.Unset();
            EventDMARequest.Unset();
        }

        private void ResetCommunicationLocked(bool finishTarget)
        {
            if(finishTarget && currentTarget != null && busBusy)
            {
                currentTarget.FinishTransmission();
            }

            receiveData.Clear();
            transmitChunk.Clear();
            currentTarget = null;
            currentTargetAddress = 0;
            remainingBytes = 0;
            controllerReadTransfer = false;
            busBusy = false;
            transmitDataEmpty = true;
            transmitInterruptStatus = false;
            addressMatched = false;
            nackReceived = false;
            stopDetected = false;
            transferComplete = false;
            transferCompleteReload = false;
            busError = false;
            arbitrationLost = false;
            overrun = false;
            pecError = false;
            timeoutError = false;
            alert = false;

            // RM0456 65.4.6: PE=0 clears only communication control bits in
            // CR2, preserving the programmed address/NBYTES/mode fields.
            control2 &= ~(Control2Start | Control2Stop | Control2Nack
                | Control2PacketErrorCheckingByte);
        }

        private bool CanAccessLocked(long offset, bool write)
        {
            if(offset < 0 || offset >= RegisterWindowSize || (offset & 0x3) != 0)
            {
                invalidAccessCount++;
                this.NoisyLog("Invalid I2C{0} 32-bit {1} at 0x{2:X}",
                    i2cNumber, write ? "write" : "read", offset);
                return false;
            }
            if(resetAsserted)
            {
                return false;
            }
            if(!clockEnabled)
            {
                clockGatedAccessCount++;
                this.NoisyLog(
                    "Ignoring I2C{0} access while RCC APB clock is disabled: offset=0x{1:X}",
                    i2cNumber, offset);
                return false;
            }
            return true;
        }

        private void WriteControl1Locked(uint value)
        {
            var oldEnabled = PeripheralEnabledLocked();
            var next = value & Control1Mask;

            // DNF, ANFOFF and NOSTRETCH can be programmed only with PE=0.
            if(oldEnabled && ((next ^ control1) & Control1DisabledOnlyMask) != 0)
            {
                configurationViolationCount++;
                next = (next & ~Control1DisabledOnlyMask)
                    | (control1 & Control1DisabledOnlyMask);
            }

            // WUPEN may be set only when the digital filter is disabled.
            if((next & Control1WakeupEnable) != 0
                && (next & Control1DigitalFilterMask) != 0)
            {
                configurationViolationCount++;
                next &= ~Control1WakeupEnable;
            }

            control1 = next;
            var newEnabled = PeripheralEnabledLocked();
            if(oldEnabled && !newEnabled)
            {
                ResetCommunicationLocked(true);
            }

            // PEC, SMBus, autonomous wakeup and target-byte-control registers
            // are visible, but their wire behavior is outside II2CPeripheral.
            if((control1 & Control1UnsupportedBehaviorMask) != 0)
            {
                unsupportedFeatureUseCount++;
            }
            UpdateOutputsLocked();
        }

        private void WriteControl2Locked(uint value)
        {
            var commandStart = (value & Control2Start) != 0;
            var commandStop = (value & Control2Stop) != 0;
            control2 = value & Control2Mask & ~(Control2Start | Control2Stop);

            if(!PeripheralEnabledLocked())
            {
                if(commandStart || commandStop)
                {
                    configurationViolationCount++;
                }
                return;
            }

            if(transferCompleteReload && !commandStart && !commandStop)
            {
                var count = ProgrammedByteCountLocked();
                if(count != 0)
                {
                    ContinueReloadTransferLocked(count);
                }
            }

            if(commandStart && commandStop)
            {
                // RM0456 65.7.3: at TC a DMA command containing STOP and
                // START emits STOP followed by START.
                if(busBusy && transferComplete)
                {
                    StopTransferLocked();
                    StartTransferLocked();
                }
                else
                {
                    configurationViolationCount++;
                    this.Log(LogLevel.Warning,
                        "Ignoring simultaneous I2C{0} START/STOP outside TC", i2cNumber);
                }
                return;
            }

            if(commandStop)
            {
                StopTransferLocked();
            }
            if(commandStart)
            {
                StartTransferLocked();
            }
        }

        private void WriteStatusLocked(uint value)
        {
            // TXE is the only ordinary software-writable ISR flag. Writing 1
            // flushes TXDR. TXIS may be forced only in NOSTRETCH target mode.
            if((value & StatusTransmitDataEmpty) != 0)
            {
                transmitDataEmpty = true;
            }
            if((value & StatusTransmitInterrupt) != 0
                && (control1 & Control1NoStretch) != 0 && !busBusy)
            {
                transmitInterruptStatus = true;
            }
            UpdateOutputsLocked();
        }

        private void ClearInterruptFlagsLocked(uint value)
        {
            var clear = value & InterruptClearMask;
            if((clear & ClearAddressMatched) != 0)
            {
                addressMatched = false;
                control2 &= ~Control2Start;
            }
            if((clear & ClearNack) != 0)
            {
                nackReceived = false;
            }
            if((clear & ClearStop) != 0)
            {
                stopDetected = false;
            }
            if((clear & ClearBusError) != 0)
            {
                busError = false;
            }
            if((clear & ClearArbitrationLost) != 0)
            {
                arbitrationLost = false;
            }
            if((clear & ClearOverrun) != 0)
            {
                overrun = false;
            }
            if((clear & ClearPacketError) != 0)
            {
                pecError = false;
            }
            if((clear & ClearTimeout) != 0)
            {
                timeoutError = false;
            }
            if((clear & ClearAlert) != 0)
            {
                alert = false;
            }
        }

        private void WriteAutonomousControlLocked(uint value)
        {
            var next = value & AutonomousControlMask;
            if(PeripheralEnabledLocked()
                && ((next ^ autonomousControl) & AutonomousControlDisabledOnlyMask) != 0)
            {
                configurationViolationCount++;
                next = (next & ~AutonomousControlDisabledOnlyMask)
                    | (autonomousControl & AutonomousControlDisabledOnlyMask);
            }
            autonomousControl = next;
            if((autonomousControl & AutonomousControlTriggerEnable) != 0)
            {
                unsupportedFeatureUseCount++;
            }
        }

        private void StartTransferLocked()
        {
            if(busBusy && !transferComplete)
            {
                configurationViolationCount++;
                this.Log(LogLevel.Warning,
                    "Ignoring I2C{0} START while transfer has not reached TC", i2cNumber);
                return;
            }

            // A repeated START at TC leaves the physical bus busy and does not
            // call FinishTransmission (which represents a STOP in Renode's
            // transaction-level I2C contract).
            transferComplete = false;
            transferCompleteReload = false;
            stopDetected = false;
            nackReceived = false;
            receiveData.Clear();
            transmitChunk.Clear();

            controllerReadTransfer = (control2 & Control2ReadDirection) != 0;
            var tenBit = (control2 & Control2TenBitAddressing) != 0;
            currentTargetAddress = tenBit
                ? (int)(control2 & Control2AddressMask)
                : (int)((control2 & Control2AddressMask) >> 1) & 0x7F;
            remainingBytes = ProgrammedByteCountLocked();
            busBusy = true;
            startCount++;
            untimedAddressPhaseCount++;

            if(!TryGetByAddress(currentTargetAddress, out currentTarget))
            {
                HandleAddressNackLocked();
                return;
            }

            if(remainingBytes == 0)
            {
                CompleteChunkLocked();
                return;
            }

            if(controllerReadTransfer)
            {
                FetchReceiveChunkLocked(remainingBytes);
            }
            else if(!transmitDataEmpty)
            {
                ConsumeTransmitByteLocked(transmitDataRegister);
            }
            else
            {
                transmitInterruptStatus = true;
            }
        }

        private void ContinueReloadTransferLocked(uint count)
        {
            transferCompleteReload = false;
            transferComplete = false;
            remainingBytes = count;
            receiveData.Clear();
            transmitChunk.Clear();
            if(controllerReadTransfer)
            {
                FetchReceiveChunkLocked(count);
            }
            else
            {
                transmitInterruptStatus = true;
            }
        }

        private void FetchReceiveChunkLocked(uint count)
        {
            var data = currentTarget.Read((int)count);
            if(data == null || data.Length != (int)count)
            {
                busError = true;
                busErrorCount++;
                this.Log(LogLevel.Warning,
                    "I2C{0} target 0x{1:X} returned {2} byte(s), expected {3}",
                    i2cNumber, currentTargetAddress,
                    data == null ? 0 : data.Length, count);
            }
            if(data != null)
            {
                var accepted = Math.Min(data.Length, (int)count);
                for(var index = 0; index < accepted; index++)
                {
                    receiveData.Enqueue(data[index]);
                }
            }
        }

        private uint ReadReceiveDataLocked()
        {
            byte value;
            if(!controllerReadTransfer || !busBusy || !receiveData.TryDequeue(out value))
            {
                invalidAccessCount++;
                this.Log(LogLevel.Warning,
                    "I2C{0} receive buffer underflow", i2cNumber);
                return 0;
            }

            transferredByteCount++;
            untimedDataByteCount++;
            if(remainingBytes > 0)
            {
                remainingBytes--;
            }
            if(remainingBytes == 0)
            {
                CompleteChunkLocked();
            }
            UpdateOutputsLocked();
            return value;
        }

        private void WriteTransmitDataLocked(byte value)
        {
            transmitDataRegister = value;
            transmitDataEmpty = false;
            transmitInterruptStatus = false;

            if(PeripheralEnabledLocked() && busBusy && !controllerReadTransfer
                && currentTarget != null && remainingBytes > 0)
            {
                ConsumeTransmitByteLocked(value);
            }
        }

        private void ConsumeTransmitByteLocked(byte value)
        {
            transmitChunk.Add(value);
            transmitDataEmpty = true;
            transferredByteCount++;
            untimedDataByteCount++;
            if(remainingBytes > 0)
            {
                remainingBytes--;
            }

            if(remainingBytes == 0)
            {
                FlushTransmitChunkLocked();
                CompleteChunkLocked();
            }
            else
            {
                transmitInterruptStatus = true;
            }
        }

        private void FlushTransmitChunkLocked()
        {
            if(currentTarget != null && transmitChunk.Count != 0)
            {
                currentTarget.Write(transmitChunk.ToArray());
                transmitChunk.Clear();
            }
        }

        private void CompleteChunkLocked()
        {
            transmitInterruptStatus = false;
            if((control2 & Control2Reload) != 0)
            {
                transferCompleteReload = true;
                return;
            }

            if((control2 & Control2AutomaticEnd) != 0)
            {
                FinishWithStopLocked();
            }
            else
            {
                transferComplete = true;
            }
        }

        private void StopTransferLocked()
        {
            if(!busBusy)
            {
                return;
            }
            FlushTransmitChunkLocked();
            FinishWithStopLocked();
        }

        private void FinishWithStopLocked()
        {
            currentTarget?.FinishTransmission();
            stopCount++;
            if((control1 & Control1StopFlagAutomaticClear) == 0)
            {
                stopDetected = true;
            }
            busBusy = false;
            transferComplete = false;
            transferCompleteReload = false;
            transmitInterruptStatus = false;
            receiveData.Clear();
            remainingBytes = 0;
            currentTarget = null;
        }

        private void HandleAddressNackLocked()
        {
            nackReceived = true;
            nackCount++;
            // In controller mode an address NACK automatically generates STOP.
            stopCount++;
            if((control1 & Control1StopFlagAutomaticClear) == 0)
            {
                stopDetected = true;
            }
            busBusy = false;
            remainingBytes = 0;
            transferComplete = false;
            transferCompleteReload = false;
            transmitInterruptStatus = false;
            currentTarget = null;
        }

        private void SignalBusErrorLocked()
        {
            if(resetAsserted || !clockEnabled || !PeripheralEnabledLocked())
            {
                return;
            }
            busError = true;
            busErrorCount++;
        }

        private void SignalArbitrationLostLocked()
        {
            if(resetAsserted || !clockEnabled || !PeripheralEnabledLocked())
            {
                return;
            }
            arbitrationLost = true;
            arbitrationLostCount++;
            if(busBusy)
            {
                FlushTransmitChunkLocked();
                currentTarget = null;
                receiveData.Clear();
                busBusy = false;
                remainingBytes = 0;
                transmitInterruptStatus = false;
                transferComplete = false;
                transferCompleteReload = false;
            }
        }

        private uint StatusLocked()
        {
            uint result = 0;
            if(transmitDataEmpty)
            {
                result |= StatusTransmitDataEmpty;
            }
            if(transmitInterruptStatus)
            {
                result |= StatusTransmitInterrupt;
            }
            if(receiveData.Count != 0)
            {
                result |= StatusReceiveDataNotEmpty;
            }
            if(addressMatched)
            {
                result |= StatusAddressMatched;
            }
            if(nackReceived)
            {
                result |= StatusNack;
            }
            if(stopDetected)
            {
                result |= StatusStop;
            }
            if(transferComplete)
            {
                result |= StatusTransferComplete;
            }
            if(transferCompleteReload)
            {
                result |= StatusTransferCompleteReload;
            }
            if(busError)
            {
                result |= StatusBusError;
            }
            if(arbitrationLost)
            {
                result |= StatusArbitrationLost;
            }
            if(overrun)
            {
                result |= StatusOverrun;
            }
            if(pecError)
            {
                result |= StatusPacketError;
            }
            if(timeoutError)
            {
                result |= StatusTimeout;
            }
            if(alert)
            {
                result |= StatusAlert;
            }
            if(busBusy)
            {
                result |= StatusBusy;
            }
            return result & StatusMask;
        }

        private void UpdateOutputsLocked()
        {
            if(resetAsserted || !clockEnabled)
            {
                EventIRQ.Unset();
                ErrorIRQ.Unset();
                TxDMARequest.Unset();
                RxDMARequest.Unset();
                EventDMARequest.Unset();
                return;
            }

            var enabled = PeripheralEnabledLocked();
            var status = StatusLocked();
            EventIRQ.Set(enabled && (
                (status & StatusTransmitInterrupt) != 0
                    && (control1 & Control1TransmitInterruptEnable) != 0
                || (status & StatusReceiveDataNotEmpty) != 0
                    && (control1 & Control1ReceiveInterruptEnable) != 0
                || (status & StatusAddressMatched) != 0
                    && (control1 & Control1AddressInterruptEnable) != 0
                || (status & StatusNack) != 0
                    && (control1 & Control1NackInterruptEnable) != 0
                || (status & StatusStop) != 0
                    && (control1 & Control1StopInterruptEnable) != 0
                || (status & (StatusTransferComplete
                        | StatusTransferCompleteReload)) != 0
                    && (control1 & Control1TransferCompleteInterruptEnable) != 0));

            ErrorIRQ.Set(enabled
                && (control1 & Control1ErrorInterruptEnable) != 0
                && (status & StatusErrorMask) != 0);

            TxDMARequest.Set(enabled
                && (control1 & Control1TransmitDMAEnable) != 0
                && (status & StatusTransmitInterrupt) != 0);
            RxDMARequest.Set(enabled
                && (control1 & Control1ReceiveDMAEnable) != 0
                && (status & StatusReceiveDataNotEmpty) != 0);
            EventDMARequest.Set(enabled
                && ((status & StatusTransferComplete) != 0
                        && (autonomousControl
                            & AutonomousControlTransferCompleteDMAEnable) != 0
                    || (status & StatusTransferCompleteReload) != 0
                        && (autonomousControl
                            & AutonomousControlReloadDMAEnable) != 0));
        }

        private bool PeripheralEnabledLocked()
        {
            return (control1 & Control1PeripheralEnable) != 0;
        }

        private uint ProgrammedByteCountLocked()
        {
            return (control2 & Control2ByteCountMask) >> Control2ByteCountShift;
        }

        private readonly Queue<byte> receiveData;
        private readonly List<byte> transmitChunk;
        private readonly object locker = new object();
        private readonly int i2cNumber;

        private II2CPeripheral currentTarget;
        private uint control1;
        private uint control2;
        private uint ownAddress1;
        private uint ownAddress2;
        private uint timing;
        private uint timeout;
        private uint packetErrorChecking;
        private uint autonomousControl;
        private byte transmitDataRegister;
        private uint remainingBytes;
        private int currentTargetAddress;

        private bool clockEnabled;
        private bool resetAsserted;
        private bool busErrorInputAsserted;
        private bool arbitrationLostInputAsserted;
        private bool controllerReadTransfer;
        private bool busBusy;
        private bool transmitDataEmpty;
        private bool transmitInterruptStatus;
        private bool addressMatched;
        private bool nackReceived;
        private bool stopDetected;
        private bool transferComplete;
        private bool transferCompleteReload;
        private bool busError;
        private bool arbitrationLost;
        private bool overrun;
        private bool pecError;
        private bool timeoutError;
        private bool alert;

        private ulong startCount;
        private ulong stopCount;
        private ulong nackCount;
        private ulong busErrorCount;
        private ulong arbitrationLostCount;
        private ulong transferredByteCount;
        private ulong untimedAddressPhaseCount;
        private ulong untimedDataByteCount;
        private ulong clockGatedAccessCount;
        private ulong invalidAccessCount;
        private ulong configurationViolationCount;
        private ulong unsupportedFeatureUseCount;

        private const long RegisterWindowSize = 0x400;
        private const int ClockEnableInput = 0;
        private const int ResetInput = 1;
        private const int BusErrorInput = 2;
        private const int ArbitrationLostInput = 3;

        private const long Control1Offset = 0x00;
        private const long Control2Offset = 0x04;
        private const long OwnAddress1Offset = 0x08;
        private const long OwnAddress2Offset = 0x0C;
        private const long TimingOffset = 0x10;
        private const long TimeoutOffset = 0x14;
        private const long InterruptAndStatusOffset = 0x18;
        private const long InterruptClearOffset = 0x1C;
        private const long PacketErrorCheckingOffset = 0x20;
        private const long ReceiveDataOffset = 0x24;
        private const long TransmitDataOffset = 0x28;
        private const long AutonomousControlOffset = 0x2C;

        // RM0456 Rev 7 section 65.9 / STM32U575 SVD masks.
        private const uint Control1Mask = 0xC1FFDFFFU;
        private const uint Control2Mask = 0x07FFFFFFU;
        private const uint OwnAddress1Mask = 0x000087FFU;
        private const uint OwnAddress2Mask = 0x000087FEU;
        private const uint TimingMask = 0xF0FFFFFFU;
        private const uint TimeoutMask = 0x8FFF9FFFU;
        private const uint StatusMask = 0x00FFBFFFU;
        private const uint InterruptClearMask = 0x00003F38U;
        private const uint AutonomousControlMask = 0x003F00C0U;

        private const uint Control1PeripheralEnable = 1U << 0;
        private const uint Control1TransmitInterruptEnable = 1U << 1;
        private const uint Control1ReceiveInterruptEnable = 1U << 2;
        private const uint Control1AddressInterruptEnable = 1U << 3;
        private const uint Control1NackInterruptEnable = 1U << 4;
        private const uint Control1StopInterruptEnable = 1U << 5;
        private const uint Control1TransferCompleteInterruptEnable = 1U << 6;
        private const uint Control1ErrorInterruptEnable = 1U << 7;
        private const uint Control1DigitalFilterMask = 0xFU << 8;
        private const uint Control1AnalogFilterOff = 1U << 12;
        private const uint Control1TransmitDMAEnable = 1U << 14;
        private const uint Control1ReceiveDMAEnable = 1U << 15;
        private const uint Control1NoStretch = 1U << 17;
        private const uint Control1WakeupEnable = 1U << 18;
        private const uint Control1StopFlagAutomaticClear = 1U << 31;
        private const uint Control1DisabledOnlyMask = Control1DigitalFilterMask
            | Control1AnalogFilterOff | Control1NoStretch;
        private const uint Control1UnsupportedBehaviorMask = (1U << 16)
            | (0x3FU << 18);

        private const uint Control2AddressMask = 0x3FFU;
        private const uint Control2ReadDirection = 1U << 10;
        private const uint Control2TenBitAddressing = 1U << 11;
        private const uint Control2Start = 1U << 13;
        private const uint Control2Stop = 1U << 14;
        private const uint Control2Nack = 1U << 15;
        private const int Control2ByteCountShift = 16;
        private const uint Control2ByteCountMask = 0xFFU << Control2ByteCountShift;
        private const uint Control2Reload = 1U << 24;
        private const uint Control2AutomaticEnd = 1U << 25;
        private const uint Control2PacketErrorCheckingByte = 1U << 26;

        private const uint StatusTransmitDataEmpty = 1U << 0;
        private const uint StatusTransmitInterrupt = 1U << 1;
        private const uint StatusReceiveDataNotEmpty = 1U << 2;
        private const uint StatusAddressMatched = 1U << 3;
        private const uint StatusNack = 1U << 4;
        private const uint StatusStop = 1U << 5;
        private const uint StatusTransferComplete = 1U << 6;
        private const uint StatusTransferCompleteReload = 1U << 7;
        private const uint StatusBusError = 1U << 8;
        private const uint StatusArbitrationLost = 1U << 9;
        private const uint StatusOverrun = 1U << 10;
        private const uint StatusPacketError = 1U << 11;
        private const uint StatusTimeout = 1U << 12;
        private const uint StatusAlert = 1U << 13;
        private const uint StatusBusy = 1U << 15;
        private const uint StatusErrorMask = StatusBusError
            | StatusArbitrationLost | StatusOverrun | StatusPacketError
            | StatusTimeout | StatusAlert;

        private const uint ClearAddressMatched = 1U << 3;
        private const uint ClearNack = 1U << 4;
        private const uint ClearStop = 1U << 5;
        private const uint ClearBusError = 1U << 8;
        private const uint ClearArbitrationLost = 1U << 9;
        private const uint ClearOverrun = 1U << 10;
        private const uint ClearPacketError = 1U << 11;
        private const uint ClearTimeout = 1U << 12;
        private const uint ClearAlert = 1U << 13;

        private const uint AutonomousControlTransferCompleteDMAEnable = 1U << 6;
        private const uint AutonomousControlReloadDMAEnable = 1U << 7;
        private const uint AutonomousControlTriggerEnable = 1U << 21;
        private const uint AutonomousControlDisabledOnlyMask = 0x003F0000U;
    }
}
