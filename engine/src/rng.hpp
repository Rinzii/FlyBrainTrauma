#pragma once

#if defined(__METAL_VERSION__)
    #include <metal_stdlib>
#else
    #include <stdint.h>
#endif

#if defined(__HIP_DEVICE_COMPILE__)
    #pragma clang force_cuda_host_device begin
#endif

namespace fbt::rng
{
    enum : uint64_t
    {
        golden_gamma = 0x9e3779b97f4a7c15ull
    };

    // SplitMix64 finalizer.
    constexpr uint64_t mix64(uint64_t z)
    {
        z ^= z >> 30;
        z *= 0xbf58476d1ce4e5b9ull;
        z ^= z >> 27;
        z *= 0x94d049bb133111ebull;
        z ^= z >> 31;

        return z;
    }

    constexpr uint64_t step_key(uint64_t seed, uint64_t step) { return mix64(seed ^ mix64(step + golden_gamma)); }

    constexpr float uniform(uint64_t key, uint32_t neuron)
    {
        // The top 24 bits fit a float mantissa exactly.
        const uint64_t bits = mix64(key + (static_cast<uint64_t>(neuron) + 1) * golden_gamma) >> 40;
        return static_cast<float>(bits) * 0x1.0p-24f;
    }
}

#if defined(__HIP_DEVICE_COMPILE__)
    #pragma clang force_cuda_host_device end
#endif
