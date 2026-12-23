#pragma once

#include "gpu_layout.hpp"
#include "rng.hpp"

#if defined(__HIP_DEVICE_COMPILE__)
    #define FBT_DEVICE __attribute__((device, always_inline))
#else
    #define FBT_DEVICE
#endif

namespace fbt::gpu
{
    FBT_DEVICE inline float decay_current(float current, float input, float decay, bool refractory)
    {
        const auto bits      = __builtin_bit_cast(uint32_t, current);
        const auto magnitude = bits & 0x7fffffffu;
        if (magnitude - 1u < 0xffffffu && input == 0.0f)
        {
            if (refractory)
            {
                return current;
            }

            const auto mantissa = (__builtin_bit_cast(uint32_t, decay) & 0x7fffffu) | 0x800000u;
            const auto product  = static_cast<uint64_t>(magnitude) * mantissa;
            const auto rounded  = static_cast<uint32_t>((product + 0x7fffffu + ((product >> 24) & 1u)) >> 24);
            return __builtin_bit_cast(float, (bits & 0x80000000u) | rounded);
        }

        const float sum = current + input;
        return refractory ? sum : sum * decay;
    }

    struct Prefix
    {
        uint32_t before;
        uint32_t total;
    };

    struct Bucket
    {
#if defined(__METAL_VERSION__)
        metal::atomic_uint head;

        void clear() threadgroup { metal::atomic_store_explicit(&head, missing, metal::memory_order_relaxed); }
        uint32_t first() threadgroup { return metal::atomic_load_explicit(&head, metal::memory_order_relaxed); }
        uint32_t push(uint32_t lane) threadgroup { return metal::atomic_exchange_explicit(&head, lane, metal::memory_order_relaxed); }
#else
        uint32_t head;

        FBT_DEVICE void clear() { head = missing; }
        FBT_DEVICE uint32_t first() const { return head; }
        FBT_DEVICE uint32_t push(uint32_t lane) { return __atomic_exchange_n(&head, lane, __ATOMIC_RELAXED); }
#endif
    };

    template<uint32_t Width>
    struct Scratch
    {
        uint32_t limits[Width];
        Bucket buckets[Width];
        uint32_t link[Width];
        uint32_t target[Width];
        float jump[Width];
#if defined(__METAL_VERSION__) || defined(__HIP_DEVICE_COMPILE__)
        uint32_t sums[Width / 32];
#else
        uint32_t sums[Width];
#endif
    };

    enum class Event : uint32_t
    {
        None,
        Spike,
        Retire
    };

    struct Integration
    {
        FBT_GLOBAL const Circuit &graph;
        State net;

        FBT_DEVICE Event update(FBT_LOCAL Cell &cell, uint32_t in)
        {
            float incoming = 0;
            if ((cell.pending & (1u << in)) != 0)
            {
                FBT_GLOBAL auto &slot = net.delay[in * graph.neurons + cell.index];
                incoming              = slot;
                slot                  = 0;
                cell.pending &= static_cast<uint16_t>(~(1u << in));
            }

            const float g         = cell.current + incoming;
            const bool refractory = cell.refractory != 0;
            cell.refractory -= static_cast<uint16_t>(refractory);
            cell.current = decay_current(cell.current, incoming, graph.synaptic_decay, refractory);

            cell.voltage = refractory ? graph.reset : graph.rest + (cell.voltage - graph.rest) * graph.membrane_decay + g * graph.coupling;

            if (cell.voltage >= graph.threshold)
            {
                cell.voltage    = graph.reset;
                cell.current    = 0;
                cell.refractory = static_cast<uint16_t>(graph.refractory - 1);
                return Event::Spike;
            }

            if (!refractory && cell.pending == 0 && __builtin_fabsf(cell.voltage - graph.rest) <= graph.epsilon &&
                __builtin_fabsf(cell.current) <= graph.epsilon)
            {
                net.idle[cell.index] = cell.current;
                net.slot[cell.index] = missing;
                cell.index           = missing;
                return Event::Retire;
            }

            return Event::None;
        }

        FBT_DEVICE Event advance(uint32_t index, uint32_t in)
        {
            auto cell = net.cells[index];
            if (cell.index == missing)
            {
                return Event::None;
            }

            const auto event = update(cell, in);
            net.cells[index] = cell;
            return event;
        }

        FBT_DEVICE void sweep(uint32_t thread_id, uint32_t stride, uint32_t active, uint32_t in)
        {
#if defined(__METAL_VERSION__) || defined(__HIP_DEVICE_COMPILE__)
            const auto lane = thread_id % 32;
            for (auto base = thread_id - lane; base < active; base += stride)
            {
                const auto index = base + lane;
                const auto event = index < active ? advance(index, in) : Event::None;
    #if defined(__METAL_VERSION__)
                const auto retired = static_cast<uint32_t>(static_cast<metal::simd_vote::vote_t>(metal::simd_ballot(event == Event::Retire)));
                const auto spiked  = static_cast<uint32_t>(static_cast<metal::simd_vote::vote_t>(metal::simd_ballot(event == Event::Spike)));
    #elif defined(__HIP_DEVICE_COMPILE__)
                const auto retired = __builtin_amdgcn_ballot_w32(event == Event::Retire);
                const auto spiked  = __builtin_amdgcn_ballot_w32(event == Event::Spike);
    #endif
                if (lane == 0)
                {
                    net.events[base / 32] = {retired, spiked};
                }
            }
#else
            for (auto base = thread_id; base < active; base += stride)
            {
                Events events{};
                for (uint32_t lane = 0; lane < 32 && base + lane < active; ++lane)
                {
                    const auto event = advance(base + lane, in);
                    events.retire |= static_cast<uint32_t>(event == Event::Retire) << lane;
                    events.fire |= static_cast<uint32_t>(event == Event::Spike) << lane;
                }

                net.events[base / 32] = events;
            }
#endif
        }
    };

    template<class Group>
    struct Kernel
    {
        static FBT_CONSTANT uint32_t width = Group::width;
        Group group;
        FBT_SHARED Scratch<width> &tile;
        FBT_GLOBAL const Circuit &graph;
        State net;
        FBT_GLOBAL const float *gains;
        Counters count;

        FBT_DEVICE void deliver(uint32_t base, uint32_t sources, uint32_t edges, uint32_t out, bool external)
        {
            const uint32_t lane = group.lane;
            const bool valid    = edges > lane;
            uint32_t target     = missing;
            float increment     = 0;
            if (valid)
            {
                uint32_t lo = 0;
                uint32_t hi = sources;
                while (lo < hi)
                {
                    const auto mid = lo + (hi - lo) / 2;
                    if (tile.limits[mid] <= lane + base)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                const auto origin = net.fired[lo];
                const auto row    = graph.rows[origin];
                const auto offset = lane + base - (lo == 0 ? 0 : tile.limits[lo - 1]);
                if (external && offset == row.length)
                {
                    target = origin;
                }
                else
                {
                    const auto packed  = graph.edges[row.begin + offset];
                    target             = packed & target_mask;
                    increment          = row.scale * static_cast<float>((packed >> neuron_bits) & weight_mask);
                    const auto channel = packed >> 30;
                    if (channel != 0 && gains)
                    {
                        increment *= gains[row.gain + channel - 1];
                    }
                }
            }

            tile.buckets[lane].clear();
            tile.target[lane] = target;
            tile.jump[lane]   = increment;
            group.sync_tile();

            const uint32_t bucket = target & (width - 1);
            if (valid)
            {
                tile.link[lane] = tile.buckets[bucket].push(lane);
            }

            group.sync_tile();
            bool first    = valid;
            uint32_t next = missing;
            if (valid)
            {
                for (auto i = tile.buckets[bucket].first(); i != missing; i = tile.link[i])
                {
                    if (tile.target[i] == target)
                    {
                        first &= i >= lane;
                        if (i > lane && i < next)
                        {
                            next = i;
                        }
                    }
                }
            }

            const auto previous   = first ? net.slot[target] : missing;
            const bool activate   = first && previous == missing;
            const auto allocation = group.flags(tile.sums, activate, false);
            tile.link[lane]       = next;
            group.sync_tile();

            if (first)
            {
                const auto slot = activate ? count.active + allocation.before : previous;
                if (activate)
                {
                    net.order[target] = count.next_order + allocation.before;
                    net.slot[target]  = slot;
                    net.cells[slot]   = {target, 0, 0, graph.rest, net.idle[target]};
                }

                FBT_GLOBAL auto &pending = net.delay[out * graph.neurons + target];
                float sum      = pending + increment;

                while (next != missing)
                {
                    sum += tile.jump[next];
                    next = tile.link[next];
                }

                pending = sum;
                auto mask               = net.cells[slot].pending;
                net.cells[slot].pending = static_cast<uint16_t>(sum != 0 ? mask | (1u << out) : mask & ~(1u << out));
            }

            count.active += allocation.total;
            count.next_order += allocation.total;
            group.sync();
        }

        FBT_DEVICE void propagate(uint32_t start, uint32_t out, bool external)
        {
            const uint32_t lane = group.lane;
            count.spikes += count.last - start;
            FBT_GLOBAL auto *all = net.fired;
            for (uint32_t begin = start; begin < count.last; begin += width)
            {
                net.fired          = all + begin;
                const auto sources = count.last - begin < width ? count.last - begin : width;
                const auto neuron  = lane < sources ? net.fired[lane] : missing;
                const bool fresh   = lane < sources && net.counts[neuron]++ == 0;
                const auto events  = group.flags(tile.sums, fresh, false);
                if (fresh)
                {
                    net.counted[count.counted + events.before] = neuron;
                }

                count.counted += events.total;
                const auto extent  = lane < sources ? graph.rows[neuron].length + static_cast<uint32_t>(external) : 0;
                const auto offsets = group.scan(tile.sums, extent);
                tile.limits[lane]  = offsets.before + extent;
                group.sync();

                for (uint32_t offset = 0; offset < offsets.total; offset += width)
                {
                    deliver(offset, sources, offsets.total - offset, out, external);
                }

                if (external && lane < sources)
                {
                    FBT_GLOBAL auto &cell = net.cells[net.slot[neuron]];
                    cell.voltage    = graph.reset;
                    cell.refractory       = static_cast<uint16_t>(graph.refractory);
                }

                group.sync();
            }

            net.fired = all;
        }

        FBT_DEVICE void compact()
        {
            uint32_t survivors = 0;
            for (uint32_t base = 0; base < count.active; base += width)
            {
                const auto index = base + group.lane;
                const auto cell     = index < count.active ? net.cells[index] : Cell{missing, 0, 0, 0, 0};
                const auto occupied = cell.index != missing;
                const auto ranks    = group.flags(tile.sums, occupied, false);
                const auto to       = survivors + ranks.before;
                if (occupied && to != index)
                {
                    net.cells[to]        = cell;
                    net.slot[cell.index] = to;
                }

                survivors += ranks.total;
            }

            count.active = survivors;
            count.holes  = 0;
            group.sync();
        }

        FBT_DEVICE void collect(bool last)
        {
            const auto waves = (count.active + 31) / 32;
            for (uint32_t base = 0; base < waves; base += width)
            {
                const auto wave  = base + group.lane;
                auto events      = wave < waves ? net.events[wave] : Events{};
                const auto ranks = group.scan(
                    tile.sums, static_cast<uint32_t>(__builtin_popcount(events.retire)) | (static_cast<uint32_t>(__builtin_popcount(events.fire)) << 16));
                auto output = count.last + (ranks.before >> 16);
                while (events.fire != 0)
                {
                    const auto lane     = static_cast<uint32_t>(__builtin_ctz(events.fire));
                    net.fired[output++] = net.cells[wave * 32 + lane].index;
                    events.fire &= events.fire - 1;
                }

                count.holes += ranks.total & 65535u;
                count.last += ranks.total >> 16;
            }

            group.sync();
            if (count.holes > spare_slots || (last && count.holes != 0))
            {
                compact();
            }
        }

        FBT_DEVICE void clear_counts()
        {
            const auto lane = group.lane;
            for (auto i = lane; i < count.counted; i += width)
            {
                net.counts[net.counted[i]] = 0;
            }

            count.counted = 0;
            count.last    = 0;
            group.sync();
            count.offset = 0;
        }

        FBT_DEVICE void stimulate(FBT_GLOBAL const Job &job, FBT_GLOBAL const Drive *drives)
        {
            const auto offset = count.offset;
            const auto lane   = group.lane;
            const auto step   = job.step + offset;
            const auto out    = static_cast<uint32_t>((step + graph.delay) % ring);
            const auto key    = rng::step_key(job.seed, step);
            const auto length = job.random + (offset % 8 == 0 ? job.forced : 0);
            count.last        = 0;

            for (uint32_t begin = 0; begin < length; begin += width)
            {
                const auto i = begin + lane;
                bool emit    = false;
                if (i < length)
                {
                    emit = i < job.random ? rng::uniform(key, drives[i].neuron) < drives[i].probability : offset / 8 < drives[i].repeats;
                }

                const auto ranks = group.flags(tile.sums, emit, false);
                if (emit)
                {
                    net.fired[count.last + ranks.before] = drives[i].neuron;
                }

                count.last += ranks.total;
            }

            if (count.last)
            {
                group.sync();
                propagate(0, out, true);
            }
        }

        FBT_DEVICE void readout(FBT_GLOBAL uint32_t *readings)
        {
            for (auto i = group.lane; i < graph.outputs; i += width)
            {
                readings[i] = net.counts[graph.readout[i]];
            }
        }

        FBT_DEVICE void start(FBT_GLOBAL const Job &job, FBT_GLOBAL const Drive *drives)
        {
            clear_counts();
            stimulate(job, drives);
        }

        FBT_DEVICE void step(FBT_GLOBAL const Job &job, FBT_GLOBAL const Drive *drives, FBT_GLOBAL uint32_t *readings)
        {
            const auto forced = count.last;
            const auto out    = static_cast<uint32_t>((job.step + count.offset + graph.delay) % ring);
            ++count.offset;
            collect(count.offset == job.steps);
            if (count.last != forced)
            {
                propagate(forced, out, false);
            }

            if (count.offset < job.steps)
            {
                stimulate(job, drives);
            }
            else
            {
                readout(readings);
            }
        }

        FBT_DEVICE void integrate(uint32_t in)
        {
            uint32_t survivors = 0;
            for (uint32_t base = 0; base < count.active; base += width)
            {
                const auto index = base + group.lane;
                const bool valid = index < count.active;
                Cell cell{};
                auto event = Event::None;
                if (valid)
                {
                    cell  = net.cells[index];
                    event = Integration{graph, net}.update(cell, in);
                }

                const auto ranks = group.flags(tile.sums, valid && event != Event::Retire, event == Event::Spike);
                if (valid && event != Event::Retire)
                {
                    const auto to = survivors + (ranks.before & 65535u);
                    net.cells[to] = cell;
                    if (to != index)
                    {
                        net.slot[cell.index] = to;
                    }

                    if (event == Event::Spike)
                    {
                        net.fired[count.last + (ranks.before >> 16)] = cell.index;
                    }
                }

                survivors += ranks.total & 65535u;
                count.last += ranks.total >> 16;
            }

            count.active = survivors;
            group.sync();
        }

        FBT_DEVICE void run(FBT_GLOBAL const Job &job, FBT_GLOBAL const Drive *drives, FBT_GLOBAL uint32_t *readings)
        {
            clear_counts();
            for (; count.offset < job.steps; ++count.offset)
            {
                if (count.active == 0 && job.random == 0 && job.forced == 0)
                {
                    break;
                }

                stimulate(job, drives);
                const auto forced = count.last;
                const auto now    = job.step + count.offset;
                integrate(static_cast<uint32_t>(now % ring));
                if (count.last != forced)
                {
                    propagate(forced, static_cast<uint32_t>((now + graph.delay) % ring), false);
                }
            }

            readout(readings);
        }
    };
}

#undef FBT_DEVICE
