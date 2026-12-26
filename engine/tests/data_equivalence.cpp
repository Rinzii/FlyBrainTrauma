#include "brain.hpp"
#include "data_fixture.hpp"
#include "reference/network.hpp"

#include <ccmath/math/basic/max.hpp>

#include <gtest/gtest.h>

#include <bit>
#include <numeric>

namespace
{
    void compare_state(const fbt::ScalarNetwork &reference, const fbt::Network &network)
    {
        ASSERT_EQ(network.step_index(), reference.step_index());
        ASSERT_EQ(network.total_spikes(), reference.total_spikes());

        for (std::uint32_t i = 0; i < fbt::test::data_graph().neuron_count; ++i)
        {
            ASSERT_EQ(std::bit_cast<std::uint32_t>(network.membrane(i)), std::bit_cast<std::uint32_t>(reference.membrane(i))) << i;
            ASSERT_EQ(std::bit_cast<std::uint32_t>(network.current(i)), std::bit_cast<std::uint32_t>(reference.current(i))) << i;
            ASSERT_EQ(network.spikes(i), reference.spikes(i)) << i;
        }

        ASSERT_EQ(network.active_count(), reference.active_count());
    }
}

TEST(Equivalence, MatchesTheTextbookNetworkThroughChangingInput)
{
    const auto &graph = fbt::test::data_graph();
    const auto wiring = fbt::looming_wiring(graph);
    ASSERT_TRUE(wiring);

    fbt::ScalarNetwork reference(graph, 401);
    fbt::Network network(graph, 401);
    std::uint32_t busiest = 0;
    for (std::uint32_t slice = 0; slice < 60; ++slice)
    {
        SCOPED_TRACE(slice);
        if (slice % 6 == 0)
        {
            const auto phase = slice / 6;
            const auto drive = [&](auto &target)
            {
                target.clear_counts();
                target.clear_stimuli();
                const auto side = phase % 2;
                if (phase < 2 || phase == 9)
                {
                    target.set_stimulus(wiring->lc4[side], 150.0);
                    target.set_stimulus(wiring->lplc2[side], 150.0);
                }

                if (phase >= 1 && phase < 4)
                {
                    target.set_stimulus(wiring->lc10d[side], 50.0);
                    target.set_stimulus(wiring->sugar[0], 120.0);
                    target.set_stimulus(wiring->sugar[1], 100.0);
                    target.set_stimulus(wiring->sugar[2], 80.0);
                }
            };

            drive(reference);
            drive(network);
        }

        const auto steps = slice % 3 == 2 ? 36u : 32u;
        reference.run(steps);
        network.run(steps);
        busiest = ccm::max(busiest, network.active_count());
        ASSERT_NO_FATAL_FAILURE(compare_state(reference, network));
    }

    EXPECT_GT(busiest, 20000u);
}

TEST(Equivalence, EveryNeuronStimulatedThenReleased)
{
    const auto &graph = fbt::test::data_graph();
    std::vector<std::uint32_t> neurons(graph.neuron_count);
    std::iota(neurons.begin(), neurons.end(), 0u);

    fbt::ScalarNetwork reference(graph, 7);
    fbt::Network network(graph, 7);
    reference.set_stimulus(neurons, 2000.0);
    network.set_stimulus(neurons, 2000.0);
    reference.run(4);
    network.run(4);
    ASSERT_NO_FATAL_FAILURE(compare_state(reference, network));

    reference.clear_stimuli();
    network.clear_stimuli();
    for (int i = 0; i < 6; ++i)
    {
        SCOPED_TRACE(i);
        reference.run(4);
        network.run(4);
        ASSERT_NO_FATAL_FAILURE(compare_state(reference, network));
    }
}
