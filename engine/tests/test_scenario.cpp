#include "scenario.hpp"
#include "tiny_graph.hpp"

#include <gtest/gtest.h>

#include <string>
#include <vector>

TEST(Scenario, RatesAreSpikesPerCellPerTickInHertz)
{
    const fbt::Graph graph = fbt::test::tiny_graph();
    const std::vector<fbt::ScenarioStimulus> stimuli{{"LC4/R", 1.0e9}};
    const std::vector<std::string> reports{"LC4/R", "LC4", "DNp01"};
    const auto result = fbt::run_scenario(graph, 1, stimuli, reports, 2);
    ASSERT_TRUE(result.has_value()) << result.error();
    ASSERT_EQ(result->ticks.size(), 2u);
    EXPECT_EQ(result->report_sizes, (std::vector<std::size_t>{1, 2, 1}));
    EXPECT_DOUBLE_EQ(result->ticks[0].rates_hz[0], 2000.0) << "one cell firing every 0.5 ms step is 2000 Hz";
    EXPECT_DOUBLE_EQ(result->ticks[0].rates_hz[1], 1000.0) << "averaged over two cells";
    EXPECT_GE(result->total_spikes, 200u) << "every step of the driven cell counted";
}

TEST(Scenario, ReportsABadPopulationSpec)
{
    const fbt::Graph graph = fbt::test::tiny_graph();
    const std::vector<fbt::ScenarioStimulus> stimuli{{"color:red", 10.0}};
    EXPECT_FALSE(fbt::run_scenario(graph, 1, stimuli, {}, 1).has_value());
}
