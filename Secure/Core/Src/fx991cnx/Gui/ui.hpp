#pragma once

#include <cstdint>

#define DEBUG_BREAKPOINT 0x01U
#define DEBUG_STEP       0x02U
#define DEBUG_RET_TRACE  0x04U

namespace casioemu {
    struct EmbeddedCodeViewer {
        uint32_t debug_flags;

        template <typename... Args>
        bool TryTrigBP(Args...) {
            return false;
        }
    };

    extern EmbeddedCodeViewer *code_viewer;
}
