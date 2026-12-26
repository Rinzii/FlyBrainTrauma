#pragma once

#include "fbt.h"
#include "model.hpp"

#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>

#include <cstdint>
#include <limits>

namespace fbt
{
    class HostBudget
    {
    public:
        static constexpr unsigned max_reserve = 75;

        static unsigned workers(unsigned available, unsigned requested, unsigned reserve)
        {
            available      = ccm::max(1u, available);
            const auto cap = ccm::max(1u, available * (100 - reserve) / 100);
            return ccm::min(cap, requested ? requested : ccm::max(1u, available - 1));
        }

        static bool out_of_memory(const fbt_device &device, unsigned reserve, std::uint64_t working_set)
        {
            return (working_set && device.allocated_bytes > working_set / 100 * (100 - reserve)) ||
                   (device.total_bytes && device.free_bytes < device.total_bytes / 100 * reserve);
        }

        std::uint32_t room() const { return m_room; }

        void measure(const fbt_device &device, std::uint32_t steps, unsigned reserve)
        {
            if (!device.batch)
            {
                return;
            }

            m_elapsed_ms += device.kernel_ms > 0 ? device.kernel_ms + device.upload_ms + device.download_ms : device.worker_ms;
            m_steps += steps;
            if (m_steps < model::steps_per_second / 5)
            {
                return;
            }

            const auto budget = m_steps * model::dt_ms * (100 - reserve) / 100;
            const auto fits   = device.batch * budget / m_elapsed_ms;
            if (fits < device.batch)
            {
                m_room = ccm::max(1u, static_cast<std::uint32_t>(fits));
            }
            else if (m_room <= device.batch && fits > device.batch * 1.25)
            {
                m_room = device.batch + ccm::max(1u, device.batch / 8);
            }

            m_steps      = 0;
            m_elapsed_ms = 0;
        }

    private:
        std::uint32_t m_room  = std::numeric_limits<std::uint32_t>::max();
        std::uint32_t m_steps = 0;
        double m_elapsed_ms   = 0;
    };
}
