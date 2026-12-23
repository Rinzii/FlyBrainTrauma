#pragma once

#include "fbt.h"
#include "model.hpp"

#include <algorithm>
#include <cstdint>

namespace fbt
{
    class HostBudget
    {
    public:
        static constexpr unsigned max_reserve = 75;

        static unsigned workers(unsigned available, unsigned requested, unsigned reserve)
        {
            available      = std::max(1u, available);
            const auto cap = std::max(1u, available * (100 - reserve) / 100);
            return std::min(cap, requested ? requested : std::max(1u, available - 1));
        }

        bool over_budget(const fbt_device &device, std::uint32_t steps, unsigned reserve, std::uint64_t working_set)
        {
            if (!reserve || !device.batch)
            {
                return false;
            }

            if (working_set && device.allocated_bytes > working_set / 100 * (100 - reserve))
            {
                return true;
            }

            if (device.total_bytes && device.free_bytes < device.total_bytes / 100 * reserve)
            {
                return true;
            }

            const auto gpu_ms = device.kernel_ms > 0 ? device.kernel_ms + device.upload_ms + device.download_ms : device.worker_ms;
            m_elapsed_ms += gpu_ms;
            m_steps += steps;

            if (m_steps < model::steps_per_second / 5)
            {
                return false;
            }

            const auto budget   = m_steps * model::dt_ms * (100 - reserve) / 100;
            const bool exceeded = m_elapsed_ms > budget;
            m_steps             = 0;
            m_elapsed_ms        = 0;
            return exceeded;
        }

    private:
        std::uint32_t m_steps = 0;
        double m_elapsed_ms   = 0;
    };
}
