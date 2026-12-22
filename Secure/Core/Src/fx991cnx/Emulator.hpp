#pragma once

#include "Config.hpp"

namespace casioemu {
    class Chipset;

    enum EmbeddedModelInfo {
        MODEL_INFO_UNKNOWN = 0,
        MODEL_INFO_HARDWARE_ID = 4,
        MODEL_INFO_REAL_HARDWARE = 1,
        MODEL_INFO_CSR_MASK = 0x000F,
        MODEL_INFO_PD_VALUE = 0
    };

    class Emulator {
    public:
        Chipset &chipset;
        bool paused;
        bool memory_error;

        explicit Emulator(Chipset &chipset);

        int GetModelInfo(const char *key) const;
        void HandleMemoryError();
        void SetPaused(bool paused);
        unsigned int GetCyclesPerSecond() const;
    };
}
