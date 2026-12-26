#include "checkpoint.hpp"
#include "fbt.h"

#include <ccmath/math/basic/fabs.hpp>
#include <ccmath/math/compare/isfinite.hpp>

#include <algorithm>
#include <array>
#include <bit>
#include <cstring>
#include <stdexcept>

namespace fbt
{
    namespace
    {
        static_assert(std::endian::native == std::endian::little);
        static_assert(sizeof(Trace) == 10 * sizeof(float));
        constexpr std::uint32_t magic = 0x53544246;
        constexpr std::array<Upgrade, FBT_MEMORY_VERSION - 1> upgrades{};
        static_assert(std::ranges::find(upgrades, nullptr) == upgrades.end(), "every new memory version needs an upgrade from the one before");

        struct Writer
        {
            std::vector<std::byte> bytes;

            template<class T>
            void write(std::span<const T> values)
            {
                static_assert(std::is_trivially_copyable_v<T>);
                const auto raw = std::as_bytes(values);
                bytes.insert(bytes.end(), raw.begin(), raw.end());
            }

            template<class... T>
            void put(const T &...values)
            {
                (write(std::span(&values, 1)), ...);
            }
        };

        struct Invalid
        {
        };

        void require(bool valid)
        {
            if (!valid)
            {
                throw Invalid{};
            }
        }

        struct Reader
        {
            std::span<const std::byte> remaining;

            template<class T>
            void read(std::span<T> values)
            {
                static_assert(std::is_trivially_copyable_v<T>);
                require(values.size_bytes() <= remaining.size());
                if (!values.empty())
                {
                    std::memcpy(values.data(), remaining.data(), values.size_bytes());
                    remaining = remaining.subspan(values.size_bytes());
                }
            }

            template<class... T>
            void get(T &...values)
            {
                (read(std::span(&values, 1)), ...);
            }

            template<class T>
            T value()
            {
                T item;
                get(item);

                return item;
            }

            std::uint32_t count(std::uint32_t limit)
            {
                const auto n = value<std::uint32_t>();
                require(n <= limit);

                return n;
            }
        };

        bool probability(float value) { return value >= 0.0f && value <= 1.0f; }

        bool valid(const Cell &cell)
        {
            return ccm::isfinite(cell.voltage) && ccm::isfinite(cell.current) && cell.spikes == 0 && (cell.state & ~refractory_mask) == listed_bit &&
                   (cell.state & refractory_mask) < model::refractory_steps;
        }
    }

    std::vector<std::byte> upgrade(std::span<const std::byte> state, std::uint32_t version, std::span<const Upgrade> steps)
    {
        require(version >= 1 && version <= steps.size() + 1);
        std::vector current(state.begin(), state.end());
        for (const auto step: steps.subspan(version - 1))
        {
            current = step(current);
        }

        return current;
    }

    std::vector<std::byte> Checkpoint::capture(const Brain &brain)
    {
        const auto &net          = brain.m_network;
        const auto &decoder      = brain.m_decoder;
        const auto &memory       = brain.m_memory;
        const auto &read         = memory.m_reading;

        // The CPU and GPU can list the same active cells in different orders.
        auto active              = net.m_active;
        std::ranges::sort(active);

        Writer out;
        out.bytes.reserve(512 + memory.m_traces.size() * sizeof(Trace) + active.size() * (sizeof(std::uint32_t) + sizeof(Cell)));
        out.put(magic, FBT_MEMORY_VERSION);
        out.put(net.m_graph.checksum, net.m_seed, net.m_step_index, net.m_total_spikes);
        out.put(brain.m_high_steps, brain.m_rest_remaining, brain.m_ramp_remaining, brain.m_exposure, brain.m_response_hz, brain.m_hum_hz);
        out.put(decoder.m_thrust, decoder.m_turn, decoder.m_quiet_ms, decoder.m_turn_age_ms, decoder.m_approach, decoder.m_act_hz);
        out.put(static_cast<std::uint32_t>(memory.m_engaged),
            memory.m_cue,
            memory.m_next,
            read.dopamine,
            read.valence,
            read.output_spikes,
            read.kenyon_spikes,
            read.modified,
            read.labile,
            read.stable,
            read.fatigue,
            read.consolidated,
            read.forgotten,
            read.pairings);
        out.put(static_cast<std::uint32_t>(memory.m_traces.size()));
        out.write(std::span(memory.m_traces));
        out.put(static_cast<std::uint32_t>(active.size()));
        out.write(std::span<const std::uint32_t>(active));
        for (const auto neuron: active)
        {
            out.put(net.m_cells[neuron]);
        }

        return std::move(out.bytes);
    }

    std::unique_ptr<Brain> Checkpoint::restore(const Graph &graph, const BrainWiring &wiring, std::uint64_t seed, std::span<const std::byte> bytes)
    {
        try
        {
            Reader header{bytes};
            require(header.value<std::uint32_t>() == magic);
            const auto version = header.value<std::uint32_t>();
            const auto state   = upgrade(header.remaining, version, upgrades);
            Reader in{state};
            require(in.value<std::uint64_t>() == graph.checksum && in.value<std::uint64_t>() == seed);
            auto brain    = std::make_unique<Brain>(graph, seed, wiring);
            auto &net     = brain->m_network;
            auto &decoder = brain->m_decoder;
            auto &memory  = brain->m_memory;
            auto &read    = memory.m_reading;
            in.get(net.m_step_index, net.m_total_spikes);
            brain->m_high_steps     = in.count(Brain::strained - 1);
            brain->m_rest_remaining = in.count(Brain::rest);
            brain->m_ramp_remaining = in.count(Brain::ramp);
            brain->m_exposure       = in.count(Brain::sustained);
            require(!brain->m_rest_remaining || (!brain->m_ramp_remaining && brain->m_high_steps <= Brain::rest - brain->m_rest_remaining));
            in.get(brain->m_response_hz, brain->m_hum_hz);
            require(ccm::isfinite(brain->m_response_hz + brain->m_hum_hz) && brain->m_response_hz >= 0.0 && brain->m_hum_hz >= 0.0);
            in.get(decoder.m_thrust, decoder.m_turn, decoder.m_quiet_ms, decoder.m_turn_age_ms, decoder.m_approach, decoder.m_act_hz);
            require(decoder.m_thrust >= 0.0 && decoder.m_thrust <= 1.0 && ccm::abs(decoder.m_turn) <= 1.0 && ccm::abs(decoder.m_approach) <= 1.0);
            require(ccm::isfinite(decoder.m_quiet_ms) && ccm::isfinite(decoder.m_turn_age_ms) && ccm::isfinite(decoder.m_act_hz));
            memory.m_engaged = in.count(1) != 0;
            require(!memory.m_engaged || memory.m_circuit);
            in.get(memory.m_cue,
                memory.m_next,
                read.dopamine,
                read.valence,
                read.output_spikes,
                read.kenyon_spikes,
                read.modified,
                read.labile,
                read.stable,
                read.fatigue,
                read.consolidated,
                read.forgotten,
                read.pairings);
            require(probability(read.dopamine[0]) && probability(read.dopamine[1]) && ccm::abs(read.valence[0]) <= 1 && ccm::abs(read.valence[1]) <= 1);
            require(ccm::isfinite(read.labile + read.stable + read.fatigue + read.consolidated + read.forgotten));
            require(in.value<std::uint32_t>() == memory.m_traces.size());
            in.read(std::span(memory.m_traces));
            for (std::size_t i = 0; i < memory.m_traces.size(); ++i)
            {
                const auto &trace = memory.m_traces[i];
                require(probability(trace.eligibility) && probability(trace.fatigue));
                for (std::size_t j = 0; j < 2; ++j)
                {
                    const auto &synapse = trace.synapse[j];
                    require(probability(synapse.stable) && probability(synapse.labile) && synapse.stable + synapse.labile <= 0.941f);
                    require(probability(synapse.tag) && probability(synapse.primed));
                    if (memory.m_circuit->cells[i].edge[j] != UINT32_MAX)
                    {
                        memory.m_gains[i][j] = (1.0f - synapse.stable - synapse.labile) * (1.0f - trace.fatigue);
                    }
                }
            }

            const auto active = in.count(graph.neuron_count);
            net.m_active.resize(active);
            in.read(std::span(net.m_active));
            std::vector<Cell> cells(active);
            in.read(std::span(cells));
            require(std::ranges::all_of(cells, valid));
            for (std::uint32_t i = 0; i < active; ++i)
            {
                const auto neuron = net.m_active[i];
                require(neuron < graph.neuron_count && net.m_cells[neuron].state == 0);
                net.m_cells[neuron] = cells[i];
            }

            require(in.remaining.empty());

            return brain;
        }
        catch (const Invalid &)
        {
            return {};
        }
    }
}
