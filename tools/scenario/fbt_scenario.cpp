#include "graph.hpp"
#include "model.hpp"
#include "scenario.hpp"

#include <charconv>
#include <cstdint>
#include <cstdio>
#include <map>
#include <print>
#include <string>
#include <string_view>
#include <vector>

namespace
{
    std::vector<std::string_view> split(std::string_view text, char separator)
    {
        std::vector<std::string_view> parts;
        std::size_t start = 0;
        for (std::size_t i = 0; i <= text.size(); ++i)
        {
            if (i == text.size() || text[i] == separator)
            {
                if (i > start)
                {
                    parts.push_back(text.substr(start, i - start));
                }

                start = i + 1;
            }
        }

        return parts;
    }

    template<typename T>
    bool parse_number(std::string_view text, T &value)
    {
        const auto [end, error] = std::from_chars(text.data(), text.data() + text.size(), value);

        return error == std::errc{} && end == text.data() + text.size();
    }

    int usage()
    {
        std::println(
            stderr, "usage: fbt_scenario --graph <file.fbg> [--ms 600] [--seed 20260903] [--stim \"spec:hz;spec:hz\"] [--report \"spec;spec\"] [--quiet 1]");
        return 2;
    }
}

int main(int argc, char **argv)
{
    std::map<std::string, std::string> args;
    for (int i = 1; i + 1 < argc; i += 2)
    {
        std::string_view key = argv[i];
        if (!key.starts_with("--"))
        {
            return usage();
        }

        args[std::string(key.substr(2))] = argv[i + 1];
    }

    if (!args.contains("graph"))
    {
        return usage();
    }

    std::uint32_t ms   = 600;
    std::uint64_t seed = fbt::model::reference_seed;
    if ((args.contains("ms") && !parse_number(args["ms"], ms)) || (args.contains("seed") && !parse_number(args["seed"], seed)))
    {
        return usage();
    }

    std::vector<fbt::ScenarioStimulus> stimuli;
    for (std::string_view entry: split(args["stim"], ';'))
    {
        // rfind because a spec such as prefix:LC carries a colon of its own.
        const std::size_t colon = entry.rfind(':');
        double rate             = 0.0;
        if (colon == std::string_view::npos || !parse_number(entry.substr(colon + 1), rate))
        {
            return usage();
        }

        stimuli.push_back({std::string(entry.substr(0, colon)), rate});
    }

    std::vector<std::string> reports;
    for (std::string_view entry: split(args["report"], ';'))
    {
        reports.emplace_back(entry);
    }

    const auto graph = fbt::load_graph_file(args["graph"]);
    if (!graph)
    {
        std::println(stderr, "{}", graph.error());
        return 1;
    }

    const std::uint32_t ticks = ms / 50;
    const auto result         = fbt::run_scenario(*graph, seed, stimuli, reports, ticks);
    if (!result)
    {
        std::println(stderr, "{}", result.error());
        return 1;
    }

    if (!args.contains("quiet") || args["quiet"] != "1")
    {
        for (std::size_t r = 0; r < reports.size(); ++r)
        {
            std::println("report {} {} neurons", reports[r], result->report_sizes[r]);
        }

        std::print("  t_ms  active  spikes");
        for (const std::string &report: reports)
        {
            std::print(" {:>12}", report.substr(0, 12));
        }

        std::println("");
        for (std::size_t t = 0; t < result->ticks.size(); ++t)
        {
            const fbt::ScenarioTick &tick = result->ticks[t];
            std::print("{:>6}{:>8}{:>8}", (t + 1) * 50, tick.active, tick.spikes);
            for (double rate: tick.rates_hz)
            {
                std::print("{:>13.1f}", rate);
            }

            std::println("");
        }
    }

    std::println("seed {} simulated {} ms, {} spikes total", seed, ticks * 50, result->total_spikes);

    return 0;
}
