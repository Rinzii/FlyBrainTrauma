#include "sparse_kernel.hpp"

namespace fbt::gpu
{
    struct SimdGroup
    {
        uint32_t lane;
        uint32_t width;

        uint32_t pad(uint32_t count) const { return (count + 31) / 32 * 32; }
        bool any(bool value) const { return metal::simd_any(value); }
        void sync() const { metal::threadgroup_barrier(metal::mem_flags::mem_device); }

        void add(device int32_t &slot, int32_t amount) const
        {
            metal::atomic_fetch_add_explicit(reinterpret_cast<device metal::atomic_int *>(&slot), amount, metal::memory_order_relaxed);
        }

        uint32_t merge(device uint32_t &word, uint32_t bits) const
        {
            device auto *shared = reinterpret_cast<device metal::atomic_uint *>(&word);
            const auto before   = metal::atomic_load_explicit(shared, metal::memory_order_relaxed);

            return (before & bits) == bits ? before : metal::atomic_fetch_or_explicit(shared, bits, metal::memory_order_relaxed);
        }

        uint32_t reserve(device uint32_t &length, uint32_t count) const
        {
            const auto total = metal::simd_sum(count);
            uint32_t place   = 0;
            if (total != 0 && metal::simd_is_first())
            {
                place = metal::atomic_fetch_add_explicit(reinterpret_cast<device metal::atomic_uint *>(&length), total, metal::memory_order_relaxed);
            }

            return metal::simd_broadcast_first(place) + metal::simd_prefix_exclusive_sum(count);
        }
    };

    inline Kernel<SimdGroup> kernel_for(device const Circuit &graph, device const uint8_t *input, device uint8_t *output, uint32_t brain, SimdGroup group)
    {
        return {group, graph, *reinterpret_cast<device const Job *>(input + brain * graph.input_stride), *reinterpret_cast<device Counters *>(output + brain * graph.output_stride)};
    }

    [[host_name("fbt_open")]] kernel void fbt_open(device const Circuit &graph [[buffer(0)]],
                                                   device const uint8_t *input [[buffer(1)]],
                                                   device uint8_t *output [[buffer(2)]],
                                                   uint2 at [[thread_position_in_grid]],
                                                   uint2 grid [[threads_per_grid]])
    {
        kernel_for(graph, input, output, at.y, {at.x, grid.x}).open();
    }

    [[host_name("fbt_advance")]] kernel void fbt_advance(device const Circuit &graph [[buffer(0)]],
                                                         device const uint8_t *input [[buffer(1)]],
                                                         device uint8_t *output [[buffer(2)]],
                                                         device const uint32_t &window [[buffer(3)]],
                                                         uint2 at [[thread_position_in_grid]],
                                                         uint2 grid [[threads_per_grid]])
    {
        kernel_for(graph, input, output, at.y, {at.x, grid.x}).advance(window);
    }

    [[host_name("fbt_deliver")]] kernel void fbt_deliver(device const Circuit &graph [[buffer(0)]],
                                                         device const uint8_t *input [[buffer(1)]],
                                                         device uint8_t *output [[buffer(2)]],
                                                         device const uint32_t &window [[buffer(3)]],
                                                         uint2 at [[thread_position_in_grid]],
                                                         uint2 grid [[threads_per_grid]])
    {
        kernel_for(graph, input, output, at.y, {at.x, grid.x}).deliver(window);
    }

    [[host_name("fbt_settle")]] kernel void fbt_settle(device const Circuit &graph [[buffer(0)]],
                                                       device const uint8_t *input [[buffer(1)]],
                                                       device uint8_t *output [[buffer(2)]],
                                                       uint2 at [[thread_position_in_grid]],
                                                       uint2 grid [[threads_per_grid]])
    {
        kernel_for(graph, input, output, at.y, {at.x, grid.x}).settle();
    }
}
