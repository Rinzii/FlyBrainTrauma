#include "brain.hpp"
#include "graph.hpp"
#include "model.hpp"
#include "population.hpp"

#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/expo/exp.hpp>
#include <ccmath/math/nearest/ceil.hpp>
#include <ccmath/math/trig/atan.hpp>

#include <charconv>
#include <cstdint>
#include <cstdio>
#include <functional>
#include <map>
#include <numbers>
#include <optional>
#include <print>
#include <random>
#include <string>
#include <string_view>
#include <vector>

namespace
{
    constexpr std::uint32_t updates_per_second = 60;
    constexpr double update_ms                 = 1000.0 / updates_per_second;

    template<typename T>
    bool parse_number(std::string_view text, T &value)
    {
        const auto [end, error] = std::from_chars(text.data(), text.data() + text.size(), value);

        return error == std::errc{} && end == text.data() + text.size();
    }

    int usage()
    {
        std::println(stderr,
            "usage: fbt_approach --graph <file.fbg> [--seed 20260903] [--radius-m 0.5] [--start-m 20] [--stop-m 1] [--speed-mps 3] [--bearing-deg 30] "
            "[--contrast 1] [--visibility-m 0] [--jitter-m 0] [--hover-m 5] [--hover-ms 3000] [--hold-ms 2500] [--every 3] [--quiet 1]");
        return 2;
    }

    std::uint32_t steps_owed(std::uint64_t update)
    {
        const auto due = [](std::uint64_t count) { return count * fbt::model::steps_per_second / updates_per_second / fbt::window_steps * fbt::window_steps; };

        return static_cast<std::uint32_t>(due(update + 1) - due(update));
    }

    struct Approach
    {
        double radius_m     = 0.5;
        double start_m      = 20.0;
        double stop_m       = 1.0;
        double speed_mps    = 3.0;
        double bearing_deg  = 30.0;
        double contrast     = 1.0;
        double visibility_m = 0.0;
        double jitter_m     = 0.0;
        double hover_m      = 5.0;
        double hover_ms     = 3000.0;
        double hold_ms      = 2500.0;
    };

    struct Path
    {
        std::string_view name;
        double bearing_deg = 0.0;
        double moving_ms   = 0.0;
        double total_ms    = 0.0;
        bool approaching   = false;
        std::function<double(double)> distance_m;
    };

    struct Readout
    {
        std::string spec;
        std::vector<std::uint32_t> ids;
        std::uint64_t spikes = 0;
    };

    struct Leg
    {
        std::optional<double> first_giant_fiber_ms;
        double first_giant_fiber_distance_m = 0.0;
        double first_giant_fiber_size_deg   = 0.0;
        double first_giant_fiber_expansion  = 0.0;
        float thrust_at_closest             = 0.0f;
        float turn_at_closest               = 0.0f;
        std::optional<double> thrust_zero_ms;
        std::uint64_t other_side_input_spikes = 0;
        std::uint32_t updates                    = 0;
        std::uint32_t moving_updates             = 0;
        std::uint32_t moving_thrust_updates      = 0;
        std::uint32_t moving_giant_fiber_updates = 0;
    };

    Leg run_leg(fbt::Brain &brain, const fbt::BrainWiring &wiring, std::vector<Readout> &readouts, const Approach &approach, const Path &path,
        std::uint64_t &update, std::mt19937_64 &jitter, std::uint32_t every, bool quiet)
    {
        Leg leg;
        std::uniform_real_distribution<double> wobble(-approach.jitter_m, approach.jitter_m);
        const auto updates = static_cast<std::uint32_t>(ccm::ceil(path.total_ms / update_ms));
        // The side away from the threat. Index 0 is left.
        const std::size_t other   = path.bearing_deg >= 0.0 ? 0 : 1;
        const char side           = path.bearing_deg >= 0.0 ? 'R' : 'L';
        double previous_size      = -1.0;
        std::uint32_t block_steps = 0;
        for (std::uint32_t u = 0; u < updates; ++u, ++update)
        {
            const double t_ms      = u * update_ms;
            const double distance  = path.distance_m(t_ms) + (approach.jitter_m > 0.0 ? wobble(jitter) : 0.0);
            // Full angle a face-on disc of radius_m subtends at this distance.
            const double size      = 2.0 * ccm::atan(approach.radius_m / distance) * 180.0 / std::numbers::pi;
            const double expansion = previous_size < 0.0 ? 0.0 : (size - previous_size) * 1000.0 / update_ms;
            previous_size          = size;

            const double contrast       = approach.visibility_m > 0.0 ? approach.contrast * ccm::exp(-distance / approach.visibility_m) : approach.contrast;
            const std::uint32_t steps   = steps_owed(update);
            const fbt::BrainSlice slice = brain.advance({size, expansion, path.bearing_deg, contrast}, steps);
            leg.other_side_input_spikes += brain.network().spikes(wiring.lc4[other]) + brain.network().spikes(wiring.lplc2[other]);
            for (Readout &readout: readouts)
            {
                readout.spikes += brain.network().spikes(readout.ids);
            }

            block_steps += steps;
            ++leg.updates;
            if (slice.giant_fiber_spikes > 0 && !leg.first_giant_fiber_ms)
            {
                leg.first_giant_fiber_ms         = t_ms;
                leg.first_giant_fiber_distance_m = distance;
                leg.first_giant_fiber_size_deg   = size;
                leg.first_giant_fiber_expansion  = expansion;
            }

            if (t_ms <= path.moving_ms)
            {
                leg.thrust_at_closest = slice.thrust;
                leg.turn_at_closest   = slice.turn;
                ++leg.moving_updates;
                leg.moving_thrust_updates += slice.thrust > 0.0f ? 1 : 0;
                leg.moving_giant_fiber_updates += slice.giant_fiber_spikes > 0 ? 1 : 0;
            }
            else if (!leg.thrust_zero_ms && slice.thrust == 0.0f)
            {
                leg.thrust_zero_ms = t_ms - path.moving_ms;
            }

            if ((u + 1) % every != 0 && u + 1 != updates)
            {
                continue;
            }

            if (!quiet)
            {
                const double block_s = block_steps * fbt::model::dt_ms / 1000.0;
                std::print("{:>7.0f} {} {:>6.2f}{:>7.1f}{:>8.1f}{:>7.1f}{:>7.1f}",
                    static_cast<double>(update + 1) * update_ms,
                    side,
                    distance,
                    size,
                    expansion,
                    slice.drive.lc4_hz,
                    slice.drive.lplc2_hz);
                for (const Readout &readout: readouts)
                {
                    std::print("{:>8.0f}", static_cast<double>(readout.spikes) / (static_cast<double>(readout.ids.size()) * block_s));
                }

                std::println("{:>8.2f}{:>7.2f}", slice.thrust, slice.turn);
            }

            for (Readout &readout: readouts)
            {
                readout.spikes = 0;
            }

            block_steps = 0;
        }

        return leg;
    }

    void summarize(const Path &path, const Leg &leg)
    {
        if (leg.first_giant_fiber_ms)
        {
            std::println("{}: first giant fiber spike {:.0f} ms into the leg at {:.2f} m, size {:.1f} deg, expansion {:.1f} deg/s",
                path.name,
                *leg.first_giant_fiber_ms,
                leg.first_giant_fiber_distance_m,
                leg.first_giant_fiber_size_deg,
                leg.first_giant_fiber_expansion);
        }
        else
        {
            std::println("{}: the giant fiber never spiked", path.name);
        }

        std::println("{}: before the hold, thrust above zero in {} of {} updates and the giant fiber spiked in {}",
            path.name,
            leg.moving_thrust_updates,
            leg.moving_updates,
            leg.moving_giant_fiber_updates);
            
        if (path.approaching)
        {
            std::println("{}: at the closest point thrust {:.2f} turn {:.2f}", path.name, leg.thrust_at_closest, leg.turn_at_closest);
            if (leg.thrust_zero_ms)
            {
                std::println("{}: thrust back to zero {:.0f} ms after the approach stopped", path.name, *leg.thrust_zero_ms);
            }
            else
            {
                std::println("{}: thrust still above zero at the end of the hold", path.name);
            }
        }

        std::println("{}: inputs on the other side spiked {} times", path.name, leg.other_side_input_spikes);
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

    Approach approach;
    std::uint64_t seed                                = fbt::model::reference_seed;
    std::uint32_t every                               = 3;
    const std::pair<const char *, double *> numbers[] = {
        {"radius-m", &approach.radius_m},
        {"start-m", &approach.start_m},
        {"stop-m", &approach.stop_m},
        {"speed-mps", &approach.speed_mps},
        {"bearing-deg", &approach.bearing_deg},
        {"contrast", &approach.contrast},
        {"visibility-m", &approach.visibility_m},
        {"jitter-m", &approach.jitter_m},
        {"hover-m", &approach.hover_m},
        {"hover-ms", &approach.hover_ms},
        {"hold-ms", &approach.hold_ms},
    };
    for (const auto &[key, value]: numbers)
    {
        if (args.contains(key) && !parse_number(args[key], *value))
        {
            return usage();
        }
    }

    if ((args.contains("seed") && !parse_number(args["seed"], seed)) || (args.contains("every") && !parse_number(args["every"], every)) || every == 0 ||
        approach.speed_mps <= 0.0 || approach.radius_m <= 0.0 || approach.stop_m <= approach.jitter_m || approach.start_m < approach.stop_m ||
        approach.jitter_m < 0.0 || approach.hover_m <= approach.jitter_m)
    {
        return usage();
    }

    const bool quiet = args.contains("quiet") && args["quiet"] == "1";
    const auto graph = fbt::load_graph_file(args["graph"]);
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

    std::vector<Readout> readouts;
    for (const char *spec: {"DNp01", "DNp02/L", "DNp02/R", "DNp04/L", "DNp04/R", "DNp11/L", "DNp11/R"})
    {
        auto ids = fbt::resolve_population(*graph, spec);
        if (!ids || ids->empty())
        {
            std::println(stderr, "{} resolves to no neurons", spec);
            return 1;
        }

        readouts.push_back({spec, std::move(*ids)});
    }

    std::println("seed {} radius {} m from {} m to {} m at {} m/s, bearing {} deg, contrast {}, visibility {} m, jitter {} m, hover {} m for {} ms, hold {} ms",
        seed,
        approach.radius_m,
        approach.start_m,
        approach.stop_m,
        approach.speed_mps,
        approach.bearing_deg,
        approach.contrast,
        approach.visibility_m,
        approach.jitter_m,
        approach.hover_m,
        approach.hover_ms,
        approach.hold_ms);
    if (!quiet)
    {
        std::print("   t_ms s  dist_m  size  exp_dps  LC4Hz LPLC2Hz");
        for (const Readout &readout: readouts)
        {
            std::print("{:>8}", readout.spec);
        }

        std::println("  thrust   turn");
    }

    const double travel_ms = (approach.start_m - approach.stop_m) / approach.speed_mps * 1000.0;
    const auto closing     = [&](double t_ms) { return ccm::max(approach.stop_m, approach.start_m - approach.speed_mps * t_ms / 1000.0); };
    const auto opening     = [&](double t_ms) { return ccm::min(approach.start_m, approach.stop_m + approach.speed_mps * t_ms / 1000.0); };
    const auto hovering    = [&](double) { return approach.hover_m; };
    const Path paths[]     = {
        {"right", approach.bearing_deg, travel_ms, travel_ms + approach.hold_ms, true, closing},
        {"left", -approach.bearing_deg, travel_ms, travel_ms + approach.hold_ms, true, closing},
        {"hover", approach.bearing_deg, approach.hover_ms, approach.hover_ms + approach.hold_ms, false, hovering},
        {"recede", approach.bearing_deg, travel_ms, travel_ms + approach.hold_ms, false, opening},
    };

    fbt::Brain brain(*graph, seed, *wiring);
    std::mt19937_64 jitter(seed);
    std::uint64_t update = 0;
    std::vector<Leg> legs;
    for (const Path &path: paths)
    {
        legs.push_back(run_leg(brain, *wiring, readouts, approach, path, update, jitter, every, quiet));
    }

    for (std::size_t i = 0; i < legs.size(); ++i)
    {
        summarize(paths[i], legs[i]);
    }

    return 0;
}
