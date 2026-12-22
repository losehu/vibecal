// Standalone RCC fixture for the ADC4 regression. It publishes the complete
// ADC4 clock/gate/reset/autonomous tuple through the same typed link expected
// from the production STM32U575 RCC model.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.STMCAL.Tests
{
    public sealed class STM32U5_ADC4ClockTestProvider :
        IDoubleWordPeripheral, IKnownSize, ISTM32U5ADC4ClockProvider
    {
        public STM32U5_ADC4ClockTestProvider(
            ulong hclkFrequency = 1000000,
            ulong kernelClockFrequency = 1000000,
            bool synchronousToHclk = true,
            bool interfaceClockEnabled = true,
            bool resetAsserted = false,
            bool autonomousModeEnabled = false)
        {
            initialHclkFrequency = hclkFrequency;
            initialKernelClockFrequency = kernelClockFrequency;
            initialSynchronousToHclk = synchronousToHclk;
            initialInterfaceClockEnabled = interfaceClockEnabled;
            initialResetAsserted = resetAsserted;
            initialAutonomousModeEnabled = autonomousModeEnabled;
            Reset();
        }

        public ulong GetADC4HclkFrequency() => hclkFrequency;
        public ulong GetADC4KernelClockFrequency() => kernelClockFrequency;
        public bool GetADC4KernelClockSynchronousToHclk() =>
            synchronousToHclk;
        public bool GetADC4InterfaceClockEnabled() => interfaceClockEnabled;
        public bool GetADC4ResetAsserted() => resetAsserted;
        public bool GetADC4AutonomousModeEnabled() => autonomousModeEnabled;

        public void RegisterADC4ClockConsumer(
            ISTM32U5ADC4ClockConsumer consumer)
        {
            if(consumer == null)
            {
                throw new ArgumentNullException(nameof(consumer));
            }
            if(this.consumer != null && this.consumer != consumer)
            {
                throw new ConstructionException(
                    "ADC4 test provider accepts one physical consumer");
            }
            this.consumer = consumer;
            Notify();
        }

        public void SetHclkFrequency(ulong frequency)
        {
            hclkFrequency = frequency;
            Notify();
        }

        public void SetKernelClockFrequency(ulong frequency)
        {
            kernelClockFrequency = frequency;
            Notify();
        }

        public void SetSynchronousToHclk(bool synchronous)
        {
            synchronousToHclk = synchronous;
            Notify();
        }

        public void SetInterfaceClockEnabled(bool enabled)
        {
            interfaceClockEnabled = enabled;
            Notify();
        }

        public void SetResetAsserted(bool asserted)
        {
            resetAsserted = asserted;
            Notify();
        }

        public void SetAutonomousModeEnabled(bool enabled)
        {
            autonomousModeEnabled = enabled;
            Notify();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case 0x0: return (uint)hclkFrequency;
            case 0x4: return (uint)kernelClockFrequency;
            case 0x8:
                return (synchronousToHclk ? 1U : 0U)
                    | (interfaceClockEnabled ? 2U : 0U)
                    | (resetAsserted ? 4U : 0U)
                    | (autonomousModeEnabled ? 8U : 0U);
            default: return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case 0x0:
                SetHclkFrequency(value);
                break;
            case 0x4:
                SetKernelClockFrequency(value);
                break;
            case 0x8:
                synchronousToHclk = (value & 1U) != 0;
                interfaceClockEnabled = (value & 2U) != 0;
                resetAsserted = (value & 4U) != 0;
                autonomousModeEnabled = (value & 8U) != 0;
                Notify();
                break;
            }
        }

        public void Reset()
        {
            hclkFrequency = initialHclkFrequency;
            kernelClockFrequency = initialKernelClockFrequency;
            synchronousToHclk = initialSynchronousToHclk;
            interfaceClockEnabled = initialInterfaceClockEnabled;
            resetAsserted = initialResetAsserted;
            autonomousModeEnabled = initialAutonomousModeEnabled;
            Notify();
        }

        public long Size => 0x100;

        private void Notify()
        {
            consumer?.UpdateADC4ClockState(hclkFrequency,
                kernelClockFrequency, synchronousToHclk,
                interfaceClockEnabled, resetAsserted,
                autonomousModeEnabled);
        }

        private readonly ulong initialHclkFrequency;
        private readonly ulong initialKernelClockFrequency;
        private readonly bool initialSynchronousToHclk;
        private readonly bool initialInterfaceClockEnabled;
        private readonly bool initialResetAsserted;
        private readonly bool initialAutonomousModeEnabled;
        private ISTM32U5ADC4ClockConsumer consumer;
        private ulong hclkFrequency;
        private ulong kernelClockFrequency;
        private bool synchronousToHclk;
        private bool interfaceClockEnabled;
        private bool resetAsserted;
        private bool autonomousModeEnabled;
    }
}
