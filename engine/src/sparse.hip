#include "sparse_kernel.hpp"

namespace fbt::gpu
{
    struct WaveGroup
    {
        uint32_t lane;
        uint32_t width;

        FBT_DEVICE uint32_t pad(uint32_t count) const { return (count + 31) / 32 * 32; }
        FBT_DEVICE bool any(bool value) const { return __builtin_amdgcn_ballot_w32(value) != 0; }

        FBT_DEVICE void sync() const
        {
            __builtin_amdgcn_fence(__ATOMIC_RELEASE, "workgroup");
            __builtin_amdgcn_s_barrier();
            __builtin_amdgcn_fence(__ATOMIC_ACQUIRE, "workgroup");
        }

        FBT_DEVICE void add(int32_t &slot, int32_t amount) const { __atomic_fetch_add(&slot, amount, __ATOMIC_RELAXED); }

        FBT_DEVICE uint32_t merge(uint32_t &word, uint32_t bits) const
        {
            const auto before = __atomic_load_n(&word, __ATOMIC_RELAXED);

            return (before & bits) == bits ? before : __atomic_fetch_or(&word, bits, __ATOMIC_RELAXED);
        }

        FBT_DEVICE uint32_t reserve(uint32_t &length, uint32_t count) const
        {
            const auto index = lane & 31u;
            auto sum         = count;
            for (uint32_t distance = 1; distance < 32; distance *= 2)
            {
                const auto other = __builtin_amdgcn_ds_bpermute(static_cast<int>(((index - distance) & 31u) * 4), static_cast<int>(sum));
                sum += index >= distance ? static_cast<uint32_t>(other) : 0;
            }

            const auto total = __builtin_amdgcn_readlane(sum, 31);
            uint32_t place   = 0;
            if (total != 0 && index == 0)
            {
                place = __atomic_fetch_add(&length, total, __ATOMIC_RELAXED);
            }

            return __builtin_amdgcn_readfirstlane(place) + sum - count;
        }
    };

    FBT_DEVICE inline Kernel<WaveGroup> kernel_for(const Circuit *graph, const uint8_t *input, uint8_t *output, uint32_t width, uint32_t grid)
    {
        const auto brain = __builtin_amdgcn_workgroup_id_y();
        const auto lane  = width * __builtin_amdgcn_workgroup_id_x() + __builtin_amdgcn_workitem_id_x();
        const auto *job  = reinterpret_cast<const Job *>(input + brain * graph->input_stride);
        auto *count      = reinterpret_cast<Counters *>(output + brain * graph->output_stride);

        return {{lane, grid}, *graph, *job, *count};
    }
}

#define FBT_KERNEL(N, NAME) \
    extern "C" __attribute__((global, amdgpu_flat_work_group_size(N, N))) void fbt_##NAME##_##N( \
        const fbt::gpu::Circuit *graph, const uint8_t *input, uint8_t *output, uint32_t window)

#define FBT_WIDTH(N) \
    FBT_KERNEL(N, open) { fbt::gpu::kernel_for(graph, input, output, N, N).open(); } \
    FBT_KERNEL(N, advance) { fbt::gpu::kernel_for(graph, input, output, N, fbt::gpu::lanes).advance(window); } \
    FBT_KERNEL(N, deliver) { fbt::gpu::kernel_for(graph, input, output, N, fbt::gpu::lanes).deliver(window); } \
    FBT_KERNEL(N, settle) { fbt::gpu::kernel_for(graph, input, output, N, fbt::gpu::lanes).settle(); }

FBT_WIDTH(128)
FBT_WIDTH(256)
FBT_WIDTH(512)
FBT_WIDTH(1024)
