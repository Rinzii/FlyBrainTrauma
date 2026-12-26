#pragma once

#include "graph.hpp"
#include "model.hpp"
#include "neuron.hpp"
#include "plasticity.hpp"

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
        double input_hz() const;
        void discharge();

        void run(std::uint32_t steps, std::span<const Pulse> pulses = {}, const Memory *memory = nullptr);
        std::span<const std::uint32_t> counts() const { return m_spike_counts; }

        std::uint64_t step_index() const { return m_step_index; }
        std::uint64_t total_spikes() const { return m_total_spikes; }
        std::uint32_t active_count() const { return static_cast<std::uint32_t>(m_active.size()); }
        float membrane(std::uint32_t neuron) const { return model::v_rest + m_cells[neuron].voltage; }
        float current(std::uint32_t neuron) const { return m_cells[neuron].current; }

        std::uint32_t spikes(std::uint32_t neuron) const { return m_spike_counts[neuron]; }
        std::uint64_t spikes(std::span<const std::uint32_t> population) const;
        void clear_counts();

    private:
        friend class Checkpoint;
        friend class gpu::Batch;

        struct Firing
        {
            std::uint32_t neuron;
            std::uint32_t steps;
        };

        void drop_silent_stimuli();
        void wake(std::uint32_t neuron);
        void force(std::uint32_t neuron, std::uint32_t steps);
        void stimulate(std::span<const Pulse> pulses, std::uint32_t window);
        void advance();
        void deliver(const Memory *memory);
        void send(std::uint32_t neuron, std::uint32_t slot, const Memory *memory);
        void settle();
        void relist();

        const Graph &m_graph;
        std::uint64_t m_seed;
        std::vector<Cell> m_cells;
        std::vector<std::uint32_t> m_active;
        std::vector<Firing> m_fired;
        std::vector<float> m_stimulus_probability;
        std::vector<std::uint8_t> m_in_stimulus;
        std::vector<std::uint32_t> m_stimulus_list;
        std::vector<std::uint32_t> m_spike_counts;
        std::vector<std::uint32_t> m_counted;
        std::uint64_t m_step_index   = 0;
        std::uint64_t m_total_spikes = 0;
    };
}
