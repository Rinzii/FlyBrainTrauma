#pragma once

#include "graph.hpp"
#include "model.hpp"
#include "plasticity.hpp"

#include <array>
#include <cstdint>
#include <span>
#include <vector>

namespace fbt
{
    namespace gpu
    {
        class Batch;
    }

    class Network
    {
    public:
        Network(const Graph &graph, std::uint64_t seed);

        void set_stimulus(std::span<const std::uint32_t> neurons, double rate_hz);
        void clear_stimuli();
        void discharge();

        void step(std::span<const Pulse> pulses = {}, std::uint32_t offset = 0);
        void run(std::uint32_t steps, std::span<const Pulse> pulses = {}, const Memory *memory = nullptr);
        std::span<const std::uint32_t> counts() const { return m_spike_counts; }

        std::uint64_t step_index() const { return m_step_index; }
        std::uint64_t total_spikes() const { return m_total_spikes; }
        std::uint32_t active_count() const { return static_cast<std::uint32_t>(m_active.size()); }
        std::span<const std::uint32_t> last_step_spikes() const { return m_step_spikes; }
        float membrane(std::uint32_t neuron) const;
        float current(std::uint32_t neuron) const;

        std::uint32_t spikes(std::uint32_t neuron) const { return m_spike_counts[neuron]; }
        std::uint64_t spikes(std::span<const std::uint32_t> population) const;
        void clear_counts();

    private:
        friend class Checkpoint;
        friend class gpu::Batch;
        static constexpr std::uint32_t width           = 4;
        static constexpr std::uint32_t inactive        = UINT32_MAX;

        using Voltages = float __attribute__((ext_vector_type(width)));
        using Counters = std::uint32_t __attribute__((ext_vector_type(width)));

        struct Block
        {
            Voltages v;
            Voltages g;
            Counters refractory;
            std::array<Voltages, model::delay_slots> delay;
        };

        std::uint32_t activate(std::uint32_t neuron);
        void retire(std::uint32_t slot);
        void emit_spike(std::uint32_t neuron, std::size_t out);
        void stimulate(std::uint32_t neuron, std::size_t out);
        template<bool Plastic>
        void propagate(std::uint32_t neuron, std::size_t out, float scale, std::uint32_t cell);
        void integrate(std::size_t in);

        const Graph &m_graph;
        const Memory *m_memory = nullptr;
        std::uint64_t m_seed;
        std::vector<Block> m_blocks;
        std::vector<std::uint32_t> m_slot;
        std::vector<float> m_idle_g;
        std::vector<std::uint32_t> m_active;
        std::vector<std::uint64_t> m_order;
        std::vector<std::uint32_t> m_retiring;
        std::vector<float> m_stimulus_probability;
        std::vector<std::uint8_t> m_in_stimulus;
        std::vector<std::uint32_t> m_stimulus_list;
        std::vector<std::uint32_t> m_threshold_spikes;
        std::vector<std::uint32_t> m_step_spikes;
        std::vector<std::uint32_t> m_spike_counts;
        std::vector<std::uint32_t> m_counted;
        std::uint64_t m_next_order   = 0;
        std::uint64_t m_step_index   = 0;
        std::uint64_t m_total_spikes = 0;
    };
}
