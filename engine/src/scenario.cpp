#include "scenario.hpp"

#include "model.hpp"
#include "network.hpp"
#include "population.hpp"

namespace fbt
{
    std::expected<ScenarioResult, std::string> run_scenario(
        const Graph &graph, std::uint64_t seed, std::span<const ScenarioStimulus> stimuli, std::span<const std::string> reports, std::uint32_t ticks)
    {
        Network network(graph, seed);
        for (const ScenarioStimulus &stimulus: stimuli)
        {
            auto ids = resolve_population(graph, stimulus.spec);
            if (!ids)
            {
                return std::unexpected(ids.error());
            }

            network.set_stimulus(*ids, stimulus.rate_hz);
        }

        std::vector<std::vector<std::uint32_t>> report_ids;
        ScenarioResult result;
        for (const std::string &spec: reports)
        {
            auto ids = resolve_population(graph, spec);
            if (!ids)
            {
                return std::unexpected(ids.error());
            }

            result.report_sizes.push_back(ids->size());
            report_ids.push_back(std::move(*ids));
        }

        const double tick_ms        = scenario_steps_per_tick * model::dt_ms;
        std::uint64_t spikes_before = 0;
        for (std::uint32_t t = 0; t < ticks; ++t)
        {
            network.run(scenario_steps_per_tick);

            ScenarioTick row;
            row.active    = network.active_count();
            row.spikes    = network.total_spikes() - spikes_before;
            spikes_before = network.total_spikes();
            for (const auto &ids: report_ids)
            {
                const double count = static_cast<double>(network.spikes(ids));
                row.rates_hz.push_back(ids.empty() ? 0.0 : count * 1000.0 / (static_cast<double>(ids.size()) * tick_ms));
            }

            network.clear_counts();
            result.ticks.push_back(std::move(row));
        }

        result.total_spikes = network.total_spikes();

        return result;
    }
}
