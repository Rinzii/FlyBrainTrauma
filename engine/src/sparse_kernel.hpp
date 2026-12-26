#pragma once

#include "gpu_layout.hpp"

namespace fbt::gpu
{
    template<class Group>
    struct Kernel
    {
        Group group;
        FBT_GLOBAL const Circuit &graph;
        FBT_GLOBAL const Job &job;
        FBT_GLOBAL Counters &count;

        FBT_DEVICE void open()
        {
            if (group.lane == 0)
            {
                count.spikes    = 0;
                count.active    = job.active;
                count.kept      = 0;
                count.queued[0] = 0;
                count.queued[1] = 0;
            }

            group.sync();
            stimulate(0);
        }

        FBT_DEVICE void advance(uint32_t window)
        {
            const auto total              = count.active;
            FBT_GLOBAL const auto *active = list(job.list);
            for (auto i = group.lane; i < group.pad(total); i += group.width)
            {
                uint32_t neuron = 0;
                uint32_t fired  = 0;
                if (i < total)
                {
                    neuron    = active[i];
                    Cell cell = job.cells[neuron];
                    fired     = fbt::advance(cell, graph.model);
                    cell.spikes += static_cast<uint32_t>(__builtin_popcount(fired));
                    job.cells[neuron] = cell;
                }

                if (group.any(fired != 0))
                {
                    enqueue(neuron, fired, window);
                }
            }
        }

        FBT_DEVICE void deliver(uint32_t window)
        {
            const auto total             = count.queued[window % 2] * piece_edges;
            FBT_GLOBAL const auto *queue = list(2);
            for (auto i = group.lane; i < group.pad(total); i += group.width)
            {
                uint32_t target = 0;
                bool arrived    = false;
                if (i < total)
                {
                    const auto packed = queue[i / piece_edges];
                    const auto row    = graph.rows[packed & target_mask];
                    const auto edge   = (packed >> piece_shift) * piece_edges + i % piece_edges;
                    arrived           = edge < row.length;
                    if (arrived)
                    {
                        const auto synapse = graph.edges[row.begin + edge];
                        target             = synapse & target_mask;
                        receive(job.cells[target], packed >> neuron_bits, strength(row, synapse));
                    }
                }

                wake(target, arrived ? listed_bit : 0);
            }

            if (group.lane == 0)
            {
                // Other groups may still be reading this window's count.
                count.queued[(window + 1) % 2] = 0;
            }

            if (window + 1 < job.windows)
            {
                stimulate(window + 1);
            }
            else
            {
                readout();
            }
        }

        FBT_DEVICE void settle()
        {
            const auto total              = count.active;
            FBT_GLOBAL const auto *active = list(job.list);
            for (auto i = group.lane; i < group.pad(total); i += group.width)
            {
                uint32_t neuron = 0;
                bool restless   = false;
                if (i < total)
                {
                    neuron            = active[i];
                    Cell cell         = job.cells[neuron];
                    restless          = !fbt::settle(cell, graph.model);
                    job.cells[neuron] = cell;
                }

                append(list(job.list ^ 1u), count.kept, neuron, restless);
            }
        }

    private:
        FBT_DEVICE FBT_GLOBAL uint32_t *list(uint32_t index) const
        {
            return reinterpret_cast<FBT_GLOBAL uint32_t *>(job.cells + graph.neurons) + index * graph.neurons;
        }

        FBT_DEVICE FBT_GLOBAL const int32_t *gains() const { return reinterpret_cast<FBT_GLOBAL const int32_t *>(&job + 1); }
        FBT_DEVICE FBT_GLOBAL const Drive *drives() const { return reinterpret_cast<FBT_GLOBAL const Drive *>(gains() + graph.gains); }
        FBT_DEVICE FBT_GLOBAL const Pulse *pulses() const { return reinterpret_cast<FBT_GLOBAL const Pulse *>(drives() + job.drives); }

        FBT_DEVICE void append(FBT_GLOBAL uint32_t *to, FBT_GLOBAL uint32_t &length, uint32_t neuron, bool wanted) const
        {
            const auto place = group.reserve(length, wanted ? 1 : 0);
            if (wanted)
            {
                to[place] = neuron;
            }
        }

        FBT_DEVICE void wake(uint32_t neuron, uint32_t bits) const
        {
            const bool fresh = bits != 0 && (group.merge(job.cells[neuron].state, bits) & listed_bit) == 0;
            append(list(job.list), count.active, neuron, fresh);
        }

        FBT_DEVICE void stimulate(uint32_t window) const
        {
            const auto total = job.drives + job.pulses;
            for (auto i = group.lane; i < group.pad(total); i += group.width)
            {
                uint32_t neuron = 0;
                uint32_t steps  = 0;
                if (i < job.drives)
                {
                    const Drive drive = drives()[i];
                    neuron            = drive.neuron;
                    steps             = forced_steps(drive, job.seed, job.step + window * window_steps);
                }
                else if (i < total)
                {
                    const Pulse pulse = pulses()[i - job.drives];
                    neuron            = pulse.neuron;
                    steps             = forced_steps(pulse, window);
                }

                wake(neuron, steps != 0 ? listed_bit | (steps << forced_shift) : 0);
            }
        }

        FBT_DEVICE void enqueue(uint32_t neuron, uint32_t fired, uint32_t window) const
        {
            const auto pieces = fired != 0 ? (graph.rows[neuron].length + piece_edges - 1) / piece_edges : 0;
            const auto place  = group.reserve(count.queued[window % 2], pieces);
            group.reserve(count.spikes, static_cast<uint32_t>(__builtin_popcount(fired)));
            for (uint32_t piece = 0; piece < pieces; ++piece)
            {
                list(2)[place + piece] = neuron | (fired << neuron_bits) | (piece << piece_shift);
            }
        }

        FBT_DEVICE int32_t strength(Row row, uint32_t synapse) const
        {
            const auto channel = synapse >> 30;
            const auto units   = channel != 0 && job.plastic != 0 ? gains()[row.gain + channel - 1] : whole_synapse;

            return row.sign * static_cast<int32_t>((synapse >> neuron_bits) & weight_mask) * units;
        }

        FBT_DEVICE void receive(FBT_GLOBAL Cell &cell, uint32_t steps, int32_t amount) const
        {
            for (uint32_t k = 0; k < window_steps; ++k)
            {
                if ((steps >> k) & 1u)
                {
                    group.add(cell.input[k], amount);
                }
            }
        }

        FBT_DEVICE void readout() const
        {
            FBT_GLOBAL auto *readings = reinterpret_cast<FBT_GLOBAL uint32_t *>(&count + 1);
            for (auto i = group.lane; i < graph.outputs; i += group.width)
            {
                readings[i] = job.cells[graph.readout[i]].spikes;
            }
        }
    };
}
