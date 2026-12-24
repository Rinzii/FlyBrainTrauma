#include "gpu_batch.hpp"
#include "model.hpp"

#include <algorithm>
#include <bit>
#include <chrono>
#include <cstring>
#include <stdexcept>

namespace fbt::gpu
{
    namespace
    {
        using Clock = std::chrono::steady_clock;

        float milliseconds(Clock::time_point start) { return std::chrono::duration<float, std::milli>(Clock::now() - start).count(); }

        std::uint32_t stride(std::size_t bytes) { return static_cast<std::uint32_t>((bytes + 63) & ~std::size_t{63}); }
    }

    Batch::Batch(std::unique_ptr<Transport> driver, const Graph &graph, const BrainWiring &wiring) : m_driver(std::move(driver))
    {
        static_assert(model::delay_slots == ring);
        if (graph.neuron_count > target_mask + 1 || std::ranges::any_of(graph.weight, [](auto w) { return w > weight_mask; }))
        {
            throw std::invalid_argument("graph exceeds lossless device packing");
        }

        const auto n = graph.neuron_count;
        std::vector<Row> rows(n);
        std::vector<std::uint32_t> edges(graph.edge_count);
        for (std::uint32_t i = 0; i < n; ++i)
        {
            const auto start = graph.row_ptr[i];
            const auto end   = graph.row_ptr[i + 1];
            rows[i]          = {start, graph.sign[i] == 0 ? 0 : end - start, missing, static_cast<float>(graph.sign[i]) * model::weight_per_synapse};
            for (auto k = start; k < end; ++k)
            {
                edges[k] = graph.post_idx[k] | (static_cast<std::uint32_t>(graph.weight[k]) << neuron_bits);
            }
        }

        const auto append = [this](const auto &ids) { m_readout.insert(m_readout.end(), ids.begin(), ids.end()); };

        append(wiring.giant_fiber);
        append(wiring.mn9);
        std::size_t drives = 0;
        for (std::size_t side = 0; side < 2; ++side)
        {
            append(wiring.turn[side]);
            append(wiring.dna02[side]);
            drives += wiring.lc4[side].size() + wiring.lplc2[side].size() + wiring.lc10d[side].size();
        }

        for (const auto &population: wiring.sugar)
        {
            drives += population.size();
        }

        if (wiring.mushroom)
        {
            const auto &circuit = *wiring.mushroom;
            for (std::uint32_t i = 0; i < circuit.cells.size(); ++i)
            {
                const auto &cell = circuit.cells[i];
                m_readout.push_back(cell.neuron);
                rows[cell.neuron].gain = 2 * i;
                for (std::uint32_t channel = 0; channel < 2; ++channel)
                {
                    if (const auto k = cell.edge[channel]; k != missing)
                    {
                        edges[k] |= (channel + 1) << 30;
                    }
                }
            }

            for (std::size_t side = 0; side < 2; ++side)
            {
                append(circuit.output[side]);
                append(circuit.dopamine[side]);
                drives += MushroomBody::pattern + circuit.dopamine[side].size();
            }

            m_layout.gains = static_cast<std::uint32_t>(2 * circuit.cells.size());
        }

        std::ranges::sort(m_readout);
        m_readout.erase(std::unique(m_readout.begin(), m_readout.end()), m_readout.end());
        m_layout.neurons        = n;
        m_layout.outputs        = static_cast<std::uint32_t>(m_readout.size());
        m_layout.input_stride   = stride(sizeof(Job) + sizeof(float) * m_layout.gains + sizeof(Drive) * drives);
        m_layout.output_stride  = stride(sizeof(Counters) + sizeof(std::uint32_t) * m_readout.size());
        m_layout.delay          = model::delay_steps;
        m_layout.refractory     = model::refractory_steps;
        m_layout.rest           = model::v_rest;
        m_layout.reset          = model::v_reset;
        m_layout.threshold      = model::v_threshold;
        m_layout.epsilon        = model::idle_epsilon;
        m_layout.membrane_decay = model::membrane_decay;
        m_layout.synaptic_decay = model::synaptic_decay;
        m_layout.coupling       = model::synaptic_coupling;

        const std::size_t graph_size = sizeof(Circuit) + rows.size() * sizeof(Row) + (edges.size() + m_readout.size()) * sizeof(std::uint32_t);
        m_connectome                 = m_driver->allocate(graph_size, false);
        auto *graph_base             = static_cast<Circuit *>(m_connectome.get());
        auto *row_base               = reinterpret_cast<Row *>(graph_base + 1);
        auto *edge_base              = reinterpret_cast<std::uint32_t *>(row_base + rows.size());
        auto *outputs                = edge_base + edges.size();

        const auto *circuit = static_cast<const Circuit *>(m_connectome.device);
        m_layout.rows       = reinterpret_cast<const Row *>(circuit + 1);
        m_layout.edges      = reinterpret_cast<const std::uint32_t *>(m_layout.rows + rows.size());
        m_layout.readout    = m_layout.edges + edges.size();

        m_driver->upload(row_base, rows.data(), rows.size() * sizeof(Row));
        m_driver->upload(edge_base, edges.data(), edges.size() * sizeof(std::uint32_t));
        m_driver->upload(outputs, m_readout.data(), m_readout.size() * sizeof(std::uint32_t));
        m_driver->upload(graph_base, &m_layout, sizeof(Circuit));
        m_image.resize(storage_size(n) / sizeof(std::uint64_t));
    }

    Grid dispatch_grid(const Buffer &inputs, const Circuit &layout, std::uint32_t brains, std::uint32_t lanes)
    {
        const auto *jobs   = static_cast<const std::byte *>(inputs.host.get());
        const auto steps   = reinterpret_cast<const Job *>(jobs)->steps;
        std::uint32_t peak = 0;
        bool stimulated    = false;
        for (std::uint32_t i = 0; i < brains; ++i)
        {
            const auto *job = reinterpret_cast<const Job *>(jobs + i * layout.input_stride);
            peak            = std::max(peak, job->before.active);
            stimulated |= job->random != 0 || job->forced != 0;
        }

        if ((!peak && !stimulated) || (brains >= 32 && peak <= 16384))
        {
            return {steps, 0};
        }

        const auto cells = std::clamp(std::bit_ceil(peak), 4096u, 32768u);
        return {steps, cells / lanes};
    }

    void Batch::reserve(std::size_t size)
    {
        if (size <= m_capacity)
        {
            return;
        }

        const auto capacity = std::max(size, m_capacity * 2);
        const auto allocate = [&](std::size_t pitch)
        {
            const auto bytes = pitch * capacity;
            return m_driver->exchange(bytes);
        };

        auto incoming = allocate(m_layout.input_stride);
        m_outputs     = allocate(m_layout.output_stride);
        m_inputs      = std::move(incoming);
        m_capacity    = capacity;
    }

    void Batch::stage(Brain &brain, Resident &resident)
    {
        const auto &net  = brain.m_network;
        const auto bytes = m_image.size() * sizeof(std::uint64_t);
        auto memory      = m_driver->allocate(bytes, false);
        std::ranges::fill(m_image, 0);
        const auto packed = state(m_image.data(), m_layout.neurons);
        std::fill_n(packed.slot, m_layout.neurons, missing);
        std::ranges::copy(net.m_idle_g, packed.idle);
        std::ranges::copy(net.m_spike_counts, packed.counts);
        std::ranges::copy(net.m_counted, packed.counted);
        std::ranges::copy(net.m_step_spikes, packed.fired);

        auto active = net.m_active;
        std::ranges::sort(active, {}, [&](auto id) { return net.m_order[id]; });
        for (std::uint32_t i = 0; i < active.size(); ++i)
        {
            const auto id     = active[i];
            const auto from   = net.m_slot[id];
            const auto &block = net.m_blocks[from / Network::width];
            const auto lane   = from % Network::width;
            packed.cells[i]   = {id, static_cast<std::uint16_t>(block.refractory[lane]), 0, block.v[lane], block.g[lane]};
            packed.slot[id]   = i;
            packed.order[id]  = net.m_order[id];
            for (std::uint32_t k = 0; k < ring; ++k)
            {
                packed.delay[k * m_layout.neurons + id] = block.delay[k][lane];
                if (block.delay[k][lane] != 0.0f)
                {
                    packed.cells[i].pending |= static_cast<std::uint16_t>(1u << k);
                }
            }
        }

        m_driver->upload(memory.get(), m_image.data(), bytes);
        resident.storage = std::move(memory);
        resident.counts  = {net.m_next_order,
            net.m_total_spikes,
            net.active_count(),
            static_cast<std::uint32_t>(net.m_counted.size()),
            static_cast<std::uint32_t>(net.m_step_spikes.size()),
            0,
            0,
            0};
    }

    void Batch::materialize(Brain &brain, const Resident &resident)
    {
        if (!resident.storage)
        {
            return;
        }

        auto &net    = brain.m_network;
        const auto n = m_layout.neurons;
        m_driver->download(m_image.data(), resident.storage.get(), m_image.size() * sizeof(std::uint64_t));
        const auto packed = state(m_image.data(), n);
        const auto size   = resident.counts.active;
        net.m_next_order  = resident.counts.next_order;
        net.m_active.resize(size);
        net.m_blocks.clear();
        net.m_blocks.resize((size + Network::width - 1) / Network::width);
        std::copy_n(packed.slot, n, net.m_slot.begin());
        std::copy_n(packed.idle, n, net.m_idle_g.begin());
        std::copy_n(packed.counts, n, net.m_spike_counts.begin());
        net.m_counted.assign(packed.counted, packed.counted + resident.counts.counted);
        net.m_step_spikes.assign(packed.fired, packed.fired + resident.counts.last);

        for (std::uint32_t i = 0; i < size; ++i)
        {
            const auto &cell = packed.cells[i];
            const auto id    = cell.index;
            if (id >= n || packed.slot[id] != i)
            {
                throw std::runtime_error("invalid GPU cell index");
            }

            net.m_active[i]        = id;
            net.m_order[id]        = packed.order[id];
            auto &block            = net.m_blocks[i / Network::width];
            const auto lane        = i % Network::width;
            block.v[lane]          = cell.voltage;
            block.g[lane]          = cell.current;
            block.refractory[lane] = cell.refractory;

            for (std::uint32_t k = 0; k < ring; ++k)
            {
                block.delay[k][lane] = packed.delay[k * n + id];
            }
        }
    }

    void Batch::prepare(Slice &slice, std::uint32_t steps, std::size_t index)
    {
        auto &brain       = *slice.brain;
        auto &net         = brain.m_network;
        auto &memory      = brain.memory();
        const auto pulses = brain.prepare(slice.output, slice.observation, slice.stimulus, steps);
        auto *base        = static_cast<std::byte *>(m_inputs.host.get()) + index * m_layout.input_stride;
        auto *job         = reinterpret_cast<Job *>(base);
        auto *gains       = reinterpret_cast<float *>(job + 1);
        if (memory.engaged())
        {
            std::memcpy(gains, memory.gains().data(), sizeof(float) * m_layout.gains);
        }

        auto *drives       = reinterpret_cast<Drive *>(gains + m_layout.gains);
        std::uint32_t kept = 0;
        for (const auto id: net.m_stimulus_list)
        {
            const auto probability = net.m_stimulus_probability[id];
            if (probability > 0.0f)
            {
                net.m_stimulus_list[kept] = id;
                drives[kept++]            = {id, {.probability = probability}};
            }
            else
            {
                net.m_in_stimulus[id] = 0;
            }
        }

        net.m_stimulus_list.resize(kept);
        for (std::size_t i = 0; i < pulses.size(); ++i)
        {
            drives[kept + i] = {pulses[i].neuron, {.repeats = pulses[i].repeats}};
        }

        *job = {static_cast<std::uint64_t *>(slice.resident->storage.device),
            net.m_seed,
            net.step_index(),
            steps,
            kept,
            static_cast<std::uint32_t>(pulses.size()),
            static_cast<std::uint32_t>(memory.engaged()),
            slice.resident->counts};
    }

    void Batch::finish(Slice &slice, std::uint32_t steps, std::size_t index)
    {
        const auto *base     = static_cast<const std::byte *>(m_outputs.host.get()) + index * m_layout.output_stride;
        const auto &counters = *reinterpret_cast<const Counters *>(base);
        const auto *counts   = reinterpret_cast<const std::uint32_t *>(&counters + 1);
        auto &net            = slice.brain->m_network;
        if (counters.holes || counters.active > m_layout.neurons || counters.counted > m_layout.neurons || counters.last > m_layout.neurons ||
            counters.spikes < net.m_total_spikes || counters.next_order < slice.resident->counts.next_order)
        {
            throw std::runtime_error("invalid GPU activity counters");
        }

        slice.resident->counts = counters;
        net.m_step_index += steps;
        net.m_total_spikes = counters.spikes;
        for (std::size_t i = 0; i < m_readout.size(); ++i)
        {
            if (counts[i])
            {
                net.m_counted.push_back(m_readout[i]);
                net.m_spike_counts[m_readout[i]] = counts[i];
            }
        }

        slice.output = slice.brain->finish(slice.output, slice.stimulus.experience, steps);

        if (slice.output.flags & FBT_COMMAND_FLAG_DISCHARGED)
        {
            net.m_next_order = counters.next_order;
            *slice.resident = {};
        }
    }

    bool Batch::advance(std::span<Slice> slices, std::uint32_t steps, fbt_device &reading)
    {
        if (slices.empty())
        {
            return true;
        }

        const auto start = Clock::now();
        try
        {
            reserve(slices.size());
            for (auto &slice: slices)
            {
                if (!slice.resident->storage)
                {
                    stage(*slice.brain, *slice.resident);
                }
            }
        }
        catch (const std::bad_alloc &)
        {
            for (auto &slice: slices)
            {
                materialize(*slice.brain, *slice.resident);
                *slice.resident = {};
            }

            return false;
        }

        for (std::size_t i = 0; i < slices.size(); ++i)
        {
            prepare(slices[i], steps, i);
        }

        reading.batch      = static_cast<std::uint32_t>(slices.size());
        reading.prepare_ms = milliseconds(start);
        m_driver->execute(static_cast<const Circuit *>(m_connectome.device), m_inputs, m_outputs, m_layout, reading);

        const auto finish_start = Clock::now();
        for (std::size_t i = 0; i < slices.size(); ++i)
        {
            finish(slices[i], steps, i);
        }

        reading.finish_ms       = milliseconds(finish_start);
        reading.allocated_bytes = bytes();

        return true;
    }
}
