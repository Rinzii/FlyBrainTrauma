#include "brain.hpp"

#include "model.hpp"
#include "population.hpp"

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
        const auto pulses = prepare(slice, observation, crew);
        m_network.run(steps, pulses, m_memory.engaged() ? &m_memory : nullptr);

        return finish(slice, crew.experience, steps);
    }

    std::span<const Pulse> Brain::prepare(BrainSlice &slice, const LoomingObservation &observation, const CrewStimulus &crew)
    {
        slice.drive           = looming_drive(observation.size_deg, observation.expansion_deg_per_s, observation.bearing_deg, observation.contrast);
        const std::size_t lit = static_cast<std::size_t>(slice.drive.side);
        for (std::size_t side = 0; side < 2; ++side)
        {
            m_network.set_stimulus(m_wiring.lc4[side], side == lit ? slice.drive.lc4_hz : 0.0);
            m_network.set_stimulus(m_wiring.lplc2[side], side == lit ? slice.drive.lplc2_hz : 0.0);
        }

        m_network.set_stimulus(m_wiring.lc10d[0], crew.left * tracking_hz);
        m_network.set_stimulus(m_wiring.lc10d[1], crew.right * tracking_hz);

        for (std::size_t group = 0; group < m_wiring.sugar.size(); ++group)
        {
            m_network.set_stimulus(m_wiring.sugar[group], crew.contact ? sugar_hz[group] : 0.0);
        }

        m_network.clear_counts();

        return m_memory.present(crew.experience, m_network.step_index());
    }

    BrainSlice Brain::finish(BrainSlice slice, const Experience &experience, std::uint32_t steps)
    {
        const auto preference = m_memory.update(m_network.counts(), experience, steps);

        const double window_ms = steps * model::dt_ms;
        const auto rate        = [&](const std::vector<std::uint32_t> &neurons)
        { return neurons.empty() ? 0.0 : static_cast<double>(m_network.spikes(neurons)) * 1000.0 / (static_cast<double>(neurons.size()) * window_ms); };

        m_decoder.update_crew(rate(m_wiring.dna02[0]), rate(m_wiring.dna02[1]), rate(m_wiring.mn9), window_ms, preference);
        slice.approach = m_decoder.approach();
        slice.act_hz   = m_decoder.act_hz();

        slice.giant_fiber_spikes = static_cast<std::uint32_t>(m_network.spikes(m_wiring.giant_fiber));
        slice.turn_left_spikes   = static_cast<std::uint32_t>(m_network.spikes(m_wiring.turn[0]));
        slice.turn_right_spikes  = static_cast<std::uint32_t>(m_network.spikes(m_wiring.turn[1]));
        m_decoder.update(slice.giant_fiber_spikes, slice.turn_left_spikes, slice.turn_right_spikes, window_ms);
        slice.thrust = m_decoder.thrust();
        slice.turn   = m_decoder.turn();

        return slice;
    }
}
