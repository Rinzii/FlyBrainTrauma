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
        ScalarNetwork(const Graph &graph, std::uint64_t seed) : m_graph(graph), m_seed(seed), m_neurons(graph.neuron_count) {}

        void set_stimulus(std::span<const std::uint32_t> neurons, double rate_hz);
        void clear_stimuli();
        void run(std::uint32_t steps);

        std::uint64_t step_index() const { return m_step; }
        std::uint64_t total_spikes() const { return m_total_spikes; }
        std::uint32_t active_count() const;
        float membrane(std::uint32_t neuron) const;
        float current(std::uint32_t neuron) const { return m_neurons[neuron].current; }

        std::uint32_t spikes(std::uint32_t neuron) const { return m_neurons[neuron].spikes; }
        void clear_counts();

    private:
        static constexpr std::size_t slots = 5;

        struct Neuron
        {
            float voltage            = 0.0f;
            float current            = 0.0f;
            float probability        = 0.0f;
            std::uint32_t refractory = 0;
            std::uint32_t spikes     = 0;
            std::int32_t input[slots]{};
        };

        static bool waiting(const Neuron &neuron);
        static bool restless(const Neuron &neuron);
        bool step(Neuron &neuron, std::uint32_t id) const;

        const Graph &m_graph;
        std::uint64_t m_seed;
        std::uint64_t m_step         = 0;
        std::uint64_t m_total_spikes = 0;
        std::vector<Neuron> m_neurons;
    };
}
