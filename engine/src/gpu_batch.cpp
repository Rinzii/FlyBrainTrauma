#include "gpu_batch.hpp"
#include "model.hpp"

#include <ccmath/math/basic/max.hpp>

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
            rows[i]          = {start, graph.sign[i] == 0 ? 0 : end - start, 0, graph.sign[i]};
            m_pieces += (rows[i].length + piece_edges - 1) / piece_edges;
            for (auto k = start; k < end; ++k)
            {
                edges[k] = graph.post_idx[k] | (static_cast<std::uint32_t>(graph.weight[k]) << neuron_bits);
            }
        }

        const auto append = [this](const auto &ids) { m_readout.insert(m_readout.end(), ids.begin(), ids.end()); };

        append(wiring.giant_fiber);
        append(wiring.mn9);
        std::size_t drives = 0;
        std::size_t pulses = 0;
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
                    if (const auto k = cell.edge[channel]; k != UINT32_MAX)
                    {
                        edges[k] |= (channel + 1) << 30;
                    }
                }
            }

            for (std::size_t side = 0; side < 2; ++side)
            {
                append(circuit.output[side]);
                append(circuit.dopamine[side]);
                pulses += MushroomBody::pattern + circuit.dopamine[side].size();
            }

            m_layout.gains = static_cast<std::uint32_t>(2 * circuit.cells.size());
        }

        std::ranges::sort(m_readout);
        m_readout.erase(std::unique(m_readout.begin(), m_readout.end()), m_readout.end());
        m_layout.model         = model::dynamics;
        m_layout.neurons       = n;
        m_layout.outputs       = static_cast<std::uint32_t>(m_readout.size());
        m_layout.input_stride  = stride(sizeof(Job) + sizeof(std::int32_t) * m_layout.gains + sizeof(Drive) * drives + sizeof(Pulse) * pulses);
        m_layout.output_stride = stride(sizeof(Counters) + sizeof(std::uint32_t) * m_readout.size());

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
    }

    void Batch::reserve(std::size_t size)
    {
        if (size <= m_capacity)
        {
            return;
        }

        const auto capacity = ccm::max(size, m_capacity * 2);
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
        const auto &net       = brain.m_network;
        const auto cells_size = net.m_cells.size() * sizeof(Cell);
        const auto lists_size = (2 * net.m_cells.size() + m_pieces) * sizeof(std::uint32_t);
        resident              = {m_driver->allocate(cells_size + lists_size, false), net.active_count(), 0};
        auto *memory          = static_cast<std::byte *>(resident.storage.get());
        m_driver->upload(memory, net.m_cells.data(), cells_size);
        if (resident.active != 0)
        {
            m_driver->upload(memory + cells_size, net.m_active.data(), resident.active * sizeof(std::uint32_t));
        }
    }

    void Batch::materialize(Brain &brain, const Resident &resident)
    {
        if (!resident.storage)
        {
            return;
        }

        auto &net = brain.m_network;
        m_driver->download(net.m_cells.data(), resident.storage.get(), net.m_cells.size() * sizeof(Cell));
        net.relist();
    }

    void Batch::prepare(Slice &slice, std::uint32_t steps, std::size_t index)
    {
        auto &brain       = *slice.brain;
        auto &net         = brain.m_network;
        auto &memory      = brain.memory();
        const auto pulses = brain.prepare(slice.output, slice.observation, slice.stimulus, steps);
        auto *base        = static_cast<std::byte *>(m_inputs.host.get()) + index * m_layout.input_stride;
        auto *job         = reinterpret_cast<Job *>(base);
        auto *gains       = reinterpret_cast<std::int32_t *>(job + 1);
        auto *drives      = reinterpret_cast<Drive *>(gains + m_layout.gains);
        net.drop_silent_stimuli();
        if (memory.engaged())
        {
            for (std::uint32_t i = 0; i < m_layout.gains; ++i)
            {
                gains[i] = memory.gain_units(i / 2, i % 2);
            }
        }

        for (const auto id: net.m_stimulus_list)
        {
            *drives++ = {id, net.m_stimulus_probability[id]};
        }

        std::ranges::copy(pulses, reinterpret_cast<Pulse *>(drives));

        *job = {static_cast<Cell *>(slice.resident->storage.device),
            net.m_seed,
            net.step_index(),
            steps / window_steps,
            static_cast<std::uint32_t>(net.m_stimulus_list.size()),
            static_cast<std::uint32_t>(pulses.size()),
            static_cast<std::uint32_t>(memory.engaged()),
            slice.resident->active,
            slice.resident->list};
    }

    void Batch::finish(Slice &slice, std::uint32_t steps, std::size_t index)
    {
        const auto *base     = static_cast<const std::byte *>(m_outputs.host.get()) + index * m_layout.output_stride;
        const auto &counters = *reinterpret_cast<const Counters *>(base);
        const auto *counts   = reinterpret_cast<const std::uint32_t *>(&counters + 1);
        auto &net            = slice.brain->m_network;
        if (counters.active > m_layout.neurons || counters.kept > counters.active)
        {
            throw std::runtime_error("invalid GPU activity counters");
        }

        slice.resident->active = counters.kept;
        slice.resident->list ^= 1u;
        net.m_step_index += steps;
        net.m_total_spikes += counters.spikes;
        for (std::size_t i = 0; i < m_readout.size(); ++i)
        {
            if (counts[i])
            {
                net.m_counted.push_back(m_readout[i]);
                net.m_spike_counts[m_readout[i]] = counts[i];
            }
        }

        slice.output = slice.brain->finish(slice.output, slice.stimulus.experience, steps);

        if (slice.output.cleared)
        {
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
