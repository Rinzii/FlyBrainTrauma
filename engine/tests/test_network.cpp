#include "fbt.h"
#include "model.hpp"
#include "network.hpp"
#include "rng.hpp"
#include "tiny_graph.hpp"

#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/fmanip/nextafter.hpp>

#include <gtest/gtest.h>

#include <cstdint>
#include <limits>
#include <vector>

using fbt::test::custom_graph;

namespace
{
    const std::vector<fbt::Pulse> pulse{{0, 1}};

    fbt::Cell arriving(std::uint32_t step, std::int32_t synapses)
    {
        fbt::Cell cell{};
        cell.input[step] = synapses * fbt::whole_synapse;

        return cell;
    }

    fbt::Cell holding(float voltage, float current, std::uint32_t state = fbt::listed_bit)
    {
        fbt::Cell cell{};
        cell.voltage = voltage;
        cell.current = current;
        cell.state   = state;

        return cell;
    }
}

TEST(Neuron, FiresOnTheStepItsInputArrives)
{
    for (std::uint32_t k = 0; k < fbt::window_steps; ++k)
    {
        auto cell = arriving(k, 3000);
        EXPECT_EQ(fbt::advance(cell, fbt::model::dynamics), 1u << k);
        EXPECT_EQ(cell.state & fbt::refractory_mask, k);
        EXPECT_EQ(cell.voltage, 0.0f);
        EXPECT_EQ(cell.current, 0.0f);
    }
}

TEST(Neuron, HoldsInputThatArrivesWhileItRecovers)
{
    auto cell = arriving(2, 3000);
    cell.state |= 1u << fbt::forced_shift;
    EXPECT_EQ(fbt::advance(cell, fbt::model::dynamics), 1u) << "only the forced spike";
    EXPECT_EQ(cell.state & fbt::refractory_mask, 0u);
    EXPECT_GT(cell.current, 0.0f);
    EXPECT_EQ(fbt::advance(cell, fbt::model::dynamics), 1u) << "the held input fires it on the first free step";
}

TEST(Neuron, SettlesOnceItIsQuietWithNothingWaiting)
{
    const auto settles = [](fbt::Cell cell) { return fbt::settle(cell, fbt::model::dynamics); };
    EXPECT_TRUE(settles(holding(0.02f, -0.02f)));
    EXPECT_FALSE(settles(holding(0.021f, 0.0f)));
    EXPECT_FALSE(settles(holding(0.0f, -0.021f)));
    EXPECT_FALSE(settles(holding(0.0f, 0.0f, fbt::listed_bit | 1u)));
    EXPECT_FALSE(settles(arriving(3, -1)));
}

TEST(Neuron, NoSliceIsLongEnoughForACurrentToTurnSubnormal)
{
    auto cell = holding(1.0f, fbt::model::dynamics.faint);
    ASSERT_FALSE(fbt::settle(cell, fbt::model::dynamics));
    EXPECT_EQ(cell.current, 0.0f);

    cell.current = ccm::nextafter(fbt::model::dynamics.faint, 1.0f);
    ASSERT_FALSE(fbt::settle(cell, fbt::model::dynamics));
    for (std::uint32_t step = 0; step < FBT_MAX_STEPS_PER_FRAME; step += fbt::window_steps)
    {
        fbt::advance(cell, fbt::model::dynamics);
    }

    EXPECT_GE(cell.current, std::numeric_limits<float>::min());
}

TEST(KeyedGenerator, IsAPureFunctionOfSeedStepAndNeuron)
{
    const std::uint64_t key = fbt::rng::step_key(7, 100);
    EXPECT_EQ(fbt::rng::uniform(key, 5), fbt::rng::uniform(fbt::rng::step_key(7, 100), 5));
    EXPECT_NE(fbt::rng::uniform(key, 5), fbt::rng::uniform(key, 6));
    EXPECT_NE(fbt::rng::uniform(key, 5), fbt::rng::uniform(fbt::rng::step_key(7, 101), 5));
    EXPECT_NE(fbt::rng::uniform(key, 5), fbt::rng::uniform(fbt::rng::step_key(8, 100), 5));
    double sum      = 0.0;
    float smallest  = 1.0f;
    float largest   = 0.0f;
    const int draws = 200000;
    for (int i = 0; i < draws; ++i)
    {
        const float u = fbt::rng::uniform(fbt::rng::step_key(3, static_cast<std::uint64_t>(i) / 100), static_cast<std::uint32_t>(i % 100));
        sum += u;
        smallest = ccm::min(smallest, u);
        largest  = ccm::max(largest, u);
    }

    EXPECT_GE(smallest, 0.0f);
    EXPECT_LT(largest, 1.0f);
    EXPECT_NEAR(sum / draws, 0.5, 0.003);
}

TEST(Network, StaysSilentWithNoInput)
{
    const fbt::Graph graph = custom_graph(3, {{{1, 50}}, {{2, 50}}, {}}, {1, 1, 1});
    fbt::Network network(graph, 1);
    network.run(2000);
    EXPECT_EQ(network.total_spikes(), 0u);
    EXPECT_EQ(network.active_count(), 0u);
    EXPECT_EQ(network.step_index(), 2000u);
}

TEST(Network, PoissonDrivenNeuronFiresNearItsRequestedRate)
{
    const fbt::Graph graph = custom_graph(1, {{}}, {1});
    fbt::Network network(graph, 11);
    const std::vector<std::uint32_t> driven{0};
    network.set_stimulus(driven, 100.0);
    network.run(20000);
    EXPECT_GT(network.total_spikes(), 850u) << "about 1000 spikes in 10 s at 100 Hz";
    EXPECT_LT(network.total_spikes(), 1150u) << "about 1000 spikes in 10 s at 100 Hz";
}

TEST(Network, StrongConnectionDrivesItsTargetOneDelayLater)
{
    const fbt::Graph graph = custom_graph(2, {{{1, 3000}}, {}}, {1, 1});
    fbt::Network network(graph, 1);
    network.run(4, pulse);
    EXPECT_EQ(network.spikes(0), 1u);
    EXPECT_EQ(network.spikes(1), 0u);
    network.run(4);
    EXPECT_EQ(network.spikes(1), 1u);
    network.run(400);
    EXPECT_EQ(network.total_spikes(), 2u) << "each fires once";
    EXPECT_EQ(network.active_count(), 0u) << "everything idles afterwards";
}

TEST(Network, WeakConnectionIntegratesWithoutFiring)
{
    const fbt::Graph graph = custom_graph(2, {{{1, 100}}, {}}, {1, 1});
    fbt::Network network(graph, 1);
    network.run(12, pulse);
    EXPECT_GT(network.membrane(1), fbt::model::v_rest + 0.1f) << "target depolarized";
    network.run(400);
    EXPECT_EQ(network.total_spikes(), 1u) << "only the source fired";
}

TEST(Network, RefractoryPeriodCapsTheThresholdFiringRate)
{
    const fbt::Graph graph = custom_graph(2, {{{1, 3000}}, {}}, {1, 1});
    fbt::Network network(graph, 1);
    const std::vector<std::uint32_t> source{0};
    network.set_stimulus(source, 1.0e9);
    for (std::uint32_t window = 0; window < 100; ++window)
    {
        const auto before = network.spikes(1);
        network.run(fbt::model::refractory_steps);
        EXPECT_LE(network.spikes(1) - before, 1u) << "window " << window;
    }

    EXPECT_EQ(network.spikes(0), 400u) << "forced spikes ignore the refractory period";
    EXPECT_GE(network.spikes(1), 95u);
}

TEST(Network, AddsUpInputsThatArriveAtDifferentTimes)
{
    const auto graph = custom_graph(2, {{{1, 230}}, {}}, {1, 1});
    fbt::Network once(graph, 401);
    once.run(400, pulse);
    EXPECT_EQ(once.spikes(1), 0u);

    fbt::Network twice(graph, 401);
    twice.run(20, pulse);
    twice.run(400, pulse);
    EXPECT_EQ(twice.spikes(1), 1u);
}

TEST(Network, EqualExcitationAndInhibitionArrivingTogetherCancel)
{
    const fbt::Graph graph = custom_graph(3, {{{2, 3000}}, {{2, 3000}}, {}}, {1, -1, 1});
    fbt::Network network(graph, 1);
    const std::vector<fbt::Pulse> both{{0, 1}, {1, 1}};
    network.run(400, both);
    EXPECT_EQ(network.total_spikes(), 2u) << "target stays silent";
    EXPECT_EQ(network.active_count(), 0u) << "pending input canceled and everything idles";
}

TEST(Network, CountsClearAndRunsAreDeterministicPerSeed)
{
    const fbt::Graph graph = custom_graph(4, {{{1, 2000}, {2, 2000}}, {{3, 2000}}, {{3, 2000}}, {}}, {1, 1, 1, 1});
    auto run               = [&](std::uint64_t seed)
    {
        fbt::Network network(graph, seed);
        const std::vector<std::uint32_t> source{0};
        network.set_stimulus(source, 150.0);
        network.run(2000);

        return network.total_spikes();
    };

    EXPECT_EQ(run(5), run(5));
    EXPECT_TRUE(run(5) != run(6) || run(5) != run(7)) << "different seeds differ";

    fbt::Network network(graph, 9);
    const std::vector<std::uint32_t> source{0};
    const std::vector<std::uint32_t> pair{1, 2};
    network.set_stimulus(source, 150.0);
    network.run(200);
    EXPECT_EQ(network.spikes(pair), network.spikes(1) + network.spikes(2));
    EXPECT_GT(network.spikes(0), 0u);
    network.clear_counts();
    EXPECT_EQ(network.spikes(0), 0u);
    EXPECT_EQ(network.spikes(pair), 0u);
}
