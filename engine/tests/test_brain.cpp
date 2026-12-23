#include "brain.hpp"
#include "tiny_graph.hpp"

#include <gtest/gtest.h>

#include <cstdint>
#include <span>

using fbt::test::custom_graph;

namespace
{
    // LC4 left and right (0 1). LPLC2 (2 3). Giant fiber (4). Turn pair (5 6).
    fbt::Graph escape_graph()
    {
        return custom_graph(
            7, {{{4, 3000}, {5, 3000}}, {{4, 3000}, {6, 3000}}, {{4, 3000}, {5, 3000}}, {{4, 3000}, {6, 3000}}, {}, {}, {}}, {1, 1, 1, 1, 1, 1, 1});
    }

    fbt::BrainWiring escape_wiring() { return {{{{0}, {1}}}, {{{2}, {3}}}, {4}, {{{5}, {6}}}}; }

    constexpr fbt::LoomingObservation right_threat{40.0, 150.0, 20.0, 1.0};
    constexpr fbt::LoomingObservation left_threat{40.0, 150.0, -20.0, 1.0};
    constexpr fbt::LoomingObservation still_threat{40.0, 0.0, 20.0, 1.0};
    constexpr std::uint32_t slice_steps = 400;

    std::uint64_t input_spikes(const fbt::Brain &brain, std::span<const std::uint32_t> lc4, std::span<const std::uint32_t> lplc2)
    {
        return brain.network().spikes(lc4) + brain.network().spikes(lplc2);
    }
}

TEST(Brain, DrivesOnlyTheSideTheObjectIsOn)
{
    const fbt::Graph graph        = escape_graph();
    const fbt::BrainWiring wiring = escape_wiring();
    fbt::Brain brain(graph, 7, escape_wiring());
    brain.advance(right_threat, slice_steps);
    EXPECT_GT(input_spikes(brain, wiring.lc4[1], wiring.lplc2[1]), 0u);
    EXPECT_EQ(input_spikes(brain, wiring.lc4[0], wiring.lplc2[0]), 0u);
}

TEST(Brain, SwitchingSidesSilencesTheSideItLeft)
{
    const fbt::Graph graph        = escape_graph();
    const fbt::BrainWiring wiring = escape_wiring();
    fbt::Brain brain(graph, 7, escape_wiring());
    brain.advance(right_threat, slice_steps);
    brain.advance(left_threat, slice_steps);
    EXPECT_EQ(input_spikes(brain, wiring.lc4[1], wiring.lplc2[1]), 0u);
    EXPECT_GT(input_spikes(brain, wiring.lc4[0], wiring.lplc2[0]), 0u);
}

TEST(Brain, StopsDrivingWhenTheObjectStopsExpanding)
{
    const fbt::Graph graph        = escape_graph();
    const fbt::BrainWiring wiring = escape_wiring();
    fbt::Brain brain(graph, 7, escape_wiring());
    brain.advance(right_threat, slice_steps);
    ASSERT_GT(input_spikes(brain, wiring.lc4[1], wiring.lplc2[1]), 0u);
    brain.advance(still_threat, slice_steps);
    EXPECT_EQ(input_spikes(brain, wiring.lc4[1], wiring.lplc2[1]), 0u);
    EXPECT_EQ(input_spikes(brain, wiring.lc4[0], wiring.lplc2[0]), 0u);
}

TEST(Brain, EscapesAwayFromTheStimulatedSide)
{
    const fbt::Graph graph = escape_graph();
    fbt::Brain right(graph, 7, escape_wiring());
    const fbt::BrainSlice from_right = right.advance(right_threat, slice_steps);
    EXPECT_EQ(from_right.thrust, 1.0f);
    EXPECT_LT(from_right.turn, 0.0f);

    fbt::Brain left(graph, 7, escape_wiring());
    const fbt::BrainSlice from_left = left.advance(left_threat, slice_steps);
    EXPECT_EQ(from_left.thrust, 1.0f);
    EXPECT_GT(from_left.turn, 0.0f);
}

TEST(Brain, MutedBrainCommandsNothing)
{
    const fbt::Graph graph = escape_graph();
    fbt::Brain brain(graph, 7, escape_wiring());
    brain.set_muted(true);
    const fbt::BrainSlice slice = brain.advance(right_threat, slice_steps);
    EXPECT_GT(slice.giant_fiber_spikes, 0u) << "the brain still runs";
    EXPECT_EQ(slice.thrust, 0.0f);
    EXPECT_EQ(slice.turn, 0.0f);
}
