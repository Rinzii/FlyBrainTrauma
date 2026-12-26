#pragma once

#include "azoth/base/config/platform.hpp"

#include <ccmath/math/basic/min.hpp>

#include <cstdint>

#if AZOTH_OS_APPLE && AZOTH_CPU_ARM

    #include "azoth/core/platform/darwin/amx.hpp"

    #include <mach/mach.h>
    #include <signal.h>
    #include <sys/mman.h>
    #include <sys/sysctl.h>
    #include <sys/wait.h>
    #include <unistd.h>

    #include <algorithm>
    #include <array>
    #include <atomic>
    #include <cerrno>
    #include <cstddef>
    #include <functional>
    #include <vector>

namespace fbt::activity
{
    inline bool probe_amx()
    {
        int version      = 0;
        std::size_t size = sizeof(version);
        if (sysctlbyname("hw.optional.amx_version", &version, &size, nullptr, 0) == 0)
        {
            return version > 0;
        }

        void *shared = mmap(nullptr, sizeof(std::uint32_t), PROT_READ | PROT_WRITE, MAP_SHARED | MAP_ANON, -1, 0);
        if (shared == MAP_FAILED)
        {
            return false;
        }

        std::atomic_ref survived(*static_cast<std::uint32_t *>(shared));
        const auto child = fork();
        if (child == 0)
        {
            alarm(2);
            task_set_exception_ports(
                mach_task_self(), EXC_MASK_ALL | EXC_MASK_CRASH | EXC_MASK_CORPSE_NOTIFY, MACH_PORT_NULL, EXCEPTION_DEFAULT, THREAD_STATE_NONE);
            for (const int fault: {SIGILL, SIGBUS, SIGSEGV, SIGTRAP})
            {
                signal(fault, [](int) { _exit(1); });
            }

            azo::amx::set();
            azo::amx::clr();
            survived.store(1);
            _exit(0);
        }

        while (child > 0 && waitpid(child, nullptr, 0) == -1 && errno == EINTR)
        {
        }

        const bool works = survived.load() == 1;
        munmap(shared, sizeof(std::uint32_t));
        return works;
    }

    inline constexpr std::uint32_t block_side = 32;
    inline constexpr std::uint32_t lane_count = 16;

    struct alignas(128) BlockRow
    {
        std::array<float, block_side> channel{};
    };

    using Block = std::array<BlockRow, block_side>;

    inline void multiply_block(const BlockRow *rows, const BlockRow *columns, std::uint32_t samples, Block &sums)
    {
        for (std::uint32_t s = 0; s < samples; ++s)
        {
            for (std::uint32_t half = 0; half < 2; ++half)
            {
                azo::amx::ldy(&rows[s].channel[half * lane_count], half);
                azo::amx::ldx(&columns[s].channel[half * lane_count], half);
            }

            for (std::uint32_t tile = 0; tile < 4; ++tile)
            {
                azo::amx::fma32({.x_offset = tile % 2 * 64, .y_offset = tile / 2 * 64, .z_row = tile, .skip_z = s == 0});
            }
        }

        for (std::uint32_t row = 0; row < block_side; ++row)
        {
            const auto z = row % lane_count * 4 + row / lane_count * 2;
            azo::amx::stz(&sums[row].channel[0], z);
            azo::amx::stz(&sums[row].channel[lane_count], z + 1);
        }
    }

    inline bool amx_product(const float *rows, std::uint32_t channels, std::uint32_t samples, float *matrix)
    {
        static const bool supported = probe_amx();
        if (!supported)
        {
            return false;
        }

        const auto stride = ccm::min(256u, samples);
        const auto blocks = (channels + block_side - 1) / block_side;
        std::vector<BlockRow> packed(blocks * stride);
        Block sums;
        std::fill_n(matrix, channels * channels, 0.0f);
        for (std::uint32_t start = 0; start < samples; start += stride)
        {
            const auto length = ccm::min(stride, samples - start);
            for (std::uint32_t c = 0; c < channels; ++c)
            {
                auto *block = &packed[c / block_side * stride];
                for (std::uint32_t s = 0; s < length; ++s)
                {
                    block[s].channel[c % block_side] = rows[c * samples + start + s];
                }
            }

            const azo::amx::scoped_state enabled;
            for (std::uint32_t row = 0; row < channels; row += block_side)
            {
                for (std::uint32_t column = 0; column < channels; column += block_side)
                {
                    multiply_block(&packed[row / block_side * stride], &packed[column / block_side * stride], length, sums);
                    const auto height = ccm::min(block_side, channels - row);
                    const auto width  = ccm::min(block_side, channels - column);
                    for (std::uint32_t i = 0; i < height; ++i)
                    {
                        auto *out = matrix + (row + i) * channels + column;
                        std::transform(out, out + width, sums[i].channel.begin(), out, std::plus{});
                    }
                }
            }
        }

        return true;
    }
}

#else

namespace fbt::activity
{
    inline bool amx_product(const float *, std::uint32_t, std::uint32_t, float *) { return false; }
}

#endif
