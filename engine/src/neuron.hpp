#pragma once

#include "rng.hpp"

#if defined(__METAL_VERSION__)
    #define FBT_GLOBAL device
    #define FBT_LOCAL thread
    #define FBT_CONSTANT constant constexpr
#else
    #define FBT_GLOBAL
    #define FBT_LOCAL
    #define FBT_CONSTANT constexpr
#endif

#if defined(__HIP_DEVICE_COMPILE__)
    #define FBT_DEVICE __attribute__((device, always_inline))
#else
    #define FBT_DEVICE
#endif

namespace fbt
{
    FBT_CONSTANT uint32_t window_steps    = 4;
    FBT_CONSTANT int32_t whole_synapse    = 4096;
    FBT_CONSTANT uint32_t refractory_mask = 7;
    FBT_CONSTANT uint32_t listed_bit      = 1u << 3;
    FBT_CONSTANT uint32_t forced_shift    = 4;

    struct Dynamics
    {
        float threshold;
        float quiet;
        float faint;
        float membrane_decay;
        float synaptic_decay;
        float coupling;
        float weight;
        uint32_t refractory;
    };

    struct Cell
    {
        float voltage;
        float current;
        uint32_t state;
        uint32_t spikes;
        int32_t input[window_steps]; // A spike arrives in the same slot of the next window.
    };

    struct Drive
    {
        uint32_t neuron;
        float probability;
    };

    struct Pulse
    {
        uint32_t neuron;
        uint32_t repeats;
    };

    static_assert(sizeof(Cell) == 32 && sizeof(Drive) == 8 && sizeof(Pulse) == 8);

    FBT_DEVICE inline uint32_t forced_steps(Drive drive, uint64_t seed, uint64_t step)
    {
        uint32_t steps = 0;
        for (uint32_t k = 0; k < window_steps; ++k)
        {
            const bool fires = rng::uniform(rng::step_key(seed, step + k), drive.neuron) < drive.probability;
            steps |= static_cast<uint32_t>(fires) << k;
        }

        return steps;
    }

    FBT_DEVICE inline uint32_t forced_steps(Pulse pulse, uint32_t window) { return window % 2 == 0 && window / 2 < pulse.repeats ? 1 : 0; }

    template<class Real>
    FBT_DEVICE inline void drift(FBT_LOCAL Real &voltage, FBT_LOCAL Real &current, Real arriving, Dynamics model)
    {
        const Real fed = current + arriving;
        voltage        = voltage * model.membrane_decay + fed * model.coupling;
        current        = fed * model.synaptic_decay;
    }

    template<class Real, class Count>
    FBT_DEVICE inline Count step(FBT_LOCAL Real &voltage, FBT_LOCAL Real &current, FBT_LOCAL Count &refractory, Real arriving, Count forced, Dynamics model)
    {
        const Real empty   = 0;
        const Count none   = 0;
        const Count one    = 1;
        const Count full   = model.refractory;
        const Count begun  = model.refractory - 1;
        const Real fed     = current + arriving;
        const Count before = forced != 0 ? full : refractory;
        const auto held    = before != 0;

        drift(voltage, current, arriving, model);
        const Count crossed = held ? none : (voltage >= model.threshold ? one : none);

        // Current can still build up while the cell is refractory.
        voltage    = held ? empty : (crossed != 0 ? empty : voltage);
        current    = held ? fed : (crossed != 0 ? empty : current);
        refractory = held ? before - 1 : (crossed != 0 ? begun : none);

        return forced | crossed;
    }

    FBT_DEVICE inline uint32_t advance(FBT_LOCAL Cell &cell, Dynamics model)
    {
        auto refractory = cell.state & refractory_mask;
        uint32_t fired  = 0;
        for (uint32_t k = 0; k < window_steps; ++k)
        {
            const auto arriving = static_cast<float>(cell.input[k]) * model.weight;
            const auto forced   = (cell.state >> (forced_shift + k)) & 1u;
            fired |= step(cell.voltage, cell.current, refractory, arriving, forced, model) << k;
            cell.input[k] = 0;
        }

        cell.state = refractory | listed_bit;

        return fired;
    }

    FBT_DEVICE inline bool within(float value, float limit) { return value <= limit && value >= -limit; }

    FBT_DEVICE inline bool settle(FBT_LOCAL Cell &cell, Dynamics model)
    {
        const bool waiting = (cell.state & refractory_mask) != 0 || (cell.input[0] | cell.input[1] | cell.input[2] | cell.input[3]) != 0;
        if (!waiting && within(cell.voltage, model.quiet) && within(cell.current, model.quiet))
        {
            cell = Cell{};
            return true;
        }

        cell.current = within(cell.current, model.faint) ? 0.0f : cell.current;
        cell.spikes  = 0;

        return false;
    }
}
