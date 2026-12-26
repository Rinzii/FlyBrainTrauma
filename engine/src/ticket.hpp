#pragma once

#include <atomic>
#include <cstdint>

namespace fbt
{
    inline std::uint64_t next_ticket()
    {
        static std::atomic<std::uint64_t> issued = 0;

        return ++issued;
    }
}
