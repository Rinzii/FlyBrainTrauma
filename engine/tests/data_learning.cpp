#include "brain.hpp"
#include "checkpoint.hpp"
#include "data_fixture.hpp"
#include "fbt.h"

#include <ccmath/math/basic/fabs.hpp>
#include <ccmath/math/basic/min.hpp>

#include <algorithm>
#include <array>
#include <cstring>
#include <iostream>
#include <limits>

namespace
{
    using namespace fbt;

    const BrainWiring &wiring()
    {
        static const auto map = *looming_wiring(test::data_graph());

        return map;
    }

    void rest(Brain &brain, std::uint32_t steps, bool learn = true)
    {
        while (steps)
        {
            const auto slice = ccm::min(steps, steps % 100 == 36 ? 36u : 32u);
            brain.advance({}, slice, {.experience = {.learn = learn}});
            steps -= slice;
        }
    }

    void pair(Brain &brain, std::uint32_t cue, bool rewarded, bool learn, bool unpaired)
    {
        brain.advance({}, 32, {.experience = {{cue, cue}, 0, 0, learn}});
        rest(brain, unpaired ? 6000 : 68, learn);
        brain.advance({}, 32, {.experience = {{}, rewarded ? 3u : 0u, rewarded ? 0u : 3u, learn}});
        rest(brain, 5800, learn);
    }

    void train(Brain &brain, std::uint32_t a, std::uint32_t b, bool learn = true, bool unpaired = false)
    {
        for (int i = 0; i < 8; ++i)
        {
            pair(brain, a, true, learn, unpaired);
            pair(brain, b, false, learn, unpaired);
        }
    }

    template<int value>
    std::vector<std::byte> append(std::span<const std::byte> state)
    {
        std::vector next(state.begin(), state.end());
        next.push_back(std::byte{value});

        return next;
    }

    float test_choice(Brain &brain, std::uint32_t left, std::uint32_t right)
    {
        float output = 0;
        for (int i = 0; i < 12; ++i)
        {
            const auto slice = brain.advance({}, i % 3 == 2 ? 36 : 32, {0.55, 0.55, false, {{left, right}, 0, 0, false}});
            output += slice.approach;
        }

        return output / 12.0f;
    }

    float preference(const Brain &brain, std::uint32_t a, std::uint32_t b)
    {
        auto left  = brain;
        auto right = brain;

        return (test_choice(right, b, a) - test_choice(left, a, b)) * 0.5f;
    }
}

TEST(Conditioning, UsesIdentifiedContactsOnTheSameSide)
{
    const auto &g   = fbt::test::data_graph();
    const auto &map = wiring().mushroom;
    ASSERT_NE(map, nullptr);
    ASSERT_EQ(map->cells.size(), 1342u);
    std::array<unsigned, 2> counts{};
    for (const auto &cell: map->cells)
    {
        ASSERT_EQ(g.type_name(cell.neuron), "KCg-m");
        for (std::size_t j = 0; j < 2; ++j)
        {
            const auto k = cell.edge[j];
            if (k != UINT32_MAX)
            {
                EXPECT_GE(k, g.row_ptr[cell.neuron]);
                EXPECT_LT(k, g.row_ptr[cell.neuron + 1]);
                EXPECT_EQ(g.side_name(cell.neuron), g.side_name(g.post_idx[k]));
                EXPECT_EQ(g.type_name(g.post_idx[k]), j ? "MBON11" : "MBON01");
                ++counts[j];
            }
        }
    }

    EXPECT_EQ(counts[0], 1338u);
    EXPECT_EQ(counts[1], 1337u);
    EXPECT_EQ(map->dopamine[0].size(), 44u);
    EXPECT_EQ(map->dopamine[1].size(), 2u);
}

TEST(Conditioning, BackgroundActivityIsNotARewardOrAnObservation)
{
    Memory memory(wiring().mushroom);
    std::vector<std::uint32_t> spikes(fbt::test::data_graph().neuron_count, 7);
    memory.present({{1, 1}}, 0);
    memory.update(spikes, {{1, 1}}, 33);
    EXPECT_GT(memory.reading().dopamine[0], 0.0f);
    EXPECT_GT(memory.reading().dopamine[1], 0.0f);
    EXPECT_EQ(memory.reading().pairings, 0u);
    EXPECT_EQ(memory.reading().labile, 0.0f);
    EXPECT_EQ(memory.reading().modified, 120u);
    memory.present({{}, 3, 0}, 33);
    memory.update(spikes, {{}, 3, 0}, 33);
    EXPECT_EQ(memory.reading().pairings, 1u);
    EXPECT_GT(memory.reading().labile, 0.0f);
    for (const auto &trace: memory.traces())
    {
        ASSERT_EQ(trace.synapse[1].labile, 0.0f);
    }

    memory.present({{}, 3, 0}, 66);
    std::ranges::fill(spikes, 0u);
    memory.update(spikes, {{}, 3, 0}, 34);
    EXPECT_EQ(memory.reading().pairings, 1u);
}

TEST(Conditioning, ReinforcedOutcomesAndMovedMemoriesPresentThroughTheThrottle)
{
    Memory memory(wiring().mushroom);
    const auto kenyon = [&](const Experience &input, std::uint64_t step)
    { return static_cast<std::size_t>(std::ranges::count_if(memory.present(input, step), [](const Pulse &pulse) { return pulse.repeats == 1; })); };

    constexpr auto burst = 2 * MushroomBody::pattern;
    EXPECT_EQ(kenyon({{1, 1}}, 1000), burst);
    EXPECT_EQ(kenyon({{2, 2}}, 1033), 0u);
    EXPECT_EQ(kenyon({{2, 2}, 3, 0}, 1066), burst);
    EXPECT_EQ(kenyon({{3, 3}, 3, 0}, 1099), burst);
    EXPECT_EQ(kenyon({{3, 3}, 0, 3}, 1132), 0u);
    EXPECT_EQ(kenyon({{4, 4}}, 1299), burst);
    EXPECT_EQ(kenyon({{4, 4}}, 33), burst);
}

TEST(Conditioning, UnfamiliarCuesDoNotSteer)
{
    for (std::uint32_t first = 1; first <= 16; first += 5)
    {
        const auto second = first % 16 + 1;
        Brain naive(fbt::test::data_graph(), 9001 + first, wiring());
        for (int i = 0; i < 60; ++i)
        {
            const auto slice = naive.advance({}, i % 3 == 2 ? 36 : 32, {.experience = {{first, second}}});
            ASSERT_LT(ccm::abs(slice.approach), 0.1f) << "cues " << first << " and " << second << " at slice " << i;
        }
    }
}

TEST(Conditioning, RepeatedInputHabituatesAndSpacedTrainingConsolidates)
{
    Brain animal(fbt::test::data_graph(), 227, wiring());
    auto spaced   = animal;
    auto single   = animal;
    auto rapid    = animal;
    auto response = [&]
    {
        animal.advance({}, 32, {.experience = {{1, 1}}});
        const auto &reading = animal.memory().reading();

        return reading.output_spikes[0] + reading.output_spikes[1];
    };

    const auto initial = response();
    EXPECT_GT(initial, 0u);
    for (int i = 0; i < 30; ++i)
    {
        rest(animal, 168);
        response();
    }

    rest(animal, 168);
    EXPECT_LT(response(), initial);
    rest(animal, 20000);
    EXPECT_GE(response(), initial);

    pair(single, 1, true, true, false);
    EXPECT_GT(single.memory().reading().labile, 0.0f);
    for (int j = 0; j < 6; ++j)
    {
        pair(spaced, 1, true, true, false);
        rapid.advance({}, 32, {.experience = {{1, 1}, 3, 0}});
        rest(rapid, 68);
    }

    EXPECT_GT(spaced.memory().reading().stable, single.memory().reading().stable);
    EXPECT_GT(spaced.memory().reading().stable, rapid.memory().reading().stable);
}

TEST(Conditioning, GainOnlyInterventionChangesOutputSpikes)
{
    Brain animal(fbt::test::data_graph(), 267, wiring());
    train(animal, 1, 2);
    auto intact  = animal.network();
    auto blocked = intact;
    intact.clear_counts();
    blocked.clear_counts();
    const auto pulses = animal.memory().present({{1, 1}}, intact.step_index());
    intact.run(32, pulses, &animal.memory());
    blocked.run(32, pulses);
    const auto &outputs = wiring().mushroom->output;
    EXPECT_LT(intact.spikes(outputs[0][0]) + intact.spikes(outputs[1][0]), blocked.spikes(outputs[0][0]) + blocked.spikes(outputs[1][0]));
    EXPECT_EQ(intact.step_index(), blocked.step_index());
}

TEST(Conditioning, ASaveFromAnotherFormatOrGraphIsRefused)
{
    const auto &graph = fbt::test::data_graph();
    Brain source(graph, 832, wiring());
    source.advance({}, 36, {0.9, 0.3, true, {{1, 2}, 3, 0}});
    const auto bytes = Checkpoint::capture(source);
    ASSERT_NE(Checkpoint::restore(graph, wiring(), 832, bytes), nullptr);
    for (const auto offset: {0u, 4u, 8u, 16u})
    {
        auto foreign = bytes;
        foreign[offset] ^= std::byte{64};
        EXPECT_EQ(Checkpoint::restore(graph, wiring(), 832, foreign), nullptr) << "byte " << offset;
    }
}

TEST(Conditioning, TheSavedLayoutOnlyChangesWithTheMemoryVersion)
{
    Brain source(fbt::test::data_graph(), 832, wiring());
    source.advance({}, 36, {0.9, 0.3, true, {{1, 2}, 3, 0}});
    const auto traces = wiring().mushroom->cells.size() * 40;
    const auto cells  = source.network().active_count() * 36;
    EXPECT_EQ(FBT_MEMORY_VERSION, 1u);
    EXPECT_EQ(Checkpoint::capture(source).size(), 216 + traces + cells);
}

TEST(Conditioning, ALearnedCueKeepsItsKenyonCells)
{
    Brain animal(fbt::test::data_graph(), 832, wiring());
    std::uint64_t cells = 0;
    for (std::uint32_t cue = 1; cue <= 64; ++cue)
    {
        auto fresh = animal;
        for (const auto &pulse: fresh.memory().present({{cue, cue}}, 0))
        {
            cells = rng::mix64(cells ^ pulse.neuron);
        }
    }

    EXPECT_EQ(cells, 1623727258526418423u) << "saved memories are stored per cell, so this mapping belongs to the memory version";
}

TEST(Conditioning, AnOlderSaveTakesEveryUpgradeInOrder)
{
    const std::array<Upgrade, 2> steps{append<2>, append<3>};
    const std::vector saved{std::byte{1}};
    EXPECT_EQ(upgrade(saved, 1, steps), (std::vector{std::byte{1}, std::byte{2}, std::byte{3}}));
    EXPECT_EQ(upgrade(saved, 2, steps), (std::vector{std::byte{1}, std::byte{3}}));
    EXPECT_EQ(upgrade(saved, 3, steps), saved);
    EXPECT_ANY_THROW(upgrade(saved, 4, steps));
    EXPECT_ANY_THROW(upgrade(saved, 0, steps));
}

TEST(Conditioning, ExactCheckpointWithSimultaneousActivityAndMalformedInputs)
{
    const auto &graph = fbt::test::data_graph();
    Brain source(graph, 429, wiring());
    for (int k = 0; k < 12; ++k)
    {
        source.advance({31.0, 201.0, -55.0, 0.75}, 32, {0.7, 0.4, true, {{2, 1}, 3, 0}});
    }

    auto bytes    = Checkpoint::capture(source);
    auto restored = Checkpoint::restore(graph, wiring(), 429, bytes);
    ASSERT_NE(restored, nullptr);
    EXPECT_TRUE(Checkpoint::capture(*restored) == bytes);
    for (int k = 0; k < 60; ++k)
    {
        const CrewStimulus probe{0.8, 0.9, false, {{3, 1}, 0, k == 6 ? 2u : 0u}};
        auto expected = source.advance({}, 32, probe);
        auto actual   = restored->advance({}, 32, probe);
        ASSERT_EQ(actual.approach, expected.approach);
        ASSERT_EQ(actual.thrust, expected.thrust);
        ASSERT_TRUE(std::ranges::equal(source.network().counts(), restored->network().counts()));
    }

    EXPECT_TRUE(Checkpoint::capture(source) == Checkpoint::capture(*restored));
    EXPECT_FALSE(Checkpoint::restore(graph, wiring(), 430, bytes));
    bytes.push_back(std::byte{});
    EXPECT_FALSE(Checkpoint::restore(graph, wiring(), 429, bytes));
    bytes.resize(bytes.size() - 2);
    EXPECT_FALSE(Checkpoint::restore(graph, wiring(), 429, bytes));
    for (std::size_t i = 0; i < 30; ++i)
    {
        EXPECT_FALSE(Checkpoint::restore(graph, wiring(), 429, std::span(bytes).first(i)));
    }
}

TEST(Conditioning, CheckpointRejectsBrokenCells)
{
    const auto &graph = fbt::test::data_graph();
    Brain source(graph, 429, wiring());
    source.advance({}, 32, {0.7, 0.4, true, {{2, 1}, 3, 0}});
    const auto bytes = Checkpoint::capture(source);
    const auto cells = source.network().active_count();
    ASSERT_GT(cells, 1u);

    const auto refuses = [&](auto change)
    {
        auto broken = bytes;
        change(broken);

        return Checkpoint::restore(graph, wiring(), 429, broken) == nullptr;
    };

    const auto last = bytes.size() - sizeof(Cell);
    const auto ids  = bytes.size() - cells * (sizeof(Cell) + sizeof(std::uint32_t));
    const auto put  = [](std::vector<std::byte> &to, std::size_t offset, auto value) { std::memcpy(to.data() + offset, &value, sizeof(value)); };
    EXPECT_FALSE(refuses([](auto &) {}));
    EXPECT_TRUE(refuses([&](auto &broken) { put(broken, last, std::numeric_limits<float>::quiet_NaN()); }));
    EXPECT_TRUE(refuses([&](auto &broken) { put(broken, last + offsetof(Cell, state), 0u); }));
    EXPECT_TRUE(refuses([&](auto &broken) { put(broken, last + offsetof(Cell, state), listed_bit | 7u); }));
    EXPECT_TRUE(refuses([&](auto &broken) { put(broken, last + offsetof(Cell, spikes), 1u); }));
    EXPECT_TRUE(refuses([&](auto &broken) { put(broken, ids, graph.neuron_count); }));
    EXPECT_TRUE(refuses([&](auto &broken) { std::memcpy(broken.data() + ids, broken.data() + ids + 4, 4); }));
}

TEST(Conditioning, PairedControlsRetentionReversalAndCausalTransfer)
{
    int passed = 0;
    std::cout << "seed,base,acquired,off,unpaired,neutral,ablation,transplant,retained,similar,disjoint,extinction,reversed,opposite,stable,labile\n";
    for (std::uint32_t i = 0; i < 8; ++i)
    {
        const auto seed = 8101u + i;
        const auto a    = i * 16u + (i % 2 == 0 ? 1u : 2u);
        const auto b    = i * 16u + (i % 2 == 0 ? 2u : 1u);
        Brain animal(fbt::test::data_graph(), seed, wiring());
        const auto base = preference(animal, a, b);
        auto off        = animal;
        auto unpaired   = animal;
        auto neutral    = animal;
        auto opposite   = animal;
        auto transplant = animal;
        train(animal, a, b);
        train(off, a, b, false);
        train(unpaired, a, b, true, true);
        train(opposite, b, a);
        for (int j = 0; j < 8; ++j)
        {
            for (auto cue: {a, b})
            {
                neutral.advance({}, 32, {.experience = {{cue, cue}}});
                rest(neutral, 5900);
            }
        }

        const auto acquired = preference(animal, a, b);
        const auto control  = preference(off, a, b);
        const auto random   = preference(unpaired, a, b);
        const auto silent   = preference(neutral, a, b);
        const auto inverse  = preference(opposite, a, b);
        EXPECT_EQ(off.memory().reading().modified, 0u);
        EXPECT_EQ(off.memory().reading().pairings, 0u);
        EXPECT_GT(animal.memory().reading().pairings, 0u);

        auto ablated        = animal;
        ablated.memory()    = Memory(wiring().mushroom);
        transplant.memory() = animal.memory();
        const auto removed  = preference(ablated, a, b);
        const auto moved    = preference(transplant, a, b);
        const auto trace    = animal.memory().reading();
        rest(animal, 120000);
        EXPECT_LT(animal.memory().reading().labile, trace.labile);
        EXPECT_LT(animal.memory().reading().stable, trace.stable);
        const auto retained = preference(animal, a, b);
        const auto similar  = preference(animal, a + 2048, b + 2048);
        const auto disjoint = preference(animal, a + 4, b + 4);
        auto exposed        = animal;
        for (int j = 0; j < 100; ++j)
        {
            exposed.advance({}, 32, {.experience = {{a, b}}});
            rest(exposed, 200);
            exposed.advance({}, 32, {.experience = {{b, a}}});
            rest(exposed, 200);
        }

        rest(exposed, 20000);
        const auto extinct = preference(exposed, a, b);
        train(animal, b, a);
        const auto reversed = preference(animal, a, b);
        std::cout << seed << ',' << base << ',' << acquired << ',' << control << ',' << random << ',' << silent << ',' << removed << ',' << moved << ','
                  << retained << ',' << similar << ',' << disjoint << ',' << extinct << ',' << reversed << ',' << inverse << ',' << trace.stable << ','
                  << trace.labile << '\n';
        passed += acquired > 0.1f && acquired > control && acquired > base && acquired > random && acquired > silent && removed == control && moved > 0.1f &&
                  retained > 0.1f && similar > disjoint && retained > extinct && reversed < -0.1f && inverse < -0.1f;
    }

    EXPECT_GE(passed, 7);
}
