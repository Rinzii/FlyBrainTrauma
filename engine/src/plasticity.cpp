#include "plasticity.hpp"

#include "model.hpp"
#include "rng.hpp"

#include <algorithm>
#include <ccmath/ext/clamp.hpp>
#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/expo/exp.hpp>

namespace fbt
{
    std::shared_ptr<const MushroomBody> mushroom_body(const Graph &graph)
    {
        auto circuit = std::make_shared<MushroomBody>();
        circuit->index.resize(graph.neuron_count, UINT32_MAX);
        for (auto &pair: circuit->output)
        {
            pair.fill(UINT32_MAX);
        }

        for (std::uint32_t i = 0; i < graph.neuron_count; ++i)
        {
            const auto type = graph.type_name(i);
            if (type == "PAM01" || type == "PPL101")
            {
                if (graph.nt_name(i) == "dopamine")
                {
                    circuit->dopamine[type == "PAM01" ? 0 : 1].push_back(i);
                }

                continue;
            }

            const auto side = graph.side_name(i);
            if (side != "L" && side != "R")
            {
                continue;
            }

            const std::size_t hemisphere = side == "L" ? 0 : 1;
            if (type == "MBON01" || type == "MBON11")
            {
                auto &output = circuit->output[hemisphere][type == "MBON01" ? 0 : 1];
                if (output != UINT32_MAX)
                {
                    return {};
                }

                output = i;
            }
        }

        for (std::size_t i = 0; i < 2; ++i)
        {
            if (circuit->dopamine[i].empty() || std::ranges::find(circuit->output[i], UINT32_MAX) != circuit->output[i].end())
            {
                return {};
            }
        }

        for (std::uint32_t i = 0; i < graph.neuron_count; ++i)
        {
            if (graph.type_name(i) != "KCg-m" || graph.sign[i] != 1 || graph.class_name(i) != "Kenyon_Cell")
            {
                continue;
            }

            const auto side = graph.side_name(i);
            if (side != "L" && side != "R")
            {
                continue;
            }

            const std::size_t hemisphere = side == "L" ? 0 : 1;
            Kenyon cell{i, {UINT32_MAX, UINT32_MAX}};
            for (auto k = graph.row_ptr[i]; k < graph.row_ptr[i + 1]; ++k)
            {
                for (std::size_t j = 0; j < 2; ++j)
                {
                    if (graph.post_idx[k] == circuit->output[hemisphere][j])
                    {
                        cell.edge[j] = k;
                    }
                }
            }

            circuit->index[i] = static_cast<std::uint32_t>(circuit->cells.size());
            circuit->cells.push_back(cell);
            if (cell.edge[0] != UINT32_MAX && cell.edge[1] != UINT32_MAX)
            {
                circuit->projection[hemisphere].push_back(i);
            }
        }

        for (auto &pool: circuit->projection)
        {
            if (pool.size() < MushroomBody::categories * MushroomBody::common + MushroomBody::pattern)
            {
                return {};
            }

            std::ranges::sort(pool, {}, [&](auto i) { return rng::mix64(static_cast<std::uint64_t>(graph.body_id[i])); });
        }

        return circuit;
    }

    Memory::Memory(std::shared_ptr<const MushroomBody> circuit) : m_circuit(std::move(circuit))
    {
        if (m_circuit)
        {
            m_traces.resize(m_circuit->cells.size());
            m_presented.resize(m_traces.size());
            m_gains.resize(m_traces.size(), {1.0f, 1.0f});
            m_pulses.reserve(2 * MushroomBody::pattern + m_circuit->dopamine[0].size() + m_circuit->dopamine[1].size());
        }
    }

    std::array<std::uint32_t, MushroomBody::pattern> Memory::assembly(std::size_t side, std::uint32_t cue) const
    {
        constexpr auto base = MushroomBody::categories * MushroomBody::common;
        constexpr auto size = MushroomBody::pattern - MushroomBody::common;
        const auto &pool    = m_circuit->projection[side];
        const auto category = (cue - 1) % MushroomBody::categories;
        const auto feature  = rng::mix64(cue) % ((pool.size() - base) / size);
        std::array<std::uint32_t, MushroomBody::pattern> cells{};
        for (std::size_t k = 0; k < MushroomBody::common; ++k)
        {
            cells[k] = pool[category * MushroomBody::common + k];
        }

        for (std::size_t k = 0; k < size; ++k)
        {
            cells[MushroomBody::common + k] = pool[base + feature * size + k];
        }

        return cells;
    }

    float Memory::learned(std::size_t side) const
    {
        if (m_cue[side] == 0)
        {
            return 0.0f;
        }

        float total = 0.0f;
        for (auto neuron: assembly(side, m_cue[side]))
        {
            const auto &synapse = m_traces[m_circuit->index[neuron]].synapse;
            total += ccm::max(synapse[0].labile + synapse[0].stable, synapse[1].labile + synapse[1].stable);
        }

        return ccm::min(1.0f, 2.0f * total / static_cast<float>(MushroomBody::pattern));
    }

    std::span<const Pulse> Memory::present(const Experience &input, std::uint64_t step)
    {
        if (!m_circuit)
        {
            return {};
        }

        constexpr std::uint64_t interval = 200;
        const bool reinforced            = input.reward > 0 || input.punishment > 0;
        m_pulses.clear();
        for (std::size_t side = 0; side < 2; ++side)
        {
            const auto cue     = input.cue[side];
            const bool changed = cue != m_cue[side];
            if (cue == 0 || changed)
            {
                m_reading.valence[side] = 0.0f;
            }

            if (cue == 0)
            {
                m_cue[side] = 0;
                continue;
            }

            // A due step more than one interval ahead came from another network clock.
            const bool waiting = step < m_next[side] && m_next[side] - step <= interval;
            if (waiting && !(changed && reinforced))
            {
                continue;
            }

            m_cue[side]             = cue;
            m_next[side]            = step + interval;
            m_reading.valence[side] = 0.0f;
            for (auto neuron: assembly(side, cue))
            {
                m_pulses.push_back({neuron, 1});
            }
        }

        std::ranges::fill(m_presented, 0);
        for (const auto &pulse: m_pulses)
        {
            m_presented[m_circuit->index[pulse.neuron]] = 1;
        }

        const std::array bursts{input.reward, input.punishment};
        for (std::size_t i = 0; i < 2; ++i)
        {
            if (bursts[i] > 0)
            {
                for (auto neuron: m_circuit->dopamine[i])
                {
                    m_pulses.push_back({neuron, ccm::min(4u, bursts[i] + 1u)});
                }
            }
        }

        m_engaged |= !m_pulses.empty();
        return m_pulses;
    }

    float Memory::update(std::span<const std::uint32_t> spikes, const Experience &input, std::uint32_t steps)
    {
        if (!m_engaged)
        {
            return 0.0f;
        }

        auto &read         = m_reading;
        read.output_spikes = {};
        read.kenyon_spikes = 0;
        read.consolidated  = 0;
        read.forgotten     = 0;
        for (std::size_t i = 0; i < 2; ++i)
        {
            const auto &population = m_circuit->dopamine[i];
            std::uint32_t count    = 0;
            for (auto neuron: population)
            {
                count += spikes[neuron];
            }

            read.dopamine[i]    = ccm::ext::clamp((static_cast<float>(count) / static_cast<float>(population.size()) - 1.0f) / 3.0f, 0.0f, 1.0f);
            const auto &output  = m_circuit->output[i];
            const auto avoid    = spikes[output[0]];
            const auto approach = spikes[output[1]];
            read.output_spikes[0] += avoid;
            read.output_spikes[1] += approach;
            if (input.cue[i] && input.cue[i] == m_cue[i] && (avoid || approach))
            {
                read.valence[i] = static_cast<float>(approach != 0) - static_cast<float>(avoid != 0);
            }
        }

        const auto decay = [steps](double seconds) { return static_cast<float>(ccm::exp(-static_cast<double>(steps) / (model::steps_per_second * seconds))); };

        const float eligibility_decay = decay(0.35);
        const float recovery          = decay(1.5);
        const float short_decay       = decay(20.0);
        const float long_decay        = decay(3600.0);
        const float maturation        = decay(0.5);
        const float fade              = decay(30.0);
        const std::array teaching_signal{input.reward ? read.dopamine[0] : 0.0f, input.punishment ? read.dopamine[1] : 0.0f};
        const bool reinforced         = teaching_signal[0] > 0.0f || teaching_signal[1] > 0.0f;
        bool paired                   = false;
        read.modified                 = 0;
        read.labile                   = 0.0f;
        read.stable                   = 0.0f;
        read.fatigue                  = 0.0f;
        for (std::size_t i = 0; i < m_traces.size(); ++i)
        {
            auto &trace      = m_traces[i];
            const auto &cell = m_circuit->cells[i];
            const bool count = m_presented[i] && spikes[cell.neuron] > 0;
            read.kenyon_spikes += spikes[cell.neuron];
            if (!count && trace.eligibility == 0.0f && trace.fatigue == 0.0f && m_gains[i][0] == 1.0f && m_gains[i][1] == 1.0f)
            {
                continue;
            }

            if (input.learn)
            {
                trace.eligibility = count ? 1.0f : trace.eligibility * eligibility_decay;
                if (trace.eligibility < 0.001f)
                {
                    trace.eligibility = 0.0f;
                }

                trace.fatigue *= recovery;
                if (count)
                {
                    trace.fatigue += (0.85f - trace.fatigue) * 0.12f;
                }
                else if (trace.fatigue < 0.0001f)
                {
                    trace.fatigue = 0.0f;
                }
            }

            read.fatigue += trace.fatigue;
            for (std::size_t j = 0; j < 2; ++j)
            {
                if (cell.edge[j] == UINT32_MAX)
                {
                    continue;
                }

                auto &synapse = trace.synapse[j];
                if (input.learn)
                {
                    const float previous = synapse.labile + synapse.stable;
                    synapse.labile *= short_decay;
                    synapse.stable *= long_decay;
                    synapse.primed = ccm::min(1.0f, synapse.primed * fade + synapse.tag * (1.0f - maturation));
                    synapse.tag *= maturation;
                    if (count && !reinforced)
                    {
                        synapse.labile *= 0.94f;
                        synapse.stable *= 0.99f;
                    }

                    const float opponent = trace.eligibility * teaching_signal[1 - j];
                    synapse.labile *= 1.0f - 0.6f * opponent;
                    synapse.stable *= 1.0f - 0.28f * opponent;
                    read.forgotten += previous - (synapse.labile + synapse.stable);
                    const float teaching = trace.eligibility * teaching_signal[j];
                    if (teaching > 0.0f)
                    {
                        const float transfer = 0.38f * teaching * synapse.primed * (0.94f - synapse.stable);
                        synapse.stable += transfer;
                        synapse.labile = ccm::max(0.0f, synapse.labile - transfer);
                        synapse.labile += 0.55f * teaching * (0.94f - synapse.stable - synapse.labile);
                        synapse.tag = ccm::max(synapse.tag, teaching);
                        synapse.primed *= 1.0f - teaching;
                        read.consolidated += transfer;
                        paired = true;
                    }

                    m_gains[i][j] = (1.0f - synapse.stable - synapse.labile) * (1.0f - trace.fatigue);
                }

                read.modified += m_gains[i][j] != 1.0f;
                read.labile += synapse.labile;
                read.stable += synapse.stable;
            }
        }

        read.pairings += paired;
        if (input.cue[0] == 0 || input.cue[1] == 0 || input.cue[0] == input.cue[1])
        {
            return 0.0f;
        }

        return (read.valence[1] * learned(1) - read.valence[0] * learned(0)) * 0.5f;
    }
}
