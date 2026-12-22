#pragma once

#include "../Config.hpp"
#include "CPU.hpp"
#include "MMU.hpp"

namespace casioemu {
    class Emulator;

    class Chipset {
        enum InterruptIndex {
            INT_CHECKFLAG,
            INT_RESET,
            INT_BREAK,
            INT_EMULATOR,
            INT_NONMASKABLE,
            INT_MASKABLE,
            INT_SOFTWARE = 64,
            INT_COUNT = 128
        };

        size_t pending_interrupt_count;
        bool interrupts_active[INT_COUNT];
        void AcceptInterrupt();
        void RaiseSoftware(size_t index);

        static const size_t managed_interrupt_base = 4U;
        static const size_t managed_interrupt_amount = 13U;
        static const uint16_t interrupt_bitfield_mask = (1U << managed_interrupt_amount) - 1U;

    public:
        enum RunMode {
            RM_STOP,
            RM_HALT,
            RM_RUN
        };
        RunMode run_mode;

        Emulator &emulator;
        CPU cpu;
        MMU mmu;

        uint16_t data_int_mask;
        uint16_t data_int_pending;

        Chipset(Emulator &emulator);
        void Setup();
        void SetupInternals();
        void Reset();
        void Break();
        void Halt();
        void Stop();
        void RaiseEmulator();
        void RaiseNonmaskable();
        void RaiseMaskable(size_t index);
        bool InterruptEnabledBySFR(size_t index);
        void SetInterruptPendingSFR(size_t index);
        bool GetInterruptPendingSFR(size_t index);
        void Tick();
        uint32_t TickRun(uint32_t cycles);
        uint32_t TickIdle(uint32_t cycles);
        bool GetRequireFrame() const;
        void Frame();

        friend class CPU;
    };
}
