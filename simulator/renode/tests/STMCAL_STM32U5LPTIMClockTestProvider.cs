// Standalone-only typed clock provider used to verify that each physical
// STM32U575 LPTIM registers exactly once and receives atomic kernel/APB
// frequency changes. This is not a production RCC substitute.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class STM32U5_LPTIMClockTestProvider :
        IDoubleWordPeripheral, IKnownSize, ISTM32U5LPTIMClockProvider
    {
        public STM32U5_LPTIMClockTestProvider(
            ulong kernelClockFrequency = 1000000,
            ulong apbClockFrequency = 1000000)
        {
            for(var number = FirstLPTIM; number <= LastLPTIM; number++)
            {
                kernelFrequencies[number] = kernelClockFrequency;
                apbFrequencies[number] = apbClockFrequency;
            }
        }

        public ulong GetLPTIMKernelClockFrequency(int lptimNumber)
        {
            lock(locker)
            {
                ValidateNumber(lptimNumber);
                return kernelFrequencies[lptimNumber];
            }
        }

        public ulong GetLPTIMApbClockFrequency(int lptimNumber)
        {
            lock(locker)
            {
                ValidateNumber(lptimNumber);
                return apbFrequencies[lptimNumber];
            }
        }

        public void RegisterLPTIMClockConsumer(
            ISTM32U5LPTIMClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            lock(locker)
            {
                var number = consumer.LPTIMNumber;
                ValidateNumber(number);
                var existing = consumers[number];
                if(existing != null
                    && !Object.ReferenceEquals(existing, consumer))
                {
                    throw new ConstructionException(String.Format(
                        "LPTIM{0} already has a physical test clock consumer",
                        number));
                }
                if(existing == null)
                {
                    consumers[number] = consumer;
                    registrationCount++;
                }
                consumer.UpdateLPTIMClockFrequencies(
                    kernelFrequencies[number], apbFrequencies[number]);
            }
        }

        public void SetClockFrequencies(int lptimNumber,
            ulong kernelClockFrequency, ulong apbClockFrequency)
        {
            lock(locker)
            {
                ValidateNumber(lptimNumber);
                kernelFrequencies[lptimNumber] = kernelClockFrequency;
                apbFrequencies[lptimNumber] = apbClockFrequency;
                var consumer = consumers[lptimNumber];
                if(consumer != null)
                {
                    consumer.UpdateLPTIMClockFrequencies(
                        kernelClockFrequency, apbClockFrequency);
                }
            }
        }

        public ulong RegistrationCount
        {
            get { lock(locker) { return registrationCount; } }
        }

        public ulong RegistrationMask
        {
            get
            {
                lock(locker)
                {
                    var result = 0UL;
                    for(var number = FirstLPTIM;
                        number <= LastLPTIM; number++)
                    {
                        if(consumers[number] != null)
                        {
                            result |= 1UL << number;
                        }
                    }
                    return result;
                }
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            return offset == 0 ? (uint)RegistrationMask : 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
        }

        public void Reset()
        {
            // Registration represents structural wiring and survives reset.
        }

        public long Size => 4;

        private static void ValidateNumber(int lptimNumber)
        {
            if(lptimNumber < FirstLPTIM || lptimNumber > LastLPTIM)
            {
                throw new ConstructionException(
                    "STM32U575 LPTIM number must be in range 1..4");
            }
        }

        private const int FirstLPTIM = 1;
        private const int LastLPTIM = 4;

        private readonly object locker = new object();
        private readonly ulong[] kernelFrequencies = new ulong[LastLPTIM + 1];
        private readonly ulong[] apbFrequencies = new ulong[LastLPTIM + 1];
        private readonly ISTM32U5LPTIMClockConsumer[] consumers =
            new ISTM32U5LPTIMClockConsumer[LastLPTIM + 1];
        private ulong registrationCount;
    }
}
