#include "sparse_kernel.hpp"

namespace fbt::gpu
{
    template<uint32_t Threads>
    struct SimdGroup
    {
        static constant constexpr uint32_t width = Threads;
        uint32_t lane;

        void sync() const
        {
            metal::threadgroup_barrier(metal::mem_flags::mem_threadgroup | metal::mem_flags::mem_device);
        }

        void sync_tile() const
        {
            metal::threadgroup_barrier(metal::mem_flags::mem_threadgroup);
        }

        Prefix scan(threadgroup uint32_t *sums, uint32_t value) const
        {
            const auto prefix = metal::simd_prefix_inclusive_sum(value);
            const auto group = lane / 32;
            sync();

            if (lane % 32 == 31)
            {
                sums[group] = prefix;
            }

            sync_tile();
            const auto index = lane % 32;
            const auto subtotal = metal::simd_prefix_inclusive_sum(index < width / 32 ? sums[index] : 0u);
            const auto previous = metal::simd_shuffle(subtotal, static_cast<ushort>((group + 31) % 32));
            const auto total = metal::simd_broadcast(subtotal, 31);
            return {prefix - value + (group == 0 ? 0 : previous), total};
        }

        Prefix flags(threadgroup uint32_t *sums, bool a, bool b) const
        {
            return scan(sums, static_cast<uint32_t>(a) | (static_cast<uint32_t>(b) << 16));
        }
    };

    template<uint32_t Width, Pass pass>
    kernel void advance(device const Circuit &graph [[buffer(0)]],
                        device const uint8_t *input [[buffer(1)]],
                        device uint8_t *output [[buffer(2)]],
                        uint32_t index [[threadgroup_position_in_grid]],
                        uint32_t lane [[thread_index_in_threadgroup]])
    {
        threadgroup Scratch<Width> tile;
        const device auto *job = reinterpret_cast<device const Job *>(input + index * graph.input_stride);
        const device auto *gains = reinterpret_cast<device const float *>(job + 1);
        const device auto *drives = reinterpret_cast<device const Drive *>(gains + graph.gains);
        device auto *counters = reinterpret_cast<device Counters *>(output + index * graph.output_stride);

        Kernel<SimdGroup<Width>> brain{{lane}, tile, graph, state(job->storage, graph.neurons), job->plastic ? gains : nullptr, pass == Pass::Step ? *counters : job->before};
        device auto *readings = reinterpret_cast<device uint32_t *>(counters + 1);
        if constexpr (pass == Pass::Start)
        {
            brain.start(*job, drives);
        }
        else if constexpr (pass == Pass::Step)
        {
            brain.step(*job, drives, readings);
        }
        else
        {
            brain.run(*job, drives, readings);
        }

        if (lane == 0)
        {
            *counters = brain.count;
        }
    }

    [[host_name("fbt_integrate")]] kernel void fbt_integrate(device const Circuit &graph [[buffer(0)]],
                              device const uint8_t *input [[buffer(1)]],
                              device const uint8_t *output [[buffer(2)]],
                              uint2 tid [[thread_position_in_grid]],
                              uint2 size [[threads_per_grid]])
    {
        const device auto *job = reinterpret_cast<device const Job *>(input + tid.y * graph.input_stride);
        const device auto *counters = reinterpret_cast<device const Counters *>(output + tid.y * graph.output_stride);
        const auto in = static_cast<uint32_t>((job->step + counters->offset) % ring);
        Integration{graph, state(job->storage, graph.neurons)}.sweep(tid.x, size.x, counters->active, in);
    }

#define FBT_PASS(N, NAME, STAGE) \
    template [[host_name("fbt_" #NAME "_" #N)]] kernel void advance<N, Pass::STAGE>(device const Circuit &, device const uint8_t *, device uint8_t *, uint32_t, uint32_t);

#define FBT_WIDTH(N) \
    FBT_PASS(N, sparse, Sparse) \
    FBT_PASS(N, start, Start) \
    FBT_PASS(N, step, Step)

    FBT_WIDTH(128)
    FBT_WIDTH(256)
    FBT_WIDTH(512)
    FBT_WIDTH(1024)
}
