#include "graph.hpp"
#include "model.hpp"
#include "network.hpp"
#include "population.hpp"
#include "scenario.hpp"

#ifdef FBT_SCALAR_REFERENCE
    #include "reference/network.hpp"
#endif

#include <benchmark/benchmark.h>

#include <cstdint>
#include <cstdio>
#include <optional>
#include <print>
#include <utility>
#include <vector>

namespace
{
    constexpr std::uint32_t warmup_steps = 4 * fbt::scenario_steps_per_tick;

    std::optional<fbt::Graph> &bench_graph()
    {
        static std::optional<fbt::Graph> graph;
        return graph;
    }

    void run_ticks(benchmark::State &state, const std::vector<fbt::ScenarioStimulus> &stimuli)
    {
        const fbt::Graph &graph = *bench_graph();
#ifdef FBT_SCALAR_REFERENCE
        fbt::ScalarNetwork network(graph, fbt::model::reference_seed);
#else
        fbt::Network network(graph, fbt::model::reference_seed);
#endif
        for (const fbt::ScenarioStimulus &stimulus: stimuli)
        {
            const auto ids = fbt::resolve_population(graph, stimulus.spec);
            if (!ids)
            {
                state.SkipWithError(ids.error());
                return;
            }

            network.set_stimulus(*ids, stimulus.rate_hz);
        }

        network.run(warmup_steps);
        const std::uint64_t spikes_before = network.total_spikes();
        for (auto _: state)
        {
            network.run(fbt::scenario_steps_per_tick);
        }

        const double ticks                = static_cast<double>(state.iterations());
        const double simulated_seconds    = ticks * fbt::scenario_steps_per_tick * fbt::model::dt_ms / 1000.0;
        state.counters["spikes_per_tick"] = static_cast<double>(network.total_spikes() - spikes_before) / ticks;
        state.counters["active_at_end"]   = static_cast<double>(network.active_count());
        state.counters["realtime_factor"] = benchmark::Counter(simulated_seconds, benchmark::Counter::kIsRate);
        state.SetItemsProcessed(state.iterations() * fbt::scenario_steps_per_tick);
    }

    const std::vector<fbt::ScenarioStimulus> silence;
    const std::vector<fbt::ScenarioStimulus> looming{{"LC4/R", 150.0}, {"LPLC2/R", 150.0}};
    const std::vector<fbt::ScenarioStimulus> sugar{{"LB3b", 120.0}, {"LB3c", 120.0}, {"PhG1a", 100.0}, {"PhG1b", 100.0}, {"PhG1c", 100.0}, {"LgLG3", 80.0}};
}

BENCHMARK_CAPTURE(run_ticks, silence, silence)->Unit(benchmark::kMillisecond)->UseRealTime();
BENCHMARK_CAPTURE(run_ticks, looming, looming)->Unit(benchmark::kMillisecond)->UseRealTime();
BENCHMARK_CAPTURE(run_ticks, sugar, sugar)->Unit(benchmark::kMillisecond)->UseRealTime();

int main(int argc, char **argv)
{
    benchmark::Initialize(&argc, argv);
    if (argc != 2)
    {
        std::println(stderr, "usage: fbt_bench [benchmark flags] <graph.fbg>");
        return 2;
    }

    auto graph = fbt::load_graph_file(argv[1]);
    if (!graph)
    {
        std::println(stderr, "cannot load {}: {}", argv[1], graph.error());
        return 1;
    }

    bench_graph() = std::move(*graph);
    benchmark::RunSpecifiedBenchmarks();
    benchmark::Shutdown();

    return 0;
}
