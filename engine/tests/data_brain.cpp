#include "brain.hpp"
#include "checkpoint.hpp"
#include "data_fixture.hpp"
#include "fbt.h"
#include "model.hpp"

#include <gtest/gtest.h>

#include <cstdint>
#include <cstring>
#include <memory>
#include <utility>

using fbt::test::data_graph;
using fbt::test::raw_graph;

namespace
{
    constexpr std::uint32_t updates_per_second = 60;

    std::uint32_t steps_owed(std::uint32_t update)
    {
        const auto due = [](std::uint32_t count) { return count * fbt::model::steps_per_second / updates_per_second / fbt::window_steps * fbt::window_steps; };

        return due(update + 1) - due(update);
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

    struct Outcome
    {
        std::uint32_t resets = 0;
        std::uint32_t rests  = 0;
        std::uint64_t spikes = 0;
        double lean          = 0.0;
    };

    Outcome watch(fbt::Brain &brain, std::uint32_t &update, std::uint32_t updates, const fbt::LoomingObservation &seen, const fbt::CrewStimulus &crew,
        std::uint32_t pulse = 1)
    {
        Outcome outcome;
        for (const std::uint32_t end = update + updates; update != end; ++update)
        {
            auto now         = crew;
            now.contact      = crew.contact && update % 16 < pulse;
            const auto slice = brain.advance(seen, steps_owed(update), now);
            outcome.resets += (slice.flags & FBT_COMMAND_FLAG_DISCHARGED) != 0;
            outcome.rests += (slice.flags & FBT_COMMAND_FLAG_RESTING) != 0;
            outcome.spikes += slice.spikes;
            outcome.lean += slice.approach;
        }

        return outcome;
    }

    std::unique_ptr<fbt::Brain> storming(const fbt::BrainWiring &wiring)
    {
        constexpr std::uint64_t seed = 416;
        constexpr double loud_hum_hz = 24'000.0;
        fbt::Brain brain(raw_graph(), seed, wiring);
        std::uint32_t update = 0;
        for (std::uint32_t bout = 0; bout < 2; ++bout)
        {
            watch(brain, update, bout * 90, {}, {});
            watch(brain, update, updates_per_second, {}, {.left = 0.6});
            watch(brain, update, 90, {}, {.contact = true}, 16);
        }

        auto state = fbt::Checkpoint::capture(brain);
        std::memcpy(state.data() + 64, &loud_hum_hz, sizeof(loud_hum_hz));

        return fbt::Checkpoint::restore(raw_graph(), wiring, seed, state);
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

TEST(LoomingBrain, GoesQuietAfterAThreatOrAReward)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();

    const fbt::CrewStimulus praised{.left = 0.6, .contact = true, .experience = {.cue = {0x00ff00ffu, 0x0f0f0f0fu}, .reward = 32}};
    for (const bool threat: {true, false})
    {
        for (std::uint64_t seed: {401ull, 8320ull})
        {
            SCOPED_TRACE(seed);
            fbt::Brain brain(data_graph(), seed, *wiring);
            std::uint32_t update = 0;
            if (threat)
            {
                watch(brain, update, updates_per_second, {40.0, 150.0, 30.0, 1.0}, {});
            }
            else
            {
                watch(brain, update, 5 * updates_per_second, {}, praised, 16);
            }

            const auto after = watch(brain, update, 10 * updates_per_second, {}, {});
            EXPECT_EQ(after.rests + after.resets, 0u);
            EXPECT_EQ(watch(brain, update, updates_per_second, {}, {}).spikes, 0u);
            EXPECT_GT(approach(brain, -30.0).turn, 0.5f);
        }
    }
}

TEST(LoomingBrain, WorkNeverSetsOffAStorm)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();

    for (std::uint64_t seed: {401ull, 403ull, 440ull, 8320ull})
    {
        SCOPED_TRACE(seed);
        fbt::Brain brain(data_graph(), seed, *wiring);
        std::uint32_t update = 0;
        const auto steady    = watch(brain, update, 10 * updates_per_second, {}, {.contact = true}, 16);
        EXPECT_EQ(steady.rests + steady.resets, 0u);
        EXPECT_LT(steady.spikes, 40'000u * 10);
        for (std::uint32_t bout = 0; bout < 4; ++bout)
        {
            const auto lean = watch(brain, update, updates_per_second, {}, {.left = 0.6});
            const auto work = watch(brain, update, 90, {}, {.contact = true}, 16);
            const auto calm = watch(brain, update, 90, {}, {});
            EXPECT_EQ(lean.rests + work.rests + calm.rests + lean.resets + work.resets + calm.resets, 0u);
        }

        EXPECT_LT(watch(brain, update, updates_per_second, {}, {}).spikes, 400u * updates_per_second);
    }
}

TEST(LoomingBrain, AStormSetOffByWorkEndsAndOffersAreHeardAgain)
{
    const auto wiring = fbt::looming_wiring(raw_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();

    for (const auto [seed, bouts]: {std::pair{403ull, 3u}, std::pair{440ull, 4u}, std::pair{404ull, 8u}})
    {
        SCOPED_TRACE(seed);
        fbt::Brain brain(raw_graph(), seed, *wiring);
        std::uint32_t update = 0;
        std::uint32_t resets = 0;
        for (std::uint32_t bout = 0; bout < bouts; ++bout)
        {
            resets += watch(brain, update, updates_per_second, {}, {.left = 0.6}).resets;
            resets += watch(brain, update, 90, {}, {.contact = true}, 16).resets;
            resets += watch(brain, update, 90, {}, {}).resets;
        }

        resets += watch(brain, update, updates_per_second, {}, {}).resets;
        EXPECT_GT(resets, 0u);
        EXPECT_LT(watch(brain, update, updates_per_second, {}, {}).spikes, 400u * updates_per_second);
        EXPECT_GT(watch(brain, update, updates_per_second, {}, {.right = 0.4}).lean, 0.1 * updates_per_second);
    }
}

TEST(LoomingBrain, AStormIsNoticedBehindOffersAndWork)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();
    const auto brain = storming(*wiring);
    ASSERT_NE(brain, nullptr);

    std::uint32_t update = 0;
    const fbt::CrewStimulus busy{.left = 0.9, .right = 0.7, .contact = true};
    EXPECT_GT(watch(*brain, update, updates_per_second, {}, busy, 3).spikes, 1'200u * updates_per_second);
    EXPECT_EQ(watch(*brain, update, 6 * updates_per_second, {}, busy, 3).resets, 1u);
    EXPECT_LT(watch(*brain, update, updates_per_second, {}, busy, 3).spikes, 400u * updates_per_second);
}

TEST(LoomingBrain, RousingEndsAStormAtOnce)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();
    const auto brain = storming(*wiring);
    ASSERT_NE(brain, nullptr);

    std::uint32_t update = 0;
    brain->rouse();
    EXPECT_EQ(watch(*brain, update, 1, {}, {}).resets, 1u);
    EXPECT_LT(watch(*brain, update, updates_per_second, {}, {}).spikes, 400u * updates_per_second);
    EXPECT_GT(watch(*brain, update, updates_per_second, {}, {.right = 0.6}).lean, 0.1 * updates_per_second);
}

TEST(LoomingBrain, RousingKeepsWhatABrainLearned)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();
    fbt::Brain brain(data_graph(), 832, *wiring);
    std::uint32_t update = 0;
    watch(brain, update, 30, {}, {.left = 0.6, .experience = {.cue = {11, 0}}});
    watch(brain, update, 3, {}, {.left = 0.6, .experience = {.cue = {11, 0}, .reward = 3}});
    watch(brain, update, 30, {}, {});
    const auto learned = brain.memory().reading();
    ASSERT_GT(learned.modified, 0u);

    brain.rouse();
    EXPECT_EQ(watch(brain, update, 1, {}, {}).resets, 1u);
    EXPECT_EQ(brain.memory().reading().modified, learned.modified);
    EXPECT_EQ(brain.memory().reading().pairings, learned.pairings);
    EXPECT_NEAR(brain.memory().reading().stable + brain.memory().reading().labile, learned.stable + learned.labile, 0.01f * (learned.stable + learned.labile));
}

TEST(LoomingBrain, ABusyBrainIsNotMistakenForAStorm)
{
    const auto wiring = fbt::looming_wiring(data_graph());
    ASSERT_TRUE(wiring.has_value()) << wiring.error();

    for (std::uint64_t seed: {501ull, 502ull, 503ull})
    {
        SCOPED_TRACE(seed);
        fbt::Brain brain(data_graph(), seed, *wiring);
        std::uint32_t update = 0;
        const fbt::CrewStimulus offers{.left = 0.9, .right = 0.7};
        for (std::uint32_t bout = 0; bout < 3; ++bout)
        {
            EXPECT_EQ(watch(brain, update, updates_per_second, {}, offers).rests, 0u);
            EXPECT_EQ(watch(brain, update, 4 * updates_per_second, {40.0, 150.0, 30.0, 1.0}, offers).rests, 0u);
            EXPECT_EQ(watch(brain, update, updates_per_second, {}, {}).rests, 0u);
        }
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
