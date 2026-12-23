#include "brain.hpp"
#include "data_fixture.hpp"
#include "model.hpp"

#include <gtest/gtest.h>

#include <cstdint>

using fbt::test::data_graph;

namespace
{
    constexpr std::uint32_t updates_per_second = 60;

    std::uint32_t steps_owed(std::uint32_t update)
    {
        const auto steps = static_cast<std::uint32_t>(fbt::model::steps_per_second);

        return (update + 1) * steps / updates_per_second - update * steps / updates_per_second;
    }

    fbt::BrainSlice approach(fbt::Brain &brain, double bearing_deg)
    {
        fbt::BrainSlice slice;
        for (std::uint32_t update = 0; update < 12; ++update)
        {
            slice = brain.advance({40.0, 150.0, bearing_deg, 1.0}, steps_owed(update));
        }

        return slice;
    }
}

TEST(LoomingBrain, WiresTheFrozenMotorMap)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();
    EXPECT_EQ(wiring->giant_fiber.size(), 2u);
    EXPECT_EQ(wiring->turn[0].size(), 1u);
    EXPECT_EQ(wiring->turn[1].size(), 1u);

    for (std::size_t side = 0; side < 2; ++side)
    {
        EXPECT_GT(wiring->lc4[side].size(), 0u);
        EXPECT_GT(wiring->lplc2[side].size(), 0u);
    }
}

TEST(LoomingBrain, EscapesAwayFromAThreatOnEitherSide)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();

    fbt::Brain right(data_graph(), fbt::model::reference_seed, *wiring);
    const fbt::BrainSlice from_right = approach(right, 30.0);
    EXPECT_EQ(from_right.thrust, 1.0f);
    EXPECT_LT(from_right.turn, -0.25f) << "a threat on the right turns the body left";

    fbt::Brain left(data_graph(), fbt::model::reference_seed, *wiring);
    const fbt::BrainSlice from_left = approach(left, -30.0);
    EXPECT_EQ(from_left.thrust, 1.0f);
    EXPECT_GT(from_left.turn, 0.25f) << "a threat on the left turns the body right";
}

TEST(LoomingBrain, ReleasesEscapeAndRespondsAgainOnEitherSide)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();

    for (double bearing: {-30.0, 30.0})
    {
        SCOPED_TRACE(bearing);
        fbt::Brain brain(data_graph(), 401, *wiring);
        fbt::BrainSlice slice;
        for (std::uint32_t update = 0; update < updates_per_second; ++update)
        {
            slice = brain.advance({40.0, 150.0, bearing, 1.0}, steps_owed(update));
        }

        ASSERT_EQ(slice.thrust, 1.0f);
        ASSERT_LT(slice.turn * bearing, 0.0);

        for (std::uint32_t update = 0; update < 3 * updates_per_second; ++update)
        {
            slice = brain.advance({}, steps_owed(update));

            if (update >= 2 * updates_per_second)
            {
                ASSERT_EQ(slice.thrust, 0.0f) << update;
            }
        }

        const auto renewed = approach(brain, -bearing);
        EXPECT_EQ(renewed.thrust, 1.0f);
        EXPECT_GT(renewed.turn * bearing, 0.0);
    }
}

TEST(LoomingBrain, MutedBrainCommandsNothing)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();

    fbt::Brain brain(data_graph(), fbt::model::reference_seed, *wiring);
    brain.set_muted(true);
    const fbt::BrainSlice slice = approach(brain, 30.0);
    EXPECT_GT(slice.giant_fiber_spikes, 0u) << "the brain still runs";
    EXPECT_EQ(slice.thrust, 0.0f);
    EXPECT_EQ(slice.turn, 0.0f);
}
