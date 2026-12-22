// STM32U575 adapter around Renode's official STM32 CRC engine.
//
// Renode 1.16.1's STM32Series.WBA configuration already implements the U575
// DR/CR/INIT/POL layout, programmable 7/8/16/32-bit polynomials, input/output
// reversal and byte/halfword/word feeds. Keep that implementation as the sole
// CRC calculation engine.
//
// One observable mismatch remains: the upstream WBA IDR is declared with a
// 32-bit WithTag field. Consequently writes are logged as unhandled and reads
// return zero. STM32U575's CRC_IDR is a real 32-bit read/write register. This
// adapter stores only IDR and delegates every other access to the upstream
// engine; it deliberately does not copy the CRC algorithm.

using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CRC;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_CRC : IBytePeripheral, IWordPeripheral,
        IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_CRC()
        {
            engine = new STM32_CRC(STM32Series.WBA, configurablePoly: true);
            Reset();
        }

        public long Size => 0x400;

        // Diagnostics used by the production topology regression. They make
        // the delegation choice reviewable without exposing engine internals.
        public bool UsesOfficialWbaEngine => true;
        public int IndependentDataWidth => 32;

        public byte ReadByte(long offset)
        {
            if(IsIndependentDataAccess(offset, 1))
            {
                return (byte)(independentData >> ByteShift(offset));
            }
            return engine.ReadByte(offset);
        }

        public ushort ReadWord(long offset)
        {
            if(IsIndependentDataAccess(offset, 2))
            {
                return (ushort)(independentData >> ByteShift(offset));
            }
            return engine.ReadWord(offset);
        }

        public uint ReadDoubleWord(long offset)
        {
            if(offset == IndependentDataOffset)
            {
                return independentData;
            }
            return engine.ReadDoubleWord(offset);
        }

        public void WriteByte(long offset, byte value)
        {
            if(IsIndependentDataAccess(offset, 1))
            {
                WriteIndependentData(offset, value, 1);
                return;
            }
            engine.WriteByte(offset, value);
        }

        public void WriteWord(long offset, ushort value)
        {
            if(IsIndependentDataAccess(offset, 2))
            {
                WriteIndependentData(offset, value, 2);
                return;
            }
            engine.WriteWord(offset, value);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset == IndependentDataOffset)
            {
                independentData = value;
                return;
            }
            engine.WriteDoubleWord(offset, value);
        }

        public void Reset()
        {
            independentData = 0;
            engine.Reset();
        }

        private static bool IsIndependentDataAccess(long offset, int width)
        {
            return offset >= IndependentDataOffset
                && offset + width <= IndependentDataOffset + 4;
        }

        private static int ByteShift(long offset)
        {
            return (int)(offset - IndependentDataOffset) * 8;
        }

        private void WriteIndependentData(long offset, uint value, int width)
        {
            var shift = ByteShift(offset);
            var mask = (width == 1 ? 0xFFU : 0xFFFFU) << shift;
            independentData = (independentData & ~mask) | ((value << shift) & mask);
        }

        private readonly STM32_CRC engine;
        private uint independentData;

        private const long IndependentDataOffset = 0x4;
    }
}
