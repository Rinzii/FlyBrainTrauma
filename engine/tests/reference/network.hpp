#pragma once

#include "graph.hpp"

#include <cstdint>
#include <span>
#include <vector>

namespace fbt
{
    class ScalarNetwork
    {
    public:
        ScalarNetwork(const Graph &graph, std::uint64_t seed);

        void set_stimulus(std::span<const std::uint32_t> neurons, double rate_hz);
        void clear_stimuli();

        void step();
        void run(std::uint32_t steps);

        std::uint64_t step_index() const { return m_step_index; }
        std::uint64_t total_spikes() const { return m_total_spikes; }
        std::uint32_t active_count() const { return static_cast<std::uint32_t>(m_active_list.size()); }
        std::span<const std::uint32_t> last_step_spikes() const { return m_step_spikes; }
        float membrane(std::uint32_t neuron) const { return m_v[neuron]; }
        float current(std::uint32_t neuron) const { return m_g[neuron]; }

        std::uint32_t spikes(std::uint32_t neuron) const { return m_spike_counts[neuron]; }
        std::uint64_t spikes(std::span<const std::uint32_t> population) const;
        void clear_counts();

    private:
        void activate(std::uint32_t neuron);
        void emit_spike(std::uint32_t neuron);

        const Graph &m_graph;
        std::uint64_t m_seed;
        std::uint32_t m_n;
        std::vector<float> m_v;
        std::vector<float> m_g;
        std::vector<std::uint64_t> m_refractory_until;
        std::vector<std::int32_t> m_pending;
        std::vector<float> m_delay;
        std::vector<float> m_pre_scale;
        std::vector<std::uint8_t> m_active;
        std::vector<std::uint32_t> m_active_list;
        std::vector<float> m_stimulus_probability;
        std::vector<std::uint8_t> m_in_stimulus;
        std::vector<std::uint32_t> m_stimulus_list;
        std::vector<std::uint32_t> m_threshold_spikes;
        std::vector<std::uint32_t> m_step_spikes;
        std::vector<std::uint32_t> m_spike_counts;
        std::vector<std::uint32_t> m_counted;
        std::uint64_t m_step_index   = 0;
        std::uint64_t m_total_spikes = 0;
    };
}
