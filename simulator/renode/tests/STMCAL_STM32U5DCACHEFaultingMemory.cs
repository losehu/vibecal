// Standalone DCACHE regression backing store. The cache reaches this object
// only through SystemBus. Its optional write failure is a real downstream bus
// exception used to verify DCACHE_SR.ERRF on self-generated clean/writeback.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.STMCAL.Tests
{
    public sealed class STM32U5_DCACHEHClockTestProvider
        : IDoubleWordPeripheral, IKnownSize, ISTM32U5HClockProvider
    {
        public STM32U5_DCACHEHClockTestProvider(
            ulong hclkFrequency = 1000000)
        {
            if(hclkFrequency == 0)
            {
                throw new ConstructionException(
                    "DCACHE test HCLK must be nonzero");
            }
            this.hclkFrequency = hclkFrequency;
        }

        public ulong GetHClockFrequency()
        {
            return hclkFrequency;
        }

        public void RegisterHClockConsumer(ISTM32U5HClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            if(this.consumer != null && this.consumer != consumer)
            {
                throw new ConstructionException(
                    "DCACHE test provider accepts one physical consumer");
            }
            this.consumer = consumer;
            consumer.UpdateHClockFrequency(hclkFrequency);
        }

        public void SetHClockFrequency(ulong frequency)
        {
            if(frequency == 0)
            {
                throw new RecoverableException(
                    "DCACHE test HCLK must be nonzero");
            }
            hclkFrequency = frequency;
            consumer?.UpdateHClockFrequency(frequency);
        }

        public uint ReadDoubleWord(long offset)
        {
            return offset == 0 ? (uint)hclkFrequency : 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset == 0)
            {
                SetHClockFrequency(value);
            }
        }

        public void Reset()
        {
        }

        public long Size => 0x100;

        private ISTM32U5HClockConsumer consumer;
        private ulong hclkFrequency;
    }

    public sealed class STM32U5_DCACHEFaultingMemory : IBytePeripheral,
        IWordPeripheral, IDoubleWordPeripheral, IKnownSize
    {
        public STM32U5_DCACHEFaultingMemory(long size = 0x4000)
        {
            if(size <= 0 || size > Int32.MaxValue)
            {
                throw new ConstructionException(
                    "DCACHE test memory size is invalid");
            }
            data = new byte[(int)size];
        }

        public byte ReadByte(long offset)
        {
            Validate(offset, 1);
            return data[(int)offset];
        }

        public ushort ReadWord(long offset)
        {
            Validate(offset, 2);
            return (ushort)(data[(int)offset]
                | (data[(int)offset + 1] << 8));
        }

        public uint ReadDoubleWord(long offset)
        {
            Validate(offset, 4);
            return (uint)(data[(int)offset]
                | (data[(int)offset + 1] << 8)
                | (data[(int)offset + 2] << 16)
                | (data[(int)offset + 3] << 24));
        }

        public void WriteByte(long offset, byte value)
        {
            ValidateWrite(offset, 1);
            data[(int)offset] = value;
        }

        public void WriteWord(long offset, ushort value)
        {
            ValidateWrite(offset, 2);
            data[(int)offset] = (byte)value;
            data[(int)offset + 1] = (byte)(value >> 8);
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            ValidateWrite(offset, 4);
            data[(int)offset] = (byte)value;
            data[(int)offset + 1] = (byte)(value >> 8);
            data[(int)offset + 2] = (byte)(value >> 16);
            data[(int)offset + 3] = (byte)(value >> 24);
        }

        public void Reset()
        {
            Array.Clear(data, 0, data.Length);
            writeFaultEnabled = false;
        }

        public void SetWriteFaultEnabled(bool enabled)
        {
            writeFaultEnabled = enabled;
        }

        public bool GetWriteFaultEnabled()
        {
            return writeFaultEnabled;
        }

        public long Size => data.LongLength;

        private void ValidateWrite(long offset, int width)
        {
            Validate(offset, width);
            if(writeFaultEnabled)
            {
                throw new RecoverableException(
                    "injected downstream AHB write failure");
            }
        }

        private void Validate(long offset, int width)
        {
            if(offset < 0 || offset > data.LongLength - width
                || (offset & (width - 1)) != 0)
            {
                throw new RecoverableException(
                    "invalid DCACHE test backing access");
            }
        }

        private readonly byte[] data;
        private bool writeFaultEnabled;
    }
}
