// Standalone-only typed HCLK provider for the STM32U575 SYSCFG regression.

using System;

using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.STMCAL;

namespace Antmicro.Renode.Peripherals.STMCAL.Tests
{
    public sealed class STM32U5_HClockTestProvider : IDoubleWordPeripheral,
        IKnownSize, ISTM32U5HClockProvider
    {
        public STM32U5_HClockTestProvider(ulong hclkFrequency = 1000000)
        {
            if(hclkFrequency == 0)
                throw new ConstructionException("HCLK must be non-zero");
            frequency = hclkFrequency;
        }

        public void Reset()
        {
            Push();
        }

        public ulong GetHClockFrequency()
        {
            return frequency;
        }

        public void RegisterHClockConsumer(ISTM32U5HClockConsumer consumer)
        {
            if(consumer == null) throw new ArgumentNullException(nameof(consumer));
            if(this.consumer != null
                && !Object.ReferenceEquals(this.consumer, consumer))
            {
                throw new ConstructionException(
                    "HCLK test provider already has a physical consumer");
            }
            if(this.consumer == null) RegistrationCount++;
            this.consumer = consumer;
            Push();
        }

        public void SetHClockFrequency(ulong hclkFrequency)
        {
            if(hclkFrequency == 0)
                throw new ConstructionException("HCLK must be non-zero");
            frequency = hclkFrequency;
            Push();
        }

        public ulong RegistrationCount { get; private set; }

        public uint ReadDoubleWord(long offset)
        {
            return offset == 0 ? (uint)RegistrationCount : 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
        }

        public long Size => 4;

        private void Push()
        {
            if(consumer != null) consumer.UpdateHClockFrequency(frequency);
        }

        private ulong frequency;
        private ISTM32U5HClockConsumer consumer;
    }
}
