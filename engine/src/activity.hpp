#pragma once

#include "fbt.h"
#include "ticket.hpp"

#include <atomic>
#include <cstdint>
#include <span>
#include <vector>

namespace fbt
{
    struct Graph;
    struct MushroomBody;
}

namespace fbt::activity
{
    class Capture
    {
    public:
        explicit Capture(std::uint32_t channels);
        bool select(const Graph &graph, const MushroomBody &circuit, std::int64_t *body_ids);
        void record(std::span<const std::uint32_t> counts, const fbt_command &command);
        fbt_status read(std::span<std::uint32_t> counts, std::uint64_t &step, std::uint32_t &steps, std::uint32_t &missed);
        void close() { m_closed.store(true); }

        const std::uint64_t ticket = next_ticket();

    private:
        static constexpr unsigned capacity = 16;

        struct Sample
        {
            std::uint64_t step  = 0;
            std::uint32_t steps = 0;
        };

        std::vector<std::uint32_t> m_neurons;
        std::vector<std::uint32_t> m_counts;
        Sample m_samples[capacity]{};
        std::atomic<unsigned> m_write  = 0;
        std::atomic<unsigned> m_read   = 0;
        std::atomic<unsigned> m_missed = 0;
        std::atomic<bool> m_closed     = false;
    };

    fbt_status correlate(std::uint32_t backend, const float *readings, std::uint32_t channels, std::uint32_t samples, float *matrix, std::uint32_t &used);

    bool mps(const float *rows, std::uint32_t channels, std::uint32_t samples, float *matrix);
    bool hipblas(const float *rows, std::uint32_t channels, std::uint32_t samples, float *matrix);
}
