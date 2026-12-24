#include "checkpoint.hpp"
#include "fbt.h"

#include <algorithm>
#include <bit>
#include <cmath>
#include <cstring>
#include <stdexcept>

namespace fbt
{
    namespace
    {
        static_assert(std::endian::native == std::endian::little);
        static_assert(sizeof(Trace) == 10 * sizeof(float));
        constexpr std::uint32_t magic   = 0x4d544246;
        constexpr std::uint32_t version = 3;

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
    }

    std::vector<std::byte> Checkpoint::canonical(const Brain &brain)
    {
        Brain ordered        = brain;
        auto &net            = ordered.m_network;
        const auto &original = brain.m_network;
        std::ranges::sort(net.m_active, {}, [&](auto i) { return original.m_order[i]; });
        net.m_blocks.clear();
        net.m_blocks.resize((net.active_count() + Network::width - 1) / Network::width);
        for (std::uint32_t slot = 0; slot < net.active_count(); ++slot)
        {
            const auto neuron    = net.m_active[slot];
            const auto from      = original.m_slot[neuron];
            const auto &block    = original.m_blocks[from / Network::width];
            auto &target         = net.m_blocks[slot / Network::width];
            const auto a         = from % Network::width;
            const auto b         = slot % Network::width;
            net.m_slot[neuron]   = slot;
            target.v[b]          = block.v[a];
            target.g[b]          = block.g[a];
            target.refractory[b] = block.refractory[a];

            for (std::size_t k = 0; k < block.delay.size(); ++k)
            {
                target.delay[k][b] = block.delay[k][a];
            }
        }

        return capture(ordered);
    }

    std::vector<std::byte> Checkpoint::capture(const Brain &brain)
    {
        const auto &net          = brain.m_network;
        const auto &decoder      = brain.m_decoder;
        const auto &memory       = brain.m_memory;
        const auto &read         = memory.m_reading;
        const auto active        = net.active_count();
        const std::size_t blocks = (active + Network::width - 1) / Network::width;
        static_assert(sizeof(Network::Block) == 128);
        Writer out;
        out.bytes.reserve(512 + net.m_idle_g.size() * sizeof(float) + memory.m_traces.size() * sizeof(Trace) + blocks * sizeof(Network::Block) +
                          12 * static_cast<std::size_t>(active) + 8 * (net.m_stimulus_list.size() + net.m_counted.size()) + 4 * net.m_step_spikes.size());
        out.put(magic, version, FBT_ABI_VERSION, FBT_MEMORY_VERSION);
        out.put(net.m_graph.checksum, motor_map_hash(), net.m_seed, net.m_step_index, net.m_total_spikes, net.m_next_order);
        out.put(brain.m_high_steps, brain.m_rest_remaining, brain.m_ramp_remaining, brain.m_exposure);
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
        out.write(std::span(net.m_idle_g));
        out.put(active);
        out.write(std::span(net.m_active));
        out.write(std::span(net.m_blocks).first(blocks));
        for (auto neuron: net.m_active)
        {
            out.put(net.m_order[neuron]);
        }

        out.put(static_cast<std::uint32_t>(net.m_stimulus_list.size()));
        for (auto neuron: net.m_stimulus_list)
        {
            out.put(neuron, net.m_stimulus_probability[neuron]);
        }

        out.put(static_cast<std::uint32_t>(net.m_counted.size()));
        for (auto neuron: net.m_counted)
        {
            out.put(neuron, net.m_spike_counts[neuron]);
        }

        out.put(static_cast<std::uint32_t>(net.m_step_spikes.size()));
        out.write(std::span(net.m_step_spikes));

        return std::move(out.bytes);
    }

    std::unique_ptr<Brain> Checkpoint::restore(const Graph &graph, const BrainWiring &wiring, std::uint64_t seed, std::span<const std::byte> bytes)
    {
        try
        {
            Reader in{bytes};
            require(in.value<std::uint32_t>() == magic);
            const auto schema = in.value<std::uint32_t>();
            if (schema == 1)
            {
                require(FBT_ABI_VERSION == 2 && FBT_MEMORY_VERSION == 1);
            }
            else
            {
                require((schema == 2 || schema == version) && in.value<std::uint32_t>() == FBT_ABI_VERSION && in.value<std::uint32_t>() == FBT_MEMORY_VERSION);
            }

            require(in.value<std::uint64_t>() == graph.checksum && in.value<std::uint64_t>() == motor_map_hash() && in.value<std::uint64_t>() == seed);
            auto brain    = std::make_unique<Brain>(graph, seed, wiring);
            auto &net     = brain->m_network;
            auto &decoder = brain->m_decoder;
            auto &memory  = brain->m_memory;
            auto &read    = memory.m_reading;
            in.get(net.m_step_index, net.m_total_spikes, net.m_next_order);
            if (schema == version)
            {
                brain->m_high_steps     = in.count(Brain::sustained - 1);
                brain->m_rest_remaining = in.count(Brain::rest);
                brain->m_ramp_remaining = in.count(Brain::ramp);
                brain->m_exposure       = in.count(Brain::sustained);
                require(!brain->m_rest_remaining || (!brain->m_ramp_remaining && brain->m_high_steps <= Brain::rest - brain->m_rest_remaining));
            }

            in.get(decoder.m_thrust, decoder.m_turn, decoder.m_quiet_ms, decoder.m_turn_age_ms, decoder.m_approach, decoder.m_act_hz);
            require(decoder.m_thrust >= 0.0 && decoder.m_thrust <= 1.0 && std::abs(decoder.m_turn) <= 1.0 && std::abs(decoder.m_approach) <= 1.0);
            require(std::isfinite(decoder.m_quiet_ms) && std::isfinite(decoder.m_turn_age_ms) && std::isfinite(decoder.m_act_hz));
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
            require(probability(read.dopamine[0]) && probability(read.dopamine[1]) && std::abs(read.valence[0]) <= 1 && std::abs(read.valence[1]) <= 1);
            require(std::isfinite(read.labile + read.stable + read.fatigue + read.consolidated + read.forgotten));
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

            in.read(std::span(net.m_idle_g));
            require(std::ranges::all_of(net.m_idle_g, [](float g) { return std::abs(g) <= model::idle_epsilon; }));
            const auto active = in.count(graph.neuron_count);
            net.m_active.resize(active);
            in.read(std::span(net.m_active));
            net.m_blocks.resize((active + Network::width - 1) / Network::width);
            in.read(std::span(net.m_blocks));
            std::vector<std::uint64_t> order(active);
            in.read(std::span(order));
            for (std::uint32_t slot = 0; slot < active; ++slot)
            {
                const auto neuron = net.m_active[slot];
                require(neuron < graph.neuron_count && net.m_slot[neuron] == Network::inactive && order[slot] < net.m_next_order);
                net.m_slot[neuron]  = slot;
                net.m_order[neuron] = order[slot];
                const auto &block   = net.m_blocks[slot / Network::width];
                const auto lane     = slot % Network::width;
                require(std::isfinite(block.v[lane]) && std::isfinite(block.g[lane]) && block.refractory[lane] < model::refractory_steps);
                for (const auto &delay: block.delay)
                {
                    require(std::isfinite(delay[lane]));
                }
            }

            for (std::size_t slot = active; slot < net.m_blocks.size() * Network::width; ++slot)
            {
                for (const auto &delay: net.m_blocks[slot / Network::width].delay)
                {
                    require(delay[slot % Network::width] == 0.0f);
                }
            }

            std::ranges::sort(order);
            require(std::adjacent_find(order.begin(), order.end()) == order.end());
            const auto lit = in.count(graph.neuron_count);
            for (std::uint32_t j = 0; j < lit; ++j)
            {
                const auto neuron = in.value<std::uint32_t>();
                const auto rate   = in.value<float>();
                require(neuron < graph.neuron_count && !net.m_in_stimulus[neuron] && probability(rate));
                const auto accepts = [neuron](const auto &groups)
                { return std::ranges::any_of(groups, [neuron](const auto &group) { return std::ranges::find(group, neuron) != group.end(); }); };

                require(accepts(wiring.lc4) || accepts(wiring.lplc2) || accepts(wiring.lc10d) || accepts(wiring.sugar));
                net.m_stimulus_list.push_back(neuron);
                net.m_stimulus_probability[neuron] = rate;
                net.m_in_stimulus[neuron]          = 1;
            }

            const auto counted = in.count(graph.neuron_count);
            for (std::uint32_t j = 0; j < counted; ++j)
            {
                const auto neuron = in.value<std::uint32_t>();
                const auto count  = in.value<std::uint32_t>();
                require(neuron < graph.neuron_count && count && count <= net.m_total_spikes && !net.m_spike_counts[neuron]);
                net.m_counted.push_back(neuron);
                net.m_spike_counts[neuron] = count;
            }

            net.m_step_spikes.resize(in.count(graph.neuron_count));
            in.read(std::span(net.m_step_spikes));
            for (auto neuron: net.m_step_spikes)
            {
                require(neuron < graph.neuron_count && net.m_spike_counts[neuron] != 0);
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
