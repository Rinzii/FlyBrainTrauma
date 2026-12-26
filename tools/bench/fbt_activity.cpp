#include "brain.hpp"
#include "workload.hpp"

#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>

#include <atomic>
#include <charconv>
#include <cstdint>
#include <print>
#include <thread>
#include <vector>

namespace
{
    struct Activity
    {
        std::uint64_t active       = 0;
        std::uint64_t spikes       = 0;
        std::uint64_t edges        = 0;
        std::uint64_t destinations = 0;
        std::uint32_t max_active   = 0;
        std::uint32_t max_spikes   = 0;
        std::uint32_t max_edges    = 0;
        std::uint32_t max_fan_in   = 0;
        std::uint32_t max_row      = 0;
    };

    void trace(const fbt::Graph &graph, const fbt::BrainWiring &wiring, std::string_view mode, std::uint32_t i, std::uint32_t measured, std::uint32_t warmup,
        Activity &activity)
    {
        fbt::Brain brain(graph, fbt::model::reference_seed + i, wiring);
        std::vector<std::uint32_t> hits(graph.neuron_count);
        std::vector<std::uint32_t> targets;
        const auto &network = brain.network();
        for (std::uint64_t frame = 0; frame < static_cast<std::uint64_t>(warmup) + measured; ++frame)
        {
            const auto observation = fbt::workload::stimulus(mode, frame, i);
            const auto *v          = observation.values;
            const fbt::LoomingObservation looming{v[0], v[1], v[2], v[3]};
            const fbt::CrewStimulus crew{v[4], v[5], observation.kind == FBT_OBSERVATION_CONTACT};
            const auto steps = static_cast<std::uint32_t>(fbt::workload::steps(frame + 1) - fbt::workload::steps(frame));
            if (frame < warmup)
            {
                brain.advance(looming, steps, crew);
                continue;
            }

            for (std::uint32_t s = 0; s < steps; s += fbt::window_steps)
            {
                brain.advance(looming, fbt::window_steps, crew);
                std::uint32_t spikes = 0;
                std::uint32_t edges  = 0;
                for (std::uint32_t neuron = 0; neuron < graph.neuron_count; ++neuron)
                {
                    const auto fired = network.spikes(neuron);
                    spikes += fired;
                    if (fired == 0 || graph.sign[neuron] == 0)
                    {
                        continue;
                    }

                    const auto begin = graph.row_ptr[neuron];
                    const auto end   = graph.row_ptr[neuron + 1];
                    edges += fired * (end - begin);
                    activity.max_row = ccm::max(activity.max_row, end - begin);
                    for (auto k = begin; k < end; ++k)
                    {
                        const auto target = graph.post_idx[k];
                        if (hits[target] == 0)
                        {
                            targets.push_back(target);
                        }

                        hits[target] += fired;
                    }
                }

                activity.active += network.active_count();
                activity.spikes += spikes;
                activity.edges += edges;
                activity.destinations += targets.size();
                activity.max_active = ccm::max(activity.max_active, network.active_count());
                activity.max_spikes = ccm::max(activity.max_spikes, spikes);
                activity.max_edges  = ccm::max(activity.max_edges, edges);
                for (const auto target: targets)
                {
                    activity.max_fan_in = ccm::max(activity.max_fan_in, hits[target]);
                    hits[target]        = 0;
                }
                targets.clear();
            }
        }
    }
}

int main(int argc, char **argv)
{
    const auto number = [](std::string_view text, std::uint32_t &n)
    {
        const auto end    = text.data() + text.size();
        const auto parsed = std::from_chars(text.data(), end, n);
        return parsed.ec == std::errc{} && parsed.ptr == end;
    };
    const std::string_view mode = argc == 6 ? argv[2] : "";
    std::uint32_t brains = 0, measured = 0, warmup = 0;
    if ((mode != "mixed" && mode != "stress" && mode != "idle" && mode != "seek") || !number(argv[3], brains) || !number(argv[4], measured) ||
        !number(argv[5], warmup) || !brains || !measured)
    {
        std::println(stderr, "usage: fbt_activity graph.fbg mixed|stress|idle|seek COUNT MEASURED_FRAMES WARMUP_FRAMES");
        return 2;
    }
    const auto graph = fbt::load_graph_file(argv[1]);
    if (!graph)
    {
        std::println(stderr, "{}", graph.error());
        return 1;
    }

    const auto wiring = fbt::looming_wiring(*graph);
    if (!wiring)
    {
        std::println(stderr, "{}", wiring.error());
        return 1;
    }

    std::vector<Activity> traces(brains);
    std::atomic<std::uint32_t> next{};
    {
        std::vector<std::jthread> workers;
        for (std::uint32_t worker = 0; worker < ccm::min(ccm::min(brains, 8u), ccm::max(std::thread::hardware_concurrency(), 1u)); ++worker)
        {
            workers.emplace_back(
                [&]
                {
                    for (;;)
                    {
                        const auto i = next.fetch_add(1, std::memory_order_relaxed);
                        if (i >= brains)
                        {
                            return;
                        }

                        trace(*graph, *wiring, mode, i, measured, warmup, traces[i]);
                    }
                });
        }
    }

    Activity sum;
    for (const auto &t: traces)
    {
        sum.active += t.active;
        sum.spikes += t.spikes;
        sum.edges += t.edges;
        sum.destinations += t.destinations;
        sum.max_active = ccm::max(sum.max_active, t.max_active);
        sum.max_spikes = ccm::max(sum.max_spikes, t.max_spikes);
        sum.max_edges  = ccm::max(sum.max_edges, t.max_edges);
        sum.max_fan_in = ccm::max(sum.max_fan_in, t.max_fan_in);
        sum.max_row    = ccm::max(sum.max_row, t.max_row);
    }

    const auto steps = fbt::workload::steps(static_cast<std::uint64_t>(warmup) + measured) - fbt::workload::steps(warmup);
    std::println("mode,brains,measured,warmup,steps_per_brain,active_end,spikes,edges,targets,max_active,max_spikes,max_edges,max_fan_in,max_row,graph");
    std::println("{},{},{},{},{},{},{},{},{},{},{},{},{},{},{:016x}",
        mode,
        brains,
        measured,
        warmup,
        steps,
        sum.active,
        sum.spikes,
        sum.edges,
        sum.destinations,
        sum.max_active,
        sum.max_spikes,
        sum.max_edges,
        sum.max_fan_in,
        sum.max_row,
        graph->checksum);
}
