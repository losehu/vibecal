// Standalone-only typed HCLK source for RAMCFG regression.

using System;

using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.STMCAL;

namespace Antmicro.Renode.Peripherals.STMCAL.Tests
{
    public sealed class STM32U5_HClockTestProvider : IDoubleWordPeripheral,
        IKnownSize,
        ISTM32U5HClockProvider
    {
        public STM32U5_HClockTestProvider(ulong frequency = 1000000)
        {
            if(frequency == 0)
            {
                throw new ConstructionException(
                    "RAMCFG test HCLK must be greater than zero");
            }
            this.frequency = frequency;
        }

        public void Reset()
        {
            Push();
        }

        public uint ReadDoubleWord(long offset)
        {
            return offset == 0 ? (uint)frequency : 0U;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset == 0 && value != 0) SetFrequency(value);
        }

        public long Size => 4;

        public ulong GetHClockFrequency() => frequency;

        public void RegisterHClockConsumer(ISTM32U5HClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            if(this.consumer != null
                && !Object.ReferenceEquals(this.consumer, consumer))
            {
                throw new ConstructionException(
                    "RAMCFG test provider already has a physical consumer");
            }
            this.consumer = consumer;
            Push();
        }

        public void SetFrequency(ulong value)
        {
            if(value == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }
            frequency = value;
            Push();
        }

        public bool HasConsumer() => consumer != null;

        private void Push()
        {
            consumer?.UpdateHClockFrequency(frequency);
        }

        private ulong frequency;
        private ISTM32U5HClockConsumer consumer;
    }
}
