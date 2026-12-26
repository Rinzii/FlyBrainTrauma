#include "data_fixture.hpp"

#include <gtest/gtest.h>

#include <algorithm>
#include <cstdint>

using fbt::test::data_graph;
using fbt::test::raw_graph;

TEST(Poc2Graph, HasThePinnedNeuronAndConnectionCounts)
{
    const fbt::Graph &graph = raw_graph();
    EXPECT_EQ(graph.neuron_count, 176422u);
    EXPECT_EQ(graph.edge_count, 6287749u);
    std::uint64_t synapses = 0;
    for (std::uint16_t count: graph.weight)
    {
        synapses += count;
    }

    EXPECT_EQ(synapses, 90296905u);
    EXPECT_EQ(std::ranges::count(graph.sign, std::int8_t{1}), 116390);
    EXPECT_EQ(std::ranges::count(graph.sign, std::int8_t{-1}), 60032);
    EXPECT_GE(std::ranges::min(graph.weight), 5) << "every connection has at least 5 synapses";
}

TEST(Poc2Graph, SelfExcitingLoopsAreCorrectedOnLoad)
{
    const fbt::Graph &graph = data_graph();
    EXPECT_EQ(graph.checksum, raw_graph().checksum);
    EXPECT_EQ(std::ranges::count(graph.sign, std::int8_t{1}), 116183);
    EXPECT_EQ(std::ranges::count(graph.sign, std::int8_t{-1}), 60224);
    EXPECT_EQ(std::ranges::count(graph.sign, std::int8_t{0}), 15);
    for (std::uint32_t i = 0; i < graph.neuron_count; ++i)
    {
        const bool local   = graph.class_name(i) == "ALLN";
        const bool unclear = graph.class_name(i) == "CX" && graph.nt_name(i) == "unclear";
        ASSERT_EQ(graph.sign[i], local ? -1 : unclear ? 0 : raw_graph().sign[i]) << i;
    }
}

TEST(Poc2Graph, EveryTargetIsInRangeAndNoNeuronConnectsToItself)
{
    const fbt::Graph &graph    = raw_graph();
    std::uint64_t out_of_range = 0;
    std::uint64_t self         = 0;
    for (std::uint32_t i = 0; i < graph.neuron_count; ++i)
    {
        for (std::uint32_t k = graph.row_ptr[i]; k < graph.row_ptr[i + 1]; ++k)
        {
            out_of_range += graph.post_idx[k] >= graph.neuron_count ? 1u : 0u;
            self += graph.post_idx[k] == i ? 1u : 0u;
        }
    }

    EXPECT_EQ(out_of_range, 0u);
    EXPECT_EQ(self, 0u);
    const auto valid = fbt::validate_graph(graph);
    EXPECT_TRUE(valid.has_value()) << valid.error();
}
