#pragma once

#include "model.hpp"

#include <cstdint>

namespace fbt
{
    class Decoder
    {
    public:
        static constexpr double thrust_tau_ms = 500.0;
        static constexpr double thrust_floor  = 0.05;
        static constexpr double turn_tau_ms   = 100.0;
        static constexpr double rearm_ms         = 500.0;
        static constexpr double turn_support_ms  = 50.0;
        static constexpr double approach_norm_hz = 100.0;
        static constexpr double approach_floor   = 0.05;
        static constexpr double crew_tau_ms      = 100.0;
        static constexpr double turn_norm_hz = static_cast<double>(model::steps_per_second) / model::refractory_steps;

        Decoder(std::uint32_t turn_left_cells, std::uint32_t turn_right_cells);

        void update(std::uint32_t giant_fiber_spikes, std::uint32_t turn_left_spikes, std::uint32_t turn_right_spikes, double window_ms);
        void update_crew(double left_hz, double right_hz, double mn9_hz, double window_ms, double preference = 0.0);
        void set_muted(bool muted);
        void settle();

        float thrust() const;
        float approach() const;
        float act_hz() const;
        float turn() const;

    private:
        friend class Checkpoint;
        double m_turn_left_cells;
        double m_turn_right_cells;
        double m_thrust = 0.0;
        double m_turn   = 0.0;
        double m_quiet_ms    = rearm_ms;
        double m_turn_age_ms = turn_support_ms;
        double m_approach    = 0.0;
        double m_act_hz      = 0.0;
        bool m_muted    = false;
    };
}
