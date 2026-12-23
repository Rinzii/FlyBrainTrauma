#include "brain.hpp"
#include "data_fixture.hpp"
#include "reference/network.hpp"

#include <gtest/gtest.h>

#include <algorithm>
#include <bit>
#include <numeric>

namespace
{
    void compare_state(const fbt::ScalarNetwork &reference, const fbt::Network &packed)
    {
        ASSERT_EQ(packed.step_index(), reference.step_index());
        ASSERT_EQ(packed.total_spikes(), reference.total_spikes());
        ASSERT_TRUE(std::ranges::equal(packed.last_step_spikes(), reference.last_step_spikes()));

        for (std::uint32_t i = 0; i < fbt::test::data_graph().neuron_count; ++i)
        {
            ASSERT_EQ(std::bit_cast<std::uint32_t>(packed.membrane(i)), std::bit_cast<std::uint32_t>(reference.membrane(i))) << i;
            ASSERT_EQ(std::bit_cast<std::uint32_t>(packed.current(i)), std::bit_cast<std::uint32_t>(reference.current(i))) << i;
            ASSERT_EQ(packed.spikes(i), reference.spikes(i)) << i;
        }

        ASSERT_EQ(packed.active_count(), reference.active_count());
    }
}

TEST(Equivalence, PreservesSpikeOrderStateAndResidualCurrent)
{
    const auto &graph = fbt::test::data_graph();
    const auto wiring = fbt::looming_wiring(graph);
    ASSERT_TRUE(wiring);

    fbt::ScalarNetwork reference(graph, 401);
    fbt::Network packed(graph, 401);
    for (std::uint32_t step = 0; step < 4000; ++step)
    {
        SCOPED_TRACE(step);
        if (step % 400 == 0)
        {
            const auto drive = [&](auto &network)
            {
                network.clear_counts();
                network.clear_stimuli();
                const auto side = (step / 400) % 2;
                if (step < 800 || step == 3600)
                {
                    network.set_stimulus(wiring->lc4[side], 150.0);
                    network.set_stimulus(wiring->lplc2[side], 150.0);
                }

                if (step >= 400 && step < 1600)
                {
                    network.set_stimulus(wiring->lc10d[side], 50.0);
                    network.set_stimulus(wiring->sugar[0], 120.0);
                    network.set_stimulus(wiring->sugar[1], 100.0);
                    network.set_stimulus(wiring->sugar[2], 80.0);
                }
            };

            drive(reference);
            drive(packed);
        }

        reference.step();
        packed.step();
        ASSERT_TRUE(std::ranges::equal(packed.last_step_spikes(), reference.last_step_spikes()));

        if (step == 1071)
        {
            EXPECT_EQ(reference.active_count(), 30578u);
        }

        if (step % 50 == 49 || step == 1071 || packed.active_count() != reference.active_count())
        {
            ASSERT_NO_FATAL_FAILURE(compare_state(reference, packed));
        }
    }
}

TEST(Equivalence, EveryNeuronStimulatedThenReleased)
{
    const auto &graph = fbt::test::data_graph();
    std::vector<std::uint32_t> neurons(graph.neuron_count);
    std::iota(neurons.begin(), neurons.end(), 0u);

    fbt::ScalarNetwork reference(graph, 7);
    fbt::Network packed(graph, 7);
    reference.set_stimulus(neurons, 2000.0);
    packed.set_stimulus(neurons, 2000.0);
    reference.run(2);
    packed.run(2);
    ASSERT_NO_FATAL_FAILURE(compare_state(reference, packed));

    reference.clear_stimuli();
    packed.clear_stimuli();
    for (int i = 0; i < 20; ++i)
    {
        SCOPED_TRACE(i);
        reference.step();
        packed.step();
        ASSERT_NO_FATAL_FAILURE(compare_state(reference, packed));
    }
}
