#include "network.hpp"

#include "rng.hpp"

#include <algorithm>
#include <bit>

namespace fbt
{
    Network::Network(const Graph &graph, std::uint64_t seed) :
        m_graph(graph), m_seed(seed), m_slot(graph.neuron_count, inactive), m_idle_g(graph.neuron_count), m_order(graph.neuron_count),
        m_stimulus_probability(graph.neuron_count), m_in_stimulus(graph.neuron_count), m_spike_counts(graph.neuron_count)
    {
        m_blocks.reserve((static_cast<std::size_t>(graph.neuron_count) + width - 1) / width);
        m_active.reserve(graph.neuron_count);
        m_retiring.reserve(graph.neuron_count);
        m_stimulus_list.reserve(graph.neuron_count);
        m_threshold_spikes.reserve(graph.neuron_count);
        m_step_spikes.reserve(graph.neuron_count);
        m_counted.reserve(graph.neuron_count);
    }

    float Network::membrane(std::uint32_t neuron) const
    {
        const auto slot = m_slot[neuron];

        return slot == inactive ? model::v_rest : m_blocks[slot / width].v[slot % width];
    }

    float Network::current(std::uint32_t neuron) const
    {
        const auto slot = m_slot[neuron];

        return slot == inactive ? m_idle_g[neuron] : m_blocks[slot / width].g[slot % width];
    }

    void Network::set_stimulus(std::span<const std::uint32_t> neurons, double rate_hz)
    {
        const float probability = model::spike_probability(rate_hz);
        for (std::uint32_t i: neurons)
        {
            m_stimulus_probability[i] = probability;
            if (probability > 0.0f && !m_in_stimulus[i])
            {
                m_in_stimulus[i] = 1;
                m_stimulus_list.push_back(i);
            }
        }
    }

    void Network::clear_stimuli()
    {
        for (std::uint32_t i: m_stimulus_list)
        {
            m_stimulus_probability[i] = 0.0f;
            m_in_stimulus[i]          = 0;
        }

        m_stimulus_list.clear();
    }

    void Network::discharge()
    {
        clear_stimuli();
        clear_counts();
        m_active.clear();
        m_blocks.clear();
        m_step_spikes.clear();
        m_threshold_spikes.clear();
        m_retiring.clear();
        std::ranges::fill(m_slot, inactive);
        std::ranges::fill(m_idle_g, 0.0f);
    }

    std::uint32_t Network::activate(std::uint32_t neuron)
    {
        const auto slot = active_count();
        m_slot[neuron]  = slot;
        m_active.push_back(neuron);
        m_order[neuron] = m_next_order++;

        if (slot / width == m_blocks.size())
        {
            m_blocks.emplace_back();
        }

        auto &block              = m_blocks[slot / width];
        block.v[slot % width]    = model::v_rest;
        block.g[slot % width]    = m_idle_g[neuron];
        block.refractory[slot % width] = 0;

        return slot;
    }

    void Network::retire(std::uint32_t slot)
    {
        const auto neuron = m_active[slot];
        const auto lane   = slot % width;
        auto &block       = m_blocks[slot / width];
        m_idle_g[neuron]  = block.g[lane];
        m_slot[neuron]    = inactive;

        const auto last = active_count() - 1;
        if (last != slot)
        {
            m_active[slot]         = m_active[last];
            m_slot[m_active[slot]] = slot;
            const auto &back       = m_blocks[last / width];
            block.v[lane]          = back.v[last % width];
            block.g[lane]          = back.g[last % width];
            block.refractory[lane] = back.refractory[last % width];

            for (std::size_t i = 0; i < block.delay.size(); ++i)
            {
                block.delay[i][lane]                          = back.delay[i][last % width];
                m_blocks[last / width].delay[i][last % width] = 0.0f;
            }
        }

        m_active.pop_back();
    }

    void Network::emit_spike(std::uint32_t neuron, std::size_t out)
    {
        ++m_total_spikes;
        if (m_spike_counts[neuron]++ == 0)
        {
            m_counted.push_back(neuron);
        }

        m_step_spikes.push_back(neuron);
        const float scale = static_cast<float>(m_graph.sign[neuron]) * model::weight_per_synapse;
        if (scale == 0.0f)
        {
            return;
        }

        const auto cell = m_memory ? m_memory->circuit()->index[neuron] : inactive;
        if (cell != inactive)
        {
            propagate<true>(neuron, out, scale, cell);
        }
        else
        {
            propagate<false>(neuron, out, scale, cell);
        }
    }

    template<bool Plastic>
    void Network::propagate(std::uint32_t neuron, std::size_t out, float scale, std::uint32_t cell)
    {
        const auto end      = m_graph.row_ptr[neuron + 1];
        const auto *targets = m_graph.post_idx.data();
        const auto *weights = m_graph.weight.data();
        for (std::uint32_t k = m_graph.row_ptr[neuron]; k < end; ++k)
        {
            const auto target = targets[k];
            auto slot         = m_slot[target];
            if (slot == inactive)
            {
                slot = activate(target);
            }

            float jump = scale * static_cast<float>(weights[k]);
            if constexpr (Plastic)
            {
                const auto &edges = m_memory->circuit()->cells[cell].edge;
                if (k == edges[0] || k == edges[1])
                {
                    jump *= m_memory->gains()[cell][k == edges[0] ? 0 : 1];
                }
            }

            m_blocks[slot / width].delay[out][slot % width] += jump;
        }
    }

    void Network::integrate(std::size_t in)
    {
        m_threshold_spikes.clear();
        m_retiring.clear();
        const auto count = active_count();
        for (std::uint32_t base = 0; base < count; base += width)
        {
            auto &block           = m_blocks[base / width];
            const Voltages input  = block.delay[in];
            block.delay[in]       = Voltages{};
            const auto refractory = block.refractory != 0u;
            block.refractory -= __builtin_convertvector(refractory, Counters) & 1u;

            const Voltages g = block.g + input;
            const Voltages v = model::v_rest + (block.v - model::v_rest) * model::membrane_decay + g * model::synaptic_coupling;
            block.g          = refractory ? g : g * model::synaptic_decay;
            block.v          = refractory ? model::v_reset : v;

            const auto quiet =
                (__builtin_elementwise_abs(block.v - model::v_rest) <= model::idle_epsilon) & (__builtin_elementwise_abs(block.g) <= model::idle_epsilon);

            Counters pending{};
            for (const auto &delay: block.delay)
            {
                pending |= std::bit_cast<Counters>(delay);
            }

            const auto settled = quiet & ~refractory & ((pending & 0x7fffffffu) == 0u);
            const auto spiked  = block.v >= model::v_threshold;
            if (__builtin_reduce_or(settled | spiked))
            {
                for (std::uint32_t lane = 0; lane < width && base + lane < count; ++lane)
                {
                    if (spiked[lane])
                    {
                        block.refractory[lane] = model::refractory_steps - 1;
                        block.v[lane] = model::v_reset;
                        block.g[lane] = 0.0f;
                        m_threshold_spikes.push_back(m_active[base + lane]);
                    }
                    else if (settled[lane])
                    {
                        m_retiring.push_back(base + lane);
                    }
                }
            }
        }

        for (auto it = m_retiring.rbegin(); it != m_retiring.rend(); ++it)
        {
            retire(*it);
        }
    }

    void Network::stimulate(std::uint32_t neuron, std::size_t out)
    {
        emit_spike(neuron, out);
        const auto slot                = m_slot[neuron] == inactive ? activate(neuron) : m_slot[neuron];
        auto &block                    = m_blocks[slot / width];
        block.v[slot % width]          = model::v_reset;
        block.refractory[slot % width] = model::refractory_steps;
    }

    void Network::step(std::span<const Pulse> pulses, std::uint32_t offset)
    {
        const auto step = m_step_index++;
        const auto out  = (step + model::delay_steps) % model::delay_slots;
        m_step_spikes.clear();
        if (!m_stimulus_list.empty())
        {
            const auto key   = rng::step_key(m_seed, step);
            std::size_t kept = 0;
            for (const auto i: m_stimulus_list)
            {
                const float probability = m_stimulus_probability[i];
                if (probability <= 0.0f)
                {
                    m_in_stimulus[i] = 0;
                    continue;
                }

                m_stimulus_list[kept++] = i;
                if (rng::uniform(key, i) < probability)
                {
                    stimulate(i, out);
                }
            }

            m_stimulus_list.resize(kept);
        }

        if (!pulses.empty() && offset % 8 == 0)
        {
            for (const auto &pulse: pulses)
            {
                if (offset / 8 < pulse.repeats)
                {
                    stimulate(pulse.neuron, out);
                }
            }
        }

        integrate(step % model::delay_slots);
        std::sort(m_threshold_spikes.begin(), m_threshold_spikes.end(), [&](auto a, auto b) { return m_order[a] < m_order[b]; });

        for (const auto i: m_threshold_spikes)
        {
            emit_spike(i, out);
        }
    }

    void Network::run(std::uint32_t steps, std::span<const Pulse> pulses, const Memory *memory)
    {
        m_memory = memory;
        for (std::uint32_t s = 0; s < steps; ++s)
        {
            if (m_active.empty() && m_stimulus_list.empty() && pulses.empty())
            {
                m_step_spikes.clear();
                m_step_index += steps - s;
                break;
            }

            step(pulses, s);
        }

        m_memory = nullptr;
    }

    std::uint64_t Network::spikes(std::span<const std::uint32_t> population) const
    {
        std::uint64_t sum = 0;
        for (std::uint32_t i: population)
        {
            sum += m_spike_counts[i];
        }

        return sum;
    }

    void Network::clear_counts()
    {
        for (std::uint32_t i: m_counted)
        {
            m_spike_counts[i] = 0;
        }

        m_counted.clear();
    }
}
