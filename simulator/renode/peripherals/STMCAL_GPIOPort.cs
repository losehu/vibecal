//
// STM32U5 GPIO register model used by the STMCAL Renode platform.
//
// The model keeps the firmware-visible GPIO register state and asks the
// STMCAL board bridge for external pad levels.  This lets keypad columns,
// KEY_ON, the LCD 8080 bus and PWR_HOLD be driven by ordinary firmware
// MODER/ODR/BSRR/IDR traffic instead of by CPU PC hooks.
//

using System;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class GPIOPort : IDoubleWordPeripheral, IKnownSize
    {
        public GPIOPort(char portName, uint bondedPinMask = PinMask)
        {
            this.portName = char.ToUpperInvariant(portName);
            this.bondedPinMask = bondedPinMask & PinMask;
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                Array.Clear(registers, 0, registers.Length);
                registers[(int)Registers.MODER / 4] = ResetModerForPort(portName);
                registers[(int)Registers.OSPEEDR / 4] = ResetSpeedForPort(portName);
                registers[(int)Registers.PUPDR / 4] = ResetPullForPort(portName);
                registers[(int)Registers.SECCFGR / 4] = PinMask;
                NotifyBoardLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Read from unsupported GPIO{0} offset 0x{1:X}", portName, offset);
                    return 0;
                }

                switch((Registers)offset)
                {
                case Registers.IDR:
                    return ReadIdrLocked();
                case Registers.BSRR:
                case Registers.BRR:
                    return 0;
                default:
                    return registers[offset / 4];
                }
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Write to unsupported GPIO{0} offset 0x{1:X}: 0x{2:X8}", portName, offset, value);
                    return;
                }

                var notify = false;
                switch((Registers)offset)
                {
                case Registers.IDR:
                    this.NoisyLog("Ignoring write to read-only GPIO{0}.IDR: 0x{1:X8}", portName, value);
                    break;
                case Registers.ODR:
                    registers[offset / 4] = value & PinMask;
                    notify = true;
                    break;
                case Registers.BSRR:
                    ApplyBsrrLocked(value);
                    notify = true;
                    break;
                case Registers.BRR:
                    registers[(int)Registers.ODR / 4] &= ~(value & PinMask);
                    notify = true;
                    break;
                case Registers.MODER:
                case Registers.OTYPER:
                case Registers.OSPEEDR:
                case Registers.PUPDR:
                case Registers.AFRL:
                case Registers.AFRH:
                case Registers.HSLVR:
                case Registers.SECCFGR:
                    registers[offset / 4] = value;
                    notify = true;
                    break;
                case Registers.LCKR:
                    registers[offset / 4] = value;
                    break;
                default:
                    registers[offset / 4] = value;
                    notify = true;
                    break;
                }

                if(notify)
                {
                    NotifyBoardLocked();
                }
            }
        }

        public long Size => RegisterWindowSize;

        protected char PortName => portName;

        public uint GetBondedPinMask()
        {
            return bondedPinMask;
        }

        public uint GetBoardOutputValue()
        {
            lock(locker)
            {
                return registers[(int)Registers.ODR / 4] & bondedPinMask;
            }
        }

        private uint ReadIdrLocked()
        {
            var value = registers[(int)Registers.IDR / 4] & PinMask;
            var moder = registers[(int)Registers.MODER / 4];
            var pupdr = registers[(int)Registers.PUPDR / 4];
            var odr = registers[(int)Registers.ODR / 4] & PinMask;

            for(var pin = 0; pin < PinCount; pin++)
            {
                var mask = 1U << pin;
                switch(GetPinMode(moder, pin))
                {
                case GpioModeOutput:
                case GpioModeAlternate:
                    value = (odr & mask) != 0 ? value | mask : value & ~mask;
                    break;
                default:
                    switch(GetPullMode(pupdr, pin))
                    {
                    case PullUp:
                        value |= mask;
                        break;
                    case PullDown:
                        value &= ~mask;
                        break;
                    }
                    break;
                }
            }

            value = UIBridge.Current?.GetGpioIdr(portName, moder, pupdr, odr, value) ?? value;
            return value & bondedPinMask;
        }

        private void ApplyBsrrLocked(uint value)
        {
            var setMask = value & PinMask;
            var resetMask = (value >> 16) & PinMask;
            var odr = registers[(int)Registers.ODR / 4] & PinMask;
            odr &= ~resetMask;
            odr |= setMask;
            registers[(int)Registers.ODR / 4] = odr;
        }

        private void NotifyBoardLocked()
        {
            UIBridge.Current?.OnGpioChanged(
                portName,
                registers[(int)Registers.MODER / 4],
                registers[(int)Registers.PUPDR / 4],
                registers[(int)Registers.ODR / 4] & bondedPinMask);
        }

        private static bool IsValidRegisterOffset(long offset)
        {
            return offset >= 0 && offset <= (long)Registers.SECCFGR && (offset % 4) == 0;
        }

        private static uint GetPinMode(uint moder, int pin)
        {
            return (moder >> (pin * 2)) & 0x3U;
        }

        private static uint GetPullMode(uint pupdr, int pin)
        {
            return (pupdr >> (pin * 2)) & 0x3U;
        }

        private static uint ResetModerForPort(char port)
        {
            switch(port)
            {
            case 'A':
                return 0xABFFFFFFU;
            case 'B':
                return 0xFFFFFEBFU;
            default:
                return 0xFFFFFFFFU;
            }
        }

        private static uint ResetSpeedForPort(char port)
        {
            switch(port)
            {
            case 'A':
                return 0x0C000000U;
            case 'B':
                return 0x000000C0U;
            default:
                return 0;
            }
        }

        private static uint ResetPullForPort(char port)
        {
            switch(port)
            {
            case 'A':
                return 0x64000000U;
            case 'B':
                return 0x00000100U;
            default:
                return 0;
            }
        }

        private readonly object locker = new object();
        private readonly uint[] registers = new uint[RegisterWindowSize / 4];
        private readonly char portName;
        private readonly uint bondedPinMask;

        // This is the package pad-bond mask, not a register implementation
        // mask.  The die-side GPIO registers retain all sixteen bits, while
        // an unbonded bit can neither observe an external level through IDR
        // nor drive the STMCAL board bridge.
        public uint BondedPinMask => bondedPinMask;

        private const long RegisterWindowSize = 0x400;
        private const uint PinMask = 0x0000FFFFU;
        private const int PinCount = 16;
        private const uint GpioModeOutput = 0x1U;
        private const uint GpioModeAlternate = 0x2U;
        private const uint PullUp = 0x1U;
        private const uint PullDown = 0x2U;

        private enum Registers : long
        {
            MODER = 0x00,
            OTYPER = 0x04,
            OSPEEDR = 0x08,
            PUPDR = 0x0C,
            IDR = 0x10,
            ODR = 0x14,
            BSRR = 0x18,
            LCKR = 0x1C,
            AFRL = 0x20,
            AFRH = 0x24,
            BRR = 0x28,
            HSLVR = 0x2C,
            SECCFGR = 0x30,
        }
    }

    public class GPIOPortA : GPIOPort
    {
        public GPIOPortA() : base('A', 0xFFFFU)
        {
        }
    }

    public class GPIOPortB : GPIOPort
    {
        public GPIOPortB() : base('B', 0xE5FFU)
        {
        }
    }

    public class GPIOPortC : GPIOPort
    {
        public GPIOPortC() : base('C', 0xFFCFU)
        {
        }
    }

    public class GPIOPortD : GPIOPort
    {
        public GPIOPortD() : base('D', 0x0004U)
        {
        }
    }

    public class GPIOPortE : GPIOPort
    {
        public GPIOPortE() : base('E', 0x0000U)
        {
        }
    }

    public class GPIOPortF : GPIOPort
    {
        public GPIOPortF() : base('F', 0x0000U)
        {
        }
    }

    public class GPIOPortG : GPIOPort
    {
        public GPIOPortG() : base('G', 0x0000U)
        {
        }
    }

    public class GPIOPortH : GPIOPort
    {
        public GPIOPortH() : base('H', 0x000BU)
        {
        }
    }

    public class GPIOPortI : GPIOPort
    {
        public GPIOPortI() : base('I', 0x0000U)
        {
        }
    }
}
