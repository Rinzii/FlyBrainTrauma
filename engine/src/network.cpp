#include "network.hpp"

#include "fbt.h"

#include <ccmath/math/basic/min.hpp>

#include <algorithm>
#include <array>
#include <bit>
#include <cstring>

namespace fbt
{
    namespace
    {
        constexpr std::uint32_t width     = 4;
        constexpr std::uint32_t lookahead = 48;

        using Reals  = float __attribute__((ext_vector_type(width)));
        using Counts = std::uint32_t __attribute__((ext_vector_type(width)));
        using Signed = std::int32_t __attribute__((ext_vector_type(width)));
        using Square = std::array<Counts, width>;

        static_assert(window_steps == width && window_steps == model::delay_steps && window_steps == FBT_STEPS_PER_WINDOW);

        Square transpose(const Square &rows)
        {
            const Counts low  = __builtin_shufflevector(rows[0], rows[1], 0, 4, 1, 5);
            const Counts high = __builtin_shufflevector(rows[0], rows[1], 2, 6, 3, 7);
            const Counts next = __builtin_shufflevector(rows[2], rows[3], 0, 4, 1, 5);
            const Counts last = __builtin_shufflevector(rows[2], rows[3], 2, 6, 3, 7);

            return {__builtin_shufflevector(low, next, 0, 1, 4, 5),
                __builtin_shufflevector(low, next, 2, 3, 6, 7),
                __builtin_shufflevector(high, last, 0, 1, 4, 5),
                __builtin_shufflevector(high, last, 2, 3, 6, 7)};
        }

        Reals arriving(Counts input) { return __builtin_convertvector(std::bit_cast<Signed>(input), Reals) * model::dynamics.weight; }

        bool coast(Reals &voltage, Reals &current, const Square &input)
        {
            auto v    = voltage;
            auto g    = current;
            auto peak = voltage;
            for (const auto &slot: input)
            {
                drift(v, g, arriving(slot), model::dynamics);
                peak = v > peak ? v : peak;
            }

            // If any lane fires we have to redo the window with resets.
            if (__builtin_reduce_max(peak) >= model::dynamics.threshold)
            {
                return false;
            }

            voltage = v;
            current = g;

            return true;
        }

        Counts advance_group(const std::array<Cell *, width> &cells)
        {
            Square body, input;
            for (std::uint32_t lane = 0; lane < width; ++lane)
            {
                std::memcpy(&body[lane], cells[lane], sizeof(Counts));
                std::memcpy(&input[lane], cells[lane]->input, sizeof(Counts));
                std::memset(cells[lane]->input, 0, sizeof(Counts));
            }

            body              = transpose(body);
            input             = transpose(input);
            auto voltage      = std::bit_cast<Reals>(body[0]);
            auto current      = std::bit_cast<Reals>(body[1]);
            Counts refractory = body[2] & refractory_mask;
            Counts fired      = 0;
            const bool calm   = __builtin_reduce_or(body[2] & ~listed_bit) == 0;
            if (!calm || !coast(voltage, current, input))
            {
                for (std::uint32_t k = 0; k < window_steps; ++k)
                {
                    const Counts forced = (body[2] >> (forced_shift + k)) & 1u;
                    fired |= step(voltage, current, refractory, arriving(input[k]), forced, model::dynamics) << k;
                }
            }

            body = transpose({std::bit_cast<Counts>(voltage), std::bit_cast<Counts>(current), refractory | listed_bit, body[3]});
            for (std::uint32_t lane = 0; lane < width; ++lane)
            {
                std::memcpy(cells[lane], &body[lane], sizeof(Counts));
            }

            return fired;
        }
    }

    Network::Network(const Graph &graph, std::uint64_t seed) :
        m_graph(graph), m_seed(seed), m_cells(graph.neuron_count), m_stimulus_probability(graph.neuron_count), m_in_stimulus(graph.neuron_count),
        m_spike_counts(graph.neuron_count)
    {
        m_active.reserve(graph.neuron_count);
        m_fired.reserve(graph.neuron_count);
        m_stimulus_list.reserve(graph.neuron_count);
        m_counted.reserve(graph.neuron_count);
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

    void Network::drop_silent_stimuli()
    {
        std::erase_if(m_stimulus_list,
            [this](std::uint32_t i)
            {
                m_in_stimulus[i] = m_stimulus_probability[i] > 0.0f;

                return !m_in_stimulus[i];
            });
    }

    double Network::input_hz() const
    {
        double expected = 0.0;
        for (std::uint32_t i: m_stimulus_list)
        {
            expected += static_cast<double>(m_stimulus_probability[i]);
        }

        return expected * model::steps_per_second;
    }

    void Network::discharge()
    {
        clear_stimuli();
        for (const auto neuron: m_active)
        {
            m_cells[neuron] = {};
        }

        m_active.clear();
    }

    void Network::wake(std::uint32_t neuron)
    {
        auto &state = m_cells[neuron].state;
        if ((state & listed_bit) == 0)
        {
            state |= listed_bit;
            m_active.push_back(neuron);
        }
    }

    void Network::force(std::uint32_t neuron, std::uint32_t steps)
    {
        if (steps != 0)
        {
            wake(neuron);
            m_cells[neuron].state |= steps << forced_shift;
        }
    }

    void Network::stimulate(std::span<const Pulse> pulses, std::uint32_t window)
    {
        for (const auto neuron: m_stimulus_list)
        {
            force(neuron, forced_steps(Drive{neuron, m_stimulus_probability[neuron]}, m_seed, m_step_index));
        }

        for (const auto pulse: pulses)
        {
            force(pulse.neuron, forced_steps(pulse, window));
        }
    }

    void Network::advance()
    {
        std::array<Cell, width> spare{};
        std::array<Cell *, width> cells;
        const auto count = m_active.size();
        m_fired.clear();
        for (std::size_t i = 0; i < count; i += width)
        {
            for (std::uint32_t lane = 0; lane < width; ++lane)
            {
                cells[lane] = i + lane < count ? &m_cells[m_active[i + lane]] : &spare[lane];
                __builtin_prefetch(&m_cells[m_active[ccm::min(i + lane + lookahead, count - 1)]], 1);
            }

            const auto fired = advance_group(cells);
            if (__builtin_reduce_or(fired) == 0)
            {
                continue;
            }

            for (std::uint32_t lane = 0; lane < width; ++lane)
            {
                if (fired[lane] != 0)
                {
                    m_fired.push_back({m_active[i + lane], fired[lane]});
                }
            }
        }
    }

    void Network::deliver(const Memory *memory)
    {
        for (const auto [neuron, steps]: m_fired)
        {
            if (m_spike_counts[neuron] == 0)
            {
                m_counted.push_back(neuron);
            }

            const auto spikes = static_cast<std::uint32_t>(std::popcount(steps));
            m_spike_counts[neuron] += spikes;
            m_total_spikes += spikes;
            for (auto left = steps; left != 0; left &= left - 1)
            {
                send(neuron, static_cast<std::uint32_t>(std::countr_zero(left)), memory);
            }
        }
    }

    void Network::send(std::uint32_t neuron, std::uint32_t slot, const Memory *memory)
    {
        const auto unit = m_graph.sign[neuron] * whole_synapse;
        if (unit == 0)
        {
            return;
        }

        const auto end = m_graph.row_ptr[neuron + 1];
        for (auto k = m_graph.row_ptr[neuron]; k < end; ++k)
        {
            const auto target = m_graph.post_idx[k];
            __builtin_prefetch(&m_cells[m_graph.post_idx[ccm::min(k + lookahead, end - 1)]], 1);
            m_cells[target].input[slot] += unit * m_graph.weight[k];
            wake(target);
        }

        const auto cell = memory ? memory->circuit()->index[neuron] : UINT32_MAX;
        if (cell == UINT32_MAX)
        {
            return;
        }

        // We already sent the full weight so only apply the difference here.
        for (std::size_t channel = 0; channel < 2; ++channel)
        {
            const auto k = memory->circuit()->cells[cell].edge[channel];
            if (k != UINT32_MAX)
            {
                const auto change = memory->gain_units(cell, channel) - whole_synapse;
                m_cells[m_graph.post_idx[k]].input[slot] += m_graph.sign[neuron] * m_graph.weight[k] * change;
            }
        }
    }

    void Network::settle()
    {
        std::erase_if(m_active, [this](std::uint32_t neuron) { return fbt::settle(m_cells[neuron], model::dynamics); });
    }

    void Network::relist()
    {
        m_active.clear();
        for (std::uint32_t i = 0; i < m_graph.neuron_count; ++i)
        {
            if (m_cells[i].state & listed_bit)
            {
                m_active.push_back(i);
            }
        }
    }

    void Network::run(std::uint32_t steps, std::span<const Pulse> pulses, const Memory *memory)
    {
        drop_silent_stimuli();
        if (m_active.empty() && m_stimulus_list.empty() && pulses.empty())
        {
            m_step_index += steps;
            return;
        }

        for (std::uint32_t window = 0; window < steps / window_steps; ++window)
        {
            stimulate(pulses, window);
            advance();
            deliver(memory);
            m_step_index += window_steps;
        }

        settle();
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
