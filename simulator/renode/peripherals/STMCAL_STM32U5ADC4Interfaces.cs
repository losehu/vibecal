// Strongly typed STM32U575 ADC4 RCC link.
//
// ADC4 consumes an AHB interface gate/reset, a separately selected ADCDAC
// kernel clock, the HCLK relationship needed for documented trigger latency,
// and RCC_SRDAMR.ADC4AMEN for autonomous Stop-mode operation.  Publishing the
// complete tuple atomically prevents a consumer from observing a new clock
// frequency with stale gate/reset attribution.

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public interface ISTM32U5ADC4ClockConsumer
    {
        void UpdateADC4ClockState(ulong hclkFrequency,
            ulong kernelClockFrequency, bool kernelClockSynchronousToHclk,
            bool interfaceClockEnabled, bool resetAsserted,
            bool autonomousModeEnabled);
    }

    public interface ISTM32U5ADC4ClockProvider
    {
        ulong GetADC4HclkFrequency();
        ulong GetADC4KernelClockFrequency();
        bool GetADC4KernelClockSynchronousToHclk();
        bool GetADC4InterfaceClockEnabled();
        bool GetADC4ResetAsserted();
        bool GetADC4AutonomousModeEnabled();
        void RegisterADC4ClockConsumer(ISTM32U5ADC4ClockConsumer consumer);
    }
}
