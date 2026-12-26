#include "network.hpp"

#include <algorithm>
#include <array>
#include <barrier>
#include <charconv>
#include <chrono>
#include <cstdint>
#include <numeric>
#include <print>
#include <string_view>
#include <thread>
#include <vector>

namespace
{
    std::uint32_t count(std::string_view text)
    {
        std::uint32_t value{};
        const auto end    = text.data() + text.size();
        const auto parsed = std::from_chars(text.data(), end, value);

        return parsed.ec == std::errc{} && parsed.ptr == end ? value : 0;
    }
}

int main(int argc, char **argv)
{
    const auto brains  = argc == 4 ? count(argv[2]) : 0;
    const auto workers = argc == 4 ? count(argv[3]) : 0;
    if (workers == 0 || workers > brains)
    {
        std::println(stderr, "usage: fbt_saturation graph.fbg BRAINS WORKERS");
        return 2;
    }

    const auto graph = fbt::load_graph_file(argv[1]);
    if (!graph)
    {
        std::println(stderr, "{}", graph.error());
        return 1;
    }

    std::vector<std::uint32_t> ids(graph->neuron_count);
    std::iota(ids.begin(), ids.end(), 0u);
    std::vector<fbt::Network> networks;
    networks.reserve(brains);
    for (std::uint32_t i = 0; i < brains; ++i)
    {
        auto &brain = networks.emplace_back(*graph, fbt::model::reference_seed + i);
        brain.set_stimulus(ids, fbt::model::steps_per_second);
    }

    using Clock                    = std::chrono::steady_clock;
    constexpr std::uint32_t warmup  = 2 * fbt::window_steps;
    constexpr std::uint32_t windows = 5;
    constexpr std::uint32_t steps   = windows * fbt::window_steps;
    std::array<Clock::time_point, windows + 1> times{};
    std::size_t sample = 0;
    std::barrier fence(workers, [&]() noexcept { times[sample++] = Clock::now(); });
    std::vector<std::jthread> threads;
    for (std::uint32_t worker = 0; worker < workers; ++worker)
    {
        threads.emplace_back(
            [&, worker]
            {
                for (std::size_t i = worker; i < brains; i += workers)
                {
                    networks[i].run(warmup);
                }

                fence.arrive_and_wait();
                for (std::uint32_t window = 0; window < windows; ++window)
                {
                    for (std::size_t i = worker; i < brains; i += workers)
                    {
                        networks[i].run(fbt::window_steps);
                    }

                    fence.arrive_and_wait();
                }
            });
    }

    for (auto &thread: threads)
    {
        thread.join();
    }

    for (const auto &network: networks)
    {
        if (network.total_spikes() != static_cast<std::uint64_t>(graph->neuron_count) * (steps + warmup) || network.step_index() != steps + warmup ||
            std::ranges::any_of(ids, [&](auto id) { return network.spikes(id) != steps + warmup; }))
        {
            std::println(stderr, "saturation check failed");
            return 1;
        }
    }

    const std::chrono::duration<double, std::milli> wall = times.back() - times.front();
    const auto edges                                     = static_cast<std::uint64_t>(graph->edge_count) * brains * steps;
    std::println("brains,workers,steps,edge_events,wall_ms,realtime_factor");
    std::println("{},{},{},{},{:.6f},{:.9f}", brains, workers, steps, edges, wall.count(), fbt::model::dt_ms * steps / wall.count());
}
