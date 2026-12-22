#pragma once

#include "../Config.hpp"

namespace casioemu {
    class Emulator;

    class MMU {
    private:
        Emulator &emulator;

    public:
        MMU(Emulator &emulator);
        ~MMU();
        void SetupInternals();
        void GenerateSegmentDispatch(size_t segment_index);
        uint16_t ReadCode(size_t offset);
        uint8_t ReadData(size_t offset);
        void WriteData(size_t offset, uint8_t data);
    };
}
