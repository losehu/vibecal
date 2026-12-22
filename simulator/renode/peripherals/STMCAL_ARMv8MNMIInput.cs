// Hardware NMI signal bridge for the Armv8-M NVIC used by STM32U575.
//
// NVIC's numbered GPIO receiver represents external IRQ0..N and therefore
// cannot be wired to architectural exception 2 in REPL.  This edge bridge
// calls the public NVIC exception API when a modeled peripheral asserts NMI;
// it does not inspect the CPU PC, registers or firmware memory.

using System;

using Antmicro.Renode.Core;
using Antmicro.Renode.Peripherals.IRQControllers;

namespace Antmicro.Renode.Peripherals.STMCAL
{
    public sealed class ARMv8M_NMIInput : IPeripheral, IGPIOReceiver
    {
        public ARMv8M_NMIInput(NVIC nvic)
        {
            this.nvic = nvic ?? throw new ArgumentNullException(nameof(nvic));
        }

        public void OnGPIO(int number, bool value)
        {
            if(number != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(number),
                    "ARMv8-M NMI bridge exposes input 0 only");
            }
            if(value && !asserted)
            {
                // Armv8-M architectural exception number for NMI.
                nvic.SetPendingIRQ(2);
                assertionCount++;
            }
            asserted = value;
        }

        public void Reset()
        {
            asserted = false;
            assertionCount = 0;
        }

        public ulong AssertionCount => assertionCount;
        public bool Asserted => asserted;

        private readonly NVIC nvic;
        private bool asserted;
        private ulong assertionCount;
    }
}
