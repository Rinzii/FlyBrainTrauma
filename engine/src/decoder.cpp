#include "decoder.hpp"

#include <ccmath/ext/clamp.hpp>
#include <ccmath/math/basic/fabs.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/expo/exp.hpp>


namespace fbt
{
    namespace
    {
        double normalized_rate(std::uint32_t spikes, double cells, double window_ms)
        {
            const double rate_hz = spikes * 1000.0 / (cells * window_ms);

            return ccm::min(1.0, rate_hz / Decoder::turn_norm_hz);
        }
    }

    Decoder::Decoder(std::uint32_t turn_left_cells, std::uint32_t turn_right_cells) : m_turn_left_cells(turn_left_cells), m_turn_right_cells(turn_right_cells) {}

    void Decoder::update(std::uint32_t giant_fiber_spikes, std::uint32_t turn_left_spikes, std::uint32_t turn_right_spikes, double window_ms)
    {
        const bool firing = giant_fiber_spikes > 0;
        const bool armed  = m_quiet_ms >= rearm_ms;
        m_quiet_ms        = firing ? 0.0 : m_quiet_ms + window_ms;
        m_turn_age_ms     = turn_left_spikes || turn_right_spikes ? 0.0 : m_turn_age_ms + window_ms;

        if (firing && (armed || m_turn_age_ms < turn_support_ms))
        {
            m_thrust = 1.0;
        }
        else
        {
            m_thrust *= ccm::exp(-window_ms / thrust_tau_ms);

            if (m_thrust < thrust_floor)
            {
                m_thrust = 0.0;
            }
        }

        const double left  = normalized_rate(turn_left_spikes, m_turn_left_cells, window_ms);
        const double right = normalized_rate(turn_right_spikes, m_turn_right_cells, window_ms);
        m_turn += (1.0 - ccm::exp(-window_ms / turn_tau_ms)) * (left - right - m_turn);
    }

    void Decoder::update_crew(double left_hz, double right_hz, double mn9_hz, double window_ms, double preference)
    {
        const double alpha = 1.0 - ccm::exp(-window_ms / crew_tau_ms);
        const double walk  = ccm::ext::clamp((right_hz - left_hz) / approach_norm_hz + preference, -1.0, 1.0);
        m_approach += alpha * (walk - m_approach);
        m_act_hz += alpha * (mn9_hz - m_act_hz);
    }

    void Decoder::set_muted(bool muted) { m_muted = muted; }

    void Decoder::settle()
    {
        m_thrust      = 0.0;
        m_turn        = 0.0;
        m_quiet_ms    = rearm_ms;
        m_turn_age_ms = turn_support_ms;
        m_approach    = 0.0;
        m_act_hz      = 0.0;
    }

    float Decoder::thrust() const { return m_muted ? 0.0f : static_cast<float>(m_thrust); }

    float Decoder::turn() const { return m_muted ? 0.0f : static_cast<float>(m_turn); }

    float Decoder::approach() const { return m_muted || ccm::abs(m_approach) < approach_floor ? 0.0f : static_cast<float>(m_approach); }

    float Decoder::act_hz() const { return m_muted ? 0.0f : static_cast<float>(m_act_hz); }
}
