//
// Minimal STM32U5 peripheral models for STMCAL firmware bring-up.
//
// These are firmware-visible register models, not PC hooks.  They keep normal
// read/write state and implement the readiness bits that STM32 HAL code polls
// during early clock/power/flash setup.
//

using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public class STM32U5_ICACHE : IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_ICACHE(IMachine machine, ulong hclkFrequency = 160000000)
        {
            if(machine == null)
            {
                throw new ArgumentNullException(nameof(machine));
            }
            if(hclkFrequency == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(hclkFrequency));
            }

            this.hclkFrequency = hclkFrequency;
            IRQ = new GPIO();
            operationTimer = new LimitTimer(
                machine.ClockSource,
                frequency: hclkFrequency,
                owner: this,
                localName: "icacheOperationClock",
                limit: OperationLatencyCycles,
                direction: Direction.Ascending,
                enabled: false,
                workMode: WorkMode.OneShot,
                eventEnabled: true,
                autoUpdate: false);
            operationTimer.LimitReached += CompletePendingOperation;
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                operationTimer.Reset();
                control = ControlWaySelection;
                // The U575 SVD reset state reports BUSYF while the reset-time
                // cache maintenance operation is in progress. Advance it in
                // virtual HCLK time; register reads are observations only.
                status = StatusBusy;
                interruptEnable = 0;
                hitMonitor = 0;
                missMonitor = 0;
                for(var index = 0; index < regions.Length; index++)
                {
                    regions[index] = RegionResetValue;
                }
                ScheduleOperationLocked();
                UpdateIrqLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                switch((Registers)offset)
                {
                case Registers.Control:
                    return control;
                case Registers.Status:
                    return status;
                case Registers.InterruptEnable:
                    return interruptEnable;
                case Registers.FlagClear:
                    return 0;
                case Registers.HitMonitor:
                    return hitMonitor;
                case Registers.MissMonitor:
                    return missMonitor;
                case Registers.Region0:
                case Registers.Region1:
                case Registers.Region2:
                case Registers.Region3:
                    return regions[(offset - (long)Registers.Region0) / 4];
                default:
                    this.NoisyLog("Read from unsupported ICACHE offset 0x{0:X}", offset);
                    return 0;
                }
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                switch((Registers)offset)
                {
                case Registers.Control:
                    WriteControlLocked(value);
                    break;
                case Registers.InterruptEnable:
                    interruptEnable = value & InterruptMask;
                    break;
                case Registers.FlagClear:
                    status &= ~(value & StatusClearableMask);
                    break;
                case Registers.Region0:
                case Registers.Region1:
                case Registers.Region2:
                case Registers.Region3:
                    if((control & ControlEnable) == 0)
                    {
                        regions[(offset - (long)Registers.Region0) / 4] = value & RegionWritableMask;
                    }
                    break;
                case Registers.Status:
                case Registers.HitMonitor:
                case Registers.MissMonitor:
                    this.NoisyLog("Ignoring write to read-only ICACHE offset 0x{0:X}: 0x{1:X8}", offset, value);
                    break;
                default:
                    this.NoisyLog("Write to unsupported ICACHE offset 0x{0:X}: 0x{1:X8}", offset, value);
                    break;
                }
                UpdateIrqLocked();
            }
        }

        public GPIO IRQ { get; }

        public long Size => RegisterWindowSize;

        private void WriteControlLocked(uint value)
        {
            if((value & ControlHitMonitorReset) != 0)
            {
                hitMonitor = 0;
            }
            if((value & ControlMissMonitorReset) != 0)
            {
                missMonitor = 0;
            }

            var invalidateRequested = (value & ControlInvalidate) != 0;
            var wasEnabled = (control & ControlEnable) != 0;
            var willBeEnabled = (value & ControlEnable) != 0;
            control = value & ControlStoredMask;

            // RM0456 defines CACHEINV as a write-only command and BSYENDF as
            // its completion indication. The exact cache-array latency is not
            // public, so use one deterministic HCLK event rather than making
            // completion depend on how many times software reads SR.
            if(invalidateRequested || (wasEnabled && !willBeEnabled))
            {
                status = (status & ~StatusBusyEnd) | StatusBusy;
                ScheduleOperationLocked();
            }
        }

        private void ScheduleOperationLocked()
        {
            operationTimer.Enabled = false;
            operationTimer.ClearInterrupt();
            operationTimer.Frequency = hclkFrequency;
            operationTimer.Limit = OperationLatencyCycles;
            operationTimer.ResetValue();
            operationTimer.Enabled = true;
        }

        private void CompletePendingOperation()
        {
            lock(locker)
            {
                status = (status & ~StatusBusy) | StatusBusyEnd;
                UpdateIrqLocked();
            }
        }

        private void UpdateIrqLocked()
        {
            IRQ.Set((status & interruptEnable & InterruptMask) != 0);
        }

        private readonly object locker = new object();
        private readonly uint[] regions = new uint[4];
        private readonly LimitTimer operationTimer;
        private readonly ulong hclkFrequency;
        private uint control;
        private uint status;
        private uint interruptEnable;
        private uint hitMonitor;
        private uint missMonitor;

        private const long RegisterWindowSize = 0x400;
        private const uint ControlEnable = 1U << 0;
        private const uint ControlInvalidate = 1U << 1;
        private const uint ControlWaySelection = 1U << 2;
        private const uint ControlHitMonitorEnable = 1U << 16;
        private const uint ControlMissMonitorEnable = 1U << 17;
        private const uint ControlHitMonitorReset = 1U << 18;
        private const uint ControlMissMonitorReset = 1U << 19;
        private const uint ControlStoredMask = ControlEnable | ControlWaySelection
            | ControlHitMonitorEnable | ControlMissMonitorEnable;
        private const uint StatusBusy = 1U << 0;
        private const uint StatusBusyEnd = 1U << 1;
        private const uint StatusError = 1U << 2;
        private const uint StatusClearableMask = StatusBusyEnd | StatusError;
        private const uint InterruptMask = StatusBusyEnd | StatusError;
        private const uint RegionResetValue = 0x00000200U;
        private const uint RegionWritableMask = 0x97FF8EFFU;
        private const ulong OperationLatencyCycles = 1;

        private enum Registers : long
        {
            Control = 0x00,
            Status = 0x04,
            InterruptEnable = 0x08,
            FlagClear = 0x0C,
            HitMonitor = 0x10,
            MissMonitor = 0x14,
            Region0 = 0x20,
            Region1 = 0x24,
            Region2 = 0x28,
            Region3 = 0x2C,
        }
    }

    public class STM32U5_RCC : IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_RCC()
        {
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                Array.Clear(registers, 0, registers.Length);
                SetResetValue(0x00, 0x00000035);
                SetResetValue(0x08, 0x44000000);
                SetResetValue(0x0C, 0x00084210);
                SetResetValue(0x10, 0x00100000);
                // Exact U575 reset (RM0456 11.8.7); 0x00006000 belongs to
                // the later U59x/5Ax/5Fx/5Gx line.
                SetResetValue(0x20, 0x00000000);
                SetResetValue(0x34, 0x01010280);
                SetResetValue(0x3C, 0x01010280);
                SetResetValue(0x44, 0x01010280);
                SetResetValue(0x88, 0xD0200100);
                SetResetValue(0x8C, 0xC0000000);
                SetResetValue(0x90, 0x80000000);
                SetResetValue(0x94, 0x80000000);
                SetResetValue(0xB0, 0xFFFFFFFF);
                SetResetValue(0xB4, 0xFFFFFFFF);
                SetResetValue(0xB8, 0xFFFFFFFF);
                SetResetValue(0xBC, 0xFFFFFFFF);
                SetResetValue(0xC4, 0xFFFFFFFF);
                SetResetValue(0xC8, 0xFFFFFFFF);
                SetResetValue(0xCC, 0xFFFFFFFF);
                SetResetValue(0xD0, 0xFFFFFFFF);
                SetResetValue(0xF4, 0x0C004400);
                UpdateDerivedStateLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Read from unsupported RCC offset 0x{0:X}", offset);
                    return 0;
                }

                UpdateDerivedStateLocked();
                return registers[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Write to unsupported RCC offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }

                switch((Registers)offset)
                {
                case Registers.CICR:
                    registers[(int)Registers.CIFR / 4] &= ~value;
                    break;
                default:
                    registers[offset / 4] = value;
                    break;
                }

                UpdateDerivedStateLocked();
            }
        }

        public long Size => RegisterWindowSize;

        private void UpdateDerivedStateLocked()
        {
            var cr = registers[(int)Registers.CR / 4];
            cr = MirrorReadyBit(cr, 0, 2);   // MSISON -> MSISRDY
            cr = MirrorReadyBit(cr, 4, 5);   // MSIKON -> MSIKRDY
            cr = MirrorReadyBit(cr, 8, 10);  // HSION -> HSIRDY
            cr = MirrorReadyBit(cr, 12, 13); // HSI48ON -> HSI48RDY
            cr = MirrorReadyBit(cr, 16, 17); // HSEON -> HSERDY
            cr = MirrorReadyBit(cr, 24, 25); // PLL1ON -> PLL1RDY
            cr = MirrorReadyBit(cr, 26, 27); // PLL2ON -> PLL2RDY
            cr = MirrorReadyBit(cr, 28, 29); // PLL3ON -> PLL3RDY
            registers[(int)Registers.CR / 4] = cr;

            var cfgr1 = registers[(int)Registers.CFGR1 / 4];
            var sw = cfgr1 & 0x3U;
            registers[(int)Registers.CFGR1 / 4] = (cfgr1 & ~0xCU) | (sw << 2);

            var bdcr = registers[(int)Registers.BDCR / 4];
            bdcr = MirrorReadyBit(bdcr, 0, 1); // LSEON -> LSERDY
            registers[(int)Registers.BDCR / 4] = bdcr;

            // STM32U575 CRRCR is the read-only HSI48 calibration value.  HSI48
            // enable/ready live in CR[12:13]; treating CRRCR[0:1] as another
            // ON/RDY pair corrupts the factory calibration code.
        }

        private static uint MirrorReadyBit(uint value, int enableBit, int readyBit)
        {
            var readyMask = 1U << readyBit;
            return (value & (1U << enableBit)) != 0 ? value | readyMask : value & ~readyMask;
        }

        private void SetResetValue(long offset, uint value)
        {
            registers[offset / 4] = value;
        }

        private static bool IsValidRegisterOffset(long offset)
        {
            return offset >= 0 && offset < RegisterWindowSize && (offset % 4) == 0;
        }

        private readonly object locker = new object();
        private readonly uint[] registers = new uint[RegisterWindowSize / 4];

        private const long RegisterWindowSize = 0x400;

        private enum Registers : long
        {
            CR = 0x00,
            CRRCR = 0x14,
            CFGR1 = 0x1C,
            CIFR = 0x54,
            CICR = 0x58,
            BDCR = 0xF0,
        }
    }

    public class STM32U5_PWR : IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_PWR()
        {
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                Array.Clear(registers, 0, registers.Length);
                registers[0x0C / 4] = 0x00008000;
                registers[0x3C / 4] = 0x00008000;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Read from unsupported PWR offset 0x{0:X}", offset);
                    return 0;
                }
                return registers[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Write to unsupported PWR offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }

                if(offset == 0x48)
                {
                    registers[0x44 / 4] &= ~value;
                }
                else if(offset == 0x0C)
                {
                    // VOS and BOOSTEN are writable; ready flags are generated
                    // from the selected state rather than forced high as
                    // unrelated magic bits.
                    registers[offset / 4] = value & ~(VosReady | BoostReady);
                }
                else if(offset == 0x3C)
                {
                    this.NoisyLog("Ignoring write to read-only PWR.SVMSR: 0x{0:X8}", value);
                }
                else
                {
                    registers[offset / 4] = value;
                }

                UpdateVoltageStatusLocked();
            }
        }

        public long Size => RegisterWindowSize;

        private static bool IsValidRegisterOffset(long offset)
        {
            return offset >= 0 && offset < RegisterWindowSize && (offset % 4) == 0;
        }

        private readonly object locker = new object();
        private readonly uint[] registers = new uint[RegisterWindowSize / 4];
        private const long RegisterWindowSize = 0x400;
        private const uint BoostReady = 1U << 14;
        private const uint VosReady = 1U << 15;
        private const uint VosSelection = 3U << 16;
        private const uint BoostEnable = 1U << 18;
        private const uint ActiveVosReady = 1U << 15;
        private const uint ActiveVosSelection = 3U << 16;

        private void UpdateVoltageStatusLocked()
        {
            var vosr = registers[0x0C / 4] | VosReady;
            if((vosr & BoostEnable) != 0)
            {
                vosr |= BoostReady;
            }
            else
            {
                vosr &= ~BoostReady;
            }
            registers[0x0C / 4] = vosr;

            var svmsr = registers[0x3C / 4] & ~(ActiveVosSelection | ActiveVosReady);
            svmsr |= ActiveVosReady | (vosr & VosSelection);
            registers[0x3C / 4] = svmsr;
        }
    }

    public class STM32U5_FlashController : IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_FlashController()
        {
            Reset();
        }

        public void Reset()
        {
            lock(locker)
            {
                Array.Clear(registers, 0, registers.Length);
                registers[0x28 / 4] = 0xC0000000;
                registers[0x2C / 4] = 0x80000000;
                registers[0x44 / 4] = 0x0000000F;
                registers[0x48 / 4] = 0x0000000F;
                registers[0x50 / 4] = 0xFF00FF00;
                registers[0x54 / 4] = 0x0F000F00;
                registers[0x58 / 4] = 0x0F00FF00;
                registers[0x5C / 4] = 0x0F00FF00;
                registers[0x60 / 4] = 0xFF00FF00;
                registers[0x64 / 4] = 0x0F000F00;
                registers[0x68 / 4] = 0x0F00FF00;
                registers[0x6C / 4] = 0x0F00FF00;
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Read from unsupported FLASH offset 0x{0:X}", offset);
                    return 0;
                }
                return registers[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Write to unsupported FLASH offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }

                switch(offset)
                {
                case 0x20:
                case 0x24:
                case 0x30:
                case 0x34:
                    registers[offset / 4] &= ~value;
                    break;
                default:
                    registers[offset / 4] = value;
                    break;
                }
            }
        }

        public long Size => RegisterWindowSize;

        private static bool IsValidRegisterOffset(long offset)
        {
            return offset >= 0 && offset < RegisterWindowSize && (offset % 4) == 0;
        }

        private readonly object locker = new object();
        private readonly uint[] registers = new uint[RegisterWindowSize / 4];
        private const long RegisterWindowSize = 0x400;
    }

    public class STM32U5_EXTI : IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_EXTI()
        {
            for(var i = 0; i < irqs.Length; i++)
            {
                irqs[i] = new GPIO();
            }

            BoardSignalBus.GpioInputChanged += OnGpioInputChanged;
            Reset();
            UIBridge.Current?.PublishExternalGpioInputs();
        }

        public void Reset()
        {
            lock(locker)
            {
                rtsr1 = 0;
                ftsr1 = 0;
                swier1 = 0;
                rpr1 = 0;
                fpr1 = 0;
                seccfgr1 = 0;
                privcfgr1 = 0;
                lockr = 0;
                imr1 = 0;
                emr1 = 0;
                Array.Clear(exticr, 0, exticr.Length);
                Array.Clear(lineLevels, 0, lineLevels.Length);
                Array.Clear(lineLevelKnown, 0, lineLevelKnown.Length);
                UpdateIrqsLocked();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Read from unsupported EXTI offset 0x{0:X}", offset);
                    return 0;
                }

                switch((Registers)offset)
                {
                case Registers.RTSR1:
                    return rtsr1;
                case Registers.FTSR1:
                    return ftsr1;
                case Registers.SWIER1:
                    return swier1;
                case Registers.RPR1:
                    return rpr1;
                case Registers.FPR1:
                    return fpr1;
                case Registers.SECCFGR1:
                    return seccfgr1;
                case Registers.PRIVCFGR1:
                    return privcfgr1;
                case Registers.EXTICR1:
                case Registers.EXTICR2:
                case Registers.EXTICR3:
                case Registers.EXTICR4:
                    return exticr[(offset - (long)Registers.EXTICR1) / 4];
                case Registers.LOCKR:
                    return lockr;
                case Registers.IMR1:
                    return imr1;
                case Registers.EMR1:
                    return emr1;
                default:
                    return 0;
                }
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            var refreshExternalLevels = false;

            lock(locker)
            {
                if(!IsValidRegisterOffset(offset))
                {
                    this.NoisyLog("Write to unsupported EXTI offset 0x{0:X}: 0x{1:X8}", offset, value);
                    return;
                }

                switch((Registers)offset)
                {
                case Registers.RTSR1:
                    rtsr1 = value;
                    break;
                case Registers.FTSR1:
                    ftsr1 = value;
                    break;
                case Registers.SWIER1:
                    swier1 |= value;
                    rpr1 |= value;
                    break;
                case Registers.RPR1:
                    rpr1 &= ~value;
                    break;
                case Registers.FPR1:
                    fpr1 &= ~value;
                    break;
                case Registers.SECCFGR1:
                    seccfgr1 = value;
                    break;
                case Registers.PRIVCFGR1:
                    privcfgr1 = value;
                    break;
                case Registers.EXTICR1:
                case Registers.EXTICR2:
                case Registers.EXTICR3:
                case Registers.EXTICR4:
                    exticr[(offset - (long)Registers.EXTICR1) / 4] = value;
                    ResetLineKnowledgeForExticrLocked(offset);
                    refreshExternalLevels = true;
                    break;
                case Registers.LOCKR:
                    lockr = value;
                    break;
                case Registers.IMR1:
                    imr1 = value;
                    break;
                case Registers.EMR1:
                    emr1 = value;
                    break;
                default:
                    break;
                }

                UpdateIrqsLocked();
            }

            if(refreshExternalLevels)
            {
                UIBridge.Current?.PublishExternalGpioInputs();
            }
        }

        public long Size => RegisterWindowSize;

        public GPIO IRQ0 => irqs[0];
        public GPIO IRQ1 => irqs[1];
        public GPIO IRQ2 => irqs[2];
        public GPIO IRQ3 => irqs[3];
        public GPIO IRQ4 => irqs[4];
        public GPIO IRQ5 => irqs[5];
        public GPIO IRQ6 => irqs[6];
        public GPIO IRQ7 => irqs[7];
        public GPIO IRQ8 => irqs[8];
        public GPIO IRQ9 => irqs[9];
        public GPIO IRQ10 => irqs[10];
        public GPIO IRQ11 => irqs[11];
        public GPIO IRQ12 => irqs[12];
        public GPIO IRQ13 => irqs[13];
        public GPIO IRQ14 => irqs[14];
        public GPIO IRQ15 => irqs[15];

        private void OnGpioInputChanged(char port, int pin, bool high)
        {
            if(pin < 0 || pin >= LineIrqCount)
            {
                return;
            }

            lock(locker)
            {
                if(!LineMatchesPortLocked(pin, port))
                {
                    return;
                }

                var mask = 1U << pin;
                if(!lineLevelKnown[pin])
                {
                    lineLevels[pin] = high;
                    lineLevelKnown[pin] = true;
                    return;
                }

                var previousHigh = lineLevels[pin];
                lineLevels[pin] = high;

                if(!previousHigh && high && (rtsr1 & mask) != 0)
                {
                    rpr1 |= mask;
                }
                if(previousHigh && !high && (ftsr1 & mask) != 0)
                {
                    fpr1 |= mask;
                }

                UpdateIrqsLocked();
            }
        }

        private void ResetLineKnowledgeForExticrLocked(long offset)
        {
            var firstLine = (int)((offset - (long)Registers.EXTICR1) / 4) * 4;
            for(var line = firstLine; line < firstLine + 4 && line < lineLevelKnown.Length; line++)
            {
                lineLevelKnown[line] = false;
            }
        }

        private bool LineMatchesPortLocked(int line, char port)
        {
            var selectedPort = (exticr[line / 4] >> ((line % 4) * 8)) & 0xFU;
            return selectedPort == (uint)(char.ToUpperInvariant(port) - 'A');
        }

        private void UpdateIrqsLocked()
        {
            var pending = (rpr1 | fpr1) & imr1;
            for(var line = 0; line < LineIrqCount; line++)
            {
                irqs[line].Set((pending & (1U << line)) != 0);
            }
        }

        private static bool IsValidRegisterOffset(long offset)
        {
            return offset >= 0 && offset < RegisterWindowSize && (offset % 4) == 0;
        }

        private readonly object locker = new object();
        private readonly GPIO[] irqs = new GPIO[LineIrqCount];
        private readonly uint[] exticr = new uint[4];
        private readonly bool[] lineLevels = new bool[LineIrqCount];
        private readonly bool[] lineLevelKnown = new bool[LineIrqCount];
        private uint rtsr1;
        private uint ftsr1;
        private uint swier1;
        private uint rpr1;
        private uint fpr1;
        private uint seccfgr1;
        private uint privcfgr1;
        private uint lockr;
        private uint imr1;
        private uint emr1;

        private const int LineIrqCount = 16;
        private const long RegisterWindowSize = 0x400;

        private enum Registers : long
        {
            RTSR1 = 0x00,
            FTSR1 = 0x04,
            SWIER1 = 0x08,
            RPR1 = 0x0C,
            FPR1 = 0x10,
            SECCFGR1 = 0x14,
            PRIVCFGR1 = 0x18,
            EXTICR1 = 0x60,
            EXTICR2 = 0x64,
            EXTICR3 = 0x68,
            EXTICR4 = 0x6C,
            LOCKR = 0x70,
            IMR1 = 0x80,
            EMR1 = 0x84,
        }
    }
}
