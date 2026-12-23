#include "sparse_kernel.hpp"

namespace fbt::gpu
{
    template<uint32_t Threads>
    struct WaveGroup
    {
        static constexpr uint32_t width = Threads;
        uint32_t lane;

        __attribute__((device, always_inline)) void sync() const
        {
            __builtin_amdgcn_fence(__ATOMIC_RELEASE, "workgroup");
            __builtin_amdgcn_s_barrier();
            __builtin_amdgcn_fence(__ATOMIC_ACQUIRE, "workgroup");
        }

        __attribute__((device, always_inline)) void sync_tile() const { sync(); }

        __attribute__((device, always_inline)) Prefix combine(uint32_t *sums, uint32_t before, uint32_t total) const
        {
            const auto wave = lane >> 5;
            sync();
            if ((lane & 31u) == 31)
            {
                sums[wave] = total;
            }

            sync();
            uint32_t all = 0;
            for (uint32_t i = 0; i < width / 32; ++i)
            {
                const auto part = sums[i];
                before += i < wave ? part : 0;
                all += part;
            }

            return {before, all};
        }

        __attribute__((device, always_inline)) Prefix flags(uint32_t *sums, bool a, bool b) const
        {
            const auto m = __builtin_amdgcn_ballot_w32(a);
            const auto n = __builtin_amdgcn_ballot_w32(b);
            const auto lower = (1u << (lane & 31u)) - 1u;
            const auto before = __builtin_popcount(m & lower) + (__builtin_popcount(n & lower) << 16);
            const auto total = __builtin_popcount(m) + (__builtin_popcount(n) << 16);

            return combine(sums, static_cast<uint32_t>(before), static_cast<uint32_t>(total));
        }

        __attribute__((device, always_inline)) Prefix scan(uint32_t *sums, uint32_t value) const
        {
            const auto index = lane & 31u;
            auto sum = value;
            for (uint32_t distance = 1; distance < 32; distance *= 2)
            {
                const auto other = __builtin_amdgcn_ds_bpermute(static_cast<int>(((index - distance) & 31u) * 4), static_cast<int>(sum));
                sum += index >= distance ? static_cast<uint32_t>(other) : 0;
            }

            return combine(sums, sum - value, sum);
        }
    };

    template<uint32_t Width, Pass pass>
    __attribute__((device, always_inline)) void batch(const Circuit *graph, const uint8_t *input, uint8_t *output)
    {
        __attribute__((shared)) Scratch<Width> tile;
        const uint32_t index = __builtin_amdgcn_workgroup_id_x();
        const uint32_t lane = __builtin_amdgcn_workitem_id_x();
        const auto *job = reinterpret_cast<const Job *>(input + graph->input_stride * index);
        const auto *gains = reinterpret_cast<const float *>(job + 1);
        const auto *drives = reinterpret_cast<const Drive *>(gains + graph->gains);
        auto *counters = reinterpret_cast<Counters *>(output + graph->output_stride * index);
        Kernel<WaveGroup<Width>> kernel{{lane}, tile, *graph, state(job->storage, graph->neurons), job->plastic ? gains : nullptr, pass == Pass::Step ? *counters : job->before};
        auto *readings = reinterpret_cast<uint32_t *>(counters + 1);
        if constexpr (pass == Pass::Start)
        {
            kernel.start(*job, drives);
        }
        else if constexpr (pass == Pass::Step)
        {
            kernel.step(*job, drives, readings);
        }
        else
        {
            kernel.run(*job, drives, readings);
        }

        if (lane == 0)
        {
            *counters = kernel.count;
        }
    }
}

#define FBT_PASS(N, NAME, STAGE) \
extern "C" __attribute__((global, amdgpu_flat_work_group_size(N, N))) void fbt_##NAME##_##N(const fbt::gpu::Circuit *graph, const uint8_t *input, uint8_t *output) \
{ \
    fbt::gpu::batch<N, fbt::gpu::Pass::STAGE>(graph, input, output); \
}

#define FBT_BATCH(N) \
    FBT_PASS(N, sparse, Sparse) \
    FBT_PASS(N, start, Start) \
    FBT_PASS(N, step, Step)

FBT_BATCH(128)
FBT_BATCH(256)
FBT_BATCH(512)
FBT_BATCH(1024)

extern "C" __attribute__((global, amdgpu_flat_work_group_size(256, 256))) void fbt_integrate(
    const fbt::gpu::Circuit *graph, const uint8_t *input, const uint8_t *output, uint32_t stride)
{
    using namespace fbt::gpu;
    const auto index = __builtin_amdgcn_workgroup_id_y();
    const auto thread_id = 256 * __builtin_amdgcn_workgroup_id_x() + __builtin_amdgcn_workitem_id_x();
    const auto *job = reinterpret_cast<const Job *>(input + graph->input_stride * index);
    const auto *counters = reinterpret_cast<const Counters *>(output + graph->output_stride * index);
    const auto in = static_cast<uint32_t>((job->step + counters->offset) % ring);
    Integration{*graph, state(job->storage, graph->neurons)}.sweep(thread_id, stride, counters->active, in);
}
