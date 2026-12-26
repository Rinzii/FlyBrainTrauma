#pragma once

#include "neuron.hpp"

#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/expo/exp.hpp>
#include <ccmath/math/nearest/floor.hpp>

#include <cstdint>

namespace fbt::model
{
    inline constexpr double dt_ms                    = 0.5;
    inline constexpr std::int32_t steps_per_second   = 2000;
    inline constexpr double tau_membrane_ms          = 20.0;
    inline constexpr double tau_synapse_ms           = 5.0;
    inline constexpr double configured_delay_ms      = 1.8;
    inline constexpr double configured_refractory_ms = 2.2;
    inline constexpr double weight_per_synapse_mv    = 0.275;
    inline constexpr double gain                     = 0.65;
    inline constexpr std::uint64_t reference_seed    = 20260903u;

    inline constexpr float v_rest       = -52.0f;
    inline constexpr float v_threshold  = -45.0f;
    inline constexpr float v_reset      = -52.0f;
    inline constexpr float idle_epsilon = 0.02f;

    constexpr std::int32_t round_steps(double ms) { return ccm::max(1, static_cast<std::int32_t>(ccm::floor(ms / dt_ms + 0.5))); }

    inline constexpr std::int32_t delay_steps      = round_steps(configured_delay_ms);
    inline constexpr std::int32_t refractory_steps = round_steps(configured_refractory_ms);

    inline constexpr float membrane_decay = static_cast<float>(ccm::exp(-dt_ms / tau_membrane_ms));
    inline constexpr float synaptic_decay = static_cast<float>(ccm::exp(-dt_ms / tau_synapse_ms));
    // Exact one step response of the membrane to a decaying synaptic input.
    inline constexpr float synaptic_coupling =
        static_cast<float>((tau_synapse_ms / (tau_membrane_ms - tau_synapse_ms)) * (ccm::exp(-dt_ms / tau_membrane_ms) - ccm::exp(-dt_ms / tau_synapse_ms)));
    inline constexpr float weight_per_synapse = static_cast<float>(weight_per_synapse_mv * gain);

    static_assert(v_reset == v_rest);

    inline constexpr Dynamics dynamics{.threshold = v_threshold - v_rest,
        .quiet                                    = idle_epsilon,
        .faint                                    = 1.0e-15f,
        .membrane_decay                           = membrane_decay,
        .synaptic_decay                           = synaptic_decay,
        .coupling                                 = synaptic_coupling,
        .weight                                   = weight_per_synapse / static_cast<float>(whole_synapse),
        .refractory                               = refractory_steps};

    // Per step Bernoulli chance for a Poisson rate. Rates past 2 kHz saturate.
    constexpr float spike_probability(double rate_hz) { return static_cast<float>(ccm::min(1.0, ccm::max(0.0, rate_hz) * dt_ms / 1000.0)); }
}
