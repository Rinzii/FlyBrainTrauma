#pragma once

#if defined(__METAL_VERSION__)
    #include <metal_stdlib>
    #define FBT_GLOBAL device
    #define FBT_LOCAL thread
    #define FBT_SHARED threadgroup
    #define FBT_CONSTANT constant constexpr
#else
    #include <stdint.h>
    #define FBT_GLOBAL
    #define FBT_LOCAL
    #define FBT_SHARED
    #define FBT_CONSTANT constexpr
#endif

namespace fbt::gpu
{
    FBT_CONSTANT uint32_t missing     = ~0u;
    FBT_CONSTANT uint32_t neuron_bits = 18;
    FBT_CONSTANT uint32_t target_mask = (1u << neuron_bits) - 1;
    FBT_CONSTANT uint32_t weight_mask = (1u << 12) - 1;
    FBT_CONSTANT uint32_t ring        = 5;

    struct Row
    {
        uint32_t begin;
        uint32_t length;
        uint32_t gain;
        float scale;
    };

    struct Circuit
    {
        FBT_GLOBAL const Row *rows;
        FBT_GLOBAL const uint32_t *edges;
        FBT_GLOBAL const uint32_t *readout;
        uint32_t neurons;
        uint32_t outputs;
        uint32_t gains;
        uint32_t input_stride;
        uint32_t output_stride;
        uint32_t delay;
        uint32_t refractory;
        float rest;
        float reset;
        float threshold;
        float epsilon;
        float membrane_decay;
        float synaptic_decay;
        float coupling;
    };

    struct Cell
    {
        uint32_t index;
        uint16_t refractory;
        uint16_t pending;
        float voltage;
        float current;
    };

    struct Drive
    {
        uint32_t neuron;
        union
        {
            float probability;
            uint32_t repeats;
        };
    };

    struct Counters
    {
        uint64_t next_order;
        uint64_t spikes;
        uint32_t active;
        uint32_t counted;
        uint32_t last;
        uint32_t holes;
        uint32_t offset;
        uint32_t reserved;
    };

    struct Job
    {
        FBT_GLOBAL uint64_t *storage;
        uint64_t seed;
        uint64_t step;
        uint32_t steps;
        uint32_t random;
        uint32_t forced;
        uint32_t plastic;
        Counters before;
    };

    enum class Pass
    {
        Sparse,
        Start,
        Step
    };

    struct Events
    {
        uint32_t retire;
        uint32_t fire;
    };

    FBT_CONSTANT uint32_t spare_slots = 4096;

    struct State
    {
        FBT_GLOBAL uint64_t *order;
        FBT_GLOBAL Cell *cells;
        FBT_GLOBAL float *delay;
        FBT_GLOBAL float *idle;
        FBT_GLOBAL uint32_t *slot;
        FBT_GLOBAL uint32_t *counts;
        FBT_GLOBAL uint32_t *counted;
        FBT_GLOBAL uint32_t *fired;
        FBT_GLOBAL Events *events;
    };

#if defined(__HIP_DEVICE_COMPILE__)
    __attribute__((device))
#endif
    inline State state(FBT_GLOBAL uint64_t *storage, uint32_t n)
    {
        FBT_GLOBAL auto *cells = reinterpret_cast<FBT_GLOBAL Cell *>(storage + n);
        FBT_GLOBAL auto *delay = reinterpret_cast<FBT_GLOBAL float *>(cells + n + spare_slots);
        FBT_GLOBAL auto *idle  = delay + ring * n;
        FBT_GLOBAL auto *slot  = reinterpret_cast<FBT_GLOBAL uint32_t *>(idle + n);

        FBT_GLOBAL auto *events = reinterpret_cast<FBT_GLOBAL Events *>(slot + 4 * n);
        return {storage, cells, delay, idle, slot, slot + n, slot + 2 * n, slot + 3 * n, events};
    }

    FBT_CONSTANT uint64_t bytes_per_cell = sizeof(uint64_t) + sizeof(Cell) + (ring + 1) * sizeof(float) + 4 * sizeof(uint32_t);

#if !defined(__METAL_VERSION__) && !defined(__HIP_DEVICE_COMPILE__)
    constexpr uint64_t storage_size(uint32_t neurons)
    {
        return neurons * bytes_per_cell + spare_slots * sizeof(Cell) + ((neurons + spare_slots + 31) / 32) * sizeof(Events);
    }
#endif

    static_assert(sizeof(Job) == 80 && sizeof(Counters) == 40 && sizeof(Row) == 16 && sizeof(Cell) == 16 && sizeof(Drive) == 8);
}
