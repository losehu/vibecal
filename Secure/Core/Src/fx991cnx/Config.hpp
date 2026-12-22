#pragma once

#include <cstddef>
#include <cstdint>

namespace casioemu {
    void EmbeddedPanic(const char *file, int line);
}

#define PANIC(...) casioemu::EmbeddedPanic(__FILE__, __LINE__)
