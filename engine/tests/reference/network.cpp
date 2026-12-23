#include "network.hpp"

#include "model.hpp"
#include "rng.hpp"

#include <cmath>

namespace fbt
{
    ScalarNetwork::ScalarNetwork(const Graph &graph, std::uint64_t seed) :
        m_graph(graph), m_seed(seed), m_n(graph.neuron_count), m_v(m_n, model::v_rest), m_g(m_n, 0.0f), m_refractory_until(m_n, 0), m_pending(m_n, 0),
        m_delay(static_cast<std::size_t>(model::delay_slots) * m_n, 0.0f), m_pre_scale(m_n), m_active(m_n, 0), m_stimulus_probability(m_n, 0.0f),
        m_in_stimulus(m_n, 0), m_spike_counts(m_n, 0)
    {
        for (std::uint32_t i = 0; i < m_n; ++i)
        {
            m_pre_scale[i] = static_cast<float>(static_cast<double>(graph.sign[i]) * model::weight_per_synapse_mv * model::gain);
        }

        m_active_list.reserve(m_n);
        m_stimulus_list.reserve(m_n);
        m_threshold_spikes.reserve(m_n);
        m_step_spikes.reserve(m_n);
        m_counted.reserve(m_n);
    }

    void ScalarNetwork::set_stimulus(std::span<const std::uint32_t> neurons, double rate_hz)
    {
        const float probability = model::spike_probability(rate_hz);
        for (std::uint32_t i: neurons)
        {
            if (probability > 0.0f)
            {
                m_stimulus_probability[i] = probability;
                if (!m_in_stimulus[i])
                {
                    m_in_stimulus[i] = 1;
                    m_stimulus_list.push_back(i);
                }
            }
            else if (m_in_stimulus[i])
            {
                m_stimulus_probability[i] = 0.0f;
            }
        }
    }

    void ScalarNetwork::clear_stimuli()
    {
        for (std::uint32_t i: m_stimulus_list)
        {
            m_stimulus_probability[i] = 0.0f;
            m_in_stimulus[i]          = 0;
        }

        m_stimulus_list.clear();
    }

    void ScalarNetwork::activate(std::uint32_t neuron)
    {
        if (!m_active[neuron])
        {
            m_active[neuron] = 1;
            m_active_list.push_back(neuron);
        }
    }

    void ScalarNetwork::emit_spike(std::uint32_t neuron)
    {
        ++m_total_spikes;
        if (m_spike_counts[neuron]++ == 0)
        {
            m_counted.push_back(neuron);
        }

        m_step_spikes.push_back(neuron);
        const float scale = m_pre_scale[neuron];
        if (scale == 0.0f)
        {
            return;
        }

        const std::size_t write_slot = static_cast<std::size_t>((m_step_index + model::delay_steps) % model::delay_slots);
        float *out                   = m_delay.data() + write_slot * m_n;
        for (std::uint32_t k = m_graph.row_ptr[neuron]; k < m_graph.row_ptr[neuron + 1]; ++k)
        {
            const std::uint32_t target = m_graph.post_idx[k];
            const float jump           = scale * static_cast<float>(m_graph.weight[k]);
            // m_pending counts nonzero delay entries so a target with input in flight stays active.
            if (out[target] == 0.0f)
            {
                ++m_pending[target];
            }

            out[target] += jump;

            if (out[target] == 0.0f)
            {
                --m_pending[target];
            }

            activate(target);
        }
    }

    void ScalarNetwork::step()
    {
        const std::uint64_t step = m_step_index;
        float *in                = m_delay.data() + static_cast<std::size_t>(step % model::delay_slots) * m_n;
        m_step_spikes.clear();

        if (!m_stimulus_list.empty())
        {
            const std::uint64_t key = rng::step_key(m_seed, step);
            std::size_t kept        = 0;
            for (std::size_t k = 0; k < m_stimulus_list.size(); ++k)
            {
                const std::uint32_t i   = m_stimulus_list[k];
                const float probability = m_stimulus_probability[i];
                // set_stimulus only zeroes a rate. The list drops it here.
                if (probability <= 0.0f)
                {
                    m_in_stimulus[i] = 0;
                    continue;
                }

                m_stimulus_list[kept++] = i;
                // A stimulus spike ignores voltage and refractoriness.
                if (rng::uniform(key, i) < probability)
                {
                    emit_spike(i);
                    m_v[i]                = model::v_reset;
                    m_refractory_until[i] = step + model::refractory_steps;
                    activate(i);
                }
            }

            m_stimulus_list.resize(kept);
        }

        m_threshold_spikes.clear();
        std::size_t kept        = 0;
        const std::size_t count = m_active_list.size();
        for (std::size_t k = 0; k < count; ++k)
        {
            const std::uint32_t i = m_active_list[k];
            const float input     = in[i];
            if (input != 0.0f)
            {
                in[i] = 0.0f;
                --m_pending[i];
            }

            float vi        = m_v[i];
            bool refractory = step < m_refractory_until[i];
            float gi        = m_g[i] + input;
            bool spiked     = false;
            if (refractory)
            {
                vi = model::v_reset;
            }
            else
            {
                vi = model::v_rest + (vi - model::v_rest) * model::membrane_decay + gi * model::synaptic_coupling;
                gi *= model::synaptic_decay;
                if (vi >= model::v_threshold)
                {
                    spiked = true;
                    vi     = model::v_reset;
                    gi     = 0.0f;
                }
            }

            m_g[i] = gi;
            if (spiked)
            {
                m_refractory_until[i] = step + model::refractory_steps;
                refractory           = true;
                m_threshold_spikes.push_back(i);
            }

            m_v[i]           = vi;

            const bool keep = refractory || m_pending[i] > 0 || std::fabs(vi - model::v_rest) > model::idle_epsilon || std::fabs(gi) > model::idle_epsilon;
            if (keep)
            {
                m_active_list[kept++] = i;
            }
            else
            {
                m_v[i]      = model::v_rest;
                m_active[i] = 0;
            }
        }

        m_active_list.resize(kept);

        // Emitted after the sweep so targets activated now are not cut by the resize.
        for (std::uint32_t i: m_threshold_spikes)
        {
            emit_spike(i);
        }

        ++m_step_index;
    }

    void ScalarNetwork::run(std::uint32_t steps)
    {
        for (std::uint32_t s = 0; s < steps; ++s)
        {
            step();
        }
    }

    std::uint64_t ScalarNetwork::spikes(std::span<const std::uint32_t> population) const
    {
        std::uint64_t sum = 0;
        for (std::uint32_t i: population)
        {
            sum += m_spike_counts[i];
        }

        return sum;
    }

    void ScalarNetwork::clear_counts()
    {
        for (std::uint32_t i: m_counted)
        {
            m_spike_counts[i] = 0;
        }
        
        m_counted.clear();
    }
}
