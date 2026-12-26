#pragma once

#include "neuron.hpp"

namespace fbt::gpu
{
    FBT_CONSTANT uint32_t neuron_bits = 18;
    FBT_CONSTANT uint32_t target_mask = (1u << neuron_bits) - 1;
    FBT_CONSTANT uint32_t weight_mask = (1u << 12) - 1;
    FBT_CONSTANT uint32_t piece_shift = neuron_bits + window_steps;
    FBT_CONSTANT uint32_t piece_edges = 64;
    FBT_CONSTANT uint32_t lanes       = 2048;

    struct Row
    {
        uint32_t begin;
        uint32_t length;
        uint32_t gain;
        int32_t sign;
    };

    struct Circuit
    {
        FBT_GLOBAL const Row *rows;
        FBT_GLOBAL const uint32_t *edges;
        FBT_GLOBAL const uint32_t *readout;
        Dynamics model;
        uint32_t neurons;
        uint32_t outputs;
        uint32_t gains;
        uint32_t input_stride;
        uint32_t output_stride;
    };

    struct Job
    {
        FBT_GLOBAL Cell *cells;
        uint64_t seed;
        uint64_t step;
        uint32_t windows;
        uint32_t drives;
        uint32_t pulses;
        uint32_t plastic;
        uint32_t active;
        uint32_t list;
    };

    struct Counters
    {
        uint32_t spikes;
        uint32_t active;
        uint32_t kept;
        uint32_t queued[2];
    };

    static_assert(sizeof(Row) == 16 && sizeof(Job) == 48 && sizeof(Counters) == 20);
}
