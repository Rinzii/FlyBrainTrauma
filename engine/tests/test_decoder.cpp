#include "decoder.hpp"

#include <ccmath/math/expo/exp.hpp>
#include <ccmath/math/expo/log.hpp>

#include <gtest/gtest.h>

#include <cstdint>

namespace
{
    constexpr double slice_ms = 50.0;

    std::uint32_t spikes_at(double rate_hz) { return static_cast<std::uint32_t>(rate_hz * slice_ms / 1000.0); }

    double turn_alpha() { return 1.0 - ccm::exp(-slice_ms / fbt::Decoder::turn_tau_ms); }
}

TEST(Decoder, StartsStill)
{
    const fbt::Decoder decoder(1, 1);
    EXPECT_EQ(decoder.thrust(), 0.0f);
    EXPECT_EQ(decoder.turn(), 0.0f);
}

TEST(Decoder, AnyGiantFiberSpikeGivesFullThrust)
{
    fbt::Decoder decoder(1, 1);
    decoder.update(1, 0, 0, slice_ms);
    EXPECT_EQ(decoder.thrust(), 1.0f);
}

TEST(Decoder, IsolatedAfterFiringDoesNotRefreshEscape)
{
    fbt::Decoder decoder(1, 1);
    decoder.update(30, 0, 20, slice_ms);
    ASSERT_EQ(decoder.thrust(), 1.0f);

    for (int tick = 0; tick < 90; ++tick)
    {
        decoder.update(tick % 3 == 0 ? 0u : 1u, 0, 0, slice_ms);

        if (tick >= 32)
        {
            ASSERT_EQ(decoder.thrust(), 0.0f) << tick;
        }
    }

    decoder.update(0, 1, 0, 0.5);
    EXPECT_EQ(decoder.thrust(), 0.0f);
    decoder.update(1, 0, 0, 0.5);
    EXPECT_EQ(decoder.thrust(), 1.0f);
}

TEST(Decoder, AQuietIntervalRearmsTheSingleSpikeResponse)
{
    fbt::Decoder decoder(1, 1);
    decoder.update(1, 0, 0, slice_ms);
    decoder.update(0, 0, 0, 500.0);
    decoder.update(1, 0, 0, slice_ms);
    EXPECT_EQ(decoder.thrust(), 1.0f);
}

TEST(Decoder, ThrustDecaysWithItsTimeConstant)
{
    fbt::Decoder decoder(1, 1);
    decoder.update(1, 0, 0, slice_ms);
    for (int s = 0; s < 10; ++s)
    {
        decoder.update(0, 0, 0, fbt::Decoder::thrust_tau_ms / 10.0);
    }

    EXPECT_NEAR(decoder.thrust(), ccm::exp(-1.0), 1e-6) << "one time constant of silence";
}

TEST(Decoder, ThrustIsAnExplicitZeroBelowItsFloor)
{
    fbt::Decoder decoder(1, 1);
    decoder.update(1, 0, 0, slice_ms);
    const double floor_ms = fbt::Decoder::thrust_tau_ms * ccm::log(1.0 / fbt::Decoder::thrust_floor);
    decoder.update(0, 0, 0, 0.99 * floor_ms);
    EXPECT_GT(decoder.thrust(), 0.0f) << "just above the floor";
    decoder.update(0, 0, 0, 0.02 * floor_ms);
    EXPECT_EQ(decoder.thrust(), 0.0f) << "just below the floor";
}

TEST(Decoder, TurnsAwayFromTheMoreActiveSide)
{
    fbt::Decoder right_active(1, 1);
    right_active.update(0, 0, spikes_at(200.0), slice_ms);
    EXPECT_LT(right_active.turn(), 0.0f) << "more activity on the right turns the body left";

    fbt::Decoder left_active(1, 1);
    left_active.update(0, spikes_at(200.0), 0, slice_ms);
    EXPECT_GT(left_active.turn(), 0.0f) << "more activity on the left turns the body right";
}

TEST(Decoder, TurnFollowsTheNormalizedRateDifferenceThroughItsLowPass)
{
    fbt::Decoder decoder(1, 1);
    decoder.update(0, spikes_at(100.0), spikes_at(300.0), slice_ms);
    const double raw = (100.0 - 300.0) / fbt::Decoder::turn_norm_hz;
    EXPECT_NEAR(decoder.turn(), turn_alpha() * raw, 1e-6);
}

TEST(Decoder, DividesEachCountByItsPopulationSize)
{
    fbt::Decoder decoder(2, 1);
    decoder.update(0, 10, 10, slice_ms);
    const double raw = (100.0 - 200.0) / fbt::Decoder::turn_norm_hz;
    EXPECT_NEAR(decoder.turn(), turn_alpha() * raw, 1e-6) << "ten spikes over two left cells is half the rate";
}

TEST(Decoder, ClipsEachRateAtTheNormalizationRate)
{
    fbt::Decoder saturated(1, 1);
    for (int s = 0; s < 100; ++s)
    {
        saturated.update(0, 0, spikes_at(2.0 * fbt::Decoder::turn_norm_hz), slice_ms);
    }

    EXPECT_GE(saturated.turn(), -1.0f);
    EXPECT_NEAR(saturated.turn(), -1.0f, 1e-4) << "a saturated side settles at a full turn";

    fbt::Decoder both(1, 1);
    both.update(0, spikes_at(2.0 * fbt::Decoder::turn_norm_hz), spikes_at(1.5 * fbt::Decoder::turn_norm_hz), slice_ms);
    EXPECT_EQ(both.turn(), 0.0f) << "two saturated sides cancel";
}

TEST(Decoder, MutedOutputsReadZeroWhileTheStateKeepsTracking)
{
    fbt::Decoder decoder(1, 1);
    decoder.set_muted(true);
    decoder.update(1, 0, spikes_at(300.0), slice_ms);
    EXPECT_EQ(decoder.thrust(), 0.0f);
    EXPECT_EQ(decoder.turn(), 0.0f);

    decoder.set_muted(false);
    EXPECT_EQ(decoder.thrust(), 1.0f) << "unmuting shows the current state";
    EXPECT_LT(decoder.turn(), 0.0f);
}
