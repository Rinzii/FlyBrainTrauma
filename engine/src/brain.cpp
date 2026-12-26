#include "brain.hpp"

#include "fbt.h"
#include "model.hpp"
#include "population.hpp"

#include <ccmath/ext/clamp.hpp>
#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/expo/exp.hpp>

#include <format>
#include <span>
#include <string_view>

namespace fbt
{
    namespace
    {
        constexpr std::string_view motor_map_specs[] = {"LC4/L",
            "LC4/R",
            "LPLC2/L",
            "LPLC2/R",
            "DNp01",
            "DNp04/L",
            "DNp04/R",
            "LC10d/L",
            "LC10d/R",
            "DNa02/L",
            "DNa02/R",
            "LB3b,LB3c",
            "PhG1a,PhG1b,PhG1c",
            "LgLG3",
            "MN9"};

        constexpr double tracking_hz              = 50.0;
        constexpr double sugar_hz[]               = {120.0, 100.0, 80.0};
        constexpr double calm_hz                  = 24'000.0;
        constexpr double loudest_hum_hz           = 24'000.0;
        constexpr double stuck_hz                 = 4'000.0;
        constexpr double looming_gain             = 8.0;
        constexpr double crew_gain                = 3.5;
        constexpr double worst_strain             = 3.0;
        constexpr double response_tau_ms          = 200.0;
        constexpr double hum_tau_ms               = 10'000.0;

        std::expected<std::vector<std::uint32_t>, std::string> wire(const Graph &graph, std::string_view spec)
        {
            auto ids = resolve_population(graph, spec);
            if (ids && ids->empty())
            {
                return std::unexpected(std::string(spec) + " resolves to no neurons");
            }

            return ids;
        }
    }

    std::expected<BrainWiring, std::string> looming_wiring(const Graph &graph)
    {
        BrainWiring wiring;
        std::vector<std::uint32_t> *const fields[] = {&wiring.lc4[0],
            &wiring.lc4[1],
            &wiring.lplc2[0],
            &wiring.lplc2[1],
            &wiring.giant_fiber,
            &wiring.turn[0],
            &wiring.turn[1],
            &wiring.lc10d[0],
            &wiring.lc10d[1],
            &wiring.dna02[0],
            &wiring.dna02[1],
            &wiring.sugar[0],
            &wiring.sugar[1],
            &wiring.sugar[2],
            &wiring.mn9};

        static_assert(std::size(fields) == std::size(motor_map_specs));

        for (std::size_t i = 0; i < std::size(fields); ++i)
        {
            auto resolved = wire(graph, motor_map_specs[i]);
            if (!resolved)
            {
                return std::unexpected(resolved.error());
            }

            *fields[i] = std::move(*resolved);
        }

        wiring.mushroom = mushroom_body(graph);

        return wiring;
    }

    std::uint64_t motor_map_hash()
    {
        std::string text;
        for (std::string_view spec: motor_map_specs)
        {
            text += spec;
            text += ';';
        }

        text += std::format("{};{};{};{};{};{};",
            Decoder::thrust_tau_ms,
            Decoder::thrust_floor,
            Decoder::turn_tau_ms,
            Decoder::turn_norm_hz,
            Decoder::rearm_ms,
            Decoder::turn_support_ms);
        text += std::format("{};[{}, {}, {}];{};{};{}",
            tracking_hz,
            sugar_hz[0],
            sugar_hz[1],
            sugar_hz[2],
            Decoder::approach_norm_hz,
            Decoder::approach_floor,
            Decoder::crew_tau_ms);

        return fnv1a(std::as_bytes(std::span(text)));
    }

    Brain::Brain(const Graph &graph, std::uint64_t seed, BrainWiring wiring) :
        m_wiring(std::move(wiring)), m_network(graph, seed),
        m_decoder(static_cast<std::uint32_t>(m_wiring.turn[0].size()), static_cast<std::uint32_t>(m_wiring.turn[1].size())), m_memory(m_wiring.mushroom)
    {
    }

    BrainSlice Brain::advance(const LoomingObservation &observation, std::uint32_t steps, CrewStimulus crew)
    {
        BrainSlice slice;
        const auto pulses = prepare(slice, observation, crew, steps);
        m_network.run(steps, pulses, m_memory.engaged() ? &m_memory : nullptr);

        return finish(slice, crew.experience, steps);
    }

    std::span<const Pulse> Brain::prepare(BrainSlice &slice, const LoomingObservation &observation, const CrewStimulus &crew, std::uint32_t steps)
    {
        slice           = {};
        m_spikes_before = m_network.total_spikes();
        m_network.clear_counts();
        if (m_rest_remaining != 0)
        {
            m_network.clear_stimuli();
            expect(0.0, steps);
            return m_memory.present({.learn = false}, m_network.step_index());
        }

        const double gain    = 1.0 - 0.9 * m_ramp_remaining / ramp;
        slice.drive          = looming_drive(observation.size_deg, observation.expansion_deg_per_s, observation.bearing_deg, observation.contrast);
        const double looming = ccm::max(slice.drive.lc4_hz, slice.drive.lplc2_hz);
        slice.drive.lc4_hz *= gain;
        slice.drive.lplc2_hz *= gain;
        const std::size_t lit = static_cast<std::size_t>(slice.drive.side);
        for (std::size_t side = 0; side < 2; ++side)
        {
            m_network.set_stimulus(m_wiring.lc4[side], side == lit ? slice.drive.lc4_hz : 0.0);
            m_network.set_stimulus(m_wiring.lplc2[side], side == lit ? slice.drive.lplc2_hz : 0.0);
        }

        const double seen_hz   = slice.drive.lc4_hz * static_cast<double>(m_wiring.lc4[lit].size()) + slice.drive.lplc2_hz * static_cast<double>(m_wiring.lplc2[lit].size());
        const double offered   = crew.left + crew.right;
        const double fresh     = gain * (1.0 - 0.4 * m_exposure / sustained);
        const double attention = fresh / (ccm::max(1.0, offered) + looming / 200.0);
        const double appetite  = fresh / (1.0 + looming / 200.0);
        m_exposure             = offered > 0.0 || crew.contact ? ccm::min(sustained, m_exposure + steps) : m_exposure - ccm::min(m_exposure, steps * 2);
        m_network.set_stimulus(m_wiring.lc10d[0], crew.left * tracking_hz * attention);
        m_network.set_stimulus(m_wiring.lc10d[1], crew.right * tracking_hz * attention);

        for (std::size_t group = 0; group < m_wiring.sugar.size(); ++group)
        {
            m_network.set_stimulus(m_wiring.sugar[group], crew.contact ? sugar_hz[group] * appetite : 0.0);
        }

        const auto pulses      = m_memory.present(crew.experience, m_network.step_index());
        const double recall_hz = static_cast<double>(pulses.size()) * 1000.0 / (steps * model::dt_ms);
        expect(looming_gain * seen_hz + crew_gain * (m_network.input_hz() - seen_hz + recall_hz), steps);

        return pulses;
    }

    void Brain::expect(double response_hz, std::uint32_t steps)
    {
        m_response_hz += (1.0 - ccm::exp(-(steps * model::dt_ms) / response_tau_ms)) * (response_hz - m_response_hz);
    }

    void Brain::discharge(BrainSlice &slice)
    {
        m_network.discharge();
        m_decoder.settle();
        m_hum_hz         = 0.0;
        m_high_steps     = 0;
        m_exposure       = 0;
        m_rest_remaining = 0;
        m_ramp_remaining = ramp;
        m_roused         = false;
        slice.flags |= FBT_COMMAND_FLAG_DISCHARGED;
        slice.cleared = true;
    }

    void Brain::regulate(BrainSlice &slice, std::uint32_t steps)
    {
        if (m_roused)
        {
            discharge(slice);
            return;
        }

        const double window_ms = steps * model::dt_ms;
        const double spikes_hz = slice.spikes * 1000.0 / window_ms;
        const double quiet_hz  = calm_hz + m_hum_hz;
        if (m_rest_remaining != 0)
        {
            slice.flags |= FBT_COMMAND_FLAG_RESTING;
            m_rest_remaining -= ccm::min(m_rest_remaining, steps);
            m_high_steps = spikes_hz >= quiet_hz ? m_high_steps + steps : 0;
            if (m_rest_remaining == 0)
            {
                if (m_high_steps >= model::steps_per_second / 10)
                {
                    discharge(slice);
                }

                m_ramp_remaining = ramp;
                m_high_steps     = 0;
                m_exposure       = 0;
            }

            return;
        }

        if (m_ramp_remaining != 0)
        {
            slice.flags |= FBT_COMMAND_FLAG_RECOVERING;
            m_ramp_remaining -= ccm::min(m_ramp_remaining, steps);
        }

        const double strain = ccm::min(spikes_hz / (quiet_hz + m_response_hz) - 1.0, worst_strain);
        m_high_steps        = static_cast<std::uint32_t>(ccm::max(0.0, m_high_steps + strain * steps));
        if (strain <= 0.0)
        {
            const double unexplained = ccm::ext::clamp(spikes_hz - m_response_hz, 0.0, loudest_hum_hz);
            m_hum_hz += (1.0 - ccm::exp(-window_ms / hum_tau_ms)) * (unexplained - m_hum_hz);
            if (m_hum_hz >= stuck_hz)
            {
                m_network.discharge();
                m_hum_hz      = 0.0;
                slice.cleared = true;
            }
        }

        if (m_high_steps >= strained / 4)
        {
            slice.flags |= FBT_COMMAND_FLAG_OVERLOAD;
        }

        if (m_high_steps >= strained)
        {
            m_high_steps     = 0;
            m_rest_remaining = rest;
            m_ramp_remaining = 0;
            m_decoder.settle();
        }
    }

    BrainSlice Brain::finish(BrainSlice slice, const Experience &experience, std::uint32_t steps)
    {
        const bool resting       = m_rest_remaining != 0;
        const auto preference    = m_memory.update(m_network.counts(), resting ? Experience{.learn = false} : experience, steps);
        slice.spikes             = static_cast<std::uint32_t>(m_network.total_spikes() - m_spikes_before);
        slice.giant_fiber_spikes = static_cast<std::uint32_t>(m_network.spikes(m_wiring.giant_fiber));
        slice.turn_left_spikes   = static_cast<std::uint32_t>(m_network.spikes(m_wiring.turn[0]));
        slice.turn_right_spikes  = static_cast<std::uint32_t>(m_network.spikes(m_wiring.turn[1]));
        regulate(slice, steps);
        if (resting || m_rest_remaining != 0 || slice.flags & FBT_COMMAND_FLAG_DISCHARGED)
        {
            return slice;
        }

        const double window_ms = steps * model::dt_ms;
        const auto rate        = [&](const std::vector<std::uint32_t> &neurons)
        { return neurons.empty() ? 0.0 : static_cast<double>(m_network.spikes(neurons)) * 1000.0 / (static_cast<double>(neurons.size()) * window_ms); };

        m_decoder.update_crew(rate(m_wiring.dna02[0]), rate(m_wiring.dna02[1]), rate(m_wiring.mn9), window_ms, preference);
        slice.approach = m_decoder.approach();
        slice.act_hz   = m_decoder.act_hz();

        m_decoder.update(slice.giant_fiber_spikes, slice.turn_left_spikes, slice.turn_right_spikes, window_ms);
        slice.thrust = m_decoder.thrust();
        slice.turn   = m_decoder.turn();

        return slice;
    }
}
