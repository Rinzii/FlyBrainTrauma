#include "network.hpp"

#include "model.hpp"
#include "rng.hpp"

#include <ccmath/math/basic/fabs.hpp>

#include <algorithm>

namespace fbt
{
    void ScalarNetwork::set_stimulus(std::span<const std::uint32_t> neurons, double rate_hz)
    {
        for (const auto i: neurons)
        {
            m_neurons[i].probability = model::spike_probability(rate_hz);
        }
    }

    void ScalarNetwork::clear_stimuli()
    {
        for (auto &neuron: m_neurons)
        {
            neuron.probability = 0.0f;
        }
    }

    void ScalarNetwork::clear_counts()
    {
        for (auto &neuron: m_neurons)
        {
            neuron.spikes = 0;
        }
    }

    float ScalarNetwork::membrane(std::uint32_t neuron) const { return model::v_rest + m_neurons[neuron].voltage; }

    bool ScalarNetwork::waiting(const Neuron &neuron)
    {
        return (neuron.input[0] | neuron.input[1] | neuron.input[2] | neuron.input[3] | neuron.input[4]) != 0;
    }

    bool ScalarNetwork::restless(const Neuron &neuron)
    {
        return neuron.refractory != 0 || ccm::abs(neuron.voltage) > model::idle_epsilon || ccm::abs(neuron.current) > model::idle_epsilon ||
               waiting(neuron);
    }

    std::uint32_t ScalarNetwork::active_count() const { return static_cast<std::uint32_t>(std::ranges::count_if(m_neurons, restless)); }

    bool ScalarNetwork::step(Neuron &neuron, std::uint32_t id) const
    {
        auto &arrived     = neuron.input[m_step % slots];
        const bool forced = neuron.probability > 0.0f && rng::uniform(rng::step_key(m_seed, m_step), id) < neuron.probability;
        neuron.current += static_cast<float>(arrived) * (model::weight_per_synapse / 4096.0f);
        arrived = 0;
        if (forced)
        {
            neuron.refractory = model::refractory_steps;
        }

        if (neuron.refractory != 0)
        {
            --neuron.refractory;
            neuron.voltage = 0.0f;
            return forced;
        }

        neuron.voltage = neuron.voltage * model::membrane_decay + neuron.current * model::synaptic_coupling;
        neuron.current *= model::synaptic_decay;
        if (neuron.voltage < model::v_threshold - model::v_rest)
        {
            return false;
        }

        neuron.voltage    = 0.0f;
        neuron.current    = 0.0f;
        neuron.refractory = model::refractory_steps - 1;

        return true;
    }

    void ScalarNetwork::run(std::uint32_t steps)
    {
        for (const auto end = m_step + steps; m_step != end; ++m_step)
        {
            const auto arrival = (m_step + model::delay_steps) % slots;
            for (std::uint32_t i = 0; i < m_neurons.size(); ++i)
            {
                auto &neuron = m_neurons[i];
                if (neuron.voltage == 0.0f && neuron.current == 0.0f && neuron.probability == 0.0f && neuron.refractory == 0 && !waiting(neuron))
                {
                    continue;
                }

                if (!step(neuron, i))
                {
                    continue;
                }

                ++neuron.spikes;
                ++m_total_spikes;
                for (auto k = m_graph.row_ptr[i]; k < m_graph.row_ptr[i + 1]; ++k)
                {
                    m_neurons[m_graph.post_idx[k]].input[arrival] += m_graph.sign[i] * m_graph.weight[k] * 4096;
                }
            }
        }

        for (auto &neuron: m_neurons)
        {
            if (!restless(neuron))
            {
                neuron.voltage = 0.0f;
                neuron.current = 0.0f;
            }
            else if (ccm::abs(neuron.current) <= 1.0e-15f)
            {
                neuron.current = 0.0f;
            }
        }
    }
}
