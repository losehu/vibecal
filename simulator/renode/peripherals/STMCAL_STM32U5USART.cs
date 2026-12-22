// STM32U575 USART/LPUART programmer's-view model.
//
// Renode's generic STM32_UART implements the legacy SR/DR register layout.
// STM32U5 uses CR1..CR3/BRR/.../ISR/ICR/RDR/TDR, so using the legacy model
// makes HAL initialization touch unrelated registers.  This model follows the
// U5 register layout and exposes Renode's IUART interface without injecting
// ready flags from the setup script.

using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.UART;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_USART : IBytePeripheral, IDoubleWordPeripheral,
        IKnownSize, IUART
    {
        public STM32U5_USART(uint frequency = 160000000, bool lowPower = false)
        {
            this.frequency = frequency;
            this.lowPower = lowPower;
            IRQ = new GPIO();
            DMARequest = new GPIO();
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                cr1 = 0;
                cr2 = 0;
                cr3 = 0;
                brr = 0;
                gtpr = 0;
                rtor = 0;
                presc = 0;
                autoCr = AutoCrReset;
                status = StatusTransmissionComplete | StatusTransmitEmpty
                    | (lowPower ? StatusTransmitFifoEmpty : 0);
                receiveFifo.Clear();
                UpdateIrqLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                switch((Registers)offset)
                {
                case Registers.Control1:
                    return cr1;
                case Registers.Control2:
                    return cr2;
                case Registers.Control3:
                    return cr3;
                case Registers.BaudRate:
                    return brr;
                case Registers.GuardTimeAndPrescaler:
                    return gtpr;
                case Registers.ReceiverTimeout:
                    return rtor;
                case Registers.Request:
                case Registers.InterruptClear:
                case Registers.TransmitData:
                    return 0;
                case Registers.InterruptAndStatus:
                    return GetStatusLocked();
                case Registers.ReceiveData:
                    return ReadReceiveDataLocked();
                case Registers.Prescaler:
                    return presc;
                case Registers.AutonomousModeControl:
                    return autoCr;
                default:
                    this.NoisyLog("Read from unsupported USART offset 0x{0:X}", offset);
                    return 0;
                }
            }
        }

        public byte ReadByte(long offset)
        {
            lock(locker)
            {
                var alignedOffset = offset & ~3L;
                var shift = (int)((offset & 3L) * 8L);
                return (byte)(ReadDoubleWord(alignedOffset) >> shift);
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                switch((Registers)offset)
                {
                case Registers.Control1:
                    if((value & ControlFifoEnable) != 0 && (cr1 & ControlFifoEnable) == 0)
                    {
                        status |= StatusTransmitFifoEmpty
                            | StatusTransmissionCompleteBeforeGuardTime;
                    }
                    cr1 = value;
                    break;
                case Registers.Control2:
                    cr2 = value;
                    break;
                case Registers.Control3:
                    cr3 = value;
                    break;
                case Registers.BaudRate:
                    brr = value & (lowPower ? 0x000FFFFFU : 0x0000FFFFU);
                    break;
                case Registers.GuardTimeAndPrescaler:
                    if(!lowPower)
                    {
                        gtpr = value & 0xFFFFU;
                    }
                    break;
                case Registers.ReceiverTimeout:
                    if(!lowPower)
                    {
                        rtor = value;
                    }
                    break;
                case Registers.Request:
                    HandleRequestLocked(value);
                    break;
                case Registers.InterruptClear:
                    ClearInterruptFlagsLocked(value);
                    break;
                case Registers.TransmitData:
                    TransmitLocked((byte)value);
                    break;
                case Registers.Prescaler:
                    presc = value & 0xFU;
                    break;
                case Registers.AutonomousModeControl:
                    autoCr = value;
                    break;
                case Registers.InterruptAndStatus:
                case Registers.ReceiveData:
                    this.NoisyLog("Ignoring write to read-only USART offset 0x{0:X}: 0x{1:X8}", offset, value);
                    break;
                default:
                    this.NoisyLog("Write to unsupported USART offset 0x{0:X}: 0x{1:X8}", offset, value);
                    break;
                }
                UpdateIrqLocked();
            }
        }

        public void WriteByte(long offset, byte value)
        {
            lock(locker)
            {
                var alignedOffset = offset & ~3L;
                if(alignedOffset == (long)Registers.ReceiveData)
                {
                    this.NoisyLog("Ignoring byte write to read-only USART RDR");
                    return;
                }

                var shift = (int)((offset & 3L) * 8L);
                var mask = 0xFFU << shift;
                var merged = (ReadDoubleWord(alignedOffset) & ~mask)
                    | ((uint)value << shift);
                WriteDoubleWord(alignedOffset, merged);
            }
        }

        public void WriteChar(byte value)
        {
            lock(locker)
            {
                if(!ReceiverActiveLocked())
                {
                    this.Log(LogLevel.Warning, "Received a character while UE/RE is disabled; dropping it.");
                    return;
                }

                var capacity = (cr1 & ControlFifoEnable) != 0 ? FifoCapacity : 1;
                if(receiveFifo.Count >= capacity)
                {
                    status |= StatusOverrunError;
                    UpdateIrqLocked();
                    return;
                }

                receiveFifo.Enqueue(value);
                UpdateIrqLocked();
            }
        }

        public uint BaudRate
        {
            get
            {
                lock(locker)
                {
                    if(brr == 0)
                    {
                        return 0;
                    }
                    var inputClock = frequency / PrescalerDivisors[presc & 0xFU];
                    if(lowPower)
                    {
                        return (uint)Math.Min(uint.MaxValue, (256UL * inputClock) / brr);
                    }

                    if((cr1 & ControlOversampleBy8) == 0)
                    {
                        return inputClock / brr;
                    }

                    // In OVER8 mode BRR[3] is not part of the fractional
                    // divider. Reconstruct the 16x-scaled divider used by the
                    // reference manual before calculating baud rate.
                    var divider16 = (brr & 0xFFF0U) | ((brr & 0x7U) << 1);
                    return divider16 == 0 ? 0 : (uint)((2UL * inputClock) / divider16);
                }
            }
        }

        public Bits StopBits
        {
            get
            {
                lock(locker)
                {
                    switch((cr2 >> 12) & 0x3U)
                    {
                    case 0:
                        return Bits.One;
                    case 1:
                        return Bits.Half;
                    case 2:
                        return Bits.Two;
                    default:
                        return Bits.OneAndAHalf;
                    }
                }
            }
        }

        public Parity ParityBit
        {
            get
            {
                lock(locker)
                {
                    if((cr1 & ControlParityEnable) == 0)
                    {
                        return Parity.None;
                    }
                    return (cr1 & ControlParityOdd) != 0 ? Parity.Odd : Parity.Even;
                }
            }
        }

        public GPIO IRQ { get; }

        // STM32U5 uses a separate receive DMA request selected by GPDMA
        // REQSEL. The request is level-sensitive: it is asserted only while
        // CR3.DMAR is enabled and unread receive data is present.
        public GPIO DMARequest { get; }

        public event Action<byte> CharReceived;

        public long Size => RegisterWindowSize;

        private uint ReadReceiveDataLocked()
        {
            if(receiveFifo.Count == 0)
            {
                return 0;
            }
            var result = receiveFifo.Dequeue();
            UpdateIrqLocked();
            return result;
        }

        private void TransmitLocked(byte value)
        {
            if(!TransmitterActiveLocked())
            {
                this.Log(LogLevel.Warning, "TDR written while UE/TE is disabled; dropping 0x{0:X2}.", value);
                return;
            }

            status &= ~(StatusTransmissionComplete | StatusTransmissionCompleteBeforeGuardTime);
            CharReceived?.Invoke(value);
            // There is no STM32U5 serial shifter RTL in Renode. Complete the
            // byte atomically, while preserving the architected flag sequence
            // and interrupt behavior at register-access boundaries.
            status |= StatusTransmissionComplete | StatusTransmitEmpty
                | StatusTransmissionCompleteBeforeGuardTime;
        }

        private void HandleRequestLocked(uint value)
        {
            if((value & RequestReceiveFlush) != 0)
            {
                receiveFifo.Clear();
            }
            if((value & RequestTransmitFlush) != 0)
            {
                status |= StatusTransmissionComplete | StatusTransmitEmpty;
            }
            if((value & RequestSendBreak) != 0)
            {
                status |= StatusSendBreak;
            }
        }

        private void ClearInterruptFlagsLocked(uint value)
        {
            // Most ICR bits clear the same-numbered ISR bit. TCBGTCF is the
            // exception: ICR[7] clears ISR[25].
            status &= ~(value & 0x00023B7FU);
            if((value & (1U << 7)) != 0)
            {
                status &= ~StatusTransmissionCompleteBeforeGuardTime;
            }
        }

        private uint GetStatusLocked()
        {
            var result = status | StatusTransmitEmpty;
            if(receiveFifo.Count != 0)
            {
                result |= StatusReceiveNotEmpty;
            }
            else
            {
                result &= ~StatusReceiveNotEmpty;
            }

            if(TransmitterActiveLocked())
            {
                result |= StatusTransmitterAcknowledge;
            }
            else
            {
                result &= ~StatusTransmitterAcknowledge;
            }
            if(ReceiverActiveLocked())
            {
                result |= StatusReceiverAcknowledge;
            }
            else
            {
                result &= ~StatusReceiverAcknowledge;
            }

            if((cr1 & ControlFifoEnable) != 0)
            {
                result |= StatusTransmitFifoEmpty;
                if(receiveFifo.Count >= FifoCapacity)
                {
                    result |= StatusReceiveFifoFull;
                }
                else
                {
                    result &= ~StatusReceiveFifoFull;
                }
            }
            else
            {
                result &= ~(StatusTransmitFifoEmpty | StatusReceiveFifoFull);
            }
            return result;
        }

        private void UpdateIrqLocked()
        {
            var current = GetStatusLocked();
            var asserted =
                ((current & StatusParityError) != 0 && (cr1 & ControlParityErrorInterrupt) != 0)
                || ((current & StatusIdle) != 0 && (cr1 & ControlIdleInterrupt) != 0)
                || ((current & StatusReceiveNotEmpty) != 0 && (cr1 & ControlReceiveInterrupt) != 0)
                || ((current & StatusTransmissionComplete) != 0 && (cr1 & ControlTransmissionCompleteInterrupt) != 0)
                || ((current & StatusTransmitEmpty) != 0 && (cr1 & ControlTransmitEmptyInterrupt) != 0)
                || ((current & StatusCharacterMatch) != 0 && (cr1 & ControlCharacterMatchInterrupt) != 0)
                || ((current & StatusReceiveTimeout) != 0 && (cr1 & ControlReceiveTimeoutInterrupt) != 0)
                || ((current & StatusEndOfBlock) != 0 && (cr1 & ControlEndOfBlockInterrupt) != 0)
                || ((current & StatusTransmitFifoEmpty) != 0 && (cr1 & ControlTransmitFifoEmptyInterrupt) != 0)
                || ((current & StatusReceiveFifoFull) != 0 && (cr1 & ControlReceiveFifoFullInterrupt) != 0)
                || ((current & (StatusFramingError | StatusNoiseError | StatusOverrunError)) != 0 && (cr3 & ControlErrorInterrupt) != 0)
                || ((current & StatusClearToSend) != 0 && (cr3 & ControlClearToSendInterrupt) != 0)
                || ((current & StatusTransmissionCompleteBeforeGuardTime) != 0 && (cr3 & ControlGuardTimeInterrupt) != 0)
                || ((current & StatusReceiveFifoThreshold) != 0 && (cr3 & ControlReceiveFifoThresholdInterrupt) != 0)
                || ((current & StatusTransmitFifoThreshold) != 0 && (cr3 & ControlTransmitFifoThresholdInterrupt) != 0);
            IRQ.Set(asserted);
            DMARequest.Set(
                (cr3 & ControlDmaReceiverEnable) != 0
                && ReceiverActiveLocked()
                && receiveFifo.Count != 0);
        }

        private bool TransmitterActiveLocked()
        {
            return (cr1 & (ControlEnable | ControlTransmitterEnable))
                == (ControlEnable | ControlTransmitterEnable);
        }

        private bool ReceiverActiveLocked()
        {
            return (cr1 & (ControlEnable | ControlReceiverEnable))
                == (ControlEnable | ControlReceiverEnable);
        }

        private readonly object locker = new object();
        private readonly Queue<byte> receiveFifo = new Queue<byte>();
        private readonly uint frequency;
        private readonly bool lowPower;
        private uint cr1;
        private uint cr2;
        private uint cr3;
        private uint brr;
        private uint gtpr;
        private uint rtor;
        private uint presc;
        private uint autoCr;
        private uint status;

        private const long RegisterWindowSize = 0x400;
        private const int FifoCapacity = 8;
        private const uint AutoCrReset = 0x80000000U;

        private const uint ControlEnable = 1U << 0;
        private const uint ControlReceiverEnable = 1U << 2;
        private const uint ControlTransmitterEnable = 1U << 3;
        private const uint ControlIdleInterrupt = 1U << 4;
        private const uint ControlReceiveInterrupt = 1U << 5;
        private const uint ControlTransmissionCompleteInterrupt = 1U << 6;
        private const uint ControlTransmitEmptyInterrupt = 1U << 7;
        private const uint ControlParityErrorInterrupt = 1U << 8;
        private const uint ControlParityOdd = 1U << 9;
        private const uint ControlParityEnable = 1U << 10;
        private const uint ControlCharacterMatchInterrupt = 1U << 14;
        private const uint ControlOversampleBy8 = 1U << 15;
        private const uint ControlReceiveTimeoutInterrupt = 1U << 26;
        private const uint ControlEndOfBlockInterrupt = 1U << 27;
        private const uint ControlFifoEnable = 1U << 29;
        private const uint ControlTransmitFifoEmptyInterrupt = 1U << 30;
        private const uint ControlReceiveFifoFullInterrupt = 1U << 31;

        private const uint ControlErrorInterrupt = 1U << 0;
        private const uint ControlDmaReceiverEnable = 1U << 6;
        private const uint ControlClearToSendInterrupt = 1U << 10;
        private const uint ControlTransmitFifoThresholdInterrupt = 1U << 23;
        private const uint ControlGuardTimeInterrupt = 1U << 24;
        private const uint ControlReceiveFifoThresholdInterrupt = 1U << 28;

        private const uint StatusParityError = 1U << 0;
        private const uint StatusFramingError = 1U << 1;
        private const uint StatusNoiseError = 1U << 2;
        private const uint StatusOverrunError = 1U << 3;
        private const uint StatusIdle = 1U << 4;
        private const uint StatusReceiveNotEmpty = 1U << 5;
        private const uint StatusTransmissionComplete = 1U << 6;
        private const uint StatusTransmitEmpty = 1U << 7;
        private const uint StatusClearToSend = 1U << 9;
        private const uint StatusReceiveTimeout = 1U << 11;
        private const uint StatusEndOfBlock = 1U << 12;
        private const uint StatusSendBreak = 1U << 18;
        private const uint StatusCharacterMatch = 1U << 17;
        private const uint StatusTransmitterAcknowledge = 1U << 21;
        private const uint StatusReceiverAcknowledge = 1U << 22;
        private const uint StatusTransmitFifoEmpty = 1U << 23;
        private const uint StatusReceiveFifoFull = 1U << 24;
        private const uint StatusTransmissionCompleteBeforeGuardTime = 1U << 25;
        private const uint StatusReceiveFifoThreshold = 1U << 26;
        private const uint StatusTransmitFifoThreshold = 1U << 27;

        private const uint RequestSendBreak = 1U << 1;
        private const uint RequestReceiveFlush = 1U << 3;
        private const uint RequestTransmitFlush = 1U << 4;

        private static readonly uint[] PrescalerDivisors =
        {
            1, 2, 4, 6, 8, 10, 12, 16, 32, 64, 128, 256, 1, 1, 1, 1
        };

        private enum Registers : long
        {
            Control1 = 0x00,
            Control2 = 0x04,
            Control3 = 0x08,
            BaudRate = 0x0C,
            GuardTimeAndPrescaler = 0x10,
            ReceiverTimeout = 0x14,
            Request = 0x18,
            InterruptAndStatus = 0x1C,
            InterruptClear = 0x20,
            ReceiveData = 0x24,
            TransmitData = 0x28,
            Prescaler = 0x2C,
            AutonomousModeControl = 0x30,
        }
    }
}
