#pragma once

#include "graph.hpp"

#include <cstdint>
#include <expected>
#include <span>
#include <string>
#include <vector>

namespace fbt
{
    struct ScenarioStimulus
    {
        std::string spec;
        double rate_hz = 0.0;
    };

    struct ScenarioTick
    {
        std::uint32_t active = 0;
        std::uint64_t spikes = 0;
        std::vector<double> rates_hz;
    };

    struct ScenarioResult
    {
        std::vector<ScenarioTick> ticks;
        std::vector<std::size_t> report_sizes;
        std::uint64_t total_spikes = 0;
    };

    inline constexpr std::uint32_t scenario_steps_per_tick = 100;

    std::expected<ScenarioResult, std::string> run_scenario(
        const Graph &graph, std::uint64_t seed, std::span<const ScenarioStimulus> stimuli, std::span<const std::string> reports, std::uint32_t ticks);
}
