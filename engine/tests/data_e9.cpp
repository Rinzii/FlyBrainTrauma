#include "data_fixture.hpp"
#include "model.hpp"
#include "network.hpp"
#include "population.hpp"
#include "scenario.hpp"

#include <gtest/gtest.h>

#include <cstdint>
#include <print>
#include <string>
#include <vector>

using fbt::test::data_graph;

namespace
{
    struct Band
    {
        std::string spec;
        double low_hz;
        double high_hz;
    };

    struct PrintedRun
    {
        std::string name;
        std::vector<fbt::ScenarioStimulus> stimuli;
        std::vector<Band> readouts;
        std::uint64_t target_total;
        std::uint64_t printed_tick_low;
        std::uint64_t printed_tick_high;
    };

    void judge(const PrintedRun &run)
    {
        std::vector<std::string> reports;
        for (const Band &band: run.readouts)
        {
            reports.push_back(band.spec);
        }

        const auto result = fbt::run_scenario(data_graph(), fbt::model::reference_seed, run.stimuli, reports, 12);
        ASSERT_TRUE(result.has_value()) << result.error();
        std::print("  {} per tick: t_ms active spikes", run.name);
        for (const Band &band: run.readouts)
        {
            std::print(" | {}", band.spec);
        }

        std::println("");
        for (std::size_t t = 0; t < result->ticks.size(); ++t)
        {
            const fbt::ScenarioTick &tick = result->ticks[t];
            const bool in_printed_range   = tick.spikes >= run.printed_tick_low && tick.spikes <= run.printed_tick_high;
            std::print("  {:>5}{:>8}{:>8}{}", (t + 1) * 50, tick.active, tick.spikes, in_printed_range ? " " : "*");
            for (std::size_t r = 0; r < run.readouts.size(); ++r)
            {
                const Band &band  = run.readouts[r];
                const double rate = tick.rates_hz[r];
                const bool inside = rate >= band.low_hz && rate <= band.high_hz;
                EXPECT_TRUE(inside) << run.name << " " << band.spec << " at " << (t + 1) * 50 << " ms: " << rate << " Hz is outside " << band.low_hz << " to "
                                    << band.high_hz;
                std::print("{:>9.1f}{}", rate, inside ? " " : "!");
            }

            std::println("");
        }

        const double target = static_cast<double>(run.target_total);
        const double total  = static_cast<double>(result->total_spikes);
        std::println("  {} total {} against target {} ({:.1f} percent)", run.name, result->total_spikes, run.target_total, 100.0 * (total - target) / target);
        EXPECT_GE(total, 0.9 * target) << run.name << " total within 10 percent";
        EXPECT_LE(total, 1.1 * target) << run.name << " total within 10 percent";
    }
}

TEST(E9, SilenceGivesNoSpikes)
{
    const auto result = fbt::run_scenario(data_graph(), fbt::model::reference_seed, {}, {}, 12);
    ASSERT_TRUE(result.has_value()) << result.error();
    EXPECT_EQ(result->total_spikes, 0u);
}

TEST(E9, SmellFadesOnceItIsGone)
{
    const auto receptors = fbt::resolve_population(data_graph(), "class:olfactory");
    const auto odor      = fbt::resolve_population(data_graph(), "ORN_DM1");
    ASSERT_TRUE(receptors.has_value() && odor.has_value());
    fbt::Network network(data_graph(), fbt::model::reference_seed);
    network.set_stimulus(*receptors, 8.0);
    network.set_stimulus(*odor, 100.0);
    network.run(2 * fbt::model::steps_per_second);
    EXPECT_GT(network.total_spikes(), 20'000u);
    EXPECT_LT(network.total_spikes(), 200'000u);

    network.clear_stimuli();
    network.run(fbt::model::steps_per_second / 2);
    const auto before = network.total_spikes();
    network.run(fbt::model::steps_per_second / 2);
    EXPECT_EQ(network.total_spikes(), before);
}

TEST(E9, LoomingMatchesTheReference)
{
    judge({"looming",
        {{"LC4/R", 150.0}, {"LPLC2/R", 150.0}},
        {{"DNp01", 320.0, 370.0},
            {"DNp04", 200.0, 250.0},
            {"DNp02", 140.0, 180.0},
            {"DNp11", 130.0, 170.0},
            {"TTMn", 50.0, 90.0},
            {"class:Kenyon_Cell", 0.0, 10.0}},
        86433,
        5878,
        7646});
}

TEST(E9, SugarMatchesTheReference)
{
    judge({"sugar",
        {{"LB3b", 120.0}, {"LB3c", 120.0}, {"PhG1a", 100.0}, {"PhG1b", 100.0}, {"PhG1c", 100.0}, {"LgLG3", 80.0}},
        {{"MN9", 20.0, 100.0},
            {"GNG232", 10.0, 70.0},
            {"DNg67", 0.0, 50.0},
            {"DNge080", 40.0, 130.0},
            {"GNG087", 0.0, 36.7},
            {"superclass:cb_motor", 0.0, 38.0},
            {"class:Kenyon_Cell", 0.0, 10.0}},
        // Reference median over seeds 1 to 60.
        31526,
        1824,
        6950});
}
